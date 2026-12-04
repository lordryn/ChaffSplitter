using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Reflection;
using ChaffSplitter.Models;
using NAudio.CoreAudioApi;
using NAudio.CoreAudioApi.Interfaces;

namespace ChaffSplitter.Audio;

public sealed class AudioSessionPanService
{
    private static readonly FieldInfo? RawComSessionField =
        typeof(AudioSessionControl).GetField("audioSessionControlInterface", BindingFlags.NonPublic | BindingFlags.Instance);

    private readonly HashSet<string> _touchedProcessNames = new(StringComparer.OrdinalIgnoreCase);

    private sealed record ProcSessionInfo(
        int Pid,
        bool IsActiveState,
        int ChannelCount,
        string DeviceId,
        string DeviceName,
        bool IsDefaultMultimedia);

    public List<AudioTargetInfo> DiscoverTargets()
    {
        var sessionByPid = new Dictionary<int, ProcSessionInfo>();
        var sessionByName = new Dictionary<string, ProcSessionInfo>(StringComparer.OrdinalIgnoreCase);
        var outputDevices = new List<AudioTargetInfo>();
        var inputDevices = new List<AudioTargetInfo>();
        string defaultMultimediaId = string.Empty;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                using var defDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultMultimediaId = defDev.ID;
            }
            catch { }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                string devId = device.ID;
                string devName = device.FriendlyName;
                bool isDefMulti = string.Equals(devId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase);

                outputDevices.Add(new AudioTargetInfo
                {
                    Mode = CaptureSourceMode.SystemOutputLoopback,
                    DeviceId = devId,
                    ProcessName = devName
                });

                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var s = sessions[i];
                        int pid = (int)s.GetProcessID;
                        if (pid <= 0) continue;

                        bool isActive = s.State == AudioSessionState.AudioSessionStateActive;
                        int chCount = GetSessionChannelCount(s);
                        var info = new ProcSessionInfo(pid, isActive, chCount, devId, devName, isDefMulti);

                        if (!sessionByPid.TryGetValue(pid, out var prev) || (isActive && !prev.IsActiveState))
                            sessionByPid[pid] = info;

