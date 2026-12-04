namespace ChaffSplitter.Models;

public enum CaptureSourceMode
{
    ProcessLoopback = 0,
    SystemOutputLoopback = 1,
    MicrophoneInput = 2
}

public class AudioTargetInfo
{
    public CaptureSourceMode Mode { get; init; } = CaptureSourceMode.ProcessLoopback;
    public int ProcessId { get; init; }
    public string ProcessName { get; init; } = string.Empty;
    public string WindowTitle { get; init; } = string.Empty;
    public string DeviceId { get; init; } = string.Empty;
    public bool HasActiveAudioSession { get; init; }
    public int AudioChannelCount { get; init; } = 2;

    // Tracks which render endpoint holds this process's active session (crucial for split Game/Voice headsets like Astro A50!)
    public string ActiveSessionDeviceId { get; init; } = string.Empty;
    public string ActiveSessionDeviceName { get; init; } = string.Empty;
    public bool IsOnDefaultMultimediaEndpoint { get; init; } = true;

    public string DisplayName
    {
        get
        {
            if (Mode == CaptureSourceMode.SystemOutputLoopback)
                return $"[Output Device] {ProcessName}";
            if (Mode == CaptureSourceMode.MicrophoneInput)
                return $"[Input Mic/Cable] {ProcessName}";

            var sessionBadge = HasActiveAudioSession ? "🔊 " : "";
            var endpointHint = (!string.IsNullOrEmpty(ActiveSessionDeviceName) && !IsOnDefaultMultimediaEndpoint)
                ? $" [{ShortenDevice(ActiveSessionDeviceName)}]"
                : "";
            var titleSuffix = string.IsNullOrWhiteSpace(WindowTitle)
                ? ""
                : $" — {(WindowTitle.Length > 28 ? WindowTitle[..28] + "…" : WindowTitle)}";
            return $"{sessionBadge}{ProcessName}.exe (PID {ProcessId}){endpointHint}{titleSuffix}";
        }
    }

    private static string ShortenDevice(string name) =>
        name.Length > 22 ? name[..22] + "…" : name;

    public override string ToString() => DisplayName;
}
