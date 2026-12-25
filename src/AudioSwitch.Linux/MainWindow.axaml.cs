using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Threading;
using AudioSwitch.Linux.LinuxCore;

namespace AudioSwitch.Linux;

public partial class MainWindow : Window
{
    private enum IslandState { ThinLine, CompactPill, ExpandedDeck }
    private enum IslandPage { Audio = 0, Media = 1, Battery = 2 }
    private enum AudioSubTab { Outputs = 0, Mics = 1, Apps = 2 }

    private static readonly IBrush AnchorActiveBg = new SolidColorBrush(Color.Parse("#382563EB")).ToImmutable();
    private static readonly IBrush AnchorActiveBorder = new SolidColorBrush(Color.Parse("#8860A5FA")).ToImmutable();
    private static readonly IBrush AnchorIdleBg = new SolidColorBrush(Color.Parse("#241F2937")).ToImmutable();
    private static readonly IBrush AnchorIdleBorder = new SolidColorBrush(Color.Parse("#26FFFFFF")).ToImmutable();

    private sealed record SinkChoice(string Name, string Label)
    {
        public override string ToString() => Label;
    }

    private sealed class AppStreamRowVm : System.ComponentModel.INotifyPropertyChanged
    {
        private int _volumePercent = 100;
        private bool _isMuted;

        public uint StreamIndex { get; init; }
        public string AppName { get; init; } = string.Empty;
        public string RouteLabel { get; init; } = string.Empty;
        public IReadOnlyList<SinkChoice> Options { get; init; } = Array.Empty<SinkChoice>();
        public int SelectedIndex { get; init; }

