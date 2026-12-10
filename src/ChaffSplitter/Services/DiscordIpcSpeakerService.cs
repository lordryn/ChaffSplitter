using System;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace ChaffSplitter.Services;

public readonly record struct DiscordIpcAttribution(
    string? DiscordUserId,
    string? DisplayName,
    string? OverlapSummary,
    bool IsPureSolo);

internal sealed class StoredDiscordToken
{
    public string ClientId { get; set; } = string.Empty;

    [JsonConverter(typeof(DpapiSecretJsonConverter))]
    public string AccessToken { get; set; } = string.Empty;

    [JsonConverter(typeof(DpapiSecretJsonConverter))]
    public string RefreshToken { get; set; } = string.Empty;

    public DateTime ExpiresAtUtc { get; set; }
}

/// <summary>
/// Native Discord Local IPC client over \\.\pipe\discord-ipc-0..9 (0.0% polling CPU, works minimized!).
/// Uses OAuth2 PKCE (S256) with token refresh and tracks exact mixer-level SPEAKING_START / SPEAKING_STOP
/// intervals keyed by immutable Discord Snowflake UserId.
/// </summary>
public sealed class DiscordIpcSpeakerService : IDisposable
{
    private const int OpHandshake = 0;
    private const int OpFrame = 1;
    private const int OpClose = 2;
    private const int OpPing = 3;
    private const int OpPong = 4;

