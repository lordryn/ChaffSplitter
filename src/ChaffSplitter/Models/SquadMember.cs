using System;
using System.Collections.Generic;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Text.Json.Serialization;

namespace ChaffSplitter.Models;

public sealed class SquadMember : INotifyPropertyChanged
{
    private string _callsign = string.Empty;
    private bool _isCommandPriority;
    private string _colorHex = "#66D9E8";

    public string Id { get; set; } = Guid.NewGuid().ToString("N")[..10];

    /// <summary>
    /// Immutable Discord Snowflake User ID bound automatically via Discord Local IPC.
    /// </summary>
    public string? DiscordUserId { get; set; }

    public string Callsign
    {
        get => _callsign;
        set
        {
            if (_callsign != value)
            {
                _callsign = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public List<string> Aliases { get; set; } = new();

    public bool IsCommandPriority
    {
        get => _isCommandPriority;
        set
        {
            if (_isCommandPriority != value)
            {
                _isCommandPriority = value;
                OnPropertyChanged();
                OnPropertyChanged(nameof(SummaryText));
            }
        }
    }

    public string ColorHex
    {
        get => _colorHex;
        set
        {
            if (_colorHex != value)
            {
                _colorHex = value;
                OnPropertyChanged();
            }
        }
    }

    [JsonIgnore]
    public string SummaryText
    {
        get
        {
            string role = IsCommandPriority ? "★ Command Priority" : "Squad Callsign";
            string ipc = !string.IsNullOrEmpty(DiscordUserId) ? " · ⚡ Discord ID Linked" : "";
            string aliases = Aliases.Count > 0 ? $" · Alt: {string.Join(", ", Aliases)}" : "";
            return $"{role}{ipc}{aliases}";
        }
    }

    public void RefreshSummary() => OnPropertyChanged(nameof(SummaryText));

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}
