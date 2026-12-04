using System;
using System.Collections.Generic;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Effects;
using System.Windows.Threading;
using ChaffSplitter.Helpers;
using ChaffSplitter.Interop;
using ChaffSplitter.Models;
using ChaffSplitter.Services;

namespace ChaffSplitter.Views;

public sealed class OverlayMessageViewModel : INotifyPropertyChanged
{
    private double _fadeMultiplier = 1.0;

    public required CommMessage Source { get; init; }
    public required string TimePrefix { get; init; }
    public required string BadgeText { get; init; }
    public required string SpeakerTag { get; init; }
    public required string PriorityPrefix { get; init; }
    public required string MessageText { get; init; }
    public required FontStyle MessageStyle { get; init; }
    public required FontWeight MessageWeight { get; init; }
    public required double FontSize { get; init; }
    public required double MetaFontSize { get; init; }
    public required Brush TextBrush { get; init; }
    public required Brush BadgeBrush { get; init; }
    public required Brush SpeakerBrush { get; init; }
    public required Brush PriorityBrush { get; init; }
    public required Brush RowBackground { get; init; }
    public required Brush RowBorder { get; init; }
    public required Thickness RowBorderThickness { get; init; }
    public Effect? TextShadowEffect { get; init; }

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

    public event PropertyChangedEventHandler? PropertyChanged;
    private void OnPropertyChanged([CallerMemberName] string? n = null) =>
        PropertyChanged?.Invoke(this, new PropertyChangedEventArgs(n));
}

public partial class OverlayWindow : Window
{
    private const int WM_SYSCOMMAND = 0x0112;
    private const int SC_SIZE = 0xF000;

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern IntPtr SendMessage(IntPtr hWnd, int msg, IntPtr wParam, IntPtr lParam);

    private static readonly DropShadowEffect SharedDropShadow = new()
    {
        Color = Colors.Black,
        BlurRadius = 4.0,
        ShadowDepth = 1.3,
        Opacity = 0.95,
        Direction = 315
    };
    private static readonly SolidColorBrush PulseActiveBrush = new(Color.FromRgb(255, 146, 43));
    private static readonly SolidColorBrush PulseIdleBrush = new(Color.FromRgb(32, 201, 151));
    private static readonly SolidColorBrush DividerChannelBrush = new(Color.FromArgb(215, 59, 201, 219));
    private static readonly SolidColorBrush DividerPriorityBrush = new(Color.FromArgb(225, 255, 146, 43));
    private static readonly SolidColorBrush HeaderSrsBorderBrush = new(Color.FromArgb(180, 34, 184, 207));
    private static readonly SolidColorBrush HeaderSrsTextBrush = new(Color.FromRgb(102, 217, 232));
    private static readonly SolidColorBrush HeaderDiscBorderBrush = new(Color.FromArgb(190, 151, 117, 250));
    private static readonly SolidColorBrush HeaderDiscTextBrush = new(Color.FromRgb(208, 191, 255));
    private static readonly SolidColorBrush HeaderCmdBorderBrush = new(Color.FromArgb(215, 255, 146, 43));
    private static readonly SolidColorBrush HeaderCmdTextBrush = new(Color.FromRgb(255, 192, 120));

    private readonly SettingsService _settingsService;
    private readonly bool _isPopoutSecondary;
    private readonly List<CommMessage> _rawMessages = new();
    private readonly ObservableCollection<OverlayMessageViewModel> _paneAMessages = new();
    private readonly ObservableCollection<OverlayMessageViewModel> _paneBMessages = new();
    private readonly DispatcherTimer _fadeAndTopmostTimer;

    private volatile int _lastSpeechActive = -1;
    private int _topmostTickCounter;
    private bool _suppressGeometrySave;
    private HudSplitMode _appliedLayoutMode = (HudSplitMode)(-1);
    private HudSplitLayout _appliedLayoutKind = (HudSplitLayout)(-1);
    private bool _appliedLockedState;

    public bool IsPopoutSecondary => _isPopoutSecondary;
    public IReadOnlyList<CommMessage> RawMessagesSnapshot => _rawMessages;

    public event Action? RequestToggleLock;
    public event Action? RequestCycleEarCup;
    public event Action? RequestCycleSplitMode;
    public event Action? RequestCycleSplitLayout;
    public event Action? RequestDockSecondary;
    public event Action? RequestClearAllFeeds;
    public event Action<double, double>? OverlaySizeChanged;

