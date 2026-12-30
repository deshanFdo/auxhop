using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

/// <summary>
/// Pure Win32 + GDI+ layered Dynamic Island window replacing WPF MainWindow.
/// Zero WPF dependencies and zero DirectX/GPU driver DLL overhead.
/// </summary>
internal sealed partial class IslandWindow : IDisposable
{
    internal enum IslandState
    {
        ThinLine,
        CompactPill,
        ExpandedDeck
    }

    internal enum IslandPage
    {
        Audio = 0,
        Media = 1,
        Battery = 2
    }

    internal enum AudioSubTab
    {
        Outputs = 0,
        Mics = 1,
        Apps = 2
    }

    private const double LineWidth = 156;
    private const double LineHeight = 14;
    private const double PillWidth = 328;
    private const double PillHeight = 46;
    private const double ExpandedWidth = 396;

    private const float ShadowPadX = 16f;
    private const float ShadowPadTop = 6f;
    private const float ShadowPadBottom = 16f;

    private const uint WsPopup = 0x80000000;
    private const uint WsClipChildren = 0x02000000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;

    private const int GwlExStyle = -20;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;

    private const int WmDestroy = 0x0002;
    private const int WmActivate = 0x0006;
    private const int WmSetCursor = 0x0020;
    private const int WmDisplayChange = 0x007E;
    private const int WmPowerBroadcast = 0x0218;
    private const int PbtApmResumeAutomatic = 0x0012;
    private const int PbtApmResumeSuspend = 0x0007;
    private const int WmCtlColorEdit = 0x0133;
    private const int WmCaptureChanged = 0x0215;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmMouseWheel = 0x020A;
    private const int WmMouseHWheel = 0x020E;
    private const int WmMouseLeave = 0x02A3;
    private const int WmDpiChanged = 0x02E0;
    private const int TmeLeave = 0x00000002;
    private const uint MonitorDefaultToNearest = 2;
    private static readonly IntPtr HwndTopmost = new(-1);

