using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Threading.Tasks;
using ChaffSplitter.Models;

namespace ChaffSplitter.Services;

/// <summary>
/// Lightweight, zero-overhead Squad &amp; Command Roster for mapping deterministic SRS UDP &amp; Discord IPC
/// caller identifiers to org callsigns, colors, cross-server aliases, and ★ Command Priority flags.
/// </summary>
public sealed class SquadRosterService
{
    private static readonly string[] CallsignPalette =
    {
        "#66D9E8", // Cyan
        "#FFD43B", // Gold
        "#69DB7C", // Emerald
        "#FFA94D", // Tangerine
        "#B197FC", // Lavender
        "#FF8787", // Coral
        "#38D9A9", // Mint
        "#74C0FC"  // Sky
    };

    private sealed class LegacyVoiceProfileRecord
    {
        public string? Id { get; set; }
        public string? DiscordUserId { get; set; }
        public string? Callsign { get; set; }
        public List<string>? Aliases { get; set; }
        public bool IsNamed { get; set; }
        public bool IsCommandPriority { get; set; }
        public string? ColorHex { get; set; }
    }

    private static readonly JsonSerializerOptions JsonOpts = new() { WriteIndented = true };

    private readonly object _lock = new();
    private readonly string _rosterPath;
    private List<SquadMember> _members = new();

    public static string DefaultRosterPath => Path.Combine(SettingsService.AppDataFolder, "squad_roster.json");

    public event Action? RosterChanged;
    public event Action<string, SquadMember>? MemberUpdated;

    public SquadRosterService(string? customRosterPath = null)
    {
        _rosterPath = string.IsNullOrWhiteSpace(customRosterPath) ? DefaultRosterPath : customRosterPath;
        LoadRoster();
    }

    public List<SquadMember> GetSnapshot()
    {
        lock (_lock)
        {
            return _members
                .OrderByDescending(m => m.IsCommandPriority)
                .ThenBy(m => m.Callsign, StringComparer.OrdinalIgnoreCase)
                .ToList();
        }
    }

    /// <summary>
    /// Resolves a deterministic API caller (from SRS UDP SentBy or Discord Local IPC UserId/Name)
    /// against the Squad Roster, automatically binding DiscordUserId onto matching callsigns/aliases.
    /// </summary>
    public SquadMember? ResolveCaller(string? discordUserId, string? callerName)
    {
        if (string.IsNullOrWhiteSpace(discordUserId) && string.IsNullOrWhiteSpace(callerName))
            return null;

        bool changed = false;
        SquadMember? matched = null;

        lock (_lock)
        {
            if (!string.IsNullOrWhiteSpace(discordUserId))
            {
                matched = _members.FirstOrDefault(m =>
                    string.Equals(m.DiscordUserId, discordUserId, StringComparison.Ordinal));

                if (matched != null && !string.IsNullOrWhiteSpace(callerName))
                {
                    string cleanNick = callerName.Trim();
                    if (!string.Equals(matched.Callsign, cleanNick, StringComparison.OrdinalIgnoreCase) &&
                        !matched.Aliases.Any(a => string.Equals(a, cleanNick, StringComparison.OrdinalIgnoreCase)) &&
                        matched.Aliases.Count < 12)
                    {
                        matched.Aliases.Add(cleanNick);
                        matched.RefreshSummary();
                        SaveNoLock();
                        changed = true;
                    }
                }
            }

            if (matched == null && !string.IsNullOrWhiteSpace(callerName))
            {
                matched = FindByCallsignOrAliasNoLock(callerName);
                if (matched != null &&
                    !string.IsNullOrWhiteSpace(discordUserId) &&
                    string.IsNullOrWhiteSpace(matched.DiscordUserId))
                {
                    matched.DiscordUserId = discordUserId;
                    matched.RefreshSummary();
                    SaveNoLock();
                    changed = true;
                }
            }
        }

        if (changed)
            Task.Run(() => RosterChanged?.Invoke());

        return matched;
    }

    public (SquadMember? Member, string StatusMessage) AddOrUpdateMember(string rawCallsign, bool isCommandPriority)
    {
        string clean = rawCallsign.Trim();
        if (string.IsNullOrEmpty(clean))
            return (null, "Enter a callsign first.");

        SquadMember member;
        bool updatedExisting = false;

        lock (_lock)
        {
            var existing = FindByCallsignOrAliasNoLock(clean);
            if (existing != null)
            {
                existing.IsCommandPriority = isCommandPriority;
                existing.RefreshSummary();
                SaveNoLock();
                member = existing;
                updatedExisting = true;
            }
            else
            {
                member = new SquadMember
                {
                    Callsign = clean,
                    IsCommandPriority = isCommandPriority,
                    ColorHex = CallsignPalette[_members.Count % CallsignPalette.Length]
                };
                _members.Add(member);
                SaveNoLock();
            }
        }

        if (updatedExisting)
            MemberUpdated?.Invoke(member.Id, member);
        RosterChanged?.Invoke();

        return (member, updatedExisting
            ? $"Updated '{member.Callsign}' in Squad Roster."
            : $"Added '{member.Callsign}' to Squad Roster{(isCommandPriority ? " (★ Command Priority)" : "")}.");
    }