    static OverlayWindow()
    {
        SharedDropShadow.Freeze();
        PulseActiveBrush.Freeze();
        PulseIdleBrush.Freeze();
        DividerChannelBrush.Freeze();
        DividerPriorityBrush.Freeze();
        HeaderSrsBorderBrush.Freeze();
        HeaderSrsTextBrush.Freeze();
        HeaderDiscBorderBrush.Freeze();
        HeaderDiscTextBrush.Freeze();
        HeaderCmdBorderBrush.Freeze();
        HeaderCmdTextBrush.Freeze();
    }

    public OverlayWindow(SettingsService settingsService, bool isPopoutSecondary = false)
    {
        _settingsService = settingsService;
        _isPopoutSecondary = isPopoutSecondary;
        InitializeComponent();

        PaneAItemsControl.ItemsSource = _paneAMessages;
        PaneBItemsControl.ItemsSource = _paneBMessages;

        var s = _settingsService.Current;
        _suppressGeometrySave = true;
        if (_isPopoutSecondary)
        {
            Title = "ChaffSplitter Secondary HUD Overlay";
            EnsureInitialSecondaryPlacement(s);
            Left = s.SecondaryOverlayLeft;
            Top = s.SecondaryOverlayTop;
            Width = Math.Max(MinWidth, s.SecondaryOverlayWidth);
            Height = Math.Max(MinHeight, s.SecondaryOverlayHeight);
        }
        else
        {
            Left = s.OverlayLeft;
            Top = s.OverlayTop;
            Width = Math.Max(MinWidth, s.OverlayWidth);
            Height = Math.Max(MinHeight, s.OverlayHeight);
        }
        HudSizeBadgeText.Text = $"{Width:F0}×{Height:F0}";
        _suppressGeometrySave = false;

        SourceInitialized += (_, _) =>
        {
            ApplyAppearance(s);
            WindowOverlayHelper.InitializeOverlayStyle(this, s.OverlayClickThrough);
        };

        LocationChanged += (_, _) => SaveGeometry();
        SizeChanged += (_, _) =>
        {
            HudSizeBadgeText.Text = $"{ActualWidth:F0}×{ActualHeight:F0}";
            SaveGeometry();
            if (!_isPopoutSecondary && !_suppressGeometrySave)
                OverlaySizeChanged?.Invoke(ActualWidth, ActualHeight);
        };

        _fadeAndTopmostTimer = new DispatcherTimer
        {
            Interval = TimeSpan.FromSeconds(1.0)
        };
        _fadeAndTopmostTimer.Tick += OnFadeTimerTick;
        _fadeAndTopmostTimer.Start();
    }

    public void SetDimensionsFromSettings(double width, double height)
    {
        _suppressGeometrySave = true;
        try
        {
            Width = Math.Clamp(width, MinWidth, 2400);
            Height = Math.Clamp(height, MinHeight, 1600);
            HudSizeBadgeText.Text = $"{Width:F0}×{Height:F0}";
        }
        finally
        {
            _suppressGeometrySave = false;
        }
    }

    private void EnsureInitialSecondaryPlacement(AppSettings s)
    {
        if (s.SecondaryOverlayPositioned)
            return;

        double w = Math.Max(300, s.OverlayWidth);
        double h = Math.Max(180, s.OverlayHeight);
        double vLeft = SystemParameters.VirtualScreenLeft;
        double vTop = SystemParameters.VirtualScreenTop;
        double vRight = vLeft + SystemParameters.VirtualScreenWidth;
        double vBottom = vTop + SystemParameters.VirtualScreenHeight;

        double candidateLeft = s.OverlayLeft + s.OverlayWidth + 14;
        if (candidateLeft + w > vRight)
            candidateLeft = s.OverlayLeft - w - 14;
        if (candidateLeft < vLeft)
            candidateLeft = Math.Clamp(s.OverlayLeft, vLeft, Math.Max(vLeft, vRight - w));

        double candidateTop = Math.Clamp(s.OverlayTop, vTop, Math.Max(vTop, vBottom - h));

        s.SecondaryOverlayLeft = candidateLeft;
        s.SecondaryOverlayTop = candidateTop;
        s.SecondaryOverlayWidth = w;
        s.SecondaryOverlayHeight = h;
        s.SecondaryOverlayPositioned = true;
        _settingsService.Save();
    }

