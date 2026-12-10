using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Threading.Channels;
using System.Threading.Tasks;
using ChaffSplitter.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wave;

namespace ChaffSplitter.Audio;

public sealed class SpeechSegment
{
    public required Guid UtteranceId { get; init; }
    public required bool IsInterim { get; init; }
    public required CommChannelKind Channel { get; init; }
    public required string SourceLabel { get; init; }
    public required float[] Samples16k { get; init; }
    public required DateTime StartedAt { get; init; }
    public double DurationSeconds => Samples16k.Length / 16000.0;
}

/// <summary>
/// Manages live capture from Process Loopback, Output Loopback, or Input device,
/// applies 95 Hz high-pass radio rumble filtering, runs VAD with 300ms pre-roll,
/// emits live mid-speech interim previews every 1.75s, and flushes completed utterances.
/// </summary>
public sealed class AudioPipelineChannel : IDisposable
{
    private const int SampleRate = 16000;
    private const int PreRollSamples = SampleRate * 300 / 1000;      // 300ms pre-roll
    private const int MinSpeechSamples = SampleRate * 260 / 1000;    // Ignore <260ms clicks
    private const int InterimStepSamples = SampleRate * 1750 / 1000; // Live preview every 1.75s of active speech

    private readonly CommChannelKind _channelKind;
    private readonly ChannelWriter<SpeechSegment> _segmentWriter;

    private ProcessLoopbackCapture? _processCapture;
    private IWaveIn? _deviceCapture;
    private MMDevice? _sessionGateDevice;
    private string? _sessionGateProcessName;
    private int _sessionGateTargetPid;
    private readonly List<AudioSessionControl> _gatedSessions = new();
    private DateTime _lastGateSessionRefresh = DateTime.MinValue;
    private DateTime _lastGatePeakPoll = DateTime.MinValue;
    private long _gateOpenUntilTicks;
    private double _deviceResamplePos;
    private float[] _deviceMonoBuf = new float[16384];
    private float[] _device16kBuf = new float[8192];

    // 95 Hz 1st-order high-pass filter state at 16 kHz (removes DC offset & mic boom rumble)
    private float _hpPrevIn;
    private float _hpPrevOut;
    private const float HighPassAlpha = 0.964f;

    // VAD & streaming state
    private readonly float[] _preRollRing = new float[PreRollSamples];
    private int _preRollWritePos;
    private int _preRollFilled;
    private readonly List<float> _activeBuffer = new(SampleRate * 12);
    private bool _inSpeech;
    private int _silenceSamplesAccum;
    private int _nextInterimSampleMark;
    private Guid _currentUtteranceId;
    private DateTime _utteranceStart;

    // Tunable parameters
    public double VadThresholdDb { get; set; } = -38.0;
    public int SilenceSplitMs { get; set; } = 380;
    public int MaxSegmentSeconds { get; set; } = 6;
    public bool EnableLiveInterimPreview { get; set; } = true;
    public string SourceLabel { get; set; } = "SRS";

    // Optional backpressure callbacks to prevent mid-sentence GPU/CPU queue pile-ups
    public Func<bool>? ShouldDeferInterimSnapshot { get; set; }
    public Func<int>? DynamicInterimStepSamples { get; set; }

    public AudioTargetInfo? CurrentTarget { get; private set; }
    public bool IsRunning { get; private set; }
    public bool IsInActiveSpeech => _inSpeech;

    public event Action<double, double, bool>? LevelUpdated;
    public event Action<string>? StatusChanged;

    private DateTime _lastMeterEmit = DateTime.MinValue;

    public AudioPipelineChannel(CommChannelKind channelKind, ChannelWriter<SpeechSegment> segmentWriter)
    {
        _channelKind = channelKind;
        _segmentWriter = segmentWriter;
    }

