using System;
using System.ComponentModel;
using System.Runtime.CompilerServices;

namespace ChaffSplitter.Models;

public enum CommChannelKind
{
    PrimarySrs = 0,
    Secondary = 1,
    System = 2
}

public class CommMessage : INotifyPropertyChanged
{
    private double _fadeMultiplier = 1.0;
    private string _text = string.Empty;
    private bool _isInterim;
    private string _speakerLabel = string.Empty;
    private string _speakerColorHex = string.Empty;
    private bool _isPriority;
    private string _matchedKeyword = string.Empty;

    public Guid Id { get; init; } = Guid.NewGuid();
    public Guid UtteranceId { get; init; } = Guid.NewGuid();
    public DateTime Timestamp { get; init; } = DateTime.Now;
    public CommChannelKind Channel { get; init; } = CommChannelKind.PrimarySrs;
    public string SourceLabel { get; init; } = "SRS";
    public int SrsRadioIndex { get; init; } = -1;
    public bool IsSrsGuard { get; init; }
    public string? SpeakerId { get; set; }
    public double SpeakerConfidence { get; set; }
    public double DurationSeconds { get; set; }
    public long InferenceLatencyMs { get; set; }

    public string SpeakerLabel
    {
        get => _speakerLabel;
        set
        {
            if (_speakerLabel != value)
            {
                _speakerLabel = value;
                OnPropertyChanged();
            }
        }
    }

    public string SpeakerColorHex
    {
        get => _speakerColorHex;
        set
        {
            if (_speakerColorHex != value)
            {
                _speakerColorHex = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsPriority
    {
        get => _isPriority;
        set
        {
            if (_isPriority != value)
            {
                _isPriority = value;
                OnPropertyChanged();
            }
        }
    }

    public string MatchedKeyword
    {
        get => _matchedKeyword;
        set
        {
            if (_matchedKeyword != value)
            {
                _matchedKeyword = value;
                OnPropertyChanged();
            }
        }
    }

    public string Text
    {
        get => _text;
        set
        {
            if (_text != value)
            {
                _text = value;
                OnPropertyChanged();
            }
        }
    }

    public bool IsInterim
    {
        get => _isInterim;
        set
        {
            if (_isInterim != value)
            {
                _isInterim = value;
                OnPropertyChanged();
            }
        }
    }

    public double FadeMultiplier
    {
        get => _fadeMultiplier;
        set
        {
            if (Math.Abs(_fadeMultiplier - value) > 0.01)
            {
                _fadeMultiplier = value;
                OnPropertyChanged();
            }
        }
    }

    public string FormattedTime => Timestamp.ToString("HH:mm:ss");

    public event PropertyChangedEventHandler? PropertyChanged;

    protected void OnPropertyChanged([CallerMemberName] string? name = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(name));
}
