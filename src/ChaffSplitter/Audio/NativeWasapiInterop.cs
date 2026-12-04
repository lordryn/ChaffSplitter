using System;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using NAudio.CoreAudioApi.Interfaces;
using NAudio.Wasapi.CoreAudioApi.Interfaces;

namespace ChaffSplitter.Audio;

internal enum AudioClientActivationType : int
{
    Default = 0,
    ProcessLoopback = 1
}

internal enum ProcessLoopbackMode : int
{
    IncludeTargetProcessTree = 0,
    ExcludeTargetProcessTree = 1
}

[StructLayout(LayoutKind.Sequential)]
internal struct AudioClientProcessLoopbackParams
{
    public uint TargetProcessId;
    public ProcessLoopbackMode ProcessLoopbackMode;
}

[StructLayout(LayoutKind.Sequential)]
internal struct AudioClientActivationParams
{
    public AudioClientActivationType ActivationType;
    public AudioClientProcessLoopbackParams ProcessLoopbackParams;
}

[StructLayout(LayoutKind.Sequential)]
internal struct BlobData
{
    public uint Length;
    public IntPtr Data;
}

[StructLayout(LayoutKind.Sequential)]
internal struct PropVariantBlob
{
    public ushort vt;
    public ushort wReserved1;
    public ushort wReserved2;
    public ushort wReserved3;
    public BlobData blob;
    public IntPtr padding;
}

[ComImport]
[Guid("1C158861-B533-4B30-B1CF-E853E51C59B8")]
[InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
internal interface IChannelAudioVolume
{
    [PreserveSig]
    int GetChannelCount(out uint dwCount);

    [PreserveSig]
    int SetChannelVolume(uint dwIndex, float fLevel, ref Guid EventContext);

    [PreserveSig]
    int GetChannelVolume(uint dwIndex, out float pfLevel);

    [PreserveSig]
    int SetAllVolumes(uint dwCount, [In, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] pfVolumes, ref Guid EventContext);

    [PreserveSig]
    int GetAllVolumes(uint dwCount, [Out, MarshalAs(UnmanagedType.LPArray, SizeParamIndex = 0)] float[] pfVolumes);
}

internal sealed class CompletionHandler : IActivateAudioInterfaceCompletionHandler
{
    private readonly TaskCompletionSource<IAudioClient> _tcs =
        new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task<IAudioClient> Task => _tcs.Task;

    public void ActivateCompleted(IActivateAudioInterfaceAsyncOperation activateOperation)
    {
        try
        {
            activateOperation.GetActivateResult(out int hr, out object unk);
            if (hr < 0)
            {
                _tcs.TrySetException(Marshal.GetExceptionForHR(hr) ?? new COMException("Process loopback activation failed.", hr));
                return;
            }

            if (unk is IAudioClient audioClient)
            {
                _tcs.TrySetResult(audioClient);
            }
            else
            {
                _tcs.TrySetException(new InvalidCastException("Activated COM object does not implement IAudioClient."));
            }
        }
        catch (Exception ex)
        {
            _tcs.TrySetException(ex);
        }
    }
}

internal static class NativeWasapiInterop
{
    public const string VirtualAudioDeviceProcessLoopback = @"VAD\Process_Loopback";
    public const ushort VT_BLOB = 65;

    public static readonly Guid IID_IAudioClient = new("1CB9AD4C-DBFA-4c32-B178-C2F568A703B2");

    [DllImport("Mmdevapi.dll", ExactSpelling = true, PreserveSig = true)]
    public static extern int ActivateAudioInterfaceAsync(
        [In, MarshalAs(UnmanagedType.LPWStr)] string deviceInterfacePath,
        [In, MarshalAs(UnmanagedType.LPStruct)] Guid riid,
        IntPtr activationParams,
        [In] IActivateAudioInterfaceCompletionHandler completionHandler,
        out IActivateAudioInterfaceAsyncOperation activationOperation);
}