                        try
                        {
                            using var p = Process.GetProcessById(pid);
                            if (!sessionByName.TryGetValue(p.ProcessName, out var prevName) || (isActive && !prevName.IsActiveState))
                                sessionByName[p.ProcessName] = info;
                        }
                        catch { }
                    }
                }
                catch { }
                finally
                {
                    device.Dispose();
                }
            }

            foreach (var mic in enumerator.EnumerateAudioEndPoints(DataFlow.Capture, DeviceState.Active))
            {
                inputDevices.Add(new AudioTargetInfo
                {
                    Mode = CaptureSourceMode.MicrophoneInput,
                    DeviceId = mic.ID,
                    ProcessName = mic.FriendlyName
                });
                mic.Dispose();
            }
        }
        catch { }

        int selfPid = Environment.ProcessId;
        var byProcessName = new Dictionary<string, AudioTargetInfo>(StringComparer.OrdinalIgnoreCase);

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id <= 4 || proc.Id == selfPid)
                    continue;

                string name = proc.ProcessName;
                if (IsIgnoredSystemProcess(name))
                    continue;

                sessionByPid.TryGetValue(proc.Id, out var directSess);
                sessionByName.TryGetValue(name, out var familySess);
                var sess = directSess ?? familySess;

                bool hasDirectActive = directSess is { IsActiveState: true };
                bool hasAnySession = sess != null;
                string title = SafeGetWindowTitle(proc);
                bool isKnownComms = IsKnownCommsProcess(name);

                if (!hasAnySession && string.IsNullOrWhiteSpace(title) && !isKnownComms)
                    continue;

                var candidate = new AudioTargetInfo
                {
                    Mode = CaptureSourceMode.ProcessLoopback,
                    ProcessId = proc.Id,
                    ProcessName = name,
                    WindowTitle = title,
                    HasActiveAudioSession = sess?.IsActiveState ?? false,
                    AudioChannelCount = sess?.ChannelCount ?? 2,
                    ActiveSessionDeviceId = sess?.DeviceId ?? string.Empty,
                    ActiveSessionDeviceName = sess?.DeviceName ?? string.Empty,
                    IsOnDefaultMultimediaEndpoint = sess?.IsDefaultMultimedia ?? true
                };

                if (!byProcessName.TryGetValue(name, out var existing))
                {
                    byProcessName[name] = candidate;
                }
                else
                {
                    bool existingDirectActive = sessionByPid.TryGetValue(existing.ProcessId, out var exS) && exS.IsActiveState;
                    // Prefer the exact PID owning the active WASAPI audio session FIRST, then main window, then lowest PID
                    bool candidateBetter =
                        (hasDirectActive && !existingDirectActive) ||
                        (hasDirectActive == existingDirectActive &&
                         !string.IsNullOrWhiteSpace(candidate.WindowTitle) && string.IsNullOrWhiteSpace(existing.WindowTitle)) ||
                        (hasDirectActive == existingDirectActive &&
                         string.IsNullOrWhiteSpace(candidate.WindowTitle) == string.IsNullOrWhiteSpace(existing.WindowTitle) &&
                         candidate.ProcessId < existing.ProcessId);

                    if (candidateBetter)
                        byProcessName[name] = candidate;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        var results = byProcessName.Values
            .OrderByDescending(t => IsKnownCommsProcess(t.ProcessName))
            .ThenByDescending(t => t.HasActiveAudioSession)
            .ThenBy(t => t.ProcessName, StringComparer.OrdinalIgnoreCase)
            .ToList();

        results.AddRange(outputDevices);
        results.AddRange(inputDevices);
        return results;
    }

    /// <summary>
    /// Lightweight background-safe lookup for a specific process pattern without enumerating
    /// all 300+ Windows processes or sending cross-process WM_GETTEXT (MainWindowTitle) messages.
    /// </summary>
    public AudioTargetInfo? FindBestProcessMatch(string pattern)
    {
        if (string.IsNullOrWhiteSpace(pattern))
            return null;

        string clean = pattern.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        var candidatePids = new HashSet<int>();
        int fallbackPid = 0;
        string matchedName = clean;

        try
        {
            var exactProcs = Process.GetProcessesByName(clean);
            foreach (var p in exactProcs)
            {
                try
                {
                    if (p.Id > 4 && p.Id != Environment.ProcessId)
                    {
                        candidatePids.Add(p.Id);
                        if (fallbackPid == 0 || p.Id < fallbackPid)
                        {
                            fallbackPid = p.Id;
                            matchedName = p.ProcessName;
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }

        if (candidatePids.Count == 0)
            return null;

        ProcSessionInfo? bestSess = null;
        string defaultMultimediaId = string.Empty;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            try
            {
                using var defDev = enumerator.GetDefaultAudioEndpoint(DataFlow.Render, Role.Multimedia);
                defaultMultimediaId = defDev.ID;
            }
            catch { }

            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    string devId = device.ID;
                    string devName = device.FriendlyName;
                    bool isDefMulti = string.Equals(devId, defaultMultimediaId, StringComparison.OrdinalIgnoreCase);

                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var s = sessions[i];
                        int pid = (int)s.GetProcessID;
                        if (!candidatePids.Contains(pid))
                            continue;

                        bool isActive = s.State == AudioSessionState.AudioSessionStateActive;
                        int chCount = GetSessionChannelCount(s);
                        var info = new ProcSessionInfo(pid, isActive, chCount, devId, devName, isDefMulti);

                        if (bestSess == null || (isActive && !bestSess.IsActiveState))
                            bestSess = info;
                    }
                }
                catch { }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch { }

        int chosenPid = bestSess?.Pid ?? fallbackPid;
        return new AudioTargetInfo
        {
            Mode = CaptureSourceMode.ProcessLoopback,
            ProcessId = chosenPid,
            ProcessName = matchedName,
            WindowTitle = string.Empty,
            HasActiveAudioSession = bestSess?.IsActiveState ?? false,
            AudioChannelCount = bestSess?.ChannelCount ?? 2,
            ActiveSessionDeviceId = bestSess?.DeviceId ?? string.Empty,
            ActiveSessionDeviceName = bestSess?.DeviceName ?? string.Empty,
            IsOnDefaultMultimediaEndpoint = bestSess?.IsDefaultMultimedia ?? true
        };
    }

    public (int MatchedSessions, int StereoPannedSessions, string StatusText) ApplyEarCupAndVolume(
        string processNameOrPattern,
        int? specificPid,
        EarCupMode cupMode,
        float masterVolume)
    {
        if (string.IsNullOrWhiteSpace(processNameOrPattern) && specificPid == null)
            return (0, 0, "No target selected");

        string cleanPattern = processNameOrPattern.Replace(".exe", "", StringComparison.OrdinalIgnoreCase).Trim();
        if (!string.IsNullOrEmpty(cleanPattern))
            _touchedProcessNames.Add(cleanPattern);

        var matchingPids = new HashSet<int>();
        if (specificPid.HasValue && specificPid.Value > 0)
            matchingPids.Add(specificPid.Value);

        if (!string.IsNullOrEmpty(cleanPattern))
        {
            try
            {
                foreach (var p in Process.GetProcessesByName(cleanPattern))
                {
                    try { matchingPids.Add(p.Id); } catch { }
                    finally { p.Dispose(); }
                }
            }
            catch { }
        }

        if (matchingPids.Count == 0)
            return (0, 0, $"Waiting for '{cleanPattern}' audio session…");

        float left = cupMode == EarCupMode.RightOnly ? 0.0f : 1.0f;
        float right = cupMode == EarCupMode.LeftOnly ? 0.0f : 1.0f;
        float master = Math.Clamp(masterVolume, 0.0f, 1.0f);

        int matched = 0;
        int stereoPanned = 0;

        try
        {
            using var enumerator = new MMDeviceEnumerator();
            foreach (var device in enumerator.EnumerateAudioEndPoints(DataFlow.Render, DeviceState.Active))
            {
                try
                {
                    var sessions = device.AudioSessionManager.Sessions;
                    for (int i = 0; i < sessions.Count; i++)
                    {
                        using var session = sessions[i];
                        int pid = (int)session.GetProcessID;
                        if (pid <= 0 || !matchingPids.Contains(pid))
                            continue;

                        matched++;
                        if (Math.Abs(session.SimpleAudioVolume.Volume - master) > 0.005f)
                            session.SimpleAudioVolume.Volume = master;

                        if (TrySetSessionStereoBalance(session, left, right))
                            stereoPanned++;
                    }
                }
                catch { }
                finally
                {
                    device.Dispose();
                }
            }
        }
        catch (Exception ex)
        {
            return (0, 0, $"Mixer error: {ex.Message}");
        }

        if (matched == 0)
            return (0, 0, $"Waiting for '{cleanPattern}' audio session…");

        string cupDesc = cupMode switch
        {
            EarCupMode.LeftOnly => "LEFT CUP ONLY",
            EarCupMode.RightOnly => "RIGHT CUP ONLY",
            _ => "BOTH CUPS"
        };

        if (stereoPanned == 0 && cupMode != EarCupMode.Both)
            return (matched, 0, $"{matched} session(s) found (mono stream — balance requires stereo session)");

        return (matched, stereoPanned, $"{cupDesc} active ({stereoPanned} session{(stereoPanned == 1 ? "" : "s")})");
    }

    public void RestoreAllTouchedSessions()
    {
        foreach (var name in _touchedProcessNames.ToList())
        {
            ApplyEarCupAndVolume(name, null, EarCupMode.Both, 1.0f);
        }
    }

    private static int GetSessionChannelCount(AudioSessionControl session)
    {
        try
        {
            var raw = RawComSessionField?.GetValue(session);
            if (raw is IChannelAudioVolume chVol && chVol.GetChannelCount(out uint count) == 0)
                return (int)count;
        }
        catch { }
        return 2;
    }

    private static bool TrySetSessionStereoBalance(AudioSessionControl session, float left, float right)
    {
        try
        {
            var raw = RawComSessionField?.GetValue(session);
            if (raw is IChannelAudioVolume chVol && chVol.GetChannelCount(out uint count) == 0 && count >= 2)
            {
                Guid ctx = Guid.Empty;
                int hr0 = chVol.SetChannelVolume(0, left, ref ctx);
                int hr1 = chVol.SetChannelVolume(1, right, ref ctx);
                return hr0 == 0 && hr1 == 0;
            }
        }
        catch { }
        return false;
    }

    private static bool IsKnownCommsProcess(string name)
    {
        return name.Contains("SR-ClientRadio", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SRS", StringComparison.OrdinalIgnoreCase)
            || name.Contains("SimpleRadio", StringComparison.OrdinalIgnoreCase)
            || name.Equals("Discord", StringComparison.OrdinalIgnoreCase)
            || name.Contains("TeamSpeak", StringComparison.OrdinalIgnoreCase)
            || name.Contains("Mumble", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsIgnoredSystemProcess(string name)
    {
        return name.Equals("svchost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("conhost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("csrss", StringComparison.OrdinalIgnoreCase)
            || name.Equals("smss", StringComparison.OrdinalIgnoreCase)
            || name.Equals("services", StringComparison.OrdinalIgnoreCase)
            || name.Equals("lsass", StringComparison.OrdinalIgnoreCase)
            || name.Equals("RuntimeBroker", StringComparison.OrdinalIgnoreCase)
            || name.Equals("SearchHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("TextInputHost", StringComparison.OrdinalIgnoreCase)
            || name.Equals("DiscordSystemHelper", StringComparison.OrdinalIgnoreCase);
    }

    private static string SafeGetWindowTitle(Process proc)
    {
        try { return proc.MainWindowTitle ?? string.Empty; }
        catch { return string.Empty; }
    }
}