    public void SyncHistory(IEnumerable<CommMessage> messages)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SyncHistory(messages));
            return;
        }

        _rawMessages.Clear();
        _rawMessages.AddRange(messages);
        RebuildRenderedCollections(_settingsService.Current);
    }

    private static bool BelongsToPaneA(CommMessage msg, HudSplitMode splitMode) =>
        splitMode switch
        {
            HudSplitMode.ChannelSrsVsDiscord => msg.Channel != CommChannelKind.Secondary,
            HudSplitMode.PriorityCmdVsGeneral => msg.IsPriority,
            HudSplitMode.SrsPrimaryRadioVsOtherNets => msg.Channel == CommChannelKind.PrimarySrs && msg.SrsRadioIndex <= 1 && !msg.IsSrsGuard,
            _ => true
        };

    public void AppendOrUpdateMessage(CommMessage msg)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => AppendOrUpdateMessage(msg));
            return;
        }

        var s = _settingsService.Current;
        bool updatedExisting = false;

        for (int i = _rawMessages.Count - 1; i >= 0; i--)
        {
            if (_rawMessages[i].UtteranceId == msg.UtteranceId)
            {
                _rawMessages[i] = msg;
                updatedExisting = true;
                break;
            }
        }

        if (updatedExisting)
        {
            bool wantPaneA = BelongsToPaneA(msg, s.SplitMode);
            var targetList = wantPaneA ? _paneAMessages : _paneBMessages;
            var otherList = wantPaneA ? _paneBMessages : _paneAMessages;

            for (int i = otherList.Count - 1; i >= 0; i--)
            {
                if (otherList[i].Source.UtteranceId == msg.UtteranceId)
                {
                    otherList.RemoveAt(i);
                    break;
                }
            }

            bool foundInTarget = false;
            for (int i = targetList.Count - 1; i >= 0; i--)
            {
                if (targetList[i].Source.UtteranceId == msg.UtteranceId)
                {
                    targetList[i] = BuildViewModel(msg, s);
                    foundInTarget = true;
                    break;
                }
            }

            if (!foundInTarget)
            {
                targetList.Add(BuildViewModel(msg, s));
                int maxPane = Math.Clamp(s.MaxMessages, 5, 200);
                while (targetList.Count > maxPane)
                    targetList.RemoveAt(0);
            }

            UpdateEmptyHints(s);
            ScrollVisiblePanesToEnd();
            return;
        }

        _rawMessages.Add(msg);
        int maxRaw = Math.Clamp(s.MaxMessages * 2, 12, 360);
        while (_rawMessages.Count > maxRaw)
            _rawMessages.RemoveAt(0);

        int maxPerPane = Math.Clamp(s.MaxMessages, 5, 200);
        var vm = BuildViewModel(msg, s);
        if (BelongsToPaneA(msg, s.SplitMode))
        {
            _paneAMessages.Add(vm);
            while (_paneAMessages.Count > maxPerPane)
                _paneAMessages.RemoveAt(0);
        }
        else
        {
            _paneBMessages.Add(vm);
            while (_paneBMessages.Count > maxPerPane)
                _paneBMessages.RemoveAt(0);
        }

        UpdateEmptyHints(s);
        ScrollVisiblePanesToEnd();
    }

    public void UpdateSpeakerInFeed(string memberId, SquadMember updated)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => UpdateSpeakerInFeed(memberId, updated));
            return;
        }

        bool changed = false;
        for (int i = 0; i < _rawMessages.Count; i++)
        {
            var m = _rawMessages[i];
            if (m.SpeakerId == memberId ||
                string.Equals(m.SpeakerLabel, updated.Callsign, StringComparison.OrdinalIgnoreCase))
            {
                m.SpeakerId = updated.Id;
                m.SpeakerLabel = updated.Callsign;
                m.SpeakerColorHex = updated.ColorHex;
                if (updated.IsCommandPriority && !m.IsPriority)
                {
                    m.IsPriority = true;
                    m.MatchedKeyword = "COMMAND";
                }
                changed = true;
            }
        }

        if (changed)
            RebuildRenderedCollections(_settingsService.Current);
    }

    public void ClearMessages()
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(ClearMessages);
            return;
        }

        _rawMessages.Clear();
        _paneAMessages.Clear();
        _paneBMessages.Clear();
        UpdateEmptyHints(_settingsService.Current);
    }

    public void ApplyAppearance(AppSettings s)
    {
        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => ApplyAppearance(s));
            return;
        }

        HudBoxBorder.Background = ColorHelpers.CreateBrush(
            s.BoxBackgroundColorHex, s.BoxBackgroundOpacity, Color.FromRgb(9, 17, 26));
        HudBoxBorder.BorderBrush = ColorHelpers.CreateBrush(
            s.BoxBorderColorHex, s.BoxBorderOpacity, Color.FromRgb(34, 184, 207));

        string cupTag = s.PrimaryEarCup switch
        {
            EarCupMode.LeftOnly => "L-CUP",
            EarCupMode.RightOnly => "R-CUP",
            _ => "BOTH"
        };

        bool locked = s.OverlayClickThrough;
        UnlockedHeader.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        UnlockedResizeFrame.Visibility = locked ? Visibility.Collapsed : Visibility.Visible;
        LockedMicroPill.Visibility = locked ? Visibility.Visible : Visibility.Collapsed;

        if (_isPopoutSecondary)
        {
            DockBackBtn.Visibility = Visibility.Visible;
            CycleSplitModeBtn.Visibility = Visibility.Collapsed;
            CycleSplitLayoutBtn.Visibility = Visibility.Collapsed;
            CycleEarBtn.Visibility = Visibility.Collapsed;

            string popTitle = s.SplitMode switch
            {
                HudSplitMode.PriorityCmdVsGeneral => "CHAFFSPLITTER // GENERAL COMMS",
                HudSplitMode.SrsPrimaryRadioVsOtherNets => "CHAFFSPLITTER // RADIOS 2-10 & AUX",
                _ => "CHAFFSPLITTER // DISCORD"
            };
            HeaderTitleText.Text = popTitle;
            LockedStatusText.Text = s.SplitMode switch
            {
                HudSplitMode.PriorityCmdVsGeneral => "GENERAL · LOCKED",
                HudSplitMode.SrsPrimaryRadioVsOtherNets => "R2+ AUX · LOCKED",
                _ => "DISC · LOCKED"
            };
        }
        else
        {
            DockBackBtn.Visibility = Visibility.Collapsed;
            CycleSplitModeBtn.Visibility = Visibility.Visible;
            CycleEarBtn.Visibility = Visibility.Visible;
            CycleEarBtn.Content = $"CUP: {cupTag}";

            CycleSplitModeBtn.Content = s.SplitMode switch
            {
                HudSplitMode.ChannelSrsVsDiscord => "SPLIT: SRS|DISC",
                HudSplitMode.PriorityCmdVsGeneral => "SPLIT: CMD|GEN",
                HudSplitMode.SrsPrimaryRadioVsOtherNets => "SPLIT: R1|R2+",
                _ => "SPLIT: OFF"
            };

            if (s.SplitMode == HudSplitMode.Unified)
            {
                CycleSplitLayoutBtn.Visibility = Visibility.Collapsed;
                HeaderTitleText.Text = "CHAFFSPLITTER // COMMS";
                LockedStatusText.Text = $"SRS [{cupTag}] · LOCKED (Ctrl+Shift+L)";
            }
            else
            {
                CycleSplitLayoutBtn.Visibility = Visibility.Visible;
                CycleSplitLayoutBtn.Content = s.SplitLayout switch
                {
                    HudSplitLayout.SideBySideLeftRight => "⇄ L / R",
                    HudSplitLayout.PopoutSecondBox => "↗ 2 BOXES",
                    _ => "⇅ TOP / BOT"
                };

                HeaderTitleText.Text = s.SplitLayout == HudSplitLayout.PopoutSecondBox
                    ? (s.SplitMode == HudSplitMode.PriorityCmdVsGeneral
                        ? "CHAFFSPLITTER // COMMAND & ALERTS"
                        : "CHAFFSPLITTER // SRS RADIO")
                    : "CHAFFSPLITTER // SPLIT COMMS";

                LockedStatusText.Text = $"SRS [{cupTag}] · SPLIT · LOCKED";
            }
        }

        ScrollBarVisibility sbVis = locked ? ScrollBarVisibility.Hidden : ScrollBarVisibility.Auto;
        PaneAScrollViewer.VerticalScrollBarVisibility = sbVis;
        PaneBScrollViewer.VerticalScrollBarVisibility = sbVis;

        ApplySplitPaneHeadersAndStructure(s, locked);
        WindowOverlayHelper.SetClickThrough(this, locked);
        RebuildRenderedCollections(s);
    }

    private void ApplySplitPaneHeadersAndStructure(AppSettings s, bool locked)
    {
        if (s.SplitMode == HudSplitMode.PriorityCmdVsGeneral)
        {
            PaneAHeaderText.Text = "⚠ COMMAND & PRIORITY ALERTS";
            PaneAHeaderText.Foreground = HeaderCmdTextBrush;
            PaneAHeaderBorder.BorderBrush = HeaderCmdBorderBrush;

            PaneBHeaderText.Text = "💬 GENERAL COMMS";
            PaneBHeaderText.Foreground = HeaderSrsTextBrush;
            PaneBHeaderBorder.BorderBrush = HeaderSrsBorderBrush;

            SplitDividerSplitter.Foreground = DividerPriorityBrush;
        }
        else if (s.SplitMode == HudSplitMode.SrsPrimaryRadioVsOtherNets)
        {
            PaneAHeaderText.Text = "📻 SRS RADIO 1 · PRIMARY NET";
            PaneAHeaderText.Foreground = HeaderSrsTextBrush;
            PaneAHeaderBorder.BorderBrush = HeaderSrsBorderBrush;

            PaneBHeaderText.Text = "📻 SRS RADIOS 2–10 / GUARD / AUX";
            PaneBHeaderText.Foreground = HeaderDiscTextBrush;
            PaneBHeaderBorder.BorderBrush = HeaderDiscBorderBrush;

            SplitDividerSplitter.Foreground = DividerChannelBrush;
        }
        else
        {
            PaneAHeaderText.Text = "📡 SRS RADIO";
            PaneAHeaderText.Foreground = HeaderSrsTextBrush;
            PaneAHeaderBorder.BorderBrush = HeaderSrsBorderBrush;

            PaneBHeaderText.Text = "🎧 DISCORD / SECONDARY";
            PaneBHeaderText.Foreground = HeaderDiscTextBrush;
            PaneBHeaderBorder.BorderBrush = HeaderDiscBorderBrush;

            SplitDividerSplitter.Foreground = DividerChannelBrush;
        }

        SplitDividerSplitter.IsEnabled = !locked;
        SplitDividerSplitter.IsHitTestVisible = !locked;

        bool structureChanged = _appliedLayoutMode != s.SplitMode ||
                                _appliedLayoutKind != s.SplitLayout ||
                                _appliedLockedState != locked ||
                                ContentPanesGrid.RowDefinitions.Count == 0;

        _appliedLayoutMode = s.SplitMode;
        _appliedLayoutKind = s.SplitLayout;
        _appliedLockedState = locked;

        if (!structureChanged)
            return;

        ContentPanesGrid.RowDefinitions.Clear();
        ContentPanesGrid.ColumnDefinitions.Clear();

        if (_isPopoutSecondary)
        {
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            PaneAContainer.Visibility = Visibility.Collapsed;
            SplitDividerSplitter.Visibility = Visibility.Collapsed;
            PaneBContainer.Visibility = Visibility.Visible;
            PaneBHeaderBorder.Visibility = Visibility.Visible;

            Grid.SetRow(PaneBContainer, 0);
            Grid.SetColumn(PaneBContainer, 0);
            return;
        }

        if (s.SplitMode == HudSplitMode.Unified || s.SplitLayout == HudSplitLayout.PopoutSecondBox)
        {
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

            PaneAContainer.Visibility = Visibility.Visible;
            PaneAHeaderBorder.Visibility = s.SplitMode == HudSplitMode.Unified ? Visibility.Collapsed : Visibility.Visible;
            SplitDividerSplitter.Visibility = Visibility.Collapsed;
            PaneBContainer.Visibility = Visibility.Collapsed;

            Grid.SetRow(PaneAContainer, 0);
            Grid.SetColumn(PaneAContainer, 0);
            return;
        }

        double ratio = Math.Clamp(s.SplitRatio, 0.18, 0.82);
        double dividerPx = locked ? 3.0 : 5.0;

        PaneAContainer.Visibility = Visibility.Visible;
        PaneAHeaderBorder.Visibility = Visibility.Visible;
        SplitDividerSplitter.Visibility = Visibility.Visible;
        PaneBContainer.Visibility = Visibility.Visible;
        PaneBHeaderBorder.Visibility = Visibility.Visible;

        if (s.SplitLayout == HudSplitLayout.SideBySideLeftRight)
        {
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition { Height = new GridLength(1, GridUnitType.Star) });
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(ratio, GridUnitType.Star),
                MinWidth = 105
            });
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(dividerPx, GridUnitType.Pixel)
            });
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition
            {
                Width = new GridLength(1.0 - ratio, GridUnitType.Star),
                MinWidth = 105
            });

            Grid.SetRow(PaneAContainer, 0);
            Grid.SetColumn(PaneAContainer, 0);

            Grid.SetRow(SplitDividerSplitter, 0);
            Grid.SetColumn(SplitDividerSplitter, 1);
            SplitDividerSplitter.ResizeDirection = GridResizeDirection.Columns;
            SplitDividerSplitter.Cursor = locked ? Cursors.Arrow : Cursors.SizeWE;

            Grid.SetRow(PaneBContainer, 0);
            Grid.SetColumn(PaneBContainer, 2);
        }
        else
        {
            ContentPanesGrid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(ratio, GridUnitType.Star),
                MinHeight = 52
            });
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(dividerPx, GridUnitType.Pixel)
            });
            ContentPanesGrid.RowDefinitions.Add(new RowDefinition
            {
                Height = new GridLength(1.0 - ratio, GridUnitType.Star),
                MinHeight = 52
            });

            Grid.SetRow(PaneAContainer, 0);
            Grid.SetColumn(PaneAContainer, 0);

            Grid.SetRow(SplitDividerSplitter, 1);
            Grid.SetColumn(SplitDividerSplitter, 0);
            SplitDividerSplitter.ResizeDirection = GridResizeDirection.Rows;
            SplitDividerSplitter.Cursor = locked ? Cursors.Arrow : Cursors.SizeNS;

            Grid.SetRow(PaneBContainer, 2);
            Grid.SetColumn(PaneBContainer, 0);
        }
    }

    private void RebuildRenderedCollections(AppSettings s)
    {
        _paneAMessages.Clear();
        _paneBMessages.Clear();

        int maxPerPane = Math.Clamp(s.MaxMessages, 5, 200);
        int maxRaw = Math.Clamp(s.MaxMessages * 2, 12, 360);
        while (_rawMessages.Count > maxRaw)
            _rawMessages.RemoveAt(0);

        foreach (var msg in _rawMessages)
        {
            var vm = BuildViewModel(msg, s);
            vm.FadeMultiplier = ComputeFade(msg, s);

            if (BelongsToPaneA(msg, s.SplitMode))
            {
                _paneAMessages.Add(vm);
                while (_paneAMessages.Count > maxPerPane)
                    _paneAMessages.RemoveAt(0);
            }
            else
            {
                _paneBMessages.Add(vm);
                while (_paneBMessages.Count > maxPerPane)
                    _paneBMessages.RemoveAt(0);
            }
        }

        UpdateEmptyHints(s);
        ScrollVisiblePanesToEnd();
    }

    private void ScrollVisiblePanesToEnd()
    {
        if (PaneAContainer.Visibility == Visibility.Visible)
            PaneAScrollViewer.ScrollToEnd();
        if (PaneBContainer.Visibility == Visibility.Visible)
            PaneBScrollViewer.ScrollToEnd();
    }

    private void SplitDivider_DragCompleted(object sender, DragCompletedEventArgs e)
    {
        var s = _settingsService.Current;
        if (s.SplitMode == HudSplitMode.Unified || s.SplitLayout == HudSplitLayout.PopoutSecondBox)
            return;

        if (s.SplitLayout == HudSplitLayout.SideBySideLeftRight)
        {
            double totalW = PaneAContainer.ActualWidth + PaneBContainer.ActualWidth;
            if (totalW > 40)
            {
                s.SplitRatio = Math.Clamp(PaneAContainer.ActualWidth / totalW, 0.18, 0.82);
                _settingsService.Save();
            }
        }
        else
        {
            double totalH = PaneAContainer.ActualHeight + PaneBContainer.ActualHeight;
            if (totalH > 40)
            {
                s.SplitRatio = Math.Clamp(PaneAContainer.ActualHeight / totalH, 0.18, 0.82);
                _settingsService.Save();
            }
        }
    }

    public void SetSpeechActiveIndicator(bool active)
    {
        int sFlag = active ? 1 : 0;
        if (_lastSpeechActive == sFlag)
            return;

        if (!Dispatcher.CheckAccess())
        {
            Dispatcher.BeginInvoke(() => SetSpeechActiveIndicator(active));
            return;
        }

        if (_lastSpeechActive == sFlag)
            return;

        _lastSpeechActive = sFlag;
        LivePulseDot.Fill = active ? PulseActiveBrush : PulseIdleBrush;
    }

    private OverlayMessageViewModel BuildViewModel(CommMessage msg, AppSettings s)
    {
        bool isSecondary = msg.Channel == CommChannelKind.Secondary;
        double textAlpha = msg.IsInterim
            ? Math.Max(0.55, (isSecondary ? s.SecondaryTextOpacity : s.SrsTextOpacity) * 0.80)
            : (isSecondary ? s.SecondaryTextOpacity : s.SrsTextOpacity);

        Brush textBrush = isSecondary
            ? ColorHelpers.CreateBrush(s.SecondaryTextColorHex, textAlpha, Color.FromRgb(208, 191, 255))
            : ColorHelpers.CreateBrush(s.SrsTextColorHex, textAlpha, Color.FromRgb(230, 252, 245));

        Brush badgeBrush = isSecondary
            ? ColorHelpers.CreateBrush(s.SecondaryBadgeColorHex, 1.0, Color.FromRgb(121, 80, 242))
            : ColorHelpers.CreateBrush(s.SrsBadgeColorHex, 1.0, Color.FromRgb(21, 170, 191));

        Brush speakerBrush = !string.IsNullOrEmpty(msg.SpeakerColorHex)
            ? ColorHelpers.CreateBrush(msg.SpeakerColorHex, 1.0, Color.FromRgb(102, 217, 232))
            : badgeBrush;

        Brush priorityBrush = ColorHelpers.CreateBrush(s.PriorityAlertColorHex, 1.0, Color.FromRgb(255, 146, 43));

        Brush rowBg = msg.IsPriority
            ? ColorHelpers.CreateBrush(s.PriorityAlertColorHex, 0.16, Color.FromRgb(255, 146, 43))
            : Brushes.Transparent;

        Brush rowBorder = msg.IsPriority
            ? ColorHelpers.CreateBrush(s.PriorityAlertColorHex, 0.85, Color.FromRgb(255, 146, 43))
            : Brushes.Transparent;

        string speakerTag = !string.IsNullOrWhiteSpace(msg.SpeakerLabel)
            ? $"{msg.SpeakerLabel}: "
            : string.Empty;

        return new OverlayMessageViewModel
        {
            Source = msg,
            TimePrefix = s.ShowTimestamps ? $"{msg.FormattedTime} " : string.Empty,
            BadgeText = s.ShowChannelBadges ? $"[{msg.SourceLabel}] " : string.Empty,
            SpeakerTag = speakerTag,
            PriorityPrefix = msg.IsPriority && !string.IsNullOrEmpty(msg.MatchedKeyword)
                ? $"⚠ {msg.MatchedKeyword} · "
                : string.Empty,
            MessageText = msg.Text,
            MessageStyle = msg.IsInterim ? FontStyles.Italic : FontStyles.Normal,
            MessageWeight = msg.IsPriority ? FontWeights.SemiBold : FontWeights.Normal,
            FontSize = Math.Clamp(s.OverlayFontSize, 10.0, 32.0),
            MetaFontSize = Math.Max(9.5, Math.Clamp(s.OverlayFontSize, 10.0, 32.0) - 2.5),
            TextBrush = textBrush,
            BadgeBrush = badgeBrush,
            SpeakerBrush = speakerBrush,
            PriorityBrush = priorityBrush,
            RowBackground = rowBg,
            RowBorder = rowBorder,
            RowBorderThickness = msg.IsPriority ? new Thickness(2.5, 0, 0, 0) : new Thickness(0),
            TextShadowEffect = s.EnableTextDropShadow ? SharedDropShadow : null
        };
    }

    private static double ComputeFade(CommMessage msg, AppSettings s)
    {
        if (!s.OverlayClickThrough || s.AutoFadeSeconds <= 0 || msg.IsInterim)
            return 1.0;

        double holdSec = msg.IsPriority ? s.AutoFadeSeconds * 1.5 : s.AutoFadeSeconds;
        double age = (DateTime.Now - msg.Timestamp).TotalSeconds;
        if (age <= holdSec)
            return 1.0;

        double fadeOutSpan = 8.0;
        return Math.Clamp(1.0 - ((age - holdSec) / fadeOutSpan), 0.12, 1.0);
    }

    private void OnFadeTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
            return;

        _topmostTickCounter++;
        if (_topmostTickCounter >= 5)
        {
            _topmostTickCounter = 0;
            WindowOverlayHelper.ReassertTopmost(this);
        }

        if (_paneAMessages.Count == 0 && _paneBMessages.Count == 0)
            return;

        var s = _settingsService.Current;
        if (!s.OverlayClickThrough || s.AutoFadeSeconds <= 0)
            return;

        foreach (var vm in _paneAMessages)
            vm.FadeMultiplier = ComputeFade(vm.Source, s);
        foreach (var vm in _paneBMessages)
            vm.FadeMultiplier = ComputeFade(vm.Source, s);
    }

    private void UpdateEmptyHints(AppSettings s)
    {
        if (s.OverlayClickThrough)
        {
            PaneAEmptyText.Visibility = Visibility.Collapsed;
            PaneBEmptyText.Visibility = Visibility.Collapsed;
            return;
        }

        if (PaneAContainer.Visibility == Visibility.Visible && _paneAMessages.Count == 0)
        {
            PaneAEmptyText.Text = s.SplitMode switch
            {
                HudSplitMode.PriorityCmdVsGeneral => "Priority Command & Alert lane ready (★ Cmd callers + alert keywords pin here).",
                HudSplitMode.ChannelSrsVsDiscord => "Listening for SRS radio comms…",
                _ => "Listening for radio comms…\nDrag header to move · Drag any edge or corner to resize · Click LOCK HUD (Ctrl+Shift+L)."
            };
            PaneAEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            PaneAEmptyText.Visibility = Visibility.Collapsed;
        }

        if (PaneBContainer.Visibility == Visibility.Visible && _paneBMessages.Count == 0)
        {
            PaneBEmptyText.Text = s.SplitMode switch
            {
                HudSplitMode.PriorityCmdVsGeneral => "General squad chatter flows here separately from Command orders.",
                HudSplitMode.SrsPrimaryRadioVsOtherNets => "Radios 2–10, Guard frequencies, and secondary nets stream here.",
                _ => s.EnableSecondaryTranscription
                    ? "Listening for Discord / secondary comms…"
                    : "Discord HUD transcription is currently OFF.\nEnable 'Transcribe Discord to HUD' in Tab 1 or Tab 4 to stream [DISC] chat here."
            };
            PaneBEmptyText.Visibility = Visibility.Visible;
        }
        else
        {
            PaneBEmptyText.Visibility = Visibility.Collapsed;
        }
    }

    private void SaveGeometry()
    {
        if (_suppressGeometrySave || !IsLoaded)
            return;

        var s = _settingsService.Current;
        if (_isPopoutSecondary)
        {
            s.SecondaryOverlayLeft = Left;
            s.SecondaryOverlayTop = Top;
            s.SecondaryOverlayWidth = Width;
            s.SecondaryOverlayHeight = Height;
            s.SecondaryOverlayPositioned = true;
        }
        else
        {
            s.OverlayLeft = Left;
            s.OverlayTop = Top;
            s.OverlayWidth = Width;
            s.OverlayHeight = Height;
        }
        _settingsService.Save();
    }

    private void Header_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.LeftButton == MouseButtonState.Pressed && !_settingsService.Current.OverlayClickThrough)
        {
            try { DragMove(); } catch { }
        }
    }

    private void ResizeBorder_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (_settingsService.Current.OverlayClickThrough || sender is not FrameworkElement { Tag: string dirTag })
            return;

        int wmsz = dirTag switch
        {
            "Left" => 1,
            "Right" => 2,
            "Top" => 3,
            "TopLeft" => 4,
            "TopRight" => 5,
            "Bottom" => 6,
            "BottomLeft" => 7,
            "BottomRight" => 8,
            _ => 0
        };

        if (wmsz == 0)
            return;

        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            e.Handled = true;
            ReleaseCapture();
            SendMessage(hwnd, WM_SYSCOMMAND, (IntPtr)(SC_SIZE + wmsz), IntPtr.Zero);
        }
    }

    private void LockBtn_Click(object sender, RoutedEventArgs e) => RequestToggleLock?.Invoke();
    private void CycleEarBtn_Click(object sender, RoutedEventArgs e) => RequestCycleEarCup?.Invoke();
    private void CycleSplitModeBtn_Click(object sender, RoutedEventArgs e) => RequestCycleSplitMode?.Invoke();
    private void CycleSplitLayoutBtn_Click(object sender, RoutedEventArgs e) => RequestCycleSplitLayout?.Invoke();
    private void DockBackBtn_Click(object sender, RoutedEventArgs e) => RequestDockSecondary?.Invoke();

    private void ClearBtn_Click(object sender, RoutedEventArgs e)
    {
        if (RequestClearAllFeeds != null)
            RequestClearAllFeeds.Invoke();
        else
            ClearMessages();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        _fadeAndTopmostTimer.Stop();
        base.OnClosing(e);
    }
}