    public string AddAlias(string targetCallsign, string aliasNickname)
    {
        string cleanTarget = targetCallsign.Trim();
        string cleanAlias = ExtractCleanUsername(aliasNickname) ?? aliasNickname.Trim();
        if (string.IsNullOrEmpty(cleanTarget) || string.IsNullOrEmpty(cleanAlias))
            return "Select a roster member and enter an alternate name.";

        lock (_lock)
        {
            var target = _members.FirstOrDefault(m =>
                string.Equals(m.Callsign, cleanTarget, StringComparison.OrdinalIgnoreCase));
            if (target == null)
                return $"'{cleanTarget}' not found in roster.";

            if (!target.Aliases.Any(a => string.Equals(a, cleanAlias, StringComparison.OrdinalIgnoreCase)))
            {
                target.Aliases.Add(cleanAlias);
                target.RefreshSummary();
                SaveNoLock();
            }
        }

        RosterChanged?.Invoke();
        return $"Linked alias '{cleanAlias}' → '{cleanTarget}'.";
    }

    public void ToggleCommandPriority(string memberId, bool isPriority)
    {
        SquadMember? target;
        lock (_lock)
        {
            target = _members.FirstOrDefault(m => m.Id == memberId);
            if (target == null)
                return;
            target.IsCommandPriority = isPriority;
            target.RefreshSummary();
            SaveNoLock();
        }

        MemberUpdated?.Invoke(memberId, target);
        RosterChanged?.Invoke();
    }

    public void DeleteMember(string memberId)
    {
        lock (_lock)
        {
            _members.RemoveAll(m => m.Id == memberId);
            SaveNoLock();
        }
        RosterChanged?.Invoke();
    }

    private SquadMember? FindByCallsignOrAliasNoLock(string name)
    {
        string trimmed = name.Trim();
        return _members.FirstOrDefault(m =>
            string.Equals(m.Callsign, trimmed, StringComparison.OrdinalIgnoreCase) ||
            m.Aliases.Any(a => string.Equals(a, trimmed, StringComparison.OrdinalIgnoreCase)));
    }

    public static string? ExtractCleanUsername(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
            return null;

        string s = raw.Split(new[] { '\r', '\n' }, StringSplitOptions.RemoveEmptyEntries)[0].Trim();
        if (s.Length == 0 || s.Length > 220)
            return null;

        s = Regex.Replace(
            s,
            @"(\s*[,·|\-—]\s*|\s+)(Server Tag|Clan Tag|Guild Tag)\s*:?\s*.*$",
            "",
            RegexOptions.IgnoreCase).Trim();

        s = Regex.Replace(
            s,
            @"(\s*[,·|\-—]\s*|\s+)(Playing|Streaming|Listening to|Watching|Competing in|Custom Status)\b.*$",
            "",
            RegexOptions.IgnoreCase).Trim();

        s = Regex.Replace(
            s,
            @"(\s*[,·|\-—]\s*|\s+\(|\s+)(LIVE|Speaking|Muted|Server Muted|Deafened|Server Deafened|Video|Screen Sharing)\b.*$",
            "",
            RegexOptions.IgnoreCase).Trim();

        s = s.Trim(' ', ',', '·', '|', '-', '—', ':');
        if (s.Length < 2)
            return null;

        if (s.Length > 28)
            s = s[..28].Trim();

        return s;
    }

    private void LoadRoster()
    {
        try
        {
            if (File.Exists(_rosterPath))
            {
                var loaded = JsonSerializer.Deserialize<List<SquadMember>>(File.ReadAllText(_rosterPath), JsonOpts);
                if (loaded != null)
                {
                    _members = loaded.Where(m => !string.IsNullOrWhiteSpace(m.Callsign)).ToList();
                    return;
                }
            }

            // One-time clean import of named squadmates from legacy voiceprints.json (stripping float arrays)
            if (string.Equals(_rosterPath, DefaultRosterPath, StringComparison.OrdinalIgnoreCase))
            {
                string legacyPath = Path.Combine(SettingsService.AppDataFolder, "voiceprints.json");
                if (File.Exists(legacyPath))
                {
                    var legacy = JsonSerializer.Deserialize<List<LegacyVoiceProfileRecord>>(File.ReadAllText(legacyPath), JsonOpts);
                    if (legacy != null)
                    {
                        _members = legacy
                            .Where(p => p.IsNamed && !string.IsNullOrWhiteSpace(p.Callsign))
                            .Select((p, idx) => new SquadMember
                            {
                                Id = !string.IsNullOrWhiteSpace(p.Id) ? p.Id! : Guid.NewGuid().ToString("N")[..10],
                                Callsign = p.Callsign!.Trim(),
                                DiscordUserId = p.DiscordUserId,
                                Aliases = p.Aliases ?? new List<string>(),
                                IsCommandPriority = p.IsCommandPriority,
                                ColorHex = !string.IsNullOrWhiteSpace(p.ColorHex)
                                    ? p.ColorHex!
                                    : CallsignPalette[idx % CallsignPalette.Length]
                            })
                            .ToList();
                        SaveNoLock();
                    }
                }
            }
        }
        catch
        {
            _members = new List<SquadMember>();
        }
    }

    private void SaveNoLock()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_rosterPath);
            if (!string.IsNullOrEmpty(dir))
                Directory.CreateDirectory(dir);
            File.WriteAllText(_rosterPath, JsonSerializer.Serialize(_members, JsonOpts));
        }
        catch { }
    }
}