        public int VolumePercent
        {
            get => _volumePercent;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_volumePercent == clamped) return;
                _volumePercent = clamped;
                OnPropertyChanged(nameof(VolumePercent));
                OnPropertyChanged(nameof(VolumeLabel));
            }
        }

        public bool IsMuted
        {
            get => _isMuted;
            set
            {
                if (_isMuted == value) return;
                _isMuted = value;
                OnPropertyChanged(nameof(IsMuted));
            }
        }

        public string VolumeLabel => $"{_volumePercent}%";

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;

        private void OnPropertyChanged(string propertyName)
            => PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(propertyName));
    }

    private sealed class BtBatteryRowVm
    {
        public string DisplayText { get; init; } = string.Empty;
    }

    private sealed class LinuxDisplayRowVm : System.ComponentModel.INotifyPropertyChanged
    {
        private int _brightnessPercent;
        private string _percentText = "0%";

        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public string KindLabel { get; init; } = string.Empty;
        public bool IsSupported { get; init; }
        public bool IsUnsupported => !IsSupported;
        public string? UnsupportedReason { get; init; }

        public int BrightnessPercent
        {
            get => _brightnessPercent;
            set
            {
                int clamped = Math.Clamp(value, 0, 100);
                if (_brightnessPercent == clamped && !string.IsNullOrEmpty(_percentText)) return;
                _brightnessPercent = clamped;
                _percentText = $"{clamped}%";
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(BrightnessPercent)));
                PropertyChanged?.Invoke(this, new System.ComponentModel.PropertyChangedEventArgs(nameof(PercentText)));
            }
        }

        public string PercentText => _percentText;

        public event System.ComponentModel.PropertyChangedEventHandler? PropertyChanged;
    }

    private readonly PipeWireAudioService _audio = new();
    private readonly MprisMediaService _mpris = new();
    private readonly LinuxMusicLauncherService _launcher = new();
    private readonly LinuxTelemetryService _telemetry = new();
    private readonly LinuxBrightnessService _brightness = new();
    private List<LinuxDisplayRowVm> _displayRows = new();
    private bool _displayRefreshInFlight;
    private bool _isUpdatingDisplaySliders;
    private readonly DispatcherTimer _collapseTimer = new();
    private readonly DispatcherTimer _telemetryTimer = new();
    private readonly DispatcherTimer _dragSaveTimer = new();
    private readonly DispatcherTimer _brightnessSaveDebounceTimer = new();
    private bool _hasPendingBrightnessSave;
    private bool _hasRestoredBrightnessOnBoot;

    private LinuxSettings _settings = new();
    private IslandState _state = IslandState.ThinLine;
    private IslandPage _page = IslandPage.Audio;
    private AudioSubTab _subTab = AudioSubTab.Outputs;
    private bool _isOpened;
    private bool _isUserDragging;
    private bool _isPointerDragActive;
    private PixelPoint _dragStartPointerRoot;
    private PixelPoint _dragStartWindowOrigin;
    private PixelPoint _lastDraggedPoint;
    private PixelPoint? _lastProgrammaticPosition;

    private IReadOnlyList<LinuxAudioEndpoint> _sinks = Array.Empty<LinuxAudioEndpoint>();
    private IReadOnlyList<LinuxAudioEndpoint> _sources = Array.Empty<LinuxAudioEndpoint>();
    private LinuxAudioEndpoint? _auxSink;
    private LinuxAudioEndpoint? _btSink;
    private LinuxAudioEndpoint? _speakersSink;
    private LinuxAudioEndpoint? _btMic;
    private LinuxAudioEndpoint? _builtInMic;

    private bool _isUpdatingUi;
    private bool _isScrubbingMedia;
    private bool _isHoveringMediaScrubber;
    private double _scrubPreviewRatio;
    private long _lastLengthMicros;
    private long _seekHoldUntilTicks;

    public MainWindow()
    {
        InitializeComponent();

        _collapseTimer.Interval = TimeSpan.FromMilliseconds(260);
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            CollapseToThinLine();
        };

        _telemetryTimer.Interval = TimeSpan.FromSeconds(2);
        _telemetryTimer.Tick += (_, _) => RefreshTelemetry();

        _brightnessSaveDebounceTimer.Interval = TimeSpan.FromMilliseconds(350);
        _brightnessSaveDebounceTimer.Tick += (_, _) => FlushPendingBrightnessSave();

        _dragSaveTimer.Interval = TimeSpan.FromMilliseconds(450);
        _dragSaveTimer.Tick += (_, _) =>
        {
            _dragSaveTimer.Stop();
            if (!_isUserDragging) return;
            _isUserDragging = false;
            if (_lastProgrammaticPosition is not { } last ||
                Math.Abs(Position.X - last.X) >= 4 ||
                Math.Abs(Position.Y - last.Y) >= 4)
            {
                _settings.DockAnchor = "Custom";
                _settings.CustomPosX = Position.X;
                _settings.CustomPosY = Position.Y;
                _settings.Save();
                UpdateAnchorButtons();
            }
        };

        _mpris.MediaUpdated += snap => Dispatcher.UIThread.Post(() => ApplyMediaSnapshot(snap));
        _audio.AudioStateChanged += () => Dispatcher.UIThread.Post(() =>
        {
            LinuxTelemetryService.InvalidateBluetoothBatteryCache();
            RefreshDevices();
        });

        Opened += (_, _) =>
        {
            _isOpened = true;
            _settings = LinuxSettings.Load();
            _isUpdatingUi = true;
            AutoMuteCheck.IsChecked = _settings.MuteInactiveDevices;
            HideMusicCheck.IsChecked = _settings.HideMusicToTray;
            ShowBrightnessCheck.IsChecked = _settings.ShowScreenBrightness;
            DisplaysBrightnessCard.IsVisible = _settings.ShowScreenBrightness;
            DelaySlider.Value = _settings.SyncDelayMs;
            DelayLabel.Text = $"{_settings.SyncDelayMs} ms";
            _isUpdatingUi = false;

            var ver = typeof(MainWindow).Assembly.GetName().Version;
            string verLabel = ver is { Major: > 0 } ? $"{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}" : "1.8.9";
            StatusBanner.Text = $"AuxHop Linux v{verLabel}";

            if (_settings.ShowScreenBrightness)
            {
                _hasRestoredBrightnessOnBoot = true;
                _ = RefreshDisplaysBrightnessAsync(restoreSaved: true);
            }

            _mpris.SetPreferredProvider(_settings.UseYouTubeMusicDefault);
            _mpris.StartMonitoring();
            _audio.StartMonitoring();
            ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: false);
            DispatcherTimer.RunOnce(() =>
            {
                if (_isOpened && !_isUserDragging) ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: false);
            }, TimeSpan.FromMilliseconds(75));
            DispatcherTimer.RunOnce(() =>
            {
                if (_isOpened && !_isUserDragging) ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: true);
            }, TimeSpan.FromMilliseconds(260));
            DispatcherTimer.RunOnce(() =>
            {
                if (_isOpened && !_isUserDragging) ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: false);
            }, TimeSpan.FromMilliseconds(650));
            RefreshDevices();
            UpdateMusicProviderButtons();
            UpdateAnchorButtons();
        };

        SizeChanged += (_, _) =>
        {
            if (_isOpened && !_isUserDragging)
            {
                ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: false);
            }
        };

        PositionChanged += (_, _) =>
        {
            if (_isUserDragging)
            {
                _dragSaveTimer.Stop();
                _dragSaveTimer.Start();
            }
        };

        Deactivated += (_, _) =>
        {
            if (_state != IslandState.ThinLine && !_isUserDragging && !LinuxDvdScreensaverCoordinator.IsActive)
            {
                CollapseToThinLine();
            }
        };

        Closed += (_, _) =>
        {
            FlushPendingBrightnessSave();
            LinuxDvdScreensaverCoordinator.WakeAll();
            _audio.StopMirror();
            _audio.Dispose();
            _brightness.Dispose();
            _mpris.Dispose();
            _collapseTimer.Stop();
            _telemetryTimer.Stop();
            _dragSaveTimer.Stop();
            _brightnessSaveDebounceTimer.Stop();
        };
    }

    public void PrepareInitialPlacement()
    {
        _settings = LinuxSettings.Load();
        var anchor = LinuxWindowPlacementService.ParseAnchor(_settings.DockAnchor);
        var target = LinuxWindowPlacementService.ComputeTargetPoint(
            Screens,
            Width,
            14,
            anchor,
            _settings.CustomPosX,
            _settings.CustomPosY);

        if (target is not { } pt) return;

        _lastProgrammaticPosition = pt;
        Position = pt;
        IntPtr xid = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        LinuxWindowPlacementService.PreparePreMapHints(xid, pt);
    }

    public void ExpandToDeckFromTray()
    {
        Activate();
        SetState(IslandState.ExpandedDeck);
        IntPtr xid = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        LinuxWindowPlacementService.EnsureKeyboardFocusIfOverrideRedirect(xid);
    }

    public void ToggleOpenOrCollapse()
    {
        if (_state == IslandState.ExpandedDeck) CollapseToThinLine();
        else ExpandToDeckFromTray();
    }

    public void CollapseToThinLine()
    {
        _collapseTimer.Stop();
        SetState(IslandState.ThinLine);
    }

    public void QuickSwapAuxBt()
    {
        bool auxDefault = _auxSink is { IsDefault: true };
        var target = auxDefault ? _btSink : _auxSink;
        if (target == null) return;
        _audio.SwitchDefaultSink(target.Name, AutoMuteCheck.IsChecked == true);
        RefreshDevices();
    }

    private void ApplyDockPlacement(bool sendCompositorHints, bool allowOverrideRedirectFallback = false)
    {
        var anchor = LinuxWindowPlacementService.ParseAnchor(_settings.DockAnchor);
        double logicalH = Bounds.Height > 1 ? Bounds.Height : 14;
        var target = LinuxWindowPlacementService.ComputeTargetPoint(
            Screens,
            Width,
            logicalH,
            anchor,
            _settings.CustomPosX,
            _settings.CustomPosY);

        if (target is not { } pt) return;

        _lastProgrammaticPosition = pt;
        Position = pt;
        IntPtr xid = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        LinuxWindowPlacementService.ApplyNativePlacement(xid, pt, allowOverrideRedirectFallback);
        if (sendCompositorHints)
        {
            LinuxWindowPlacementService.ApplyCompositorPlacementAsync(pt, force: true);
        }
    }

    private void SetAnchorPreset(LinuxDockAnchor anchor)
    {
        _settings.DockAnchor = LinuxWindowPlacementService.AnchorToSettingString(anchor);
        _settings.CustomPosX = null;
        _settings.CustomPosY = null;
        _settings.Save();
        UpdateAnchorButtons();
        ApplyDockPlacement(sendCompositorHints: true, allowOverrideRedirectFallback: false);
    }

    private void UpdateAnchorButtons()
    {
        var current = LinuxWindowPlacementService.ParseAnchor(_settings.DockAnchor);
        AnchorHintText.Text = current switch
        {
            LinuxDockAnchor.TopLeft => "Top Left",
            LinuxDockAnchor.TopRight => "Top Right",
            LinuxDockAnchor.BottomCenter => "Bottom Center",
            LinuxDockAnchor.Custom => "Custom (Dragged)",
            _ => "Top Center"
        };

        void StyleBtn(Button btn, bool active)
        {
            btn.Background = active ? AnchorActiveBg : AnchorIdleBg;
            btn.BorderBrush = active ? AnchorActiveBorder : AnchorIdleBorder;
        }

        StyleBtn(AnchorTopCenterBtn, current == LinuxDockAnchor.TopCenter);
        StyleBtn(AnchorTopLeftBtn, current == LinuxDockAnchor.TopLeft);
        StyleBtn(AnchorTopRightBtn, current == LinuxDockAnchor.TopRight);
        StyleBtn(AnchorBottomBtn, current == LinuxDockAnchor.BottomCenter);
    }

    private void HeaderDrag_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        _isUserDragging = true;

        IntPtr xid = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (!LinuxWindowPlacementService.IsTilingWaylandCompositor() &&
            LinuxWindowPlacementService.TryGetPointerAndWindowOrigin(xid, out var ptrRoot, out var winOrigin))
        {
            _isPointerDragActive = true;
            _dragStartPointerRoot = ptrRoot;
            _dragStartWindowOrigin = winOrigin;
            _lastDraggedPoint = winOrigin;
            e.Pointer.Capture(HeaderDragBar);
            e.Handled = true;
            return;
        }

        _dragSaveTimer.Stop();
        _dragSaveTimer.Start();
        BeginMoveDrag(e);
    }

    private void HeaderDrag_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isPointerDragActive) return;

        IntPtr xid = TryGetPlatformHandle()?.Handle ?? IntPtr.Zero;
        if (!LinuxWindowPlacementService.TryGetPointerAndWindowOrigin(xid, out var ptrRoot, out _)) return;

        int rawX = _dragStartWindowOrigin.X + (ptrRoot.X - _dragStartPointerRoot.X);
        int rawY = _dragStartWindowOrigin.Y + (ptrRoot.Y - _dragStartPointerRoot.Y);
        var clamped = LinuxWindowPlacementService.ComputeTargetPoint(
            Screens,
            Width,
            Bounds.Height > 1 ? Bounds.Height : 40,
            LinuxDockAnchor.Custom,
            rawX,
            rawY);
        if (clamped is not { } nextPt) return;

        _lastDraggedPoint = nextPt;
        Position = nextPt;
        LinuxWindowPlacementService.MoveX11WindowDirect(xid, nextPt);
        e.Handled = true;
    }

    private void HeaderDrag_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isPointerDragActive) return;
        FinishManualPointerDrag(e.Pointer);
        e.Handled = true;
    }

    private void HeaderDrag_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_isPointerDragActive)
        {
            FinishManualPointerDrag(null);
        }
    }

    private void FinishManualPointerDrag(IPointer? pointer)
    {
        _isPointerDragActive = false;
        _isUserDragging = false;
        try { pointer?.Capture(null); } catch { }

        _lastProgrammaticPosition = _lastDraggedPoint;
        _settings.DockAnchor = "Custom";
        _settings.CustomPosX = _lastDraggedPoint.X;
        _settings.CustomPosY = _lastDraggedPoint.Y;
        _settings.Save();
        UpdateAnchorButtons();
    }

    private void AnchorTopCenterBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetAnchorPreset(LinuxDockAnchor.TopCenter);
    private void AnchorTopLeftBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetAnchorPreset(LinuxDockAnchor.TopLeft);
    private void AnchorTopRightBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetAnchorPreset(LinuxDockAnchor.TopRight);
    private void AnchorBottomBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SetAnchorPreset(LinuxDockAnchor.BottomCenter);

    private void SetState(IslandState next)
    {
        _state = next;
        ThinLineView.IsVisible = next == IslandState.ThinLine;
        CompactPillView.IsVisible = next == IslandState.CompactPill;
        ExpandedDeckView.IsVisible = next == IslandState.ExpandedDeck;

        IslandShell.Width = next switch
        {
            IslandState.ThinLine => 120,
            IslandState.CompactPill => 300,
            _ => 356
        };

        if (next == IslandState.ThinLine)
        {
            _telemetryTimer.Stop();
        }
        else
        {
            RefreshDevices();
            if (next == IslandState.ExpandedDeck && _page == IslandPage.Battery)
            {
                RefreshTelemetry();
                _telemetryTimer.Start();
            }
            else
            {
                _telemetryTimer.Stop();
            }
        }
    }

    private void IslandShell_PointerEntered(object? sender, PointerEventArgs e)
    {
        _collapseTimer.Stop();
        if (_state == IslandState.ThinLine)
        {
            SetState(IslandState.CompactPill);
        }
    }

    private void IslandShell_PointerExited(object? sender, PointerEventArgs e)
    {
        if (_state == IslandState.CompactPill)
        {
            _collapseTimer.Start();
        }
    }

    private void ThinLine_PointerPressed(object? sender, PointerPressedEventArgs e) => ExpandToDeckFromTray();
    private void CompactPill_PointerPressed(object? sender, PointerPressedEventArgs e) => ExpandToDeckFromTray();
    private void CollapseBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => CollapseToThinLine();
    private void SwapBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => QuickSwapAuxBt();

    private void NavAudio_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchPage(IslandPage.Audio);
    private void NavMedia_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchPage(IslandPage.Media);
    private void NavBattery_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchPage(IslandPage.Battery);

    private void SwitchPage(IslandPage page)
    {
        _page = page;
        AudioPage.IsVisible = page == IslandPage.Audio;
        MediaPage.IsVisible = page == IslandPage.Media;
        BatteryPage.IsVisible = page == IslandPage.Battery;

        NavAudioBtn.Background = page == IslandPage.Audio ? SolidColorBrush.Parse("#283B82F6") : Brushes.Transparent;
        NavMediaBtn.Background = page == IslandPage.Media ? SolidColorBrush.Parse("#2822C55E") : Brushes.Transparent;
        NavBatteryBtn.Background = page == IslandPage.Battery ? SolidColorBrush.Parse("#2810B981") : Brushes.Transparent;

        NavAudioBtn.Foreground = page == IslandPage.Audio ? Brushes.White : SolidColorBrush.Parse("#94A3B8");
        NavMediaBtn.Foreground = page == IslandPage.Media ? Brushes.White : SolidColorBrush.Parse("#94A3B8");
        NavBatteryBtn.Foreground = page == IslandPage.Battery ? Brushes.White : SolidColorBrush.Parse("#94A3B8");

        if (page == IslandPage.Battery)
        {
            RefreshTelemetry();
            if (_state == IslandState.ExpandedDeck && !_telemetryTimer.IsEnabled)
            {
                _telemetryTimer.Start();
            }
            if (_settings.ShowScreenBrightness)
            {
                _hasRestoredBrightnessOnBoot = true;
                _ = RefreshDisplaysBrightnessAsync(restoreSaved: true);
            }
        }
        else if (_telemetryTimer.IsEnabled)
        {
            _telemetryTimer.Stop();
        }
    }

    private void SubOutputs_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchSubTab(AudioSubTab.Outputs);
    private void SubMics_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchSubTab(AudioSubTab.Mics);
    private void SubApps_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => SwitchSubTab(AudioSubTab.Apps);

    private void SwitchSubTab(AudioSubTab sub)
    {
        _subTab = sub;
        OutputsSubPanel.IsVisible = sub == AudioSubTab.Outputs;
        MicsSubPanel.IsVisible = sub == AudioSubTab.Mics;
        AppsSubPanel.IsVisible = sub == AudioSubTab.Apps;

        SubOutputsBtn.Background = sub == AudioSubTab.Outputs ? SolidColorBrush.Parse("#2563EB") : Brushes.Transparent;
        SubMicsBtn.Background = sub == AudioSubTab.Mics ? SolidColorBrush.Parse("#2563EB") : Brushes.Transparent;
        SubAppsBtn.Background = sub == AudioSubTab.Apps ? SolidColorBrush.Parse("#2563EB") : Brushes.Transparent;

        SubOutputsBtn.Foreground = sub == AudioSubTab.Outputs ? Brushes.White : SolidColorBrush.Parse("#94A3B8");
        SubMicsBtn.Foreground = sub == AudioSubTab.Mics ? Brushes.White : SolidColorBrush.Parse("#94A3B8");
        SubAppsBtn.Foreground = sub == AudioSubTab.Apps ? Brushes.White : SolidColorBrush.Parse("#94A3B8");

        if (sub == AudioSubTab.Apps) RefreshAppStreams();
    }

    private void RefreshDevices()
    {
        _isUpdatingUi = true;
        try
        {
            _sinks = _audio.GetSinks();
            _sources = _audio.GetSources();

            _auxSink = _sinks.FirstOrDefault(s => s.Category == LinuxAudioCategory.AuxWired);
            _btSink = _sinks.FirstOrDefault(s => s.Category == LinuxAudioCategory.Bluetooth);
            _speakersSink = _sinks.FirstOrDefault(s => s.Category == LinuxAudioCategory.BuiltInSpeakers);

            _btMic = _sources.FirstOrDefault(s => s.Category == LinuxAudioCategory.Bluetooth);
            _builtInMic = _sources.FirstOrDefault(s => s.Category == LinuxAudioCategory.BuiltInMic || s.Category == LinuxAudioCategory.AuxWired);

            AuxNameText.Text = _auxSink?.FriendlyName ?? "No AUX headphone detected";
            AuxToggle.IsEnabled = _auxSink != null;
            AuxToggle.IsChecked = _auxSink is { IsDefault: true, IsMuted: false };
            AuxVolSlider.Value = _auxSink?.VolumePercent ?? 0;
            AuxVolLabel.Text = $"{_auxSink?.VolumePercent ?? 0}%";

            BtNameText.Text = _btSink?.FriendlyName ?? "No Bluetooth output connected";
            BtToggle.IsEnabled = _btSink != null;
            BtToggle.IsChecked = _btSink is { IsDefault: true, IsMuted: false };
            BtVolSlider.Value = _btSink?.VolumePercent ?? 0;
            BtVolLabel.Text = $"{_btSink?.VolumePercent ?? 0}%";

            SpeakersCard.IsVisible = _speakersSink != null;
            SpeakersNameText.Text = _speakersSink?.FriendlyName ?? "Built-in Speakers";
            SpeakersToggle.IsChecked = _speakersSink is { IsDefault: true, IsMuted: false };
            SpeakersVolSlider.Value = _speakersSink?.VolumePercent ?? 0;
            SpeakersVolLabel.Text = $"{_speakersSink?.VolumePercent ?? 0}%";

            BtMicText.Text = _btMic?.FriendlyName ?? "No Bluetooth mic";
            BtMicToggle.IsEnabled = _btMic != null;
            BtMicToggle.IsChecked = _btMic is { IsDefault: true, IsMuted: false };

            BuiltInMicText.Text = _builtInMic?.FriendlyName ?? "Internal Microphone";
            BuiltInMicToggle.IsEnabled = _builtInMic != null;
            BuiltInMicToggle.IsChecked = _builtInMic is { IsDefault: true, IsMuted: false };

            var def = _sinks.FirstOrDefault(s => s.IsDefault);
            PillTitleText.Text = def != null ? def.FriendlyName : "No Output";
            HeaderSubText.Text = _audio.IsMirroring ? "Mirroring AUX + Bluetooth" : (def?.FriendlyName ?? "PipeWire");
            MirrorBtn.Content = _audio.IsMirroring ? "Stop" : "Sync";

            if (_subTab == AudioSubTab.Apps && _state == IslandState.ExpandedDeck)
            {
                RefreshAppStreams();
            }
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void AuxToggle_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi || _auxSink == null) return;
        if (AuxToggle.IsChecked == true)
        {
            _audio.StopMirror();
            _audio.SwitchDefaultSink(_auxSink.Name, AutoMuteCheck.IsChecked == true);
        }
        else if (_btSink != null)
        {
            _audio.SwitchDefaultSink(_btSink.Name, AutoMuteCheck.IsChecked == true);
        }
        RefreshDevices();
    }

    private void BtToggle_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi || _btSink == null) return;
        if (BtToggle.IsChecked == true)
        {
            _audio.StopMirror();
            _audio.SwitchDefaultSink(_btSink.Name, AutoMuteCheck.IsChecked == true);
        }
        else if (_auxSink != null)
        {
            _audio.SwitchDefaultSink(_auxSink.Name, AutoMuteCheck.IsChecked == true);
        }
        RefreshDevices();
    }

    private void SpeakersToggle_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi || _speakersSink == null) return;
        if (SpeakersToggle.IsChecked == true)
        {
            _audio.StopMirror();
            _audio.SwitchDefaultSink(_speakersSink.Name, AutoMuteCheck.IsChecked == true);
        }
        RefreshDevices();
    }

    private void AuxVol_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi || _auxSink == null) return;
        int pct = (int)Math.Round(e.NewValue);
        AuxVolLabel.Text = $"{pct}%";
        _audio.SetVolume(_auxSink.Name, pct);
    }

    private void BtVol_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi || _btSink == null) return;
        int pct = (int)Math.Round(e.NewValue);
        BtVolLabel.Text = $"{pct}%";
        _audio.SetVolume(_btSink.Name, pct);
    }

    private void SpeakersVol_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi || _speakersSink == null) return;
        int pct = (int)Math.Round(e.NewValue);
        SpeakersVolLabel.Text = $"{pct}%";
        _audio.SetVolume(_speakersSink.Name, pct);
    }

    private void MirrorBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_audio.IsMirroring)
        {
            _audio.StopMirror();
            StatusBanner.Text = "Stopped Multi-Output mirroring.";
        }
        else if (_auxSink != null && _btSink != null)
        {
            int delay = (int)Math.Round(DelaySlider.Value);
            bool ok = _audio.StartMirror(_btSink.Name, [_auxSink.Name], delay);
            StatusBanner.Text = ok ? $"Mirroring AUX + Bluetooth ({delay} ms delay)" : "Loopback module unavailable.";
        }
        else
        {
            StatusBanner.Text = "Connect both AUX and Bluetooth to mirror.";
        }
        RefreshDevices();
    }

    private void DelaySlider_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        int delay = (int)Math.Round(e.NewValue);
        DelayLabel.Text = $"{delay} ms";
        if (_isUpdatingUi) return;
        _settings.SyncDelayMs = delay;
        _settings.Save();
        if (_audio.IsMirroring && _auxSink != null && _btSink != null)
        {
            _audio.StartMirror(_btSink.Name, [_auxSink.Name], delay);
        }
    }

    private void BtMicToggle_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi || _btMic == null) return;
        if (BtMicToggle.IsChecked == true)
        {
            _audio.SwitchDefaultSource(_btMic.Name, AutoMuteCheck.IsChecked == true);
        }
        else if (_builtInMic != null)
        {
            _audio.SwitchDefaultSource(_builtInMic.Name, AutoMuteCheck.IsChecked == true);
        }
        RefreshDevices();
    }

    private void BuiltInMicToggle_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi || _builtInMic == null) return;
        if (BuiltInMicToggle.IsChecked == true)
        {
            _audio.SwitchDefaultSource(_builtInMic.Name, AutoMuteCheck.IsChecked == true);
        }
        else if (_btMic != null)
        {
            _audio.SwitchDefaultSource(_btMic.Name, AutoMuteCheck.IsChecked == true);
        }
        RefreshDevices();
    }

    private void RefreshApps_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e) => RefreshAppStreams();

    private void DualSplitBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_auxSink == null || _btSink == null)
        {
            StatusBanner.Text = "Connect both AUX and Bluetooth first to split audio.";
            return;
        }
        var (mediaMoved, callsMoved) = _audio.AutoDualSplit(_auxSink.Name, _btSink.Name, _btMic?.Name);
        StatusBanner.Text = $"Split: {mediaMoved} music → AUX • {callsMoved} call → BT";
        RefreshAppStreams();
    }

    private void RefreshAppStreams()
    {
        _isUpdatingUi = true;
        try
        {
            var inputs = _audio.GetSinkInputs();
            var options = _sinks.Select(s => new SinkChoice(s.Name, s.FriendlyName)).ToList();
            var rows = new List<AppStreamRowVm>();

            foreach (var inp in inputs.Take(12))
            {
                int idx = options.FindIndex(o => o.Name.Equals(inp.CurrentSinkOrSourceName, StringComparison.OrdinalIgnoreCase));
                rows.Add(new AppStreamRowVm
                {
                    StreamIndex = inp.StreamIndex,
                    AppName = inp.AppName,
                    RouteLabel = idx >= 0 ? options[idx].Label : inp.CurrentSinkOrSourceName,
                    Options = options,
                    SelectedIndex = Math.Max(0, idx),
                    VolumePercent = inp.VolumePercent,
                    IsMuted = inp.IsMuted
                });
            }

            AppStreamsList.ItemsSource = rows;
            AppsEmptyText.IsVisible = rows.Count == 0;
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void AppSinkCombo_SelectionChanged(object? sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (sender is not ComboBox combo) return;
        if (combo.Tag is not uint streamId) return;
        if (combo.SelectedItem is not SinkChoice choice) return;

        _audio.MoveAppOutput(streamId, choice.Name);
        StatusBanner.Text = $"Routed stream to {choice.Label}";
        RefreshAppStreams();
    }

    private void AppStreamVol_Changed(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (sender is not Slider slider || slider.Tag is not AppStreamRowVm row) return;
        int pct = Math.Clamp((int)Math.Round(e.NewValue), 0, 100);
        if (row.VolumePercent == pct) return;

        row.VolumePercent = pct;
        if (pct > 0 && row.IsMuted) row.IsMuted = false;
        _audio.SetSinkInputVolume(row.StreamIndex, pct);
    }

    private void AppStreamMute_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (sender is not Avalonia.Controls.Primitives.ToggleButton toggle || toggle.Tag is not AppStreamRowVm row) return;

        bool mute = toggle.IsChecked == true;
        row.IsMuted = mute;
        _audio.SetSinkInputMute(row.StreamIndex, mute);
        StatusBanner.Text = mute ? $"Muted {row.AppName}." : $"Unmuted {row.AppName}.";
    }

    private void ApplyMediaSnapshot(LinuxMediaSnapshot snap)
    {
        string providerLabel = _settings.UseYouTubeMusicDefault ? "YouTube Music" : "Spotify";
        _lastLengthMicros = snap.LengthMicros;

        if (!snap.HasSession)
        {
            MediaStatusText.Text = "Ready";
            MediaTitleText.Text = $"Play {providerLabel}";
            MediaArtistText.Text = "Click ▶ to launch & play";
            MediaPlayPauseBtn.Content = "▶";
            PillPlayBtn.Content = "▶";
            PillSubText.Text = $"Play {providerLabel}";
            ApplyLinuxScrubberVisuals(0, 0, 0);
        }
        else
        {
            MediaStatusText.Text = snap.IsPlaying ? $"{snap.SourceApp} • Playing" : $"{snap.SourceApp} • Paused";
            MediaTitleText.Text = string.IsNullOrWhiteSpace(snap.Title) ? snap.SourceApp : snap.Title;
            MediaArtistText.Text = string.IsNullOrWhiteSpace(snap.Artist) ? snap.SourceApp : snap.Artist;
            MediaPlayPauseBtn.Content = snap.IsPlaying ? "⏸" : "▶";
            PillPlayBtn.Content = snap.IsPlaying ? "⏸" : "▶";
            PillSubText.Text = MediaTitleText.Text;

            if (!_isScrubbingMedia && Environment.TickCount64 >= _seekHoldUntilTicks)
            {
                double ratio = snap.LengthMicros > 0
                    ? Math.Clamp((double)snap.PositionMicros / snap.LengthMicros, 0.0, 1.0)
                    : 0.0;
                ApplyLinuxScrubberVisuals(ratio, snap.PositionMicros, snap.LengthMicros);
            }
        }

        bool isYt = snap.HasSession
            ? snap.SourceApp.Contains("YouTube", StringComparison.OrdinalIgnoreCase)
            : _settings.UseYouTubeMusicDefault;
        var accent = SolidColorBrush.Parse(isYt ? "#EF4444" : "#22C55E");
        MediaProgressFill.Background = accent;
        MediaScrubThumb.Stroke = accent;
        UpdateLinuxScrubberChrome(snap.HasSession && snap.LengthMicros > 0);
        UpdateMusicProviderButtons();
    }

    private void UpdateMusicProviderButtons()
    {
        bool useYt = _settings.UseYouTubeMusicDefault;
        SpotifySwitchBtn.Background = SolidColorBrush.Parse(useYt ? "#24FFFFFF" : "#166534");
        YtMusicSwitchBtn.Background = SolidColorBrush.Parse(useYt ? "#991B1B" : "#24FFFFFF");
        PillProviderBtn.Content = useYt ? "YT" : "SP";
        PillProviderBtn.Foreground = SolidColorBrush.Parse(useYt ? "#FCA5A5" : "#4ADE80");
    }

    private async void SpotifySelect_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SwitchProviderAsync(LinuxMusicKind.Spotify);

    private async void YtMusicSelect_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
        => await SwitchProviderAsync(LinuxMusicKind.YouTubeMusic);

    private async void PillProviderBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var next = _settings.UseYouTubeMusicDefault ? LinuxMusicKind.Spotify : LinuxMusicKind.YouTubeMusic;
        await SwitchProviderAsync(next);
    }

    private async Task SwitchProviderAsync(LinuxMusicKind kind)
    {
        bool useYt = kind == LinuxMusicKind.YouTubeMusic;
        _settings.UseYouTubeMusicDefault = useYt;
        _settings.Save();
        _mpris.SetPreferredProvider(useYt);
        UpdateMusicProviderButtons();

        var (_, msg) = await _launcher.LaunchAndPlayAsync(
            kind,
            _mpris,
            HideMusicCheck.IsChecked == true,
            status => Dispatcher.UIThread.Post(() => StatusBanner.Text = status));
        StatusBanner.Text = msg;
    }

    private async void MediaPlayPauseBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var kind = _settings.UseYouTubeMusicDefault ? LinuxMusicKind.YouTubeMusic : LinuxMusicKind.Spotify;
        if (_mpris.HasSessionFor(kind))
        {
            if (!_mpris.IsKindPlaying(kind))
            {
                _mpris.PauseCompetingPlayers(kind);
            }
            _mpris.TogglePlayPause();
            return;
        }

        var (_, msg) = await _launcher.LaunchAndPlayAsync(
            kind,
            _mpris,
            HideMusicCheck.IsChecked == true,
            status => Dispatcher.UIThread.Post(() => StatusBanner.Text = status));
        StatusBanner.Text = msg;
    }

    private void MediaPrevBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _seekHoldUntilTicks = 0;
        _mpris.Previous();
    }

    private void MediaNextBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _seekHoldUntilTicks = 0;
        _mpris.Next();
    }

    private void ApplyLinuxScrubberVisuals(double ratio, long positionMicros, long lengthMicros)
    {
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        double trackWidth = MediaProgressScrubber.Bounds.Width;
        if (trackWidth > 0)
        {
            MediaProgressFill.Width = clamped * trackWidth;
            double maxTravel = Math.Max(0.0, trackWidth - MediaScrubThumb.Width);
            MediaScrubThumb.Margin = new Thickness(clamped * maxTravel, 0, 0, 0);
        }

        MediaElapsedText.Text = FormatLinuxTime(positionMicros);
        MediaDurationText.Text = lengthMicros > 0 ? FormatLinuxTime(lengthMicros) : "--:--";
    }

    private static string FormatLinuxTime(long micros)
    {
        if (micros <= 0) return "0:00";
        var ts = TimeSpan.FromTicks(micros * 10L);
        return ts.TotalHours >= 1.0
            ? $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}"
            : $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    private void UpdateLinuxScrubberChrome(bool canScrub)
    {
        bool active = canScrub && (_isHoveringMediaScrubber || _isScrubbingMedia);
        MediaProgressTrack.Height = active ? 5 : 4;
        MediaScrubThumb.Opacity = active ? 1.0 : 0.0;
    }

    private void MediaProgressScrubber_PointerEntered(object? sender, PointerEventArgs e)
    {
        _isHoveringMediaScrubber = true;
        UpdateLinuxScrubberChrome(_mpris.Current.HasSession && _lastLengthMicros > 0);
    }

    private void MediaProgressScrubber_PointerExited(object? sender, PointerEventArgs e)
    {
        _isHoveringMediaScrubber = false;
        UpdateLinuxScrubberChrome(_mpris.Current.HasSession && _lastLengthMicros > 0);
    }

    private void MediaProgressScrubber_SizeChanged(object? sender, SizeChangedEventArgs e)
    {
        long pos = (long)Math.Round(_lastLengthMicros * _scrubPreviewRatio);
        ApplyLinuxScrubberVisuals(_scrubPreviewRatio, pos, _lastLengthMicros);
    }

    private void MediaProgressScrubber_PointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(MediaProgressScrubber).Properties.IsLeftButtonPressed) return;
        e.Handled = true;
        if (!_mpris.Current.HasSession || _lastLengthMicros <= 0 || MediaProgressScrubber.Bounds.Width <= 0) return;

        double ratio = Math.Clamp(e.GetPosition(MediaProgressScrubber).X / MediaProgressScrubber.Bounds.Width, 0.0, 1.0);
        _isScrubbingMedia = true;
        _scrubPreviewRatio = ratio;
        e.Pointer.Capture(MediaProgressScrubber);
        long previewMicros = (long)Math.Round(_lastLengthMicros * ratio);
        UpdateLinuxScrubberChrome(true);
        ApplyLinuxScrubberVisuals(ratio, previewMicros, _lastLengthMicros);
    }

    private void MediaProgressScrubber_PointerMoved(object? sender, PointerEventArgs e)
    {
        if (!_isScrubbingMedia || _lastLengthMicros <= 0 || MediaProgressScrubber.Bounds.Width <= 0) return;
        e.Handled = true;

        double ratio = Math.Clamp(e.GetPosition(MediaProgressScrubber).X / MediaProgressScrubber.Bounds.Width, 0.0, 1.0);
        _scrubPreviewRatio = ratio;
        long previewMicros = (long)Math.Round(_lastLengthMicros * ratio);
        ApplyLinuxScrubberVisuals(ratio, previewMicros, _lastLengthMicros);
    }

    private void MediaProgressScrubber_PointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (!_isScrubbingMedia) return;
        e.Handled = true;
        if (Equals(e.Pointer.Captured, MediaProgressScrubber))
        {
            e.Pointer.Capture(null);
        }

        _isScrubbingMedia = false;
        UpdateLinuxScrubberChrome(_mpris.Current.HasSession && _lastLengthMicros > 0);
        if (!_mpris.Current.HasSession || _lastLengthMicros <= 0 || MediaProgressScrubber.Bounds.Width <= 0) return;

        double ratio = Math.Clamp(e.GetPosition(MediaProgressScrubber).X / MediaProgressScrubber.Bounds.Width, 0.0, 1.0);
        _scrubPreviewRatio = ratio;
        long targetMicros = (long)Math.Round(_lastLengthMicros * ratio);
        _seekHoldUntilTicks = Environment.TickCount64 + 900;
        ApplyLinuxScrubberVisuals(ratio, targetMicros, _lastLengthMicros);
        MediaPlayPauseBtn.Content = "⏸";
        PillPlayBtn.Content = "⏸";

        _ = Task.Run(() => _mpris.SetPosition(targetMicros));
    }

    private void MediaProgressScrubber_PointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (!_isScrubbingMedia) return;
        _isScrubbingMedia = false;
        UpdateLinuxScrubberChrome(_mpris.Current.HasSession && _lastLengthMicros > 0);
    }

    private void MusicHide_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        var kind = _settings.UseYouTubeMusicDefault ? LinuxMusicKind.YouTubeMusic : LinuxMusicKind.Spotify;
        bool shouldHide = MusicHideBtn.Content?.ToString() == "Hide";
        LinuxMusicLauncherService.ToggleWindowOnX11(kind, shouldHide);
        MusicHideBtn.Content = shouldHide ? "Show" : "Hide";
    }

    private void RefreshTelemetry()
    {
        var snap = _telemetry.CaptureSnapshot();
        LaptopPowerText.Text = snap.HasLaptopBattery
            ? $"Laptop: {snap.LaptopBatteryPercent}% {(snap.IsPluggedIn ? "(Plugged In)" : "(Battery)")}"
            : "Power: AC / Desktop";

        BtBatteriesList.ItemsSource = snap.BluetoothBatteries
            .Select(b => new BtBatteryRowVm { DisplayText = $"🎧 {b.DeviceName}: {b.Percent}%" })
            .ToList();

        SysRamCpuText.Text = $"RAM: {snap.RamUsagePercent}% · CPU: {snap.CpuUsagePercent}%";
        SessionTypeText.Text = $"Session: {(LinuxMusicLauncherService.IsWaylandSession ? "Wayland (Tray Host)" : "X11 (Top-Edge Island)")}";
        ClockText.Text = DateTime.Now.ToString("h:mm tt");
    }

    private void SettingsCheck_Changed(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _settings.MuteInactiveDevices = AutoMuteCheck.IsChecked == true;
        _settings.HideMusicToTray = HideMusicCheck.IsChecked == true;
        _settings.ShowScreenBrightness = ShowBrightnessCheck.IsChecked == true;
        _settings.Save();

        DisplaysBrightnessCard.IsVisible = _settings.ShowScreenBrightness;
        if (_settings.ShowScreenBrightness)
        {
            bool restore = !_hasRestoredBrightnessOnBoot;
            _hasRestoredBrightnessOnBoot = true;
            _ = RefreshDisplaysBrightnessAsync(restoreSaved: restore);
        }
        else
        {
            _displayRows = new List<LinuxDisplayRowVm>();
            DisplaysBrightnessList.ItemsSource = null;
        }
    }

    private async Task RefreshDisplaysBrightnessAsync(bool restoreSaved = false)
    {
        if (!_settings.ShowScreenBrightness)
        {
            DisplaysBrightnessCard.IsVisible = false;
            return;
        }

        DisplaysBrightnessCard.IsVisible = true;
        if (_displayRefreshInFlight) return;
        _displayRefreshInFlight = true;
        try
        {
            var savedToRestore = restoreSaved && _settings.DisplayBrightnessLevels.Count > 0
                ? new Dictionary<string, int>(_settings.DisplayBrightnessLevels, StringComparer.OrdinalIgnoreCase)
                : null;
            var items = await Task.Run(() => _brightness.GetDisplays(savedToRestore));
            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (!_settings.ShowScreenBrightness) return;
                var rows = items.Select(d =>
                {
                    var vm = new LinuxDisplayRowVm
                    {
                        Id = d.Id,
                        Name = d.Name,
                        KindLabel = d.IsSoftware ? "Soft Dim" : (d.IsInternal ? "Built-in" : "External"),
                        IsSupported = d.IsSupported,
                        UnsupportedReason = d.UnsupportedReason
                    };
                    vm.BrightnessPercent = d.BrightnessPercent;
                    return vm;
                }).ToList();

                _isUpdatingDisplaySliders = true;
                try
                {
                    _displayRows = rows;
                    DisplaysBrightnessList.ItemsSource = _displayRows;
                    NoDisplaysText.IsVisible = rows.Count == 0;
                }
                finally
                {
                    _isUpdatingDisplaySliders = false;
                }
            });
        }
        finally
        {
            _displayRefreshInFlight = false;
        }
    }

    private void RefreshDisplaysBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        _ = RefreshDisplaysBrightnessAsync();
    }

    private void FlushPendingBrightnessSave()
    {
        _brightnessSaveDebounceTimer.Stop();
        if (!_hasPendingBrightnessSave) return;
        _hasPendingBrightnessSave = false;
        _settings.Save();
    }

    private void SleepDvdBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        CollapseToThinLine();
        LinuxDvdScreensaverCoordinator.Start(this);
    }

    private void DisplayBrightnessSlider_ValueChanged(object? sender, Avalonia.Controls.Primitives.RangeBaseValueChangedEventArgs e)
    {
        if (_isUpdatingDisplaySliders || _isUpdatingUi) return;
        if (sender is not Slider slider || slider.Tag is not string id || string.IsNullOrWhiteSpace(id)) return;

        int pct = (int)Math.Round(e.NewValue);
        var row = _displayRows.FirstOrDefault(r => string.Equals(r.Id, id, StringComparison.Ordinal));
        if (row != null)
        {
            row.BrightnessPercent = pct;
        }

        _settings.DisplayBrightnessLevels[id] = pct;
        _hasPendingBrightnessSave = true;
        _brightnessSaveDebounceTimer.Stop();
        _brightnessSaveDebounceTimer.Start();

        _brightness.QueueSetBrightness(id, pct, (_, ok, err) =>
        {
            if (!ok && !string.IsNullOrWhiteSpace(err))
            {
                Dispatcher.UIThread.Post(() => StatusBanner.Text = $"Brightness: {err}");
            }
        });
    }

    private void UninstallBtn_Click(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        LinuxInstallerService.UninstallAll();
        Close();
    }
}
