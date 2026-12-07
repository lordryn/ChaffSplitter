using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace ChaffSplitter.Services;

public readonly record struct SrsRadioChannelSnapshot(
    int Index,
    string Name,
    double FrequencyHz,
    int ChannelNumber,
    int Modulation);

public readonly record struct SrsTransmissionAttribution(
    bool HasTelemetry,
    string? TransmitterCallsign,
    string? OverlapSummary,
    bool IsPureSolo,
    int RadioIndex,
    string RadioName,
    string FrequencyMHzText,
    bool IsSecondaryGuard);

/// <summary>
/// Zero-setup, zero-polling listener for SR-ClientRadio.exe's native localhost UDP JSON telemetry
/// (OutgoingDCSUDPInfo = 7080 &amp; OutgoingDCSUDPOther = 7082).
/// Binding 7080 prevents Windows Winsock ICMP Port Unreachable (10054) from aborting SRS's single-UdpClient
/// SendRadioUpdateToDCSAsync loop when DCS World isn't running, while 7082 acts as a parallel fallback.
/// </summary>
public sealed class SrsTelemetryService : IDisposable
{
    private sealed class SrsRxInterval
    {
        public required int RadioIndex { get; init; }
        public required string RadioName { get; set; }
        public required double FrequencyHz { get; set; }
        public required bool IsSecondary { get; set; }
        public required string SentBy { get; set; }
        public required DateTime StartLocal { get; init; }
        public required DateTime EndLocal { get; set; }
        public required long LastPacketTicks { get; set; }
    }

    private readonly object _lock = new();
    private readonly List<SrsRxInterval> _intervals = new();
    private readonly List<SrsRxInterval> _selfTxIntervals = new();
    private readonly long[] _lastSeenTicksByRadio = new long[16];
    private readonly SrsRadioChannelSnapshot[] _radios = new SrsRadioChannelSnapshot[16];

    private CancellationTokenSource? _cts;
    private const int SioUdpConnReset = -1744830452;

    private readonly List<UdpClient> _udpClients = new();
    private readonly object _socketsLock = new();
    private readonly object _dedupLock = new();
    private int _lastPacketHash;
    private int _lastPacketLen;
    private long _lastPacketDedupTicks;
    private volatile bool _isEnabled = true;
    private volatile bool _disposed;

    private DateTime _lastPacketUtc = DateTime.MinValue;
    private string _localPilotName = string.Empty;
    private int _connectedClientsCount;
    private int _selectedRadioIndex = 1;
    private int _boundPort = 7080;
    private bool _sawNamedTransmission;
    private bool _sawAnonymousTransmission;
    private bool? _clientConfigShowsName;
    private DateTime _lastStatusEmitUtc = DateTime.MinValue;
    private string _lastEmittedStatus = string.Empty;

    public bool IsEnabled
    {
        get => _isEnabled;
        set => _isEnabled = value;
    }

    public bool IsReceivingTelemetry => (DateTime.UtcNow - _lastPacketUtc).TotalSeconds < 3.5;
    public string LocalPilotName => _localPilotName;
    public int ConnectedClientsCount => _connectedClientsCount;
    public int BoundPort => _boundPort;
    public string StatusText { get; private set; } = "SRS Telemetry standby (waiting for SR-ClientRadio EAM/Server connection…)";

    public event Action<string, bool>? StatusChanged; // (statusText, isConnected)
    public event Action<string, string>? LiveTransmitterDetected; // (callsign, radioBadge)

    public void Start()
    {
        if (_cts != null)
            return;

        _cts = new CancellationTokenSource();
        var token = _cts.Token;
        _ = Task.Run(() => ListenLoopAsync(token), token);
    }

