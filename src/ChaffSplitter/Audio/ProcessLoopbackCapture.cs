using System;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using NAudio.CoreAudioApi;
using NAudio.Wave;

namespace ChaffSplitter.Audio;

/// <summary>
/// Captures audio from a specific Windows Process ID using WASAPI Process Loopback
/// (VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK) with zero virtual audio cables, and emits
/// 16 kHz mono float[-1..1] frames ready for VAD & Whisper.
/// </summary>
public sealed class ProcessLoopbackCapture : IDisposable
{
    public const int OutputSampleRate = 16000;

    private AudioClient? _audioClient;
    private AudioCaptureClient? _captureClient;
    private EventWaitHandle? _frameEvent;
    private CancellationTokenSource? _cts;
    private Task? _captureTask;
    private WaveFormat _captureFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);

    public int TargetProcessId { get; }
    public bool IsCapturing { get; private set; }

    /// <summary>
    /// Invoked on background capture thread with 16 kHz mono float samples.
    /// </summary>
    public event Action<float[], int>? SamplesAvailable;

    public event Action<string>? CaptureError;

    public ProcessLoopbackCapture(int targetProcessId)
    {
        TargetProcessId = targetProcessId;
    }

    public async Task StartAsync(CancellationToken externalToken = default)
    {
        if (IsCapturing)
            return;

        var activationParams = new AudioClientActivationParams
        {
            ActivationType = AudioClientActivationType.ProcessLoopback,
            ProcessLoopbackParams = new AudioClientProcessLoopbackParams
            {
                TargetProcessId = (uint)TargetProcessId,
                ProcessLoopbackMode = ProcessLoopbackMode.IncludeTargetProcessTree
            }
        };

        int paramsSize = Marshal.SizeOf<AudioClientActivationParams>();
        IntPtr pParams = Marshal.AllocCoTaskMem(paramsSize);
        IntPtr pPropVariant = Marshal.AllocCoTaskMem(Marshal.SizeOf<PropVariantBlob>());

        try
        {
            Marshal.StructureToPtr(activationParams, pParams, false);

            var propVariant = new PropVariantBlob
            {
                vt = NativeWasapiInterop.VT_BLOB,
                blob = new BlobData
                {
                    Length = (uint)paramsSize,
                    Data = pParams
                }
            };
            Marshal.StructureToPtr(propVariant, pPropVariant, false);

            var handler = new CompletionHandler();
            int hr = NativeWasapiInterop.ActivateAudioInterfaceAsync(
                NativeWasapiInterop.VirtualAudioDeviceProcessLoopback,
                NativeWasapiInterop.IID_IAudioClient,
                pPropVariant,
                handler,
                out var asyncOp);

            if (hr < 0)
                Marshal.ThrowExceptionForHR(hr);

            using var reg = externalToken.Register(() => { });
            var rawClient = await handler.Task.ConfigureAwait(false);
            if (asyncOp != null && Marshal.IsComObject(asyncOp))
                Marshal.ReleaseComObject(asyncOp);

            _audioClient = new AudioClient(rawClient);

            // Process loopback clients do NOT implement GetMixFormat(); specify explicit PCM/Float format.
            _captureFormat = WaveFormat.CreateIeeeFloatWaveFormat(48000, 2);
            const AudioClientStreamFlags flags =
                AudioClientStreamFlags.Loopback |
                AudioClientStreamFlags.EventCallback |
                AudioClientStreamFlags.AutoConvertPcm |
                AudioClientStreamFlags.SrcDefaultQuality;

            _audioClient.Initialize(
                AudioClientShareMode.Shared,
                flags,
                2_000_000, // 200ms buffer in 100-ns units
                0,
                _captureFormat,
                Guid.Empty);

            _frameEvent = new EventWaitHandle(false, EventResetMode.AutoReset);
            _audioClient.SetEventHandle(_frameEvent.SafeWaitHandle.DangerousGetHandle());
            _captureClient = _audioClient.AudioCaptureClient;

            _cts = new CancellationTokenSource();
            _audioClient.Start();
            IsCapturing = true;
            _captureTask = Task.Run(() => CaptureLoop(_cts.Token));
        }
        finally
        {
            Marshal.FreeCoTaskMem(pPropVariant);
            Marshal.FreeCoTaskMem(pParams);
        }
    }

    private void CaptureLoop(CancellationToken token)
    {
        float[] mono48k = new float[16384];
        float[] out16k = new float[8192];
        double resamplePos = 0.0;
        double step = (double)_captureFormat.SampleRate / OutputSampleRate; // 48000 / 16000 = 3.0

        try
        {
            while (!token.IsCancellationRequested && _captureClient != null && _frameEvent != null)
            {
                _frameEvent.WaitOne(60);
                if (token.IsCancellationRequested)
                    break;

                int packetSize = _captureClient.GetNextPacketSize();
                while (packetSize > 0 && !token.IsCancellationRequested)
                {
                    IntPtr pBuffer = _captureClient.GetBuffer(out int numFramesRead, out AudioClientBufferFlags bufferFlags);
                    try
                    {
                        if (numFramesRead > 0)
                        {
                            if (mono48k.Length < numFramesRead)
                                mono48k = new float[numFramesRead * 2];

                            if ((bufferFlags & AudioClientBufferFlags.Silent) != 0)
                            {
                                Array.Clear(mono48k, 0, numFramesRead);
                            }
                            else
                            {
                                ConvertFramesToMonoFloat(pBuffer, numFramesRead, _captureFormat, mono48k);
                            }

                            int outCount = DownsampleTo16k(mono48k, numFramesRead, step, ref resamplePos, ref out16k);
                            if (outCount > 0)
                            {
                                SamplesAvailable?.Invoke(out16k, outCount);
                            }
                        }
                    }
                    finally
                    {
                        _captureClient.ReleaseBuffer(numFramesRead);
                    }

                    packetSize = _captureClient.GetNextPacketSize();
                }
            }
        }
        catch (Exception ex) when (!token.IsCancellationRequested)
        {
            CaptureError?.Invoke(ex.Message);
        }
    }

    private static readonly Guid IeeeFloatSubFormat = new("00000003-0000-0010-8000-00aa00389b71");

    public static unsafe void ConvertFramesToMonoFloat(IntPtr pBuffer, int frames, WaveFormat fmt, float[] destMono)
    {
        int channels = fmt.Channels;
        if (fmt.Encoding == WaveFormatEncoding.IeeeFloat || (fmt is WaveFormatExtensible ext && ext.SubFormat == IeeeFloatSubFormat))
        {
            float* src = (float*)pBuffer.ToPointer();
            if (channels == 1)
            {
                for (int i = 0; i < frames; i++)
                    destMono[i] = src[i];
            }
            else
            {
                // Smart stereo downmix: if user panned SRS to Left-only or Right-only,
                // preserve full signal energy instead of halving amplitude!
                float absSumL = 0f, absSumR = 0f;
                for (int i = 0; i < frames; i++)
                {
                    absSumL += MathF.Abs(src[i * channels]);
                    absSumR += MathF.Abs(src[i * channels + 1]);
                }

                bool leftSilent = absSumL < 1e-5f && absSumR >= 1e-5f;
                bool rightSilent = absSumR < 1e-5f && absSumL >= 1e-5f;

                for (int i = 0; i < frames; i++)
                {
                    float l = src[i * channels];
                    float r = src[i * channels + 1];
                    if (leftSilent) destMono[i] = r;
                    else if (rightSilent) destMono[i] = l;
                    else destMono[i] = (l + r) * 0.5f;
                }
            }
        }
        else if (fmt.BitsPerSample == 16)
        {
            short* src = (short*)pBuffer.ToPointer();
            for (int i = 0; i < frames; i++)
            {
                if (channels == 1)
                {
                    destMono[i] = src[i] / 32768f;
                }
                else
                {
                    float l = src[i * channels] / 32768f;
                    float r = src[i * channels + 1] / 32768f;
                    destMono[i] = (MathF.Abs(l) < 1e-4f) ? r : (MathF.Abs(r) < 1e-4f ? l : (l + r) * 0.5f);
                }
            }
        }
    }

    public static int DownsampleTo16k(float[] monoSrc, int srcFrames, double step, ref double pos, ref float[] out16k)
    {
        if (Math.Abs(step - 1.0) < 0.001)
        {
            if (out16k.Length < srcFrames)
                out16k = new float[srcFrames * 2];
            Array.Copy(monoSrc, 0, out16k, 0, srcFrames);
            return srcFrames;
        }

        int maxOut = (int)(srcFrames / step) + 4;
        if (out16k.Length < maxOut)
            out16k = new float[maxOut * 2];

        // Simple 3-tap box anti-alias filter when step ~ 3.0 (48k -> 16k)
        int outIdx = 0;
        while ((int)pos < srcFrames)
        {
            int idx = (int)pos;
            float s0 = monoSrc[idx];
            float sPrev = idx > 0 ? monoSrc[idx - 1] : s0;
            float sNext = idx + 1 < srcFrames ? monoSrc[idx + 1] : s0;
            out16k[outIdx++] = (sPrev * 0.25f) + (s0 * 0.5f) + (sNext * 0.25f);
            pos += step;
        }

        pos -= srcFrames;
        if (pos < 0) pos = 0;
        return outIdx;
    }

    public void Stop()
    {
        if (!IsCapturing && _cts == null)
            return;

        IsCapturing = false;
        try { _cts?.Cancel(); } catch { }
        try { _frameEvent?.Set(); } catch { }
        try { _captureTask?.Wait(500); } catch { }
        try { _audioClient?.Stop(); } catch { }

        _captureClient?.Dispose();
        _captureClient = null;

        _audioClient?.Dispose();
        _audioClient = null;

        _frameEvent?.Dispose();
        _frameEvent = null;

        _cts?.Dispose();
        _cts = null;
    }

    public void Dispose()
    {
        Stop();
    }
}