    public async Task StartAsync(AudioTargetInfo target)
    {
        Stop();
        ResetVadState();
        CurrentTarget = target;

        try
        {
            if (target.Mode == CaptureSourceMode.ProcessLoopback)
            {
                try
                {
                    // Always use kernel-isolated WASAPI Process Loopback (VIRTUAL_AUDIO_DEVICE_PROCESS_LOOPBACK +
                    // IncludeTargetProcessTree): captures ONLY the target process tree across ALL endpoints
                    // (Default Multimedia, Default Communications / A50 Voice, and custom devices) with zero cross-bleed
                    // when SRS and Discord speak simultaneously on the same headset.
                    _processCapture = new ProcessLoopbackCapture(target.ProcessId);
                    _processCapture.SamplesAvailable += OnSamples16k;
                    _processCapture.CaptureError += err => StatusChanged?.Invoke($"Capture stopped: {err}");
                    await _processCapture.StartAsync().ConfigureAwait(false);
                    IsRunning = true;
                    string devSuffix = !string.IsNullOrWhiteSpace(target.ActiveSessionDeviceName)
                        ? $" · {target.ActiveSessionDeviceName}"
                        : string.Empty;
                    StatusChanged?.Invoke($"Isolated capture: {target.ProcessName}.exe (PID {target.ProcessId}){devSuffix}");
                }
                catch when (!string.IsNullOrEmpty(target.ActiveSessionDeviceId))
                {
                    // Legacy fallback ONLY if ActivateAudioInterfaceAsync is unsupported (older pre-20348 Windows 10)
                    _processCapture?.Dispose();
                    _processCapture = null;
                    using var enumerator = new MMDeviceEnumerator();
                    var targetDevice = enumerator.GetDevice(target.ActiveSessionDeviceId);
                    _sessionGateDevice = targetDevice;
                    _sessionGateProcessName = target.ProcessName;
                    _sessionGateTargetPid = target.ProcessId;
                    RefreshGatedSessions();
                    var loopback = new WasapiLoopbackCapture(targetDevice);
                    HookDeviceCapture(loopback, useProcessSessionGate: true);
                    loopback.StartRecording();
                    IsRunning = true;
                    StatusChanged?.Invoke($"Legacy capture: {target.ProcessName}.exe via {target.ActiveSessionDeviceName}");
                }
            }
            else if (target.Mode == CaptureSourceMode.SystemOutputLoopback)
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(target.DeviceId);
                var loopback = new WasapiLoopbackCapture(device);
                HookDeviceCapture(loopback);
                loopback.StartRecording();
                IsRunning = true;
                StatusChanged?.Invoke($"Capturing output: {target.ProcessName}");
            }
            else
            {
                using var enumerator = new MMDeviceEnumerator();
                var device = enumerator.GetDevice(target.DeviceId);
                var mic = new WasapiCapture(device);
                HookDeviceCapture(mic);
                mic.StartRecording();
                IsRunning = true;
                StatusChanged?.Invoke($"Capturing input: {target.ProcessName}");
            }
        }
        catch (Exception ex)
        {
            IsRunning = false;
            StatusChanged?.Invoke($"Failed to attach: {ex.Message}");
        }
    }

    private void RefreshGatedSessions()
    {
        foreach (var old in _gatedSessions)
        {
            try { old.Dispose(); } catch { }
        }
        _gatedSessions.Clear();
        _lastGateSessionRefresh = DateTime.UtcNow;

        if (_sessionGateDevice == null || string.IsNullOrWhiteSpace(_sessionGateProcessName))
            return;

        string clean = _sessionGateProcessName.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        var pids = new HashSet<int>();
        if (_sessionGateTargetPid > 0)
            pids.Add(_sessionGateTargetPid);

        try
        {
            foreach (var p in Process.GetProcessesByName(clean))
            {
                try { pids.Add(p.Id); } catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        if (pids.Count == 0)
            return;

        try
        {
            var sessions = _sessionGateDevice.AudioSessionManager.Sessions;
            for (int i = 0; i < sessions.Count; i++)
            {
                var s = sessions[i];
                int pid = 0;
                try { pid = (int)s.GetProcessID; } catch { }
                if (pid > 0 && pids.Contains(pid))
                {
                    _gatedSessions.Add(s);
                }
                else
                {
                    try { s.Dispose(); } catch { }
                }
            }
        }
        catch { }
    }

    private bool IsTargetProcessProducingAudio()
    {
        var now = DateTime.UtcNow;
        if ((now - _lastGateSessionRefresh).TotalSeconds >= 5.0)
        {
            RefreshGatedSessions();
        }

        if ((now - _lastGatePeakPoll).TotalMilliseconds >= 30)
        {
            _lastGatePeakPoll = now;
            float maxPeak = 0f;
            for (int i = 0; i < _gatedSessions.Count; i++)
            {
                try
                {
                    var s = _gatedSessions[i];
                    if (s.State == AudioSessionState.AudioSessionStateActive)
                    {
                        float p = s.AudioMeterInformation.MasterPeakValue;
                        if (p > maxPeak)
                            maxPeak = p;
                    }
                }
                catch { }
            }

            if (maxPeak > 0.0012f)
            {
                _gateOpenUntilTicks = now.AddMilliseconds(220).Ticks;
            }
        }

        return now.Ticks <= _gateOpenUntilTicks;
    }

    private unsafe void HookDeviceCapture(IWaveIn waveIn, bool useProcessSessionGate = false)
    {
        _deviceCapture = waveIn;
        _deviceResamplePos = 0;
        var fmt = waveIn.WaveFormat;
        double step = (double)fmt.SampleRate / SampleRate;

        waveIn.DataAvailable += (_, args) =>
        {
            if (args.BytesRecorded <= 0)
                return;

            int bytesPerFrame = fmt.BlockAlign > 0 ? fmt.BlockAlign : (fmt.BitsPerSample / 8) * fmt.Channels;
            if (bytesPerFrame <= 0)
                return;

            int frames = args.BytesRecorded / bytesPerFrame;
            if (_deviceMonoBuf.Length < frames)
                _deviceMonoBuf = new float[frames * 2];

            if (useProcessSessionGate && !IsTargetProcessProducingAudio())
            {
                Array.Clear(_deviceMonoBuf, 0, frames);
            }
            else
            {
                fixed (byte* pBytes = args.Buffer)
                {
                    ProcessLoopbackCapture.ConvertFramesToMonoFloat((IntPtr)pBytes, frames, fmt, _deviceMonoBuf);
                }
            }

            int count16k = ProcessLoopbackCapture.DownsampleTo16k(_deviceMonoBuf, frames, step, ref _deviceResamplePos, ref _device16kBuf);
            if (count16k > 0)
            {
                OnSamples16k(_device16kBuf, count16k);
            }
        };

        waveIn.RecordingStopped += (_, args) =>
        {
            if (args.Exception != null)
            {
                IsRunning = false;
                StatusChanged?.Invoke($"Device stopped: {args.Exception.Message}");
            }
        };
    }

    private void OnSamples16k(float[] samples, int count)
    {
        if (count <= 0)
            return;

        // Apply 95 Hz high-pass filter in-place & measure speech band RMS
        double sumSq = 0.0;
        for (int i = 0; i < count; i++)
        {
            float x = samples[i];
            float y = HighPassAlpha * (_hpPrevOut + x - _hpPrevIn);
            _hpPrevIn = x;
            _hpPrevOut = y;
            samples[i] = y;
            sumSq += y * y;
        }

        double rms = Math.Sqrt(sumSq / count);
        double db = rms > 1e-6 ? 20.0 * Math.Log10(rms) : -80.0;
        bool aboveThreshold = db >= VadThresholdDb;

        var now = DateTime.UtcNow;
        if ((now - _lastMeterEmit).TotalMilliseconds >= 50)
        {
            _lastMeterEmit = now;
            double norm = Math.Clamp((db + 60.0) / 60.0, 0.0, 1.0);
            try { LevelUpdated?.Invoke(norm, Math.Clamp(db, -60.0, 0.0), _inSpeech || aboveThreshold); } catch { }
        }

        if (!_inSpeech)
        {
            if (aboveThreshold)
            {
                _inSpeech = true;
                _silenceSamplesAccum = 0;
                _currentUtteranceId = Guid.NewGuid();
                _utteranceStart = DateTime.Now;
                _nextInterimSampleMark = GetEffectiveInterimStepSamples();
                _activeBuffer.Clear();

                if (_preRollFilled > 0)
                {
                    int start = _preRollFilled < PreRollSamples ? 0 : _preRollWritePos;
                    for (int i = 0; i < _preRollFilled; i++)
                    {
                        _activeBuffer.Add(_preRollRing[(start + i) % PreRollSamples]);
                    }
                }

                for (int i = 0; i < count; i++)
                    _activeBuffer.Add(samples[i]);
            }
            else
            {
                PushToPreRoll(samples, count);
            }
        }
        else
        {
            for (int i = 0; i < count; i++)
                _activeBuffer.Add(samples[i]);

            if (aboveThreshold)
            {
                _silenceSamplesAccum = 0;
            }
            else
            {
                _silenceSamplesAccum += count;
            }

            int splitSilenceSamples = SampleRate * Math.Clamp(SilenceSplitMs, 220, 2000) / 1000;
            int maxSamples = SampleRate * Math.Clamp(MaxSegmentSeconds, 3, 20);

            if (_silenceSamplesAccum >= splitSilenceSamples || _activeBuffer.Count >= maxSamples)
            {
                FlushSegment();
            }
            else if (EnableLiveInterimPreview && _activeBuffer.Count >= _nextInterimSampleMark)
            {
                if (ShouldDeferInterimSnapshot?.Invoke() == true)
                {
                    // Engine is mid-inference; defer interim preview by 400ms instead of piling onto GPU queue
                    _nextInterimSampleMark = _activeBuffer.Count + (SampleRate * 400 / 1000);
                }
                else
                {
                    _nextInterimSampleMark = _activeBuffer.Count + GetEffectiveInterimStepSamples();
                    EmitInterimSnapshot();
                }
            }
        }
    }

    private int GetEffectiveInterimStepSamples()
    {
        int dynamicStep = DynamicInterimStepSamples?.Invoke() ?? InterimStepSamples;
        return Math.Clamp(dynamicStep, SampleRate * 1400 / 1000, SampleRate * 4500 / 1000);
    }

    private void EmitInterimSnapshot()
    {
        var snap = _activeBuffer.ToArray();
        NormalizeSpeechCleanly(snap);

        _segmentWriter.TryWrite(new SpeechSegment
        {
            UtteranceId = _currentUtteranceId,
            IsInterim = true,
            Channel = _channelKind,
            SourceLabel = SourceLabel,
            Samples16k = snap,
            StartedAt = _utteranceStart
        });
    }

    private void PushToPreRoll(float[] samples, int count)
    {
        for (int i = 0; i < count; i++)
        {
            _preRollRing[_preRollWritePos] = samples[i];
            _preRollWritePos = (_preRollWritePos + 1) % PreRollSamples;
            if (_preRollFilled < PreRollSamples)
                _preRollFilled++;
        }
    }

    private void FlushSegment()
    {
        int activeCount = Math.Max(0, _activeBuffer.Count - (_silenceSamplesAccum / 2));
        int speechEstimate = _activeBuffer.Count - _silenceSamplesAccum;

        if (speechEstimate >= MinSpeechSamples && activeCount >= MinSpeechSamples)
        {
            var arr = new float[activeCount];
            _activeBuffer.CopyTo(0, arr, 0, activeCount);
            NormalizeSpeechCleanly(arr);

            _segmentWriter.TryWrite(new SpeechSegment
            {
                UtteranceId = _currentUtteranceId,
                IsInterim = false,
                Channel = _channelKind,
                SourceLabel = SourceLabel,
                Samples16k = arr,
                StartedAt = _utteranceStart
            });
        }

        _activeBuffer.Clear();
        _inSpeech = false;
        _silenceSamplesAccum = 0;
        _preRollFilled = 0;
        _preRollWritePos = 0;
    }

    private static void NormalizeSpeechCleanly(float[] samples)
    {
        float peak = 0f;
        double sumSq = 0.0;
        for (int i = 0; i < samples.Length; i++)
        {
            float a = MathF.Abs(samples[i]);
            if (a > peak) peak = a;
            sumSq += samples[i] * samples[i];
        }

        double rms = Math.Sqrt(sumSq / Math.Max(1, samples.Length));
        // Only boost genuine voice energy (avoid boosting near-silent static hiss)
        if (rms > 0.004 && peak > 0.01f && peak < 0.65f)
        {
            float gain = MathF.Min(0.82f / peak, 5.5f);
            for (int i = 0; i < samples.Length; i++)
            {
                samples[i] = Math.Clamp(samples[i] * gain, -1.0f, 1.0f);
            }
        }
    }

    private void ResetVadState()
    {
        _activeBuffer.Clear();
        _inSpeech = false;
        _silenceSamplesAccum = 0;
        _preRollFilled = 0;
        _preRollWritePos = 0;
        _hpPrevIn = 0;
        _hpPrevOut = 0;
    }

    public void Stop(bool flushPending = true)
    {
        IsRunning = false;
        if (flushPending && _inSpeech && _activeBuffer.Count >= MinSpeechSamples)
        {
            FlushSegment();
        }

        if (_processCapture != null)
        {
            _processCapture.Dispose();
            _processCapture = null;
        }

        if (_deviceCapture != null)
        {
            try { _deviceCapture.StopRecording(); } catch { }
            _deviceCapture.Dispose();
            _deviceCapture = null;
        }

        foreach (var s in _gatedSessions)
        {
            try { s.Dispose(); } catch { }
        }
        _gatedSessions.Clear();

        if (_sessionGateDevice != null)
        {
            try { _sessionGateDevice.Dispose(); } catch { }
            _sessionGateDevice = null;
        }
        _sessionGateProcessName = null;
        _sessionGateTargetPid = 0;
        _gateOpenUntilTicks = 0;

        LevelUpdated?.Invoke(0.0, -60.0, false);
    }

    public void Dispose()
    {
        Stop(flushPending: false);
    }
}