    private async Task ListenLoopAsync(CancellationToken token)
    {
        var (portOther, portInfo, showNameFlag) = DiscoverSrsConfigSettings();
        _clientConfigShowsName = showNameFlag;

        // Bind portInfo (7080) FIRST plus portOther (7082): in SR-ClientRadio.exe, DCSRadioSyncHandler sends to
        // OutgoingDCSUDPInfo (7080) before OutgoingDCSUDPOther (7082) on the same UdpClient. If nothing listens on 7080,
        // Windows Winsock raises WSAECONNRESET (10054) and aborts the 7082 send!
        int[] candidatePorts = new[] { portInfo, portOther, 7080, 7082 }
            .Where(p => p is > 0 and < 65536)
            .Distinct()
            .ToArray();

        var boundPorts = new List<int>();
        var readerTasks = new List<Task>();

        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                if (!_isEnabled)
                {
                    if (HasOpenSockets())
                    {
                        CloseSockets();
                        boundPorts.Clear();
                        readerTasks.Clear();
                    }
                    EmitStatusThrottled("SRS Native Telemetry paused.", false, force: true);
                    await Task.Delay(1000, token).ConfigureAwait(false);
                    continue;
                }

                if (!HasOpenSockets())
                {
                    boundPorts.Clear();
                    readerTasks.Clear();

                    foreach (int port in candidatePorts)
                    {
                        if (_disposed || token.IsCancellationRequested)
                            break;

                        if (TryBindSharedLoopbackUdp(port, out var client) && client != null)
                        {
                            lock (_socketsLock)
                            {
                                if (_disposed)
                                {
                                    try { client.Dispose(); } catch { }
                                    break;
                                }
                                _udpClients.Add(client);
                            }
                            boundPorts.Add(port);
                            readerTasks.Add(ReceiveSocketLoopAsync(client, port, token));
                        }
                    }

                    if (!HasOpenSockets())
                    {
                        EmitStatusThrottled("SRS UDP telemetry ports (7080/7082) busy — retrying…", false, force: false);
                        await Task.Delay(3000, token).ConfigureAwait(false);
                        continue;
                    }

                    _boundPort = boundPorts[0];
                    string portsLabel = string.Join("/", boundPorts);
                    EmitStatusThrottled($"Listening on 127.0.0.1:{portsLabel} for SR-ClientRadio telemetry…", false, force: true);
                }

                await Task.Delay(3000, token).ConfigureAwait(false);

                if (!IsReceivingTelemetry)
                {
                    string portsLabel = boundPorts.Count > 0 ? string.Join("/", boundPorts) : _boundPort.ToString();
                    EmitStatusThrottled(
                        $"SRS UDP :{portsLabel} ready · Connect SR-ClientRadio to an SRS server (EAM) for live ID",
                        false,
                        force: false);
                }
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                CloseSockets();
                boundPorts.Clear();
                readerTasks.Clear();
                try { await Task.Delay(1500, token).ConfigureAwait(false); } catch { break; }
            }
        }

        CloseSockets();
    }

    private async Task ReceiveSocketLoopAsync(UdpClient client, int port, CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_disposed && _isEnabled)
        {
            try
            {
                UdpReceiveResult pkt = await client.ReceiveAsync(token).ConfigureAwait(false);
                var buf = pkt.Buffer;
                if (buf is not { Length: > 2 })
                    continue;

                long nowTicks = Environment.TickCount64;
                if (IsDuplicateDatagram(buf, nowTicks))
                    continue;

                _boundPort = port;
                ProcessCombinedRadioStateJson(buf, DateTime.Now);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                break;
            }
            catch (SocketException)
            {
                try { await Task.Delay(150, token).ConfigureAwait(false); } catch { break; }
            }
            catch
            {
                try { await Task.Delay(150, token).ConfigureAwait(false); } catch { break; }
            }
        }
    }

    private bool IsDuplicateDatagram(byte[] buf, long nowMs)
    {
        var hc = new HashCode();
        hc.Add(buf.Length);
        int step = Math.Max(1, buf.Length / 64);
        for (int i = 0; i < buf.Length; i += step)
            hc.Add(buf[i]);
        int hash = hc.ToHashCode();

        lock (_dedupLock)
        {
            if (buf.Length == _lastPacketLen && hash == _lastPacketHash && (nowMs - _lastPacketDedupTicks) < 85)
                return true;

            _lastPacketLen = buf.Length;
            _lastPacketHash = hash;
            _lastPacketDedupTicks = nowMs;
            return false;
        }
    }

    private static bool TryBindSharedLoopbackUdp(int port, out UdpClient? client)
    {
        client = null;
        try
        {
            var u = new UdpClient();
            u.Client.ExclusiveAddressUse = false;
            u.Client.SetSocketOption(SocketOptionLevel.Socket, SocketOptionName.ReuseAddress, true);
            try
            {
                // Suppress Windows Winsock WSAECONNRESET (10054) on loopback UDP sockets
                u.Client.IOControl((IOControlCode)SioUdpConnReset, new byte[] { 0, 0, 0, 0 }, null);
            }
            catch { }
            u.Client.Bind(new IPEndPoint(IPAddress.Loopback, port));
            client = u;
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static (int OutgoingOtherPort, int OutgoingInfoPort, bool? ShowTransmitterName) DiscoverSrsConfigSettings()
    {
        int portOther = 7082;
        int portInfo = 7080;
        bool? showName = null;

        try
        {
            string? cfgPath = null;
            var procs = Process.GetProcessesByName("SR-ClientRadio");
            foreach (var p in procs)
            {
                try
                {
                    string? exePath = p.MainModule?.FileName;
                    if (!string.IsNullOrEmpty(exePath))
                    {
                        string candidate = Path.Combine(Path.GetDirectoryName(exePath)!, "global.cfg");
                        if (File.Exists(candidate))
                        {
                            cfgPath = candidate;
                            break;
                        }
                    }
                }
                catch { }
                finally { p.Dispose(); }
            }

            cfgPath ??= @"C:\Program Files\DCS-SimpleRadio-Standalone\Client\global.cfg";
            if (!File.Exists(cfgPath))
                return (portOther, portInfo, showName);

            foreach (string rawLine in File.ReadAllLines(cfgPath))
            {
                string line = rawLine.Trim();
                if (line.StartsWith("OutgoingDCSUDPOther=", StringComparison.OrdinalIgnoreCase) &&
                    int.TryParse(line.AsSpan("OutgoingDCSUDPOther=".Length), out int po))
                {
                    portOther = po;
                }
                else if (line.StartsWith("OutgoingDCSUDPInfo=", StringComparison.OrdinalIgnoreCase) &&
                         int.TryParse(line.AsSpan("OutgoingDCSUDPInfo=".Length), out int pi))
                {
                    portInfo = pi;
                }
                else if (line.StartsWith("ShowTransmitterName=", StringComparison.OrdinalIgnoreCase) &&
                         bool.TryParse(line.AsSpan("ShowTransmitterName=".Length), out bool sn))
                {
                    showName = sn;
                }
            }
        }
        catch { }

        return (portOther, portInfo, showName);
    }

    /// <summary>
    /// Parses a CombinedRadioState JSON datagram emitted by SR-ClientRadio.exe.
    /// Publicly callable for deterministic unit testing as well as live UDP sockets.
    /// </summary>
    public void ProcessCombinedRadioStateJson(ReadOnlySpan<byte> utf8Json, DateTime packetReceivedLocal)
    {
        try
        {
            using var doc = JsonDocument.Parse(utf8Json.ToArray());
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
                return;

            _lastPacketUtc = DateTime.UtcNow;

            if (root.TryGetProperty("ClientCountConnected", out var ccEl) && ccEl.TryGetInt32(out int cc))
                _connectedClientsCount = cc;

            if (root.TryGetProperty("RadioInfo", out var radioInfo) && radioInfo.ValueKind == JsonValueKind.Object)
            {
                if (radioInfo.TryGetProperty("name", out var nEl) && nEl.ValueKind == JsonValueKind.String)
                    _localPilotName = nEl.GetString() ?? string.Empty;

                if (radioInfo.TryGetProperty("selected", out var selEl) && selEl.TryGetInt32(out int sel))
                    _selectedRadioIndex = sel;

                if (radioInfo.TryGetProperty("radios", out var radiosArr) && radiosArr.ValueKind == JsonValueKind.Array)
                {
                    int idx = 0;
                    foreach (var rEl in radiosArr.EnumerateArray())
                    {
                        if (idx >= _radios.Length)
                            break;

                        if (rEl.ValueKind == JsonValueKind.Object)
                        {
                            string rName = rEl.TryGetProperty("name", out var rn) && rn.ValueKind == JsonValueKind.String
                                ? (rn.GetString()?.Trim() ?? string.Empty)
                                : string.Empty;
                            double freq = rEl.TryGetProperty("freq", out var rf) && rf.TryGetDouble(out double fVal)
                                ? fVal
                                : 0.0;
                            int chan = rEl.TryGetProperty("channel", out var rc) && rc.TryGetInt32(out int cVal)
                                ? cVal
                                : -1;
                            int mod = rEl.TryGetProperty("modulation", out var rm) && rm.TryGetInt32(out int mVal)
                                ? mVal
                                : 3;

                            _radios[idx] = new SrsRadioChannelSnapshot(idx, rName, freq, chan, mod);
                        }
                        idx++;
                    }
                }
            }

            string? newlyActiveCallsign = null;
            string? newlyActiveBadge = null;

            // Track local PTT (RadioSendingState) so solo Mic-Output testing in SRS identifies your own callsign & radio!
            if (root.TryGetProperty("RadioSendingState", out var txObj) && txObj.ValueKind == JsonValueKind.Object)
            {
                bool isSending = txObj.TryGetProperty("IsSending", out var sendEl) && sendEl.ValueKind == JsonValueKind.True;
                int sendingOn = txObj.TryGetProperty("SendingOn", out var soEl) && soEl.TryGetInt32(out int soVal)
                    ? soVal
                    : _selectedRadioIndex;

                if (isSending && !string.IsNullOrWhiteSpace(_localPilotName))
                {
                    int safeTxIdx = Math.Clamp(sendingOn, 0, _radios.Length - 1);
                    var txSnap = _radios[safeTxIdx];
                    lock (_lock)
                    {
                        PruneIntervalsNoLock(packetReceivedLocal);
                        SrsRxInterval? openTx = null;
                        for (int i = _selfTxIntervals.Count - 1; i >= 0; i--)
                        {
                            var cand = _selfTxIntervals[i];
                            if (cand.RadioIndex == safeTxIdx && (packetReceivedLocal - cand.EndLocal).TotalMilliseconds <= 550)
                            {
                                openTx = cand;
                                break;
                            }
                        }

                        if (openTx == null)
                        {
                            _selfTxIntervals.Add(new SrsRxInterval
                            {
                                RadioIndex = safeTxIdx,
                                RadioName = txSnap.Name,
                                FrequencyHz = txSnap.FrequencyHz,
                                IsSecondary = false,
                                SentBy = _localPilotName,
                                StartLocal = packetReceivedLocal.AddMilliseconds(-180),
                                EndLocal = packetReceivedLocal.AddMilliseconds(220),
                                LastPacketTicks = packetReceivedLocal.Ticks
                            });
                            newlyActiveCallsign = $"{_localPilotName} (Self TX)";
                            newlyActiveBadge = FormatCompactRadioBadge(safeTxIdx, txSnap.Name, txSnap.FrequencyHz, false);
                        }
                        else
                        {
                            openTx.EndLocal = packetReceivedLocal.AddMilliseconds(220);
                            openTx.RadioName = txSnap.Name;
                            openTx.FrequencyHz = txSnap.FrequencyHz;
                        }
                    }
                }
            }

            if (root.TryGetProperty("RadioReceivingState", out var rxArr) && rxArr.ValueKind == JsonValueKind.Array)
            {
                lock (_lock)
                {
                    PruneIntervalsNoLock(packetReceivedLocal);

                    int rIdx = 0;
                    foreach (var rxEl in rxArr.EnumerateArray())
                    {
                        if (rIdx >= _lastSeenTicksByRadio.Length)
                            break;

                        if (rxEl.ValueKind == JsonValueKind.Object)
                        {
                            long ticks = rxEl.TryGetProperty("LastReceivedAt", out var tEl) && tEl.TryGetInt64(out long tVal)
                                ? tVal
                                : 0L;
                            bool isReceiving = rxEl.TryGetProperty("IsReceiving", out var irEl) && irEl.ValueKind == JsonValueKind.True;
                            bool isSecondary = rxEl.TryGetProperty("IsSecondary", out var isEl) && isEl.ValueKind == JsonValueKind.True;
                            int receivedOn = rxEl.TryGetProperty("ReceivedOn", out var roEl) && roEl.TryGetInt32(out int roVal)
                                ? roVal
                                : rIdx;
                            string sentBy = rxEl.TryGetProperty("SentBy", out var sbEl) && sbEl.ValueKind == JsonValueKind.String
                                ? (sbEl.GetString()?.Trim() ?? string.Empty)
                                : string.Empty;

                            int safeIdx = Math.Clamp(receivedOn, 0, _radios.Length - 1);
                            bool isFreshPacket = ticks > 0 && ticks > _lastSeenTicksByRadio[safeIdx];

                            // Ignore ancient historical LastReceivedAt timestamps (>10s old) on initial startup
                            DateTime rxTimeLocal = ticks > DateTime.MinValue.Ticks && ticks < DateTime.MaxValue.Ticks
                                ? new DateTime(ticks, DateTimeKind.Local)
                                : packetReceivedLocal;
                            bool isRecent = Math.Abs((packetReceivedLocal - rxTimeLocal).TotalSeconds) <= 8.0;

                            if ((isReceiving || isFreshPacket) && isRecent)
                            {
                                _lastSeenTicksByRadio[safeIdx] = Math.Max(_lastSeenTicksByRadio[safeIdx], ticks);

                                if (!string.IsNullOrEmpty(sentBy))
                                    _sawNamedTransmission = true;
                                else
                                    _sawAnonymousTransmission = true;

                                var snap = _radios[safeIdx];
                                DateTime effectiveEnd = rxTimeLocal > packetReceivedLocal ? rxTimeLocal : packetReceivedLocal;

                                // Merge into open/recent interval (< 480ms gap) for the same radio & speaker
                                SrsRxInterval? open = null;
                                for (int i = _intervals.Count - 1; i >= 0; i--)
                                {
                                    var candidate = _intervals[i];
                                    if (candidate.RadioIndex == safeIdx &&
                                        string.Equals(candidate.SentBy, sentBy, StringComparison.Ordinal) &&
                                        (rxTimeLocal - candidate.EndLocal).TotalMilliseconds <= 480)
                                    {
                                        open = candidate;
                                        break;
                                    }
                                }

                                if (open == null)
                                {
                                    DateTime estStart = rxTimeLocal.AddMilliseconds(-180);
                                    _intervals.Add(new SrsRxInterval
                                    {
                                        RadioIndex = safeIdx,
                                        RadioName = snap.Name,
                                        FrequencyHz = snap.FrequencyHz,
                                        IsSecondary = isSecondary,
                                        SentBy = sentBy,
                                        StartLocal = estStart,
                                        EndLocal = effectiveEnd,
                                        LastPacketTicks = ticks
                                    });

                                    if (!string.IsNullOrEmpty(sentBy))
                                    {
                                        newlyActiveCallsign = sentBy;
                                        newlyActiveBadge = FormatCompactRadioBadge(safeIdx, snap.Name, snap.FrequencyHz, isSecondary);
                                    }
                                }
                                else
                                {
                                    open.EndLocal = effectiveEnd > open.EndLocal ? effectiveEnd : open.EndLocal;
                                    open.LastPacketTicks = ticks;
                                    open.RadioName = snap.Name;
                                    open.FrequencyHz = snap.FrequencyHz;
                                    open.IsSecondary = isSecondary;
                                    if (!string.IsNullOrEmpty(sentBy))
                                        open.SentBy = sentBy;
                                }
                            }
                            else if (ticks > 0 && _lastSeenTicksByRadio[safeIdx] == 0)
                            {
                                // Seed baseline ticks on startup so stale pre-launch transmissions aren't replayed
                                _lastSeenTicksByRadio[safeIdx] = ticks;
                            }
                        }

                        rIdx++;
                    }
                }
            }

            if (!string.IsNullOrEmpty(newlyActiveCallsign))
            {
                LiveTransmitterDetected?.Invoke(newlyActiveCallsign, newlyActiveBadge ?? "SRS");
            }

            UpdateConnectedBanner();
        }
        catch
        {
            // Ignore malformed UDP datagrams
        }
    }

    /// <summary>
    /// Queries the SRS telemetry ledger for [startedLocal .. endedLocal] to identify the exact transmitting
    /// pilot callsign (when server SHOW_TRANSMITTER_NAME is on) AND receiving radio/frequency.
    /// </summary>
    public SrsTransmissionAttribution QueryTransmission(DateTime startedLocal, DateTime endedLocal)
    {
        if (!_isEnabled || !IsReceivingTelemetry)
            return default;

        double durMs = (endedLocal - startedLocal).TotalMilliseconds;
        if (durMs < 150)
            return default;

        DateTime windowStart = startedLocal.AddMilliseconds(-220);
        DateTime windowEnd = endedLocal.AddMilliseconds(220);
        DateTime coreStart = startedLocal.AddMilliseconds(Math.Min(120, durMs * 0.15));
        DateTime coreEnd = endedLocal.AddMilliseconds(-Math.Min(80, durMs * 0.10));
        if (coreEnd <= coreStart)
        {
            coreStart = startedLocal;
            coreEnd = endedLocal;
        }

        var msBySpeaker = new Dictionary<string, double>(StringComparer.OrdinalIgnoreCase);
        int bestRadioIdx = -1;
        string bestRadioName = string.Empty;
        double bestFreqHz = 0.0;
        bool bestIsSec = false;
        double bestRadioOverlapMs = -1.0;
        int distinctSendersInWindow = 0;

        lock (_lock)
        {
            PruneIntervalsNoLock(DateTime.Now);

            foreach (var iv in _intervals)
            {
                if (iv.EndLocal <= windowStart || iv.StartLocal >= windowEnd)
                    continue;

                DateTime ovStart = iv.StartLocal > windowStart ? iv.StartLocal : windowStart;
                DateTime ovEnd = iv.EndLocal < windowEnd ? iv.EndLocal : windowEnd;
                double ovMs = Math.Max(0.0, (ovEnd - ovStart).TotalMilliseconds);
                if (ovMs < 40.0)
                    continue;

                if (ovMs > bestRadioOverlapMs)
                {
                    bestRadioOverlapMs = ovMs;
                    bestRadioIdx = iv.RadioIndex;
                    bestRadioName = iv.RadioName;
                    bestFreqHz = iv.FrequencyHz;
                    bestIsSec = iv.IsSecondary;
                }

                if (!string.IsNullOrWhiteSpace(iv.SentBy))
                {
                    DateTime cStart = iv.StartLocal > coreStart ? iv.StartLocal : coreStart;
                    DateTime cEnd = iv.EndLocal < coreEnd ? iv.EndLocal : coreEnd;
                    double cMs = Math.Max(45.0, (cEnd - cStart).TotalMilliseconds);
                    msBySpeaker[iv.SentBy] = msBySpeaker.GetValueOrDefault(iv.SentBy, 0.0) + cMs;
                }
                else
                {
                    distinctSendersInWindow++;
                }
            }
        }

        if (bestRadioIdx < 0)
        {
            // No external RadioReceivingState in this window — check if user was testing solo via SRS Mic Output (RadioSendingState)!
            SrsRxInterval? selfTxMatch = null;
            double bestSelfOverlap = 0.0;
            lock (_lock)
            {
                foreach (var tx in _selfTxIntervals)
                {
                    if (tx.EndLocal <= windowStart || tx.StartLocal >= windowEnd)
                        continue;

                    DateTime ovStart = tx.StartLocal > windowStart ? tx.StartLocal : windowStart;
                    DateTime ovEnd = tx.EndLocal < windowEnd ? tx.EndLocal : windowEnd;
                    double ovMs = (ovEnd - ovStart).TotalMilliseconds;
                    if (ovMs > bestSelfOverlap && ovMs >= 60.0)
                    {
                        bestSelfOverlap = ovMs;
                        selfTxMatch = tx;
                    }
                }
            }

            if (selfTxMatch != null)
            {
                return new SrsTransmissionAttribution(
                    HasTelemetry: true,
                    TransmitterCallsign: selfTxMatch.SentBy,
                    OverlapSummary: null,
                    IsPureSolo: false, // Never auto-train incoming voiceprints from self mic test!
                    RadioIndex: selfTxMatch.RadioIndex,
                    RadioName: selfTxMatch.RadioName,
                    FrequencyMHzText: FormatFrequencyMHz(selfTxMatch.RadioIndex, selfTxMatch.FrequencyHz),
                    IsSecondaryGuard: false);
            }

            int fallbackIdx = Math.Clamp(_selectedRadioIndex, 0, _radios.Length - 1);
            var fallbackSnap = _radios[fallbackIdx];
            return new SrsTransmissionAttribution(
                HasTelemetry: true,
                TransmitterCallsign: null,
                OverlapSummary: null,
                IsPureSolo: false,
                RadioIndex: fallbackIdx,
                RadioName: fallbackSnap.Name,
                FrequencyMHzText: FormatFrequencyMHz(fallbackIdx, fallbackSnap.FrequencyHz),
                IsSecondaryGuard: false);
        }

        string freqText = FormatFrequencyMHz(bestRadioIdx, bestFreqHz);

        if (msBySpeaker.Count == 0)
        {
            return new SrsTransmissionAttribution(
                HasTelemetry: true,
                TransmitterCallsign: null,
                OverlapSummary: null,
                IsPureSolo: false,
                RadioIndex: bestRadioIdx,
                RadioName: bestRadioName,
                FrequencyMHzText: freqText,
                IsSecondaryGuard: bestIsSec);
        }

        var ranked = msBySpeaker.OrderByDescending(kv => kv.Value).ToList();
        if (ranked.Count == 1)
        {
            bool pureSolo = distinctSendersInWindow == 0;
            return new SrsTransmissionAttribution(
                HasTelemetry: true,
                TransmitterCallsign: ranked[0].Key,
                OverlapSummary: null,
                IsPureSolo: pureSolo,
                RadioIndex: bestRadioIdx,
                RadioName: bestRadioName,
                FrequencyMHzText: freqText,
                IsSecondaryGuard: bestIsSec);
        }

        double totalMs = ranked.Sum(x => x.Value);
        if (ranked[0].Value / totalMs >= 0.85)
        {
            return new SrsTransmissionAttribution(
                HasTelemetry: true,
                TransmitterCallsign: ranked[0].Key,
                OverlapSummary: null,
                IsPureSolo: false,
                RadioIndex: bestRadioIdx,
                RadioName: bestRadioName,
                FrequencyMHzText: freqText,
                IsSecondaryGuard: bestIsSec);
        }

        string overlap = string.Join(" + ", ranked.Take(2).Select(x => x.Key));
        return new SrsTransmissionAttribution(
            HasTelemetry: true,
            TransmitterCallsign: null,
            OverlapSummary: overlap,
            IsPureSolo: false,
            RadioIndex: bestRadioIdx,
            RadioName: bestRadioName,
            FrequencyMHzText: freqText,
            IsSecondaryGuard: bestIsSec);
    }

    public static string FormatFrequencyMHz(int radioIndex, double freqHz)
    {
        if (radioIndex == 0 || freqHz <= 1000.0)
            return "INT";

        double mhz = freqHz / 1_000_000.0;
        return mhz.ToString("0.0##", CultureInfo.InvariantCulture);
    }

    public static string FormatCompactRadioBadge(int radioIndex, string radioName, double freqHz, bool isGuard)
    {
        if (radioIndex == 0)
            return "SRS·INT";

        if (isGuard)
            return $"SRS·R{radioIndex} GRD";

        string freq = FormatFrequencyMHz(radioIndex, freqHz);
        return !string.IsNullOrEmpty(freq) ? $"SRS·R{radioIndex} {freq}" : $"SRS·R{radioIndex}";
    }

    private void UpdateConnectedBanner()
    {
        string pilot = string.IsNullOrWhiteSpace(_localPilotName) ? "Connected" : _localPilotName;
        string nameMode = _clientConfigShowsName == false
            ? "Client 'Show Transmitter Name' OFF in SRS General Settings"
            : (_sawNamedTransmission
                ? "Native Caller ID & Freq Active"
                : (_sawAnonymousTransmission
                    ? "Radio/Freq Active · Enable 'Show Transmitter Name' on SRS Server for Callsigns"
                    : "Radio/Freq Ready · Waiting for RX"));

        string text = $"⚡ SRS UDP :{_boundPort} ({pilot} · {_connectedClientsCount} online) · {nameMode}";
        EmitStatusThrottled(text, true, force: false);
    }

    private void EmitStatusThrottled(string text, bool connected, bool force)
    {
        DateTime now = DateTime.UtcNow;
        if (!force &&
            string.Equals(_lastEmittedStatus, text, StringComparison.Ordinal) &&
            (now - _lastStatusEmitUtc).TotalSeconds < 5.0)
        {
            return;
        }

        _lastEmittedStatus = text;
        _lastStatusEmitUtc = now;
        StatusText = text;
        StatusChanged?.Invoke(text, connected);
    }

    private void PruneIntervalsNoLock(DateTime nowLocal)
    {
        DateTime cutoff = nowLocal.AddSeconds(-30);
        _intervals.RemoveAll(iv => iv.EndLocal < cutoff);
        _selfTxIntervals.RemoveAll(iv => iv.EndLocal < cutoff);
    }

    private bool HasOpenSockets()
    {
        lock (_socketsLock)
        {
            return _udpClients.Count > 0;
        }
    }

    private void CloseSockets()
    {
        UdpClient[] snapshot;
        lock (_socketsLock)
        {
            snapshot = _udpClients.ToArray();
            _udpClients.Clear();
        }

        foreach (var c in snapshot)
        {
            try { c.Close(); } catch { }
            try { c.Dispose(); } catch { }
        }
    }

    public void Dispose()
    {
        _disposed = true;
        try { _cts?.Cancel(); } catch { }
        CloseSockets();
        try { _cts?.Dispose(); } catch { }
    }
}