    private static readonly string[] ChannelScopedEvents =
    {
        "VOICE_STATE_CREATE",
        "VOICE_STATE_UPDATE",
        "VOICE_STATE_DELETE",
        "SPEAKING_START",
        "SPEAKING_STOP"
    };

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromSeconds(20) };
    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private sealed class SpeakingInterval
    {
        public required string UserId { get; init; }
        public required DateTime StartUtc { get; init; }
        public DateTime? EndUtc { get; set; }
    }

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly SemaphoreSlim _connectLock = new(1, 1);
    private readonly ConcurrentDictionary<string, TaskCompletionSource<JsonElement>> _pendingRpc = new();
    private readonly ConcurrentDictionary<string, string> _channelMembers = new(); // userId -> cleanDisplayName
    private readonly object _ledgerLock = new();
    private readonly List<SpeakingInterval> _intervals = new();

    private NamedPipeClientStream? _pipe;
    private CancellationTokenSource? _readCts;
    private CancellationTokenSource? _supervisorCts;
    private TaskCompletionSource<bool>? _readyTcs;

    private string? _subscribedChannelId;
    private string _subscribedChannelName = string.Empty;
    private string _authenticatedUserId = string.Empty;
    private string _authenticatedUsername = string.Empty;
    private volatile bool _isConnectedAndAuthed;
    private volatile bool _disposed;

    public static string TokenFilePath => Path.Combine(SettingsService.AppDataFolder, "discord_ipc_token.json");

    public bool IsConnected => _isConnectedAndAuthed;
    public string StatusText { get; private set; } = "Discord IPC ready — click '⚡ Connect Discord IPC' to authorize";

    public Func<(string ClientId, string RedirectUri, string ClientSecret)> CredentialsProvider { get; set; } =
        () => (string.Empty, "http://127.0.0.1/callback", string.Empty);

    public event Action<string, bool>? StatusChanged; // (statusText, isConnected)
    public event Action<string, string>? LiveSpeakerStarted; // (discordUserId, displayName)

    public void StartBackgroundSupervisor()
    {
        if (_supervisorCts != null)
            return;

        _supervisorCts = new CancellationTokenSource();
        var token = _supervisorCts.Token;
        _ = Task.Run(() => SupervisorLoopAsync(token), token);
    }

    private async Task SupervisorLoopAsync(CancellationToken token)
    {
        while (!token.IsCancellationRequested && !_disposed)
        {
            try
            {
                if (!_isConnectedAndAuthed)
                {
                    var (clientId, redirectUri, secret) = CredentialsProvider();
                    var saved = LoadSavedToken();
                    string effectiveClientId = !string.IsNullOrWhiteSpace(clientId)
                        ? clientId.Trim()
                        : (saved?.ClientId ?? string.Empty);

                    if (!string.IsNullOrWhiteSpace(effectiveClientId) &&
                        saved != null &&
                        string.Equals(saved.ClientId, effectiveClientId, StringComparison.Ordinal) &&
                        !string.IsNullOrWhiteSpace(saved.AccessToken) &&
                        IsAnyDiscordPipeAvailable())
                    {
                        await TrySilentConnectWithSavedTokenAsync(effectiveClientId, redirectUri, secret, saved, token).ConfigureAwait(false);
                    }
                }
            }
            catch { }

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(6), token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    private static bool IsAnyDiscordPipeAvailable()
    {
        try
        {
            for (int i = 0; i <= 3; i++)
            {
                if (File.Exists($@"\\.\pipe\discord-ipc-{i}"))
                    return true;
            }
        }
        catch { }
        return false;
    }

    public async Task<bool> ConnectInteractiveAsync(
        string clientId,
        string redirectUri,
        string clientSecret = "",
        CancellationToken externalToken = default)
    {
        clientId = clientId.Trim();
        if (string.IsNullOrEmpty(clientId))
        {
            SetStatus("Enter your Discord Application Client ID first (see Client ID setup box).", false);
            return false;
        }

        await _connectLock.WaitAsync(externalToken).ConfigureAwait(false);
        try
        {
            ClosePipeInternal();
            SetStatus("Connecting to local Discord pipe (discord-ipc-0)…", false);

            if (!await OpenPipeAndHandshakeAsync(clientId, externalToken).ConfigureAwait(false))
                return false;

            // Check if we already have a valid saved token for this ClientId first
            var saved = LoadSavedToken();
            if (saved != null &&
                string.Equals(saved.ClientId, clientId, StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(saved.AccessToken))
            {
                string? tokenToTry = saved.AccessToken;
                if (saved.ExpiresAtUtc <= DateTime.UtcNow.AddHours(6) && !string.IsNullOrWhiteSpace(saved.RefreshToken))
                {
                    var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, externalToken).ConfigureAwait(false);
                    if (refreshed != null)
                        tokenToTry = refreshed.AccessToken;
                }

                if (await TryAuthenticateAndSubscribeAsync(tokenToTry!, externalToken).ConfigureAwait(false))
                    return true;
            }

            // Full 1-Click PKCE S256 Authorization inside Discord Desktop Client!
            SetStatus("Waiting for 1-click 'Authorize' approval inside your Discord app…", false);
            var (verifier, challenge) = GeneratePkcePair();

            var authArgs = new Dictionary<string, object?>
            {
                ["client_id"] = clientId,
                ["scopes"] = new[] { "rpc", "rpc.voice.read" },
                ["response_type"] = "code",
                ["code_challenge"] = challenge,
                ["code_challenge_method"] = "S256"
            };

            JsonElement authResp = await SendRpcCommandAsync("AUTHORIZE", authArgs, TimeSpan.FromSeconds(90), externalToken).ConfigureAwait(false);
            if (TryGetRpcErrorMessage(authResp, out string? authErr))
            {
                SetStatus($"Discord Authorize declined/failed: {authErr}", false);
                ClosePipeInternal();
                return false;
            }

            if (!authResp.TryGetProperty("data", out var dataEl) ||
                !dataEl.TryGetProperty("code", out var codeEl) ||
                string.IsNullOrWhiteSpace(codeEl.GetString()))
            {
                SetStatus("Discord Authorize did not return an authorization code.", false);
                ClosePipeInternal();
                return false;
            }

            string code = codeEl.GetString()!;
            SetStatus("Exchanging PKCE code for token…", false);

            var tokenRecord = await ExchangeCodeForTokenAsync(clientId, code, verifier, redirectUri, clientSecret, externalToken).ConfigureAwait(false);
            if (tokenRecord == null)
            {
                ClosePipeInternal();
                return false;
            }

            SaveToken(tokenRecord);

            if (!await TryAuthenticateAndSubscribeAsync(tokenRecord.AccessToken, externalToken).ConfigureAwait(false))
            {
                ClosePipeInternal();
                return false;
            }

            return true;
        }
        catch (Exception ex)
        {
            SetStatus($"Discord IPC error: {ex.Message}", false);
            ClosePipeInternal();
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    private async Task<bool> TrySilentConnectWithSavedTokenAsync(
        string clientId,
        string redirectUri,
        string clientSecret,
        StoredDiscordToken saved,
        CancellationToken token)
    {
        if (!await _connectLock.WaitAsync(0, token).ConfigureAwait(false))
            return false;

        try
        {
            if (_isConnectedAndAuthed)
                return true;

            ClosePipeInternal();
            if (!await OpenPipeAndHandshakeAsync(clientId, token, quietErrors: true).ConfigureAwait(false))
                return false;

            string accessToken = saved.AccessToken;
            if (saved.ExpiresAtUtc <= DateTime.UtcNow.AddHours(12) && !string.IsNullOrWhiteSpace(saved.RefreshToken))
            {
                var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, token).ConfigureAwait(false);
                if (refreshed != null)
                {
                    SaveToken(refreshed);
                    accessToken = refreshed.AccessToken;
                }
            }

            if (await TryAuthenticateAndSubscribeAsync(accessToken, token).ConfigureAwait(false))
                return true;

            // One retry via refresh_token if access_token was revoked/expired early
            if (!string.IsNullOrWhiteSpace(saved.RefreshToken))
            {
                var refreshed = await TryRefreshTokenAsync(clientId, clientSecret, saved.RefreshToken, token).ConfigureAwait(false);
                if (refreshed != null)
                {
                    SaveToken(refreshed);
                    if (await TryAuthenticateAndSubscribeAsync(refreshed.AccessToken, token).ConfigureAwait(false))
                        return true;
                }
            }

            ClosePipeInternal();
            return false;
        }
        catch
        {
            ClosePipeInternal();
            return false;
        }
        finally
        {
            _connectLock.Release();
        }
    }

    public void Disconnect(bool clearSavedToken = false)
    {
        if (clearSavedToken)
        {
            try { if (File.Exists(TokenFilePath)) File.Delete(TokenFilePath); } catch { }
        }
        ClosePipeInternal();
        SetStatus("Discord IPC disconnected.", false);
    }

    /// <summary>
    /// Test helper to verify exact solo-interval ledger math without requiring a live Discord desktop pipe.
    /// </summary>
    public void LoadSyntheticLedgerForTest(
        IReadOnlyDictionary<string, string> members,
        IEnumerable<(string UserId, DateTime StartUtc, DateTime? EndUtc)> intervals)
    {
        _channelMembers.Clear();
        foreach (var kv in members)
            _channelMembers[kv.Key] = kv.Value;

        lock (_ledgerLock)
        {
            _intervals.Clear();
            foreach (var iv in intervals)
            {
                _intervals.Add(new SpeakingInterval
                {
                    UserId = iv.UserId,
                    StartUtc = iv.StartUtc,
                    EndUtc = iv.EndUtc
                });
            }
        }

        _isConnectedAndAuthed = true;
    }

    /// <summary>
    /// Queries Discord's exact mixer speaking ledger for [startedLocal .. endedLocal]:
    /// IsPureSolo == true iff EXACTLY ONE UserId was active inside [start + 120ms .. end - 60ms]
    /// AND ZERO other UserId overlapped anywhere inside [start - 150ms .. end + 100ms].
    /// </summary>
    public DiscordIpcAttribution QuerySoloSpeaker(DateTime startedLocal, DateTime endedLocal)
    {
        if (!_isConnectedAndAuthed)
            return default;

        DateTime nowUtc = DateTime.UtcNow;
        DateTime startUtc = startedLocal.ToUniversalTime();
        DateTime endUtc = endedLocal.ToUniversalTime();
        if (endUtc > nowUtc)
            endUtc = nowUtc;

        double durMs = (endUtc - startUtc).TotalMilliseconds;
        if (durMs < 200)
            return default;

        double trimLead = Math.Min(120.0, durMs * 0.18);
        double trimTail = Math.Min(60.0, durMs * 0.10);

        DateTime coreStart = startUtc.AddMilliseconds(trimLead);
        DateTime coreEnd = endUtc.AddMilliseconds(-trimTail);
        if (coreEnd <= coreStart)
        {
            coreStart = startUtc;
            coreEnd = endUtc;
        }

        DateTime guardStart = startUtc.AddMilliseconds(-150);
        DateTime guardEnd = endUtc.AddMilliseconds(100);

        var overlapMsByUser = new Dictionary<string, double>(StringComparer.Ordinal);
        var guardUsers = new HashSet<string>(StringComparer.Ordinal);

        lock (_ledgerLock)
        {
            PruneIntervalsNoLock(nowUtc);

            foreach (var iv in _intervals)
            {
                DateTime ivEnd = iv.EndUtc ?? nowUtc;
                // Auto-cap stale stuck intervals (>25s) just in case Discord dropped a SPEAKING_STOP
                if (iv.EndUtc == null && (nowUtc - iv.StartUtc).TotalSeconds > 25)
                    ivEnd = iv.StartUtc.AddSeconds(25);

                if (ivEnd > guardStart && iv.StartUtc < guardEnd)
                {
                    guardUsers.Add(iv.UserId);
                }

                DateTime ovStart = iv.StartUtc > coreStart ? iv.StartUtc : coreStart;
                DateTime ovEnd = ivEnd < coreEnd ? ivEnd : coreEnd;
                if (ovEnd > ovStart)
                {
                    overlapMsByUser[iv.UserId] = overlapMsByUser.GetValueOrDefault(iv.UserId, 0.0) + (ovEnd - ovStart).TotalMilliseconds;
                }
            }
        }

        if (overlapMsByUser.Count == 0)
            return default;

        var ranked = overlapMsByUser
            .Where(kv => kv.Value >= 80.0)
            .OrderByDescending(kv => kv.Value)
            .ToList();

        if (ranked.Count == 0)
            return default;

        if (ranked.Count == 1)
        {
            string soloUid = ranked[0].Key;
            double activeMs = ranked[0].Value;
            string name = ResolveDisplayName(soloUid);

            bool zeroGuardOverlap = guardUsers.Count == 1 && guardUsers.Contains(soloUid);
            bool pureSolo = zeroGuardOverlap && activeMs >= 180.0;
            return new DiscordIpcAttribution(soloUid, name, null, pureSolo);
        }

        double totalActive = ranked.Sum(x => x.Value);
        if (ranked[0].Value / totalActive >= 0.85)
        {
            string domUid = ranked[0].Key;
            return new DiscordIpcAttribution(domUid, ResolveDisplayName(domUid), null, IsPureSolo: false);
        }

        string summary = string.Join(" + ", ranked.Take(2).Select(x => ResolveDisplayName(x.Key)));
        return new DiscordIpcAttribution(null, null, summary, IsPureSolo: false);
    }

    private string ResolveDisplayName(string userId)
    {
        if (_channelMembers.TryGetValue(userId, out var name) && !string.IsNullOrWhiteSpace(name))
            return name;
        return $"Pilot-{userId[^Math.Min(4, userId.Length)..]}";
    }

    private async Task<bool> OpenPipeAndHandshakeAsync(string clientId, CancellationToken token, bool quietErrors = false)
    {
        for (int i = 0; i <= 9; i++)
        {
            var candidate = new NamedPipeClientStream(".", $"discord-ipc-{i}", PipeDirection.InOut, PipeOptions.Asynchronous);
            try
            {
                await candidate.ConnectAsync(750, token).ConfigureAwait(false);
                _pipe = candidate;
                break;
            }
            catch
            {
                candidate.Dispose();
            }
        }

        if (_pipe == null || !_pipe.IsConnected)
        {
            if (!quietErrors)
                SetStatus("Discord desktop client pipe not found (make sure Discord is running).", false);
            return false;
        }

        _readyTcs = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        _readCts = new CancellationTokenSource();
        _ = Task.Run(() => ReadLoopAsync(_readCts.Token));

        string handshake = JsonSerializer.Serialize(new { v = 1, client_id = clientId });
        await SendFrameAsync(OpHandshake, handshake, token).ConfigureAwait(false);

        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(token);
        timeoutCts.CancelAfter(TimeSpan.FromSeconds(5));
        using var reg = timeoutCts.Token.Register(() => _readyTcs.TrySetResult(false));

        bool ready = await _readyTcs.Task.ConfigureAwait(false);
        if (!ready && !quietErrors)
            SetStatus("Discord IPC handshake rejected — verify your Discord Client ID is valid.", false);
        return ready;
    }

    private async Task<bool> TryAuthenticateAndSubscribeAsync(string accessToken, CancellationToken token)
    {
        var resp = await SendRpcCommandAsync(
            "AUTHENTICATE",
            new Dictionary<string, object?> { ["access_token"] = accessToken },
            TimeSpan.FromSeconds(8),
            token).ConfigureAwait(false);

        if (TryGetRpcErrorMessage(resp, out string? err))
        {
            SetStatus($"Discord IPC auth failed: {err}", false);
            return false;
        }

        if (resp.TryGetProperty("data", out var data) &&
            data.TryGetProperty("user", out var user))
        {
            _authenticatedUserId = user.TryGetProperty("id", out var idEl) && idEl.ValueKind == JsonValueKind.String
                ? (idEl.GetString() ?? string.Empty)
                : string.Empty;
            _authenticatedUsername = ExtractUserBestName(user, null);
        }

        _isConnectedAndAuthed = true;

        // Subscribe to channel changes and sync current voice channel immediately!
        await SendSubscribeAsync("VOICE_CHANNEL_SELECT", null, subscribe: true, token).ConfigureAwait(false);
        await SyncSelectedVoiceChannelAsync(token).ConfigureAwait(false);
        return true;
    }

    private async Task SyncSelectedVoiceChannelAsync(CancellationToken token)
    {
        var resp = await SendRpcCommandAsync(
            "GET_SELECTED_VOICE_CHANNEL",
            new Dictionary<string, object?>(),
            TimeSpan.FromSeconds(6),
            token).ConfigureAwait(false);

        if (TryGetRpcErrorMessage(resp, out string? err))
        {
            SetStatus($"Connected as {_authenticatedUsername} · Note: missing 'rpc.voice.read' scope ({err})", true);
            return;
        }

        if (!resp.TryGetProperty("data", out var data) || data.ValueKind == JsonValueKind.Null)
        {
            await SwitchSubscribedVoiceChannelAsync(null, string.Empty, null, token).ConfigureAwait(false);
            return;
        }

        string? chanId = data.TryGetProperty("id", out var idEl) ? idEl.GetString() : null;
        string chanName = data.TryGetProperty("name", out var nEl) ? (nEl.GetString() ?? "Voice") : "Voice";
        JsonElement? voiceStates = data.TryGetProperty("voice_states", out var vsEl) && vsEl.ValueKind == JsonValueKind.Array
            ? vsEl
            : null;

        await SwitchSubscribedVoiceChannelAsync(chanId, chanName, voiceStates, token).ConfigureAwait(false);
    }

    private async Task SwitchSubscribedVoiceChannelAsync(
        string? newChannelId,
        string channelName,
        JsonElement? initialVoiceStates,
        CancellationToken token)
    {
        string? oldId = _subscribedChannelId;
        if (!string.IsNullOrEmpty(oldId) && !string.Equals(oldId, newChannelId, StringComparison.Ordinal))
        {
            foreach (var evt in ChannelScopedEvents)
            {
                try { await SendSubscribeAsync(evt, oldId, subscribe: false, token).ConfigureAwait(false); } catch { }
            }
        }

        _subscribedChannelId = newChannelId;
        _subscribedChannelName = channelName;
        _channelMembers.Clear();

        lock (_ledgerLock)
        {
            _intervals.Clear();
        }

        if (string.IsNullOrEmpty(newChannelId))
        {
            SetStatus($"⚡ IPC Connected ({_authenticatedUsername}) · Join any Discord voice channel to harvest", true);
            return;
        }

        if (initialVoiceStates.HasValue)
        {
            foreach (var vs in initialVoiceStates.Value.EnumerateArray())
            {
                UpsertVoiceStateMember(vs);
            }
        }

        foreach (var evt in ChannelScopedEvents)
        {
            await SendSubscribeAsync(evt, newChannelId, subscribe: true, token).ConfigureAwait(false);
        }

        UpdateChannelStatusBanner();
    }

    private void UpsertVoiceStateMember(JsonElement vs)
    {
        if (!vs.TryGetProperty("user", out var userEl) ||
            !userEl.TryGetProperty("id", out var idEl))
            return;

        string? uid = idEl.GetString();
        if (string.IsNullOrEmpty(uid))
            return;

        string? nick = vs.TryGetProperty("nick", out var nickEl) && nickEl.ValueKind == JsonValueKind.String
            ? nickEl.GetString()
            : null;

        string clean = ExtractUserBestName(userEl, nick);
        if (!string.IsNullOrEmpty(clean))
            _channelMembers[uid] = clean;
    }

    private static string ExtractUserBestName(JsonElement userEl, string? guildNick)
    {
        string? raw = !string.IsNullOrWhiteSpace(guildNick) ? guildNick : null;

        if (string.IsNullOrWhiteSpace(raw) &&
            userEl.TryGetProperty("global_name", out var gn) &&
            gn.ValueKind == JsonValueKind.String)
        {
            raw = gn.GetString();
        }

        if (string.IsNullOrWhiteSpace(raw) &&
            userEl.TryGetProperty("username", out var un) &&
            un.ValueKind == JsonValueKind.String)
        {
            raw = un.GetString();
        }

        return SquadRosterService.ExtractCleanUsername(raw) ?? (raw?.Trim() ?? "Pilot");
    }

    private async Task ReadLoopAsync(CancellationToken token)
    {
        byte[] header = new byte[8];
        try
        {
            while (!token.IsCancellationRequested && _pipe is { IsConnected: true })
            {
                if (!await ReadExactAsync(_pipe, header, 8, token).ConfigureAwait(false))
                    break;

                int op = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, 4));
                int len = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(4, 4));
                if (len < 0 || len > 4 * 1024 * 1024)
                    break;

                byte[] payload = new byte[len];
                if (len > 0 && !await ReadExactAsync(_pipe, payload, len, token).ConfigureAwait(false))
                    break;

                if (op == OpPing)
                {
                    await SendRawFrameAsync(OpPong, payload, token).ConfigureAwait(false);
                    continue;
                }

                if (op == OpClose)
                    break;

                if (op != OpFrame || len == 0)
                    continue;

                using var doc = JsonDocument.Parse(payload);
                JsonElement root = doc.RootElement.Clone();

                string? nonce = root.TryGetProperty("nonce", out var nEl) && nEl.ValueKind == JsonValueKind.String
                    ? nEl.GetString()
                    : null;

                if (!string.IsNullOrEmpty(nonce) && _pendingRpc.TryRemove(nonce, out var tcs))
                {
                    tcs.TrySetResult(root);
                    continue;
                }

                string? cmd = root.TryGetProperty("cmd", out var cmdEl) ? cmdEl.GetString() : null;
                string? evt = root.TryGetProperty("evt", out var evtEl) && evtEl.ValueKind == JsonValueKind.String
                    ? evtEl.GetString()
                    : null;

                if (string.Equals(cmd, "DISPATCH", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrEmpty(evt))
                {
                    HandleDispatchEvent(evt, root);
                }
            }
        }
        catch { }
        finally
        {
            bool wasAuthed = _isConnectedAndAuthed;
            _isConnectedAndAuthed = false;
            _readyTcs?.TrySetResult(false);
            foreach (var kv in _pendingRpc)
                kv.Value.TrySetCanceled();
            _pendingRpc.Clear();

            if (wasAuthed && !_disposed)
                SetStatus("Discord IPC connection closed — auto-reconnecting when Discord is active…", false);
        }
    }

    private void HandleDispatchEvent(string evt, JsonElement root)
    {
        if (string.Equals(evt, "READY", StringComparison.OrdinalIgnoreCase))
        {
            _readyTcs?.TrySetResult(true);
            return;
        }

        if (!root.TryGetProperty("data", out var data) || data.ValueKind != JsonValueKind.Object)
            return;

        switch (evt)
        {
            case "VOICE_CHANNEL_SELECT":
            {
                // Re-query full channel details & voice_states cleanly on background task
                _ = Task.Run(async () =>
                {
                    try { await SyncSelectedVoiceChannelAsync(_readCts?.Token ?? CancellationToken.None).ConfigureAwait(false); }
                    catch { }
                });
                break;
            }

            case "VOICE_STATE_CREATE":
            case "VOICE_STATE_UPDATE":
            {
                UpsertVoiceStateMember(data);
                UpdateChannelStatusBanner();
                break;
            }

            case "VOICE_STATE_DELETE":
            {
                if (data.TryGetProperty("user", out var u) && u.TryGetProperty("id", out var idEl))
                {
                    string? uid = idEl.GetString();
                    if (!string.IsNullOrEmpty(uid))
                    {
                        _channelMembers.TryRemove(uid, out _);
                        CloseOpenInterval(uid, DateTime.UtcNow);
                        UpdateChannelStatusBanner();
                    }
                }
                break;
            }

            case "SPEAKING_START":
            {
                string? uid = data.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
                // Ignore local user (self) — self audio never plays through Discord output, and ignoring self prevents status spam & false overlap!
                if (!string.IsNullOrEmpty(uid) && !string.Equals(uid, _authenticatedUserId, StringComparison.Ordinal))
                {
                    var nowUtc = DateTime.UtcNow;
                    lock (_ledgerLock)
                    {
                        PruneIntervalsNoLock(nowUtc);
                        bool alreadyOpen = _intervals.Any(iv => iv.EndUtc == null && iv.UserId == uid);
                        if (!alreadyOpen)
                        {
                            _intervals.Add(new SpeakingInterval
                            {
                                UserId = uid,
                                StartUtc = nowUtc
                            });
                        }
                    }

                    string name = ResolveDisplayName(uid);
                    LiveSpeakerStarted?.Invoke(uid, name);
                }
                break;
            }

            case "SPEAKING_STOP":
            {
                string? uid = data.TryGetProperty("user_id", out var uEl) ? uEl.GetString() : null;
                if (!string.IsNullOrEmpty(uid) && !string.Equals(uid, _authenticatedUserId, StringComparison.Ordinal))
                {
                    CloseOpenInterval(uid, DateTime.UtcNow);
                }
                break;
            }
        }
    }

    private void CloseOpenInterval(string uid, DateTime endUtc)
    {
        lock (_ledgerLock)
        {
            for (int i = _intervals.Count - 1; i >= 0; i--)
            {
                if (_intervals[i].EndUtc == null && _intervals[i].UserId == uid)
                {
                    _intervals[i].EndUtc = endUtc;
                }
            }
        }
    }

    private void PruneIntervalsNoLock(DateTime nowUtc)
    {
        DateTime cutoff = nowUtc.AddSeconds(-30);
        _intervals.RemoveAll(iv => iv.EndUtc.HasValue && iv.EndUtc.Value < cutoff);
    }

    private void UpdateChannelStatusBanner()
    {
        if (!_isConnectedAndAuthed || string.IsNullOrEmpty(_subscribedChannelId))
            return;

        SetStatus(
            $"⚡ IPC Connected ({_authenticatedUsername}) · Watching #{_subscribedChannelName} ({_channelMembers.Count} pilot{(_channelMembers.Count == 1 ? "" : "s")}) · 0% poll CPU",
            true);
    }

    private async Task SendSubscribeAsync(string evtName, string? channelId, bool subscribe, CancellationToken token)
    {
        var args = new Dictionary<string, object?>();
        if (!string.IsNullOrEmpty(channelId))
            args["channel_id"] = channelId;

        string nonce = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[nonce] = tcs;

        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = subscribe ? "SUBSCRIBE" : "UNSUBSCRIBE",
            ["args"] = args,
            ["evt"] = evtName,
            ["nonce"] = nonce
        };

        await SendFrameAsync(OpFrame, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(TimeSpan.FromSeconds(5));
        using var reg = cts.Token.Register(() => tcs.TrySetCanceled());
        try { await tcs.Task.ConfigureAwait(false); } catch { _pendingRpc.TryRemove(nonce, out _); }
    }

    private async Task<JsonElement> SendRpcCommandAsync(
        string cmd,
        Dictionary<string, object?> args,
        TimeSpan timeout,
        CancellationToken token)
    {
        string nonce = Guid.NewGuid().ToString("N");
        var tcs = new TaskCompletionSource<JsonElement>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingRpc[nonce] = tcs;

        var payload = new Dictionary<string, object?>
        {
            ["cmd"] = cmd,
            ["args"] = args,
            ["nonce"] = nonce
        };

        await SendFrameAsync(OpFrame, JsonSerializer.Serialize(payload), token).ConfigureAwait(false);

        using var cts = CancellationTokenSource.CreateLinkedTokenSource(token);
        cts.CancelAfter(timeout);
        using var reg = cts.Token.Register(() =>
        {
            if (_pendingRpc.TryRemove(nonce, out var pending))
                pending.TrySetException(new TimeoutException($"Discord IPC command '{cmd}' timed out."));
        });

        return await tcs.Task.ConfigureAwait(false);
    }

    private async Task SendFrameAsync(int opcode, string json, CancellationToken token)
    {
        byte[] utf8 = Encoding.UTF8.GetBytes(json);
        await SendRawFrameAsync(opcode, utf8, token).ConfigureAwait(false);
    }

    private async Task SendRawFrameAsync(int opcode, byte[] payload, CancellationToken token)
    {
        if (_pipe == null || !_pipe.IsConnected)
            throw new IOException("Discord IPC pipe is not connected.");

        byte[] frame = new byte[8 + payload.Length];
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(0, 4), opcode);
        BinaryPrimitives.WriteInt32LittleEndian(frame.AsSpan(4, 4), payload.Length);
        Buffer.BlockCopy(payload, 0, frame, 8, payload.Length);

        await _writeLock.WaitAsync(token).ConfigureAwait(false);
        try
        {
            await _pipe.WriteAsync(frame, token).ConfigureAwait(false);
            await _pipe.FlushAsync(token).ConfigureAwait(false);
        }
        finally
        {
            _writeLock.Release();
        }
    }

    private static async Task<bool> ReadExactAsync(Stream stream, byte[] buffer, int count, CancellationToken token)
    {
        int offset = 0;
        while (offset < count)
        {
            int read = await stream.ReadAsync(buffer.AsMemory(offset, count - offset), token).ConfigureAwait(false);
            if (read <= 0)
                return false;
            offset += read;
        }
        return true;
    }

    private static (string Verifier, string Challenge) GeneratePkcePair()
    {
        byte[] randomBytes = RandomNumberGenerator.GetBytes(48);
        string verifier = Base64UrlEncode(randomBytes);
        byte[] hash = SHA256.HashData(Encoding.ASCII.GetBytes(verifier));
        string challenge = Base64UrlEncode(hash);
        return (verifier, challenge);
    }

    private static string Base64UrlEncode(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private async Task<StoredDiscordToken?> ExchangeCodeForTokenAsync(
        string clientId,
        string code,
        string codeVerifier,
        string redirectUri,
        string clientSecret,
        CancellationToken token)
    {
        // Try standard IPC PKCE exchange first, then retry with redirect_uri if Discord's OAuth2 app requires it
        var attempts = new List<Dictionary<string, string>>
        {
            BuildTokenForm(clientId, code, codeVerifier, includeRedirect: false, redirectUri, clientSecret),
            BuildTokenForm(clientId, code, codeVerifier, includeRedirect: true, redirectUri, clientSecret)
        };

        string lastError = string.Empty;
        foreach (var form in attempts)
        {
            using var content = new FormUrlEncodedContent(form);
            using var resp = await Http.PostAsync("https://discord.com/api/oauth2/token", content, token).ConfigureAwait(false);
            string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);

            if (resp.IsSuccessStatusCode)
            {
                return ParseTokenResponse(clientId, body);
            }

            lastError = body;
        }

        SetStatus($"Token exchange failed — enable 'Public Client' in Discord Dev Portal OAuth2 (or supply Client Secret): {Truncate(lastError, 90)}", false);
        return null;
    }

    private static Dictionary<string, string> BuildTokenForm(
        string clientId,
        string code,
        string codeVerifier,
        bool includeRedirect,
        string redirectUri,
        string clientSecret)
    {
        var dict = new Dictionary<string, string>
        {
            ["client_id"] = clientId,
            ["grant_type"] = "authorization_code",
            ["code"] = code,
            ["code_verifier"] = codeVerifier
        };

        if (includeRedirect && !string.IsNullOrWhiteSpace(redirectUri))
            dict["redirect_uri"] = redirectUri.Trim();
        if (!string.IsNullOrWhiteSpace(clientSecret))
            dict["client_secret"] = clientSecret.Trim();
        return dict;
    }

    private async Task<StoredDiscordToken?> TryRefreshTokenAsync(
        string clientId,
        string clientSecret,
        string refreshToken,
        CancellationToken token)
    {
        try
        {
            var dict = new Dictionary<string, string>
            {
                ["client_id"] = clientId,
                ["grant_type"] = "refresh_token",
                ["refresh_token"] = refreshToken
            };
            if (!string.IsNullOrWhiteSpace(clientSecret))
                dict["client_secret"] = clientSecret.Trim();

            using var content = new FormUrlEncodedContent(dict);
            using var resp = await Http.PostAsync("https://discord.com/api/oauth2/token", content, token).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
                return null;

            string body = await resp.Content.ReadAsStringAsync(token).ConfigureAwait(false);
            return ParseTokenResponse(clientId, body);
        }
        catch
        {
            return null;
        }
    }

    private static StoredDiscordToken? ParseTokenResponse(string clientId, string json)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        string? access = root.TryGetProperty("access_token", out var a) ? a.GetString() : null;
        if (string.IsNullOrWhiteSpace(access))
            return null;

        string refresh = root.TryGetProperty("refresh_token", out var r) ? (r.GetString() ?? string.Empty) : string.Empty;
        int expiresIn = root.TryGetProperty("expires_in", out var e) && e.TryGetInt32(out int sec) ? sec : 604800;

        return new StoredDiscordToken
        {
            ClientId = clientId,
            AccessToken = access,
            RefreshToken = refresh,
            ExpiresAtUtc = DateTime.UtcNow.AddSeconds(expiresIn)
        };
    }

    private static bool TryGetRpcErrorMessage(JsonElement resp, out string? message)
    {
        message = null;
        if (resp.TryGetProperty("evt", out var evt) &&
            evt.ValueKind == JsonValueKind.String &&
            string.Equals(evt.GetString(), "ERROR", StringComparison.OrdinalIgnoreCase))
        {
            if (resp.TryGetProperty("data", out var data) &&
                data.TryGetProperty("message", out var msgEl))
            {
                message = msgEl.GetString();
            }
            message ??= "RPC Error";
            return true;
        }
        return false;
    }

    internal static StoredDiscordToken? LoadOrMigrateSavedToken(string? customPath = null) =>
        LoadSavedToken(customPath);

    internal static void SaveTokenToPath(StoredDiscordToken record, string? customPath = null) =>
        SaveToken(record, customPath);

    private static StoredDiscordToken? LoadSavedToken(string? customPath = null)
    {
        string path = string.IsNullOrWhiteSpace(customPath) ? TokenFilePath : customPath;
        try
        {
            if (File.Exists(path))
            {
                string json = File.ReadAllText(path);
                bool hadPlaintextTokens = DpapiSecretProtector.JsonHasPlaintextSecrets(
                    json,
                    nameof(StoredDiscordToken.AccessToken),
                    nameof(StoredDiscordToken.RefreshToken));

                var record = JsonSerializer.Deserialize<StoredDiscordToken>(json, JsonOpts);
                if (record != null && hadPlaintextTokens)
                {
                    // Transparently migrate existing plaintext tokens on disk to DPAPI immediately
                    SaveToken(record, path);
                }

                return record;
            }
        }
        catch { }
        return null;
    }

    private static void SaveToken(StoredDiscordToken record, string? customPath = null)
    {
        string path = string.IsNullOrWhiteSpace(customPath) ? TokenFilePath : customPath;
        try
        {
            string? dir = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);

            string json = JsonSerializer.Serialize(record, JsonOpts);
            string tmpPath = path + ".tmp";
            File.WriteAllText(tmpPath, json);
            File.Move(tmpPath, path, overwrite: true);
        }
        catch { }
    }

    private static string Truncate(string s, int max) =>
        s.Length <= max ? s : s[..max] + "…";

    private void ClosePipeInternal()
    {
        _isConnectedAndAuthed = false;
        _subscribedChannelId = null;
        try { _readCts?.Cancel(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        _pipe = null;
        _readCts?.Dispose();
        _readCts = null;
    }

    private void SetStatus(string text, bool connected)
    {
        StatusText = text;
        StatusChanged?.Invoke(text, connected);
    }

    public void Dispose()
    {
        _disposed = true;
        try { _supervisorCts?.Cancel(); } catch { }
        ClosePipeInternal();
        _writeLock.Dispose();
        _connectLock.Dispose();
        _supervisorCts?.Dispose();
    }
}