    private static string? _className;
    private static readonly WndProcInstanceMap InstanceMap = new();
    private static readonly Win32AppLoop.WndProcDelegate StaticProcRef = StaticWndProc;

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime);

    private struct SpringValue
    {
        public double Value;
        public double Target;
        public double Velocity;

        public bool Step(double dt, double stiffness, double damping)
        {
            double force = -stiffness * (Value - Target);
            double accel = force - damping * Velocity;
            Velocity += accel * dt;
            Value += Velocity * dt;

            if (Math.Abs(Target - Value) < 0.2 && Math.Abs(Velocity) < 1.2)
            {
                Value = Target;
                Velocity = 0;
                return true;
            }
            return false;
        }
    }

    private sealed class MultiOutputOption
    {
        public required string Id { get; init; }
        public required AudioCategory Category { get; init; }
        public required string ShortLabel { get; init; }
        public required string DisplayLabel { get; init; }
        public bool IsCheckable { get; init; }
        public bool IsChecked { get; set; }
        public bool IsMuted { get; init; }
    }

    private sealed class DisplayBrightnessRow
    {
        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string KindLabel { get; init; }
        public required bool IsSupported { get; init; }
        public string? UnsupportedReason { get; init; }
        public int BrightnessPercent { get; set; }
        public string PercentText => $"{Math.Clamp(BrightnessPercent, 0, 100)}%";
    }

    private readonly AudioRouterService _router = new();
    private readonly AudioMirrorService _mirror = new();
    private readonly BackgroundPeakSampler _peakSampler = new();
    private readonly SystemStatusService _telemetry = new();
    private readonly DisplayBrightnessService _brightness = new();
    private readonly MediaPlayerService _media = new();
    private readonly AppAudioRouterService _appRouter = new();
    private readonly LayeredDibSurface _surface = new();
    private readonly UiHitTracker _hits = new();
    private readonly NativePopupMenuWindow _popupMenu = new();
    private readonly NativeEditOverlay _lyricsEdit = new();
    private readonly Win32AppLoop.WndProcDelegate _wndProc;

    private readonly UiTimer _meterTimer = new() { IntervalMs = 50 };
    private readonly UiTimer _collapseTimer = new() { IntervalMs = 280 };
    private readonly UiTimer _hoverRevealTimer = new() { IntervalMs = 120 };
    private readonly UiTimer _refreshDebounceTimer = new() { IntervalMs = 240 };
    private readonly UiTimer _telemetryTimer = new() { IntervalMs = 2500 };
    private readonly UiTimer _mediaProgressTimer = new() { IntervalMs = 250 };
    private readonly UiTimer _pillVolumeHudTimer = new() { IntervalMs = 1350 };
    private readonly UiTimer _pillBoostHudTimer = new() { IntervalMs = 2200 };
    private readonly UiTimer _brightnessSaveDebounceTimer = new() { IntervalMs = 350 };
    private readonly UiTimer _focusSyncTimer = new() { IntervalMs = 120 };
    private readonly UiTimer _springTimer = new() { IntervalMs = 15 };

    private MusicAppControllerService? _musicApp;
    private NativeTrayIcon? _trayIcon;
    private IslandSettings _settings = new();

    private IntPtr _hwnd;
    private IntPtr _foregroundHook;
    private WinEventDelegate? _winEventDelegate;
    private double _dpiScale = 1.0;
    private bool _isVisible;
    private bool _disposed;

    private readonly bool _expandOnLaunch;
    private IslandState _state = IslandState.ThinLine;
    private IslandPage _activePage = IslandPage.Audio;
    private AudioSubTab _activeAudioSubTab = AudioSubTab.Outputs;
    private bool _isCustomizing;
    private bool _isPinnedOpen;
    private bool _isUpdatingUi;

    // Window & drag state
    private double _winLeft;
    private double _winTop;
    private SpringValue _springW = new() { Value = LineWidth, Target = LineWidth };
    private SpringValue _springH = new() { Value = LineHeight, Target = LineHeight };
    private SpringValue _springGlass = new() { Value = 0, Target = 0 };
    private SpringValue _springMarginTop = new() { Value = 2, Target = 2 };
    private SpringValue _springBounce = new() { Value = 1.0, Target = 1.0 };
    private SpringValue _springTabIndex = new() { Value = 0, Target = 0 };
    private SpringValue _springSubTabIndex = new() { Value = 0, Target = 0 };
    private SpringValue _springPillSlide = new() { Value = 0, Target = 0 };
    private IslandPage _pillOutgoingPage = IslandPage.Audio;
    private SpringValue _springWinLeft;
    private SpringValue _springWinTop;
    private bool _animateWindowPos;
    private bool _springRunning;
    private long _lastRenderTicks;

    private bool _isDragging;
    private int _dragStartCursorX;
    private int _dragStartCursorY;
    private double _dragStartWinLeft;
    private double _dragStartWinTop;
    private bool _dragMoved;

    private bool _pillPressTracking;
    private int _pillPressStartX;
    private int _pillPressStartY;
    private int _pillPressX;
    private int _pillPressY;
    private float _pillDragOffsetX;
    private bool _pillSwipedInGesture;
    private bool _swipeTrackingDeck;
    private bool _trackingMouseLeave;
    private long _lastWheelSwipeTicks;
    private long _lastWorkingSetTrimTicks;
    private long _revealReadyTicks;
    private long _collapseCooldownUntilTicks;

    private UiHitRegion? _capturedSlider;
    private double _capturedSliderRatio;
    private float _lastPointerLogicalX;
    private float _lastPointerLogicalY;

    // Scroll offsets for scrollable lists
    private float _appsScrollOffset;
    private float _appsMaxScroll;
    private UiRect _appsViewportRect;

    private float _lyricsScrollOffset;
    private float _lyricsMaxScroll;
    private UiRect _lyricsViewportRect;

    private float _displaysScrollOffset;
    private float _displaysMaxScroll;
    private UiRect _displaysViewportRect;

    private float _customizeScrollOffset;
    private float _customizeMaxScroll;
    private UiRect _customizeViewportRect;

    private UiRect _lyricsSearchBarRect;

    // Audio & Mirror state
    private AudioEndpointInfo? _auxEndpoint;
    private AudioEndpointInfo? _speakersEndpoint;
    private AudioEndpointInfo? _selectedBtEndpoint;
    private List<AudioEndpointInfo> _btEndpoints = new();
    private string? _preferredBtId;

    private AudioEndpointInfo? _auxMicEndpoint;
    private AudioEndpointInfo? _builtInMicEndpoint;
    private AudioEndpointInfo? _selectedBtMicEndpoint;
    private List<AudioEndpointInfo> _btMicEndpoints = new();
    private string? _preferredBtMicId;
    private AudioEndpointInfo? _selectedOtherMicEndpoint;
    private List<AudioEndpointInfo> _otherMicEndpoints = new();
    private string? _preferredOtherMicId;

    private readonly HashSet<string> _multiSelectedIds = new(StringComparer.OrdinalIgnoreCase);
    private List<MultiOutputOption> _multiOptions = new();
    private int _btWiredDelayMs = 170;
    private int _wiredDelayMs;
    private bool _mirrorHasBtAndWired;

    private double _smoothedOutLevel;
    private double _smoothedActiveMic;
    private double _eq1 = 0.25;
    private double _eq2 = 0.35;
    private double _eq3 = 0.22;
    private double _eq4 = 0.30;
    private double _eq5 = 0.20;

    // Media & ThinLine reactive state
    private MediaSessionSnapshot _lastMedia = new(false, string.Empty, string.Empty, string.Empty, false, null, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, 1.0);
    private UiColor _currentAudioAccent = ThemeManager.Current.AccentColor;
    private UiColor _thinLineRouteColor = ThemeManager.Current.AccentColor;
    private UiColor _thinLineSongColor = ThemeManager.Current.AccentColor;
    private string _thinLineColorKey = string.Empty;
    private bool _thinLineAudioActive;
    private bool _isLaunchingMusicApp;
    private bool _isScrubbingMedia;
    private bool _isHoveringMediaScrubber;
    private TimeSpan _scrubPreviewPosition;
    private double _scrubPreviewRatio;
    private UiRect _mediaScrubberRect;

    private bool _missingAppVisible;
    private string _missingAppTitle = string.Empty;
    private string _missingAppBody = string.Empty;
    private string _missingAppActionLabel = "Download";

    private string _lastRouteIcon = "AUX";
    private string _lastRouteLabel = "AUX";
    private string? _pillVolumeHudText;
    private bool _isPillVolumePeek;
    private string? _pillBoostHudTitle;
    private string? _pillBoostHudSub;
    private string _statusBannerText = "Drag dock header to reposition · scroll wheel switches islands";

    // Power & Display telemetry state
    private bool _telemetryRefreshInFlight;
    private bool _boostInFlight;
    private bool _displayRefreshInFlight;
    private bool _hasPendingBrightnessSave;
    private bool _hasRestoredBrightnessOnBoot;
    private double _laptopBatPct;
    private string _laptopBatStateText = "Laptop";
    private string _laptopBatSubText = "Checking...";
    private double _ramPct;
    private double _cpuPct;
    private string _boostStatusText = "Trim idle RAM & quiet background helpers";
    private string _clockText = DateTime.Now.ToString("h:mm tt");
    private string _dateText = DateTime.Now.ToString("ddd, MMM d");
    private List<BluetoothBatteryInfo> _btBatteries = new();
    private List<DisplayBrightnessRow> _displayRows = new();

    // App audio routes state
    private readonly List<AppAudioRow> _appRows = new();
    private bool _splitActive;

    public IslandWindow(bool expandOnLaunch = false)
    {
        _expandOnLaunch = expandOnLaunch;
        _settings = IslandSettings.Load();
        ThemeManager.Apply(_settings.Theme, _settings.Accent);

        EnsureClassRegistered();
        _wndProc = InstanceWndProc;
        _hwnd = Win32AppLoop.CreateWindowExW(
            WsExLayered | WsExTopmost | WsExToolWindow | WsExNoActivate,
            _className!,
            "AuxHop",
            WsPopup | WsClipChildren,
            0, 0, 180, 32,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);
        InstanceMap.Register(_hwnd, this);

        _dpiScale = Win32AppLoop.GetDpiScale(_hwnd);
        _lyricsEdit.EnterPressed += () => _ = RunInAppWebLyricsSearchAsync();
        _lyricsEdit.EscapePressed += () => { _lyricsEdit.Hide(); Render(); };

        _router.AudioStateChanged += OnAudioStateChanged;
        _router.EndpointVolumeChanged += OnEndpointVolumeChanged;
        _peakSampler.OutputAudioActivityChanged += OnOutputAudioActivityChanged;
        _media.MediaUpdated += snap => Win32AppLoop.BeginInvoke(() => UpdateMediaUi(snap));

        _musicApp = new MusicAppControllerService(
            Win32AppLoop.Dispatcher,
            () => HandlePlayPauseOrLaunchAsync(),
            () => _media.NextPreferredAsync(_settings.UseYouTubeMusicDefault),
            () => _media.PreviousPreferredAsync(_settings.UseYouTubeMusicDefault));
        _media.IsYouTubeMusicRunningCheck = () => _musicApp?.IsAppRunning(MusicAppKind.YouTubeMusic) == true;

        WireTimers();
    }

    private void WireTimers()
    {
        _meterTimer.Tick += MeterTimer_Tick;

        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (_state != IslandState.ThinLine
                && !_isDragging
                && !_isPinnedOpen
                && _capturedSlider == null
                && !_pillPressTracking
                && !(_state == IslandState.CompactPill && _isPillVolumePeek)
                && NativePopupMenuWindow.ActivePopup == null
                && !_lyricsEdit.IsVisible
                && (!_trackingMouseLeave || !IsCursorOverShell()))
            {
                CollapseToThinLine();
            }
        };

        _hoverRevealTimer.Tick += (_, _) =>
        {
            _hoverRevealTimer.Stop();
            if (_state == IslandState.ThinLine
                && _isVisible
                && Environment.TickCount64 >= _collapseCooldownUntilTicks
                && IsCursorInsideThinLineBar())
            {
                RevealCompactPill();
            }
        };

        _refreshDebounceTimer.Tick += (_, _) =>
        {
            _refreshDebounceTimer.Stop();
            RefreshDevices();
            UpdateMeterTimerState();
        };

        _telemetryTimer.Tick += (_, _) => RefreshTelemetry(forceBluetoothRefresh: false);

        _mediaProgressTimer.Tick += (_, _) => UpdateMediaProgressState();

        _pillVolumeHudTimer.Tick += (_, _) => ClearPillVolumeHud(collapseIfPeek: true);

        _pillBoostHudTimer.Tick += (_, _) =>
        {
            _pillBoostHudTimer.Stop();
            _pillBoostHudTitle = null;
            _pillBoostHudSub = null;
            Render();
        };

        _brightnessSaveDebounceTimer.Tick += (_, _) => FlushPendingBrightnessSave();

        _focusSyncTimer.Tick += (_, _) =>
        {
            _focusSyncTimer.Stop();
            if (_musicApp != null && (_settings.HideSpotifyToTray || _musicApp.HasAnyTrayIcon))
            {
                _musicApp.SyncAllStates(_settings.HideSpotifyToTray);
            }
        };

        _springTimer.Tick += (_, _) => OnSpringFrame();
    }

    public void ShowInitial()
    {
        if (_hwnd == IntPtr.Zero) return;
        _isVisible = true;

        InstallForegroundHook();
        PositionTopCenter();
        SetupTrayIcon();
        RefreshDevices();
        UpdateThinLineSongVisuals();
        UpdateMeterTimerState();
        ShowWindow(_hwnd, 8 /* SW_SHOWNA */);
        EnsureTopmostNoActivate();
        Render();

        _media.SetPreferredProvider(_settings.UseYouTubeMusicDefault);
        _ = InitializeMediaAsync();
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);

        if (_expandOnLaunch)
        {
            ExpandIslandFromWake();
            ShowUpdatedConfirmationPill();
        }
        else
        {
            _ = Task.Run(async () =>
            {
                await Task.Delay(2200);
                Win32AppLoop.BeginInvoke(() =>
                {
                    if (_state == IslandState.ThinLine)
                    {
                        TrimIdleWorkingSet(aggressive: true);
                    }
                });
            });
        }
    }

    private async Task InitializeMediaAsync()
    {
        await _media.InitializeAsync();
        _media.SetPreferredProvider(_settings.UseYouTubeMusicDefault);
        UpdateThinLineSongVisuals();
        UpdateMeterTimerState();
        Render();
    }

    private void SetupTrayIcon()
    {
        _trayIcon?.Dispose();
        IntPtr hIcon = IntPtr.Zero;
        using (var icoStream = typeof(Program).Assembly.GetManifestResourceStream("Assets.AuxHop.ico"))
        {
            if (icoStream != null)
            {
                hIcon = NativeTrayIcon.CreateIconFromIcoStream(icoStream, 32);
            }
        }

        var entries = new List<TrayMenuEntry?>
        {
            new("Open Audio Dock", () => Win32AppLoop.BeginInvoke(ExpandToDeck)),
            new("Quick Swap (AUX <-> Bluetooth)", () => Win32AppLoop.BeginInvoke(() => _ = ToggleQuickRouteAsync())),
            null,
            new("Switch to AUX", () => Win32AppLoop.BeginInvoke(() => _ = ActivateAuxAsync())),
            new("Switch to Bluetooth", () => Win32AppLoop.BeginInvoke(() => _ = ActivateBluetoothAsync())),
            new("Switch to Speakers", () => Win32AppLoop.BeginInvoke(ActivateSpeakers)),
            null,
            new("DVD Sleep", () => Win32AppLoop.BeginInvoke(StartDvdScreensaver)),
            new("Pin / Unpin Dock", () => Win32AppLoop.BeginInvoke(() =>
            {
                _isPinnedOpen = !_isPinnedOpen;
                if (_isPinnedOpen && _state != IslandState.ExpandedDeck) ExpandToDeck();
                Render();
            })),
            null,
            new("Uninstall AuxHop...", () => Win32AppLoop.BeginInvoke(HandleUninstallFromTray)),
            new("Exit", () => Win32AppLoop.Shutdown(0))
        };

        _trayIcon = new NativeTrayIcon(
            hIcon,
            ownsIcon: hIcon != IntPtr.Zero,
            tooltip: $"AuxHop v{UpdateService.CurrentVersion}",
            menuEntries: entries,
            onLeftClick: () => Win32AppLoop.BeginInvoke(ToggleFromTray))
        {
            Visible = true
        };
    }

    private void ToggleFromTray()
    {
        if (!_isVisible)
        {
            _isVisible = true;
            ShowWindow(_hwnd, 8);
            SnapToCurrentScreenTopCenter(animate: false);
            EnsureTopmostNoActivate();
            ExpandToDeck();
            return;
        }

        if (_state == IslandState.ExpandedDeck)
        {
            _isPinnedOpen = false;
            CollapseToThinLine();
        }
        else
        {
            ExpandToDeck();
        }
    }

    private void HandleUninstallFromTray()
    {
        bool ok = NativeDialogHelper.ConfirmYesNo(
            "Uninstall AuxHop and remove all installed files, shortcuts, settings, and startup entries?",
            "Uninstall AuxHop");
        if (!ok) return;

        InstallerService.UninstallAsync(scheduleDeferredSelfDelete: true).GetAwaiter().GetResult();
        Win32AppLoop.Shutdown(0);
    }

    private void StartSpringLoop()
    {
        if (_springRunning) return;
        _springRunning = true;
        _lastRenderTicks = Stopwatch.GetTimestamp();
        _springTimer.Start();
    }

    private void StopSpringLoop()
    {
        if (!_springRunning) return;
        _springRunning = false;
        _springTimer.Stop();
    }

    private void OnSpringFrame()
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastRenderTicks) / (double)Stopwatch.Frequency;
        _lastRenderTicks = now;
        dt = Math.Clamp(dt, 0.001, 0.032);

        bool wDone = _springW.Step(dt, 285, 29);
        bool hDone = _springH.Step(dt, 275, 28);
        bool gDone = _springGlass.Step(dt, 310, 32);
        bool mDone = _springMarginTop.Step(dt, 290, 29);
        bool bDone = _springBounce.Step(dt, 360, 26);
        bool tabDone = _springTabIndex.Step(dt, 320, 30);
        bool subDone = _springSubTabIndex.Step(dt, 320, 30);
        bool pillSlideDone = _springPillSlide.Step(dt, 340, 31);

        bool posDone = true;
        if (_animateWindowPos)
        {
            bool xDone = _springWinLeft.Step(dt, 290, 29);
            bool yDone = _springWinTop.Step(dt, 290, 29);
            posDone = xDone && yDone;
            _winLeft = _springWinLeft.Value;
            _winTop = _springWinTop.Value;
            if (posDone) _animateWindowPos = false;
        }
        else
        {
            var wa = GetCurrentMonitorWorkArea(_hwnd);
            double monWidth = Math.Max(320, (wa.Right - wa.Left) / _dpiScale);
            double curW = _springW.Value;
            double minLeft = wa.Left / _dpiScale + 8;
            double maxLeft = wa.Left / _dpiScale + monWidth - curW - 8;
            double desiredLeft = wa.Left / _dpiScale + (monWidth - curW) * 0.5;
            _winLeft = maxLeft >= minLeft ? Math.Clamp(desiredLeft, minLeft, maxLeft) : desiredLeft;
        }

        Render();

        if (wDone && hDone && gDone && mDone && bDone && tabDone && subDone && pillSlideDone && posDone)
        {
            StopSpringLoop();
            if (_state == IslandState.ThinLine)
            {
                _surface.ShrinkToCompact();
            }
        }
    }

    private void AnimateToTargets(double w, double h, double glass, double marginTop, double bounceImpulse = 1.0, bool animatePos = false, double? targetLeft = null, double? targetTop = null)
    {
        _springW.Target = w;
        _springH.Target = h;
        _springGlass.Target = glass;
        _springMarginTop.Target = marginTop;
        if (Math.Abs(bounceImpulse - 1.0) > 0.001)
        {
            _springBounce.Value = bounceImpulse;
            _springBounce.Target = 1.0;
        }
        if (animatePos && targetLeft.HasValue && targetTop.HasValue)
        {
            _springWinLeft.Value = _winLeft;
            _springWinLeft.Target = targetLeft.Value;
            _springWinTop.Value = _winTop;
            _springWinTop.Target = targetTop.Value;
            _animateWindowPos = true;
        }
        StartSpringLoop();
    }

    private void SpringExpandedHeightToFit()
    {
        if (_state != IslandState.ExpandedDeck) return;
        double desiredH = CalculateExpandedDeckHeight();
        AnimateToTargets(ExpandedWidth, desiredH, 1.0, 6.0);
    }

    private void PositionTopCenter()
    {
        var wa = GetCurrentMonitorWorkArea(_hwnd);
        double monWidth = Math.Max(320, (wa.Right - wa.Left) / _dpiScale);
        _winLeft = wa.Left / _dpiScale + (monWidth - LineWidth) * 0.5;
        _winTop = wa.Top / _dpiScale;
        _springW = new SpringValue { Value = LineWidth, Target = LineWidth };
        _springH = new SpringValue { Value = LineHeight, Target = LineHeight };
        _springGlass = new SpringValue { Value = 0, Target = 0 };
        _springMarginTop = new SpringValue { Value = 2, Target = 2 };
    }

    private void SnapToCurrentScreenTopCenter(bool animate)
    {
        var wa = GetCurrentMonitorWorkArea(_hwnd);
        double monWidth = Math.Max(320, (wa.Right - wa.Left) / _dpiScale);
        double shellW = _state switch
        {
            IslandState.ExpandedDeck => ExpandedWidth,
            IslandState.CompactPill => PillWidth,
            _ => LineWidth
        };
        double targetLeft = wa.Left / _dpiScale + (monWidth - shellW) * 0.5;
        double targetTop = wa.Top / _dpiScale;
        if (animate)
        {
            AnimateToTargets(shellW, _springH.Target, _springGlass.Target, _springMarginTop.Target, 1.0, true, targetLeft, targetTop);
        }
        else
        {
            _animateWindowPos = false;
            _winLeft = targetLeft;
            _winTop = targetTop;
            Render();
        }
    }

    private void RevealCompactPill()
    {
        if (_state == IslandState.ExpandedDeck) return;
        _hoverRevealTimer.Stop();
        _lyricsEdit.Hide();
        bool wasLine = _state == IslandState.ThinLine;
        _state = IslandState.CompactPill;
        if (wasLine)
        {
            _revealReadyTicks = Environment.TickCount64 + 140;
        }
        UpdatePillVisuals();
        UpdatePeakSamplerTargets();
        UpdateMeterTimerState();
        AnimateToTargets(PillWidth, PillHeight, 1.0, 6.0, bounceImpulse: 1.02);
        EnsureTopmostNoActivate();

        if (!_isPillVolumePeek && !_pillPressTracking && !IsCursorOverShell())
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
        else
        {
            _collapseTimer.Stop();
        }
    }

    private void ExpandToDeck()
    {
        if (!_isVisible)
        {
            _isVisible = true;
            ShowWindow(_hwnd, 8);
        }
        _hoverRevealTimer.Stop();
        _collapseTimer.Stop();
        _pillVolumeHudTimer.Stop();
        _isPillVolumePeek = false;
        _pillVolumeHudText = null;
        _state = IslandState.ExpandedDeck;
        EnsureNoActivateClearedForEdit();
        UpdatePageUiAfterSwitch(animateIndicator: false);
        UpdatePeakSamplerTargets();
        UpdateMeterTimerState();
        UpdateMediaProgressState();
        if (_activePage == IslandPage.Battery)
        {
            RefreshTelemetry(forceBluetoothRefresh: true);
            if (_settings.ShowScreenBrightness) _ = RefreshDisplaysBrightnessAsync();
        }
        double targetH = CalculateExpandedDeckHeight();
        AnimateToTargets(ExpandedWidth, targetH, 1.0, 6.0, bounceImpulse: 1.03);
        EnsureTopmostNoActivate();
    }

    private void ExpandIslandFromWake()
    {
        SnapToCurrentScreenTopCenter(animate: false);
        ExpandToDeck();
    }

    private void CollapseToThinLine()
    {
        _hoverRevealTimer.Stop();
        _collapseTimer.Stop();
        _pillVolumeHudTimer.Stop();
        _isPillVolumePeek = false;
        _pillVolumeHudText = null;
        _pillBoostHudTimer.Stop();
        _pillBoostHudTitle = null;
        _pillBoostHudSub = null;
        _collapseCooldownUntilTicks = Environment.TickCount64 + 450;
        _lyricsEdit.Hide();
        _popupMenu.Hide();
        RestoreNoActivateStyle();
        if (_lyricsEdit.IsVisible)
        {
            _lyricsEdit.Hide();
            RestoreNoActivateStyle();
        }
        _state = IslandState.ThinLine;
        _isCustomizing = false;
        _isPinnedOpen = false;
        _mediaProgressTimer.Stop();
        _telemetryTimer.Stop();
        UpdateThinLineSongVisuals();
        UpdatePeakSamplerTargets();
        UpdateMeterTimerState();
        AnimateToTargets(LineWidth, LineHeight, 0.0, 2.0, bounceImpulse: 0.98);
        TrimIdleWorkingSet(aggressive: false);
    }

    private void SelectPage(IslandPage page)
    {
        if (_isCustomizing) _isCustomizing = false;
        if (_activePage == page)
        {
            Render();
            return;
        }

        _activePage = page;
        _lyricsEdit.Hide();
        _springTabIndex.Target = (int)page;
        UpdatePageUiAfterSwitch(animateIndicator: true);
        UpdateMeterTimerState();
        UpdateMediaProgressState();

        if (page == IslandPage.Battery)
        {
            RefreshTelemetry(forceBluetoothRefresh: true);
            if (_settings.ShowScreenBrightness) _ = RefreshDisplaysBrightnessAsync();
        }

        SpringExpandedHeightToFit();
    }

    private void UpdatePageUiAfterSwitch(bool animateIndicator)
    {
        if (!animateIndicator)
        {
            _springTabIndex.Value = (int)_activePage;
        }
        if (_activePage != IslandPage.Media)
        {
            _lyricsEdit.Hide();
        }
        if (_activePage == IslandPage.Battery)
        {
            _telemetryTimer.Start();
        }
        else
        {
            _telemetryTimer.Stop();
        }
    }

    private void HideToTray()
    {
        _lyricsEdit.Hide();
        _popupMenu.Hide();
        _hoverRevealTimer.Stop();
        _collapseTimer.Stop();
        _meterTimer.Stop();
        _telemetryTimer.Stop();
        _mediaProgressTimer.Stop();
        StopSpringLoop();
        _isPinnedOpen = false;
        _state = IslandState.ThinLine;
        _isVisible = false;
        ShowWindow(_hwnd, 0);
        TrimIdleWorkingSet(aggressive: true);
    }

    private void EnsureNoActivateClearedForEdit()
    {
        if (_hwnd == IntPtr.Zero) return;
        long style = GetWindowLongPtr64(_hwnd, GwlExStyle).ToInt64();
        if ((style & WsExNoActivate) != 0)
        {
            SetWindowLongPtr64(_hwnd, GwlExStyle, new IntPtr(style & ~WsExNoActivate));
        }
        SetForegroundWindow(_hwnd);
    }

    private void RestoreNoActivateStyle()
    {
        if (_hwnd == IntPtr.Zero) return;
        long style = GetWindowLongPtr64(_hwnd, GwlExStyle).ToInt64();
        if ((style & WsExNoActivate) == 0)
        {
            SetWindowLongPtr64(_hwnd, GwlExStyle, new IntPtr(style | WsExNoActivate));
        }
    }

    private void EnsureTopmostNoActivate()
    {
        if (!_isVisible || _hwnd == IntPtr.Zero || DvdScreensaverCoordinator.IsActive) return;
        SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
    }

    private void InstallForegroundHook()
    {
        if (_foregroundHook != IntPtr.Zero) return;
        _winEventDelegate = OnForegroundWindowChanged;
        _foregroundHook = SetWinEventHook(
            EventSystemForeground,
            EventSystemForeground,
            IntPtr.Zero,
            _winEventDelegate,
            0, 0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    private void OnForegroundWindowChanged(
        IntPtr hWinEventHook, uint eventType, IntPtr hwnd, int idObject, int idChild, uint dwEventThread, uint dwmsEventTime)
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            EnsureTopmostNoActivate();
            if (_musicApp != null && (_settings.HideSpotifyToTray || _musicApp.HasAnyTrayIcon))
            {
                _focusSyncTimer.Stop();
                _focusSyncTimer.Start();
            }
        });
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            SnapToCurrentScreenTopCenter(animate: false);
            EnsureTopmostNoActivate();
        });
    }

    private void OnPowerResume()
    {
        Win32AppLoop.BeginInvoke(() =>
        {
            SnapToCurrentScreenTopCenter(animate: false);
            EnsureTopmostNoActivate();
            if (_settings.ShowScreenBrightness)
            {
                _ = RefreshDisplaysBrightnessAsync(restoreSaved: true);
            }
        });
    }

    private void TrimIdleWorkingSet(bool aggressive = false)
    {
        long now = Environment.TickCount64;
        if (!aggressive && now - _lastWorkingSetTrimTicks < 15_000) return;
        _lastWorkingSetTrimTicks = now;
        try
        {
            if (aggressive)
            {
                System.Runtime.GCSettings.LargeObjectHeapCompactionMode = System.Runtime.GCLargeObjectHeapCompactionMode.CompactOnce;
                GC.Collect(2, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            }
            else
            {
                GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
            }
            SetProcessWorkingSetSize(GetCurrentProcess(), new IntPtr(-1), new IntPtr(-1));
        }
        catch { }
    }

    private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmMouseMove:
                HandleMouseMove(hwnd, lParam);
                return IntPtr.Zero;

            case WmMouseLeave:
                _trackingMouseLeave = false;
                _hoverRevealTimer.Stop();
                if (_capturedSlider == null)
                {
                    _hits.HoveredId = null;
                    _isHoveringMediaScrubber = false;
                    if ((_state == IslandState.CompactPill || _state == IslandState.ExpandedDeck)
                        && !_isDragging
                        && !_isPinnedOpen
                        && !_pillPressTracking
                        && !(_state == IslandState.CompactPill && _isPillVolumePeek)
                        && NativePopupMenuWindow.ActivePopup == null
                        && !_lyricsEdit.IsVisible)
                    {
                        _collapseTimer.Stop();
                        _collapseTimer.Start();
                    }
                    Render();
                }
                return IntPtr.Zero;

            case WmLButtonDown:
                HandleLeftButtonDown(hwnd, lParam);
                return IntPtr.Zero;

            case WmLButtonUp:
                HandleLeftButtonUp(lParam);
                return IntPtr.Zero;

            case WmRButtonUp:
                HandleRightButtonUp(lParam);
                return IntPtr.Zero;

            case WmMouseWheel:
                HandleMouseWheel(wParam, lParam, horizontal: false);
                return IntPtr.Zero;

            case WmMouseHWheel:
                HandleMouseWheel(wParam, lParam, horizontal: true);
                return IntPtr.Zero;

            case WmSetCursor:
            {
                bool hand = _hits.FindById(_hits.HoveredId)?.HandCursor == true || _state != IslandState.ExpandedDeck;
                SetCursor(LoadCursorW(IntPtr.Zero, hand ? new IntPtr(32649) : new IntPtr(32512)));
                return new IntPtr(1);
            }

            case WmCtlColorEdit:
                if (_lyricsEdit.Handle != IntPtr.Zero && lParam == _lyricsEdit.Handle)
                {
                    return _lyricsEdit.HandleCtlColorEdit(wParam, ThemeManager.Current);
                }
                break;

            case WmCaptureChanged:
                if (lParam != hwnd)
                {
                    ResetPointerGestures();
                }
                return IntPtr.Zero;

            case WmActivate:
            {
                int active = (int)wParam & 0xFFFF;
                if (active == 0 /* WA_INACTIVE */ && _state == IslandState.ExpandedDeck)
                {
                    if (!_isDragging && !_isPinnedOpen && NativePopupMenuWindow.ActivePopup == null && !_lyricsEdit.IsVisible)
                    {
                        _collapseTimer.Stop();
                        CollapseToThinLine();
                    }
                }
                return IntPtr.Zero;
            }

            case WmDisplayChange:
                SnapToCurrentScreenTopCenter(animate: false);
                EnsureTopmostNoActivate();
                return IntPtr.Zero;

            case WmPowerBroadcast:
            {
                int pbt = (int)wParam;
                if (pbt == PbtApmResumeAutomatic || pbt == PbtApmResumeSuspend)
                {
                    OnPowerResume();
                }
                return new IntPtr(1);
            }

            case WmDpiChanged:
                _dpiScale = Win32AppLoop.GetDpiScale(hwnd);
                SnapToCurrentScreenTopCenter(animate: false);
                Render();
                return IntPtr.Zero;

            case WmDestroy:
                CleanupOnDestroy();
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void HandleMouseMove(IntPtr hwnd, IntPtr lParam)
    {
        if (!_trackingMouseLeave)
        {
            var tme = new TrackMouseEventStruct
            {
                cbSize = (uint)Marshal.SizeOf<TrackMouseEventStruct>(),
                dwFlags = TmeLeave,
                hwndTrack = hwnd
            };
            TrackMouseEvent(ref tme);
            _trackingMouseLeave = true;
        }

        float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
        float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);
        _lastPointerLogicalX = lx;
        _lastPointerLogicalY = ly;

        if (_capturedSlider != null)
        {
            double ratio = ComputeSliderRatio(_capturedSlider.Rect, lx);
            _capturedSliderRatio = ratio;
            _capturedSlider.OnSliderRatio?.Invoke(ratio);
            if (_capturedSlider.Kind == HitTargetKind.Scrubber)
            {
                _scrubPreviewRatio = ratio;
                _scrubPreviewPosition = TimeSpan.FromMilliseconds(_lastMedia.Duration.TotalMilliseconds * ratio);
            }
            Render();
            return;
        }

        if (_isDragging)
        {
            GetCursorPos(out PointStruct pt);
            double dx = (pt.x - _dragStartCursorX) / _dpiScale;
            double dy = (pt.y - _dragStartCursorY) / _dpiScale;
            if (Math.Abs(dx) > 3 || Math.Abs(dy) > 3) _dragMoved = true;
            _winLeft = _dragStartWinLeft + dx;
            _winTop = _dragStartWinTop + dy;
            Render();
            return;
        }

        if (_pillPressTracking)
        {
            if (_pillSwipedInGesture)
            {
                return;
            }
            GetCursorPos(out PointStruct pt);
            double dx = (pt.x - _pillPressX) / _dpiScale;
            if (Math.Abs(dx) > 24)
            {
                _pillSwipedInGesture = true;
                _pillDragOffsetX = 0f;
                CyclePage(dx < 0 ? 1 : -1);
                return;
            }
            float clamped = Math.Clamp((float)dx, -22f, 22f);
            if (Math.Abs(clamped - _pillDragOffsetX) >= 1f)
            {
                _pillDragOffsetX = clamped;
                Render();
            }
            return;
        }

        if (_state == IslandState.ThinLine)
        {
            _collapseTimer.Stop();
            bool inBar = lx >= ShadowPadX
                         && lx <= ShadowPadX + LineWidth
                         && ly >= ShadowPadTop
                         && ly <= ShadowPadTop + LineHeight;
            if (!inBar || Environment.TickCount64 < _collapseCooldownUntilTicks)
            {
                _hoverRevealTimer.Stop();
                return;
            }
            if (!_hoverRevealTimer.IsEnabled)
            {
                _hoverRevealTimer.Start();
            }
            return;
        }

        if (_state == IslandState.CompactPill || _state == IslandState.ExpandedDeck)
        {
            _collapseTimer.Stop();
        }

        var hit = _hits.HitTest(lx, ly);
        string? nextHover = hit?.Id;
        bool wasScrubHover = _isHoveringMediaScrubber;
        _isHoveringMediaScrubber = hit?.Kind == HitTargetKind.Scrubber;
        if (_isHoveringMediaScrubber && _mediaScrubberRect.Width > 1)
        {
            _scrubPreviewRatio = ComputeSliderRatio(_mediaScrubberRect, lx);
            _scrubPreviewPosition = TimeSpan.FromMilliseconds(_lastMedia.Duration.TotalMilliseconds * _scrubPreviewRatio);
        }

        if (!string.Equals(_hits.HoveredId, nextHover, StringComparison.Ordinal) || wasScrubHover != _isHoveringMediaScrubber)
        {
            _hits.HoveredId = nextHover;
            Render();
        }
    }

    private void HandleLeftButtonDown(IntPtr hwnd, IntPtr lParam)
    {
        float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
        float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);

        if (_state == IslandState.ThinLine)
        {
            RevealCompactPill();
            return;
        }

        if (_state == IslandState.CompactPill)
        {
            _pillPressTracking = true;
            _pillSwipedInGesture = false;
            _pillDragOffsetX = 0f;
            GetCursorPos(out PointStruct pt);
            _pillPressStartX = pt.x;
            _pillPressStartY = pt.y;
            _pillPressX = pt.x;
            _pillPressY = pt.y;
            SetCapture(hwnd);
            return;
        }

        var hit = _hits.HitTest(lx, ly);
        if (hit != null && (hit.Kind == HitTargetKind.Slider || hit.Kind == HitTargetKind.Scrubber))
        {
            _capturedSlider = hit;
            _hits.ActiveSliderId = hit.Id;
            if (hit.Kind == HitTargetKind.Scrubber) _isScrubbingMedia = true;
            double ratio = ComputeSliderRatio(hit.Rect, lx);
            _capturedSliderRatio = ratio;
            hit.OnSliderRatio?.Invoke(ratio);
            SetCapture(hwnd);
            Render();
            return;
        }

        if (hit == null || hit.Kind == HitTargetKind.HeaderDrag)
        {
            // Begin dragging the dock by header or chrome
            if (ly <= ShadowPadTop + 56f)
            {
                _isDragging = true;
                _dragMoved = false;
                GetCursorPos(out PointStruct pt);
                _dragStartCursorX = pt.x;
                _dragStartCursorY = pt.y;
                _dragStartWinLeft = _winLeft;
                _dragStartWinTop = _winTop;
                SetCapture(hwnd);
            }
            else if (_state == IslandState.ExpandedDeck && _activePage != IslandPage.Media)
            {
                _swipeTrackingDeck = true;
                GetCursorPos(out PointStruct pt);
                _dragStartCursorX = pt.x;
                _dragStartCursorY = pt.y;
                SetCapture(hwnd);
            }
        }
    }

    private void HandleLeftButtonUp(IntPtr lParam)
    {
        float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
        float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);

        if (_capturedSlider != null)
        {
            var finished = _capturedSlider;
            _capturedSlider = null;
            _hits.ActiveSliderId = null;
            ReleaseCapture();
            double ratio = ComputeSliderRatio(finished.Rect, lx);
            finished.OnSliderRatio?.Invoke(ratio);
            finished.OnSliderCommit?.Invoke(ratio);
            _isScrubbingMedia = false;
            Render();
            return;
        }

        if (_isDragging)
        {
            _isDragging = false;
            ReleaseCapture();
            if (!_dragMoved)
            {
                var hit = _hits.HitTest(lx, ly);
                hit?.OnClick?.Invoke();
            }
            return;
        }

        if (_swipeTrackingDeck)
        {
            _swipeTrackingDeck = false;
            ReleaseCapture();
            GetCursorPos(out PointStruct pt);
            double dx = (pt.x - _dragStartCursorX) / _dpiScale;
            double dy = (pt.y - _dragStartCursorY) / _dpiScale;
            if (Math.Abs(dx) > 48)
            {
                int dir = dx < 0 ? 1 : -1;
                CyclePage(dir);
                return;
            }
            if (Math.Abs(dx) > 6 || Math.Abs(dy) > 6)
            {
                return;
            }
        }

        if (_pillPressTracking)
        {
            GetCursorPos(out PointStruct pt);
            double totalDx = (pt.x - _pillPressStartX) / _dpiScale;
            double totalDy = (pt.y - _pillPressStartY) / _dpiScale;
            bool swiped = _pillSwipedInGesture;
            _pillPressTracking = false;
            _pillSwipedInGesture = false;
            _pillDragOffsetX = 0f;
            ReleaseCapture();
            if (swiped || Math.Abs(totalDx) > 6 || Math.Abs(totalDy) > 6)
            {
                Render();
                return;
            }
            var pillHit = _hits.HitTest(lx, ly);
            if (pillHit?.OnClick != null)
            {
                pillHit.OnClick();
            }
            else if (Environment.TickCount64 >= _revealReadyTicks)
            {
                ExpandToDeck();
            }
            return;
        }

        if (_state == IslandState.CompactPill)
        {
            var hit = _hits.HitTest(lx, ly);
            if (hit?.OnClick != null)
            {
                hit.OnClick();
            }
            else if (Environment.TickCount64 >= _revealReadyTicks)
            {
                ExpandToDeck();
            }
            return;
        }

        if (_state == IslandState.ExpandedDeck)
        {
            var hit = _hits.HitTest(lx, ly);
            if (hit?.OnClick != null)
            {
                hit.OnClick();
            }
            else if (_lyricsEdit.IsVisible && !_lyricsSearchBarRect.Contains(lx, ly))
            {
                _lyricsEdit.Hide();
                Render();
            }
        }
    }

    private void ResetPointerGestures()
    {
        bool needsRender = Math.Abs(_pillDragOffsetX) > 0.01f || _capturedSlider != null;
        _isDragging = false;
        _dragMoved = false;
        _swipeTrackingDeck = false;
        _pillPressTracking = false;
        _pillSwipedInGesture = false;
        _pillDragOffsetX = 0f;
        _capturedSlider = null;
        _hits.ActiveSliderId = null;
        _isScrubbingMedia = false;
        if (needsRender)
        {
            Render();
        }
    }

    private void HandleRightButtonUp(IntPtr lParam)
    {
        GetCursorPos(out PointStruct pt);
        var items = new List<PopupMenuItem?>
        {
            new(_state == IslandState.ExpandedDeck ? "Collapse Dock" : "Expand Dock", () =>
            {
                if (_state == IslandState.ExpandedDeck) CollapseToThinLine();
                else ExpandToDeck();
            }),
            new(_isPinnedOpen ? "Unpin Dock Open" : "Keep Dock Pinned", () =>
            {
                _isPinnedOpen = !_isPinnedOpen;
                if (_isPinnedOpen && _state != IslandState.ExpandedDeck) ExpandToDeck();
                Render();
            }),
            null,
            new("Switch to AUX", () => _ = ActivateAuxAsync()),
            new("Switch to Bluetooth", () => _ = ActivateBluetoothAsync()),
            new("Switch to Speakers", ActivateSpeakers),
            new("DVD Sleep", StartDvdScreensaver),
            null,
            new("Exit AuxHop", () => Win32AppLoop.Shutdown(0))
        };
        _popupMenu.Show(pt.x, pt.y, items, minWidth: 190);
    }

    private void HandleMouseWheel(IntPtr wParam, IntPtr lParam, bool horizontal)
    {
        int delta = unchecked((short)(((long)wParam >> 16) & 0xFFFF));
        if (delta == 0) return;

        if (horizontal)
        {
            long now = Environment.TickCount64;
            if (now - _lastWheelSwipeTicks < 220) return;
            _lastWheelSwipeTicks = now;
            if (_state == IslandState.ExpandedDeck && !_isCustomizing)
            {
                CyclePage(delta > 0 ? 1 : -1);
            }
            return;
        }

        if (_state == IslandState.CompactPill)
        {
            long now = Environment.TickCount64;
            if (now - _lastWheelSwipeTicks < 110) return;
            _lastWheelSwipeTicks = now;
            CyclePage(delta < 0 ? 1 : -1);
            return;
        }

        if (_state != IslandState.ExpandedDeck) return;

        if (_isCustomizing && _customizeMaxScroll > 1f && _customizeViewportRect.Contains(_lastPointerLogicalX, _lastPointerLogicalY))
        {
            _customizeScrollOffset = Math.Clamp(_customizeScrollOffset - delta * 0.25f, 0f, _customizeMaxScroll);
            Render();
            return;
        }

        if (_activePage == IslandPage.Media && _lyricsOpen && _lyricsMaxScroll > 1f && _lyricsViewportRect.Contains(_lastPointerLogicalX, _lastPointerLogicalY))
        {
            _lyricsScrollOffset = Math.Clamp(_lyricsScrollOffset - delta * 0.25f, 0f, _lyricsMaxScroll);
            Render();
            return;
        }

        if (_activePage == IslandPage.Audio && _activeAudioSubTab == AudioSubTab.Apps && _appsMaxScroll > 1f && _appsViewportRect.Contains(_lastPointerLogicalX, _lastPointerLogicalY))
        {
            _appsScrollOffset = Math.Clamp(_appsScrollOffset - delta * 0.25f, 0f, _appsMaxScroll);
            Render();
            return;
        }

        if (_activePage == IslandPage.Battery && _settings.ShowScreenBrightness && _displaysMaxScroll > 1f && _displaysViewportRect.Contains(_lastPointerLogicalX, _lastPointerLogicalY))
        {
            _displaysScrollOffset = Math.Clamp(_displaysScrollOffset - delta * 0.25f, 0f, _displaysMaxScroll);
            Render();
            return;
        }

        if (!_isCustomizing)
        {
            long now = Environment.TickCount64;
            if (now - _lastWheelSwipeTicks < 110) return;
            _lastWheelSwipeTicks = now;
            CyclePage(delta < 0 ? 1 : -1);
        }
    }

    private void CyclePage(int dir)
    {
        var enabled = new List<IslandPage> { IslandPage.Audio };
        if (_settings.ShowMediaPlayer) enabled.Add(IslandPage.Media);
        if (_settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries || _settings.ShowSystemStats || _settings.ShowScreenBrightness)
            enabled.Add(IslandPage.Battery);

        if (enabled.Count <= 1) return;
        int cur = enabled.IndexOf(_activePage);
        if (cur < 0) cur = 0;
        int next = (cur + dir + enabled.Count) % enabled.Count;
        if (_state == IslandState.CompactPill)
        {
            _pillOutgoingPage = _activePage;
            _springPillSlide.Value = dir >= 0 ? 1.0 : -1.0;
            _springPillSlide.Target = 0.0;
            StartSpringLoop();
        }
        SelectPage(enabled[next]);
        if (_state == IslandState.CompactPill)
        {
            Render();
        }
    }

    private static double ComputeSliderRatio(UiRect rect, float lx)
    {
        if (rect.Width <= 1f) return 0.0;
        return Math.Clamp((lx - rect.X) / rect.Width, 0.0, 1.0);
    }

    private void CleanupOnDestroy()
    {
        if (_foregroundHook != IntPtr.Zero)
        {
            UnhookWinEvent(_foregroundHook);
            _foregroundHook = IntPtr.Zero;
        }
        _winEventDelegate = null;
        StopSpringLoop();
        _meterTimer.Stop();
        _collapseTimer.Stop();
        _refreshDebounceTimer.Stop();
        _telemetryTimer.Stop();
        _mediaProgressTimer.Stop();
        _pillVolumeHudTimer.Stop();
        _pillBoostHudTimer.Stop();
        _brightnessSaveDebounceTimer.Stop();
        _focusSyncTimer.Stop();
        FlushPendingBrightnessSave();
        DvdScreensaverCoordinator.WakeAll();
        _lyricsEdit.Dispose();
        _popupMenu.Dispose();
        _trayIcon?.Dispose();
        _trayIcon = null;
        _musicApp?.Dispose();
        _lyricsCts?.Cancel();
        _lyrics?.Dispose();
        _updater?.Dispose();
        _brightness.Dispose();
        _media.Dispose();
        _peakSampler.OutputAudioActivityChanged -= OnOutputAudioActivityChanged;
        _peakSampler.Dispose();
        _mirror.Dispose();
        _router.AudioStateChanged -= OnAudioStateChanged;
        _router.EndpointVolumeChanged -= OnEndpointVolumeChanged;
        _appRouter.Dispose();
        _router.Dispose();
        _surface.Dispose();
        InstanceMap.Unregister(_hwnd);
        _hwnd = IntPtr.Zero;
    }

    public void RenderAllStatesToPngs(string outDir)
    {
        System.IO.Directory.CreateDirectory(outDir);
        void Capture(string name, IslandState st, IslandPage pg, AudioSubTab sub, bool cust, double w, double? h = null)
        {
            _isVisible = true;
            _isCustomizing = cust;
            _state = st;
            _activePage = pg;
            _activeAudioSubTab = sub;
            _springTabIndex.Value = (int)pg;
            _springSubTabIndex.Value = (int)sub;
            _springW.Value = w;
            _springH.Value = h ?? (st == IslandState.ExpandedDeck ? CalculateExpandedDeckHeight() : (st == IslandState.CompactPill ? PillHeight : LineHeight));
            _springGlass.Value = st == IslandState.ThinLine ? 0.0 : 1.0;
            if (pg == IslandPage.Battery) RefreshTelemetry(true);
            Render();
            _surface.SavePng(System.IO.Path.Combine(outDir, name + ".png"));
        }

        Capture("01_ThinLine", IslandState.ThinLine, IslandPage.Audio, AudioSubTab.Outputs, false, LineWidth);
        bool prevActive = _thinLineAudioActive;
        double prevSmooth = _smoothedOutLevel;
        double[] prevEq = [_eq1, _eq2, _eq3, _eq4, _eq5];
        _thinLineAudioActive = true;
        _smoothedOutLevel = 0.74;
        _eq1 = 0.42; _eq2 = 0.82; _eq3 = 1.0; _eq4 = 0.76; _eq5 = 0.46;
        Capture("01b_ThinLineActive", IslandState.ThinLine, IslandPage.Audio, AudioSubTab.Outputs, false, LineWidth);
        _thinLineAudioActive = prevActive;
        _smoothedOutLevel = prevSmooth;
        _eq1 = prevEq[0]; _eq2 = prevEq[1]; _eq3 = prevEq[2]; _eq4 = prevEq[3]; _eq5 = prevEq[4];
        Capture("02_CompactPill", IslandState.CompactPill, IslandPage.Audio, AudioSubTab.Outputs, false, PillWidth);
        Capture("02b_CompactPillPower", IslandState.CompactPill, IslandPage.Battery, AudioSubTab.Outputs, false, PillWidth);
        Capture("03_AudioOutputs", IslandState.ExpandedDeck, IslandPage.Audio, AudioSubTab.Outputs, false, ExpandedWidth);
        Capture("04_AudioMics", IslandState.ExpandedDeck, IslandPage.Audio, AudioSubTab.Mics, false, ExpandedWidth);
        Capture("05_MediaLyrics", IslandState.ExpandedDeck, IslandPage.Media, AudioSubTab.Outputs, false, ExpandedWidth);
        Capture("06_PowerBrightness", IslandState.ExpandedDeck, IslandPage.Battery, AudioSubTab.Outputs, false, ExpandedWidth);
        Capture("07_Customize", IslandState.ExpandedDeck, IslandPage.Audio, AudioSubTab.Outputs, true, ExpandedWidth);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
        }
    }

    private bool IsCursorInsideThinLineBar()
    {
        if (_hwnd == IntPtr.Zero || !_isVisible) return false;
        GetCursorPos(out PointStruct pt);
        double lx = pt.x / _dpiScale - _winLeft;
        double ly = pt.y / _dpiScale - _winTop;
        return lx >= 0 && lx <= LineWidth && ly >= 0 && ly <= LineHeight;
    }

    private bool IsCursorOverShell()
    {
        if (_hwnd == IntPtr.Zero || !_isVisible) return false;
        GetCursorPos(out PointStruct pt);
        double lx = pt.x / _dpiScale - _winLeft;
        double ly = pt.y / _dpiScale - _winTop;
        double w = Math.Max(40.0, _springW.Target);
        double h = Math.Max(14.0, _springH.Target);
        return lx >= -4 && lx <= w + 4 && ly >= -4 && ly <= h + 4;
    }

    private NativeRect GetCurrentMonitorWorkArea(IntPtr hwnd)
    {
        IntPtr hMon = hwnd != IntPtr.Zero
            ? MonitorFromWindow(hwnd, MonitorDefaultToNearest)
            : IntPtr.Zero;
        if (hMon != IntPtr.Zero)
        {
            var mi = new NativeMonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
            if (GetMonitorInfoW(hMon, ref mi))
            {
                return mi.rcMonitor;
            }
        }
        return new NativeRect { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (InstanceMap.TryGet(hwnd, out IslandWindow? inst) && inst != null)
        {
            return inst._wndProc(hwnd, msg, wParam, lParam);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EnsureClassRegistered()
    {
        if (_className != null) return;
        _className = "AuxHop_IslandWin_" + Environment.ProcessId;
        var wc = new Win32AppLoop.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<Win32AppLoop.WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProcRef),
            hInstance = Win32AppLoop.GetModuleHandleW(null),
            lpszClassName = _className
        };
        Win32AppLoop.RegisterClassExW(ref wc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PointStruct { public int x, y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventStruct
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeMonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventStruct lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(uint eventMin, uint eventMax, IntPtr hmodWinEventProc, WinEventDelegate lpfnWinEventProc, uint idProcess, uint idThread, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll")]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);
}
