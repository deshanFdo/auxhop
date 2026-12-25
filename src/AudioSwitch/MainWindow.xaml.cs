using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Threading;
using AudioSwitch.AudioCore;

namespace AudioSwitch;

public partial class MainWindow : Window
{
    private enum IslandState
    {
        ThinLine,
        CompactPill,
        ExpandedDeck
    }

    private enum IslandPage
    {
        Audio = 0,
        Media = 1,
        Battery = 2
    }

    private const double LineWidth = 156;
    private const double LineHeight = 14;
    private const double PillWidth = 282;
    private const double PillHeight = 40;
    private const double ExpandedWidth = 348;
    internal const double ExpandedStripHorizontalChrome = 30.0;

    private readonly AudioRouterService _router = new();
    private readonly AudioMirrorService _mirror = new();
    private readonly BackgroundPeakSampler _peakSampler = new();
    private readonly SystemStatusService _telemetry = new();
    private readonly DisplayBrightnessService _brightness = new();
    private readonly MediaPlayerService _media = new();
    private IslandSettings _settings = new();
    private bool _isCustomizing;
    private IslandPage _activePage = IslandPage.Audio;
    private Point _pillPressPoint;
    private bool _pillPressTracking;
    private bool _swipeTrackingDeck;
    private bool _swipeDragMoved;
    private long _lastWheelSwipeTicks;
    private long _lastWorkingSetTrimTicks;

    private readonly DispatcherTimer _meterTimer = new();
    private readonly DispatcherTimer _collapseTimer = new();
    private readonly DispatcherTimer _refreshDebounceTimer = new();
    private readonly DispatcherTimer _telemetryTimer = new();
    private readonly DispatcherTimer _mediaProgressTimer = new();
    private readonly DispatcherTimer _pillVolumeHudTimer = new();
    private readonly DispatcherTimer _brightnessSaveDebounceTimer = new();
    private readonly DispatcherTimer _focusSyncTimer = new();
    private static readonly SolidColorBrush PillHitSurfaceBrush = CreateFrozenBrush(Color.FromArgb(0x02, 0, 0, 0));
    private Color? _cachedHeaderAccent;
    private SolidColorBrush? _cachedHeaderBrush;
    private double _lastEqBar1Y = -1;
    private double _lastEqBar2Y = -1;
    private double _lastEqBar3Y = -1;
    private double _lastAuxMeterX = -1;
    private double _lastBtMeterX = -1;
    private double _lastMicMeterX = -1;
    private string _lastMicDbText = string.Empty;

    private static SolidColorBrush CreateFrozenBrush(Color color)
    {
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
    private bool _hasPendingBrightnessSave;
    private bool _hasRestoredBrightnessOnBoot;
    private NativeTrayIcon? _trayIcon;

    private sealed class BtRingItem
    {
        public required string Name { get; init; }
        public required double Percent { get; init; }
        public required string PercentText { get; init; }
    }

    private sealed class DisplayBrightnessRow : System.ComponentModel.INotifyPropertyChanged
    {
        private int _brightnessPercent;
        private string _percentText = "0%";

        public required string Id { get; init; }
        public required string Name { get; init; }
        public required string KindLabel { get; init; }
        public required bool IsSupported { get; init; }
        public string? UnsupportedReason { get; init; }

        public Visibility SliderVisibility => IsSupported ? Visibility.Visible : Visibility.Collapsed;
        public Visibility UnsupportedVisibility => IsSupported ? Visibility.Collapsed : Visibility.Visible;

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

    private readonly System.Runtime.CompilerServices.ConditionalWeakTable<Slider, object> _attachedDisplaySliders = new();
    private List<DisplayBrightnessRow> _displayRows = new();
    private bool _displayRefreshInFlight;
    private bool _isUpdatingDisplaySliders;

    private MediaSessionSnapshot _lastMedia = new(false, string.Empty, string.Empty, string.Empty, false, null, TimeSpan.Zero, TimeSpan.Zero, DateTimeOffset.MinValue, 1.0);
    private bool _telemetryRefreshInFlight;
    private bool _isScrubbingMedia;
    private bool _isHoveringMediaScrubber;
    private TimeSpan _scrubPreviewPosition;
    private double _scrubPreviewRatio;
    private Color _currentAudioAccent = ThemeManager.Current.AccentColor;
    private string _lastRouteIcon = "AUX";
    private string _lastRouteLabel = "AUX";
    private string? _pillVolumeHudText;
    private bool _isPillVolumePeek;

    private const int GwlExStyle = -20;
    private const int WsExToolWindow = 0x00000080;
    private const uint SwpNoSize = 0x0001;
    private const uint SwpNoMove = 0x0002;
    private const uint SwpNoActivate = 0x0010;
    private const uint EventSystemForeground = 0x0003;
    private const uint WinEventOutOfContext = 0x0000;
    private const uint WinEventSkipOwnProcess = 0x0002;
    private const int WmSysCommand = 0x0112;
    private const int ScMinimize = 0xF020;
    private const int WmDisplayChange = 0x007E;
    private const int WmDpiChanged = 0x02E0;
    private static readonly IntPtr HwndTopmost = new(-1);

    private delegate void WinEventDelegate(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern IntPtr GetWindowLongPtr64(IntPtr hWnd, int nIndex);

    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")]
    private static extern IntPtr SetWindowLongPtr64(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetWinEventHook(
        uint eventMin,
        uint eventMax,
        IntPtr hmodWinEventProc,
        WinEventDelegate lpfnWinEventProc,
        uint idProcess,
        uint idThread,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern bool UnhookWinEvent(IntPtr hWinEventHook);

    private const uint MonitorDefaultToNearest = 2;

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromWindow(IntPtr hwnd, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    [DllImport("kernel32.dll")]
    private static extern IntPtr GetCurrentProcess();

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessWorkingSetSize(IntPtr hProcess, IntPtr dwMinimumWorkingSetSize, IntPtr dwMaximumWorkingSetSize);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NativeMonitorInfo
    {
        public uint cbSize;
        public NativeRect rcMonitor;
        public NativeRect rcWork;
        public uint dwFlags;
    }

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

    private SpringValue _springW = new() { Value = LineWidth, Target = LineWidth };
    private SpringValue _springH = new() { Value = LineHeight, Target = LineHeight };
    private SpringValue _springGlass = new() { Value = 0, Target = 0 };
    private SpringValue _springMarginTop = new() { Value = 2, Target = 2 };
    private SpringValue _springBounce = new() { Value = 1.0, Target = 1.0 };
    private SpringValue _springWinLeft;
    private SpringValue _springWinTop;
    private bool _animateWindowPos;
    private bool _springLoopHooked;
    private long _lastRenderTicks;

    private sealed class MultiOutputOption
    {
        public required string Id { get; init; }
        public required AudioCategory Category { get; init; }
        public required string ShortLabel { get; init; }
        public required string DisplayLabel { get; init; }
        public bool IsCheckable { get; init; }
        public bool IsChecked { get; set; }
        public bool IsMuted { get; init; }
        public System.Windows.Media.Brush TextBrush { get; init; } = System.Windows.Media.Brushes.White;
    }

    private readonly HashSet<string> _multiSelectedIds = new(StringComparer.OrdinalIgnoreCase);
    private List<MultiOutputOption> _multiOptions = new();
    private int _btWiredDelayMs = 170;
    private int _wiredDelayMs = 0;
    private bool _mirrorHasBtAndWired;

    private IslandState _state = IslandState.ThinLine;
    private bool _isUpdatingUi;
    private bool _isPinnedOpen;
    private enum AudioSubTab
    {
        Outputs = 0,
        Mics = 1,
        Apps = 2
    }

    private readonly AppAudioRouterService _appRouter = new();
    private MusicAppControllerService? _musicApp;
    private bool _isLaunchingMusicApp;
    private AudioSubTab _activeAudioSubTab = AudioSubTab.Outputs;
    private bool _isAppRouteComboOpen;
    private IntPtr _hwnd;
    private HwndSource? _hwndSource;
    private IntPtr _foregroundHook;
    private WinEventDelegate? _winEventDelegate;
    private bool _isDragging;
    private bool _beaconRunning;

    // Output (Render) state
    private AudioEndpointInfo? _auxEndpoint;
    private AudioEndpointInfo? _speakersEndpoint;
    private AudioEndpointInfo? _selectedBtEndpoint;
    private List<AudioEndpointInfo> _btEndpoints = new();
    private string? _preferredBtId;

    // Mic (Capture) state
    private AudioEndpointInfo? _auxMicEndpoint;
    private AudioEndpointInfo? _builtInMicEndpoint;
    private AudioEndpointInfo? _selectedBtMicEndpoint;
    private List<AudioEndpointInfo> _btMicEndpoints = new();
    private string? _preferredBtMicId;
    private AudioEndpointInfo? _selectedOtherMicEndpoint;
    private List<AudioEndpointInfo> _otherMicEndpoints = new();
    private string? _preferredOtherMicId;

    private readonly bool _expandOnLaunch;
    // Smoothed meter values
    private double _smoothedOutLevel;
    private double _smoothedActiveMic;

    public MainWindow(bool expandOnLaunch = false)
    {
        _expandOnLaunch = expandOnLaunch;
        InitializeComponent();
        _router.AudioStateChanged += OnAudioStateChanged;
        _router.EndpointVolumeChanged += OnEndpointVolumeChanged;
        _peakSampler.OutputAudioActivityChanged += OnOutputAudioActivityChanged;

        _meterTimer.Interval = TimeSpan.FromMilliseconds(33);
        _meterTimer.Tick += MeterTimer_Tick;

        _focusSyncTimer.Interval = TimeSpan.FromMilliseconds(250);
        _focusSyncTimer.Tick += (_, _) =>
        {
            _focusSyncTimer.Stop();
            if (_settings.HideSpotifyToTray || _musicApp?.HasAnyTrayIcon == true)
            {
                _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
            }
        };

        _collapseTimer.Interval = TimeSpan.FromMilliseconds(240);
        _collapseTimer.Tick += (_, _) =>
        {
            _collapseTimer.Stop();
            if (!ShouldStayVisible())
            {
                CollapseToThinLine();
            }
        };

        _refreshDebounceTimer.Interval = TimeSpan.FromMilliseconds(55);
        _refreshDebounceTimer.Tick += (_, _) =>
        {
            _refreshDebounceTimer.Stop();
            RefreshDevices();
        };

        _telemetryTimer.Interval = TimeSpan.FromSeconds(2);
        _telemetryTimer.Tick += (_, _) => _ = RefreshTelemetryAsync();

        _mediaProgressTimer.Interval = TimeSpan.FromMilliseconds(500);
        _mediaProgressTimer.Tick += (_, _) => UpdateMediaProgressVisuals();

        _pillVolumeHudTimer.Interval = TimeSpan.FromMilliseconds(1450);
        _pillVolumeHudTimer.Tick += (_, _) => ClearPillVolumeHud(collapseIfPeek: true);

        _brightnessSaveDebounceTimer.Interval = TimeSpan.FromMilliseconds(350);
        _brightnessSaveDebounceTimer.Tick += (_, _) => FlushPendingBrightnessSave();

        foreach (var slider in new[]
        {
            AuxVolumeSlider, BtVolumeSlider, SpeakersVolumeSlider,
            AuxMicSlider, BtMicSlider, BuiltInMicSlider, SyncDelaySlider
        })
        {
            AttachContinuousDragSlider(slider);
        }

        _musicApp = new MusicAppControllerService(
            Dispatcher,
            () => HandlePlayPauseOrLaunchAsync(),
            () => _media.NextPreferredAsync(_settings.UseYouTubeMusicDefault),
            () => _media.PreviousPreferredAsync(_settings.UseYouTubeMusicDefault));
        _media.IsYouTubeMusicRunningCheck = () => _musicApp?.IsAppRunning(MusicAppKind.YouTubeMusic) == true;

        _media.MediaUpdated += snap => Dispatcher.BeginInvoke(() => UpdateMediaUi(snap));

        Loaded += async (_, _) =>
        {
            _settings = IslandSettings.Load();
            ApplyThemeFromSettings(save: false, refreshUi: false);
            SyncCheckboxesFromSettings();
            ApplySettingsToUi();
            PositionTopCenter();
            SetupTrayIcon();
            RefreshDevices();
            // Keep meters, telemetry, & beacon animations stopped while resting as ThinLine (0% idle CPU)
            AnimateInitialLineEntrance();
            _media.SetPreferredProvider(_settings.UseYouTubeMusicDefault);
            await _media.InitializeAsync();
            _media.SetPreferredProvider(_settings.UseYouTubeMusicDefault);
            _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
            SyncCustomizeUpdateCard();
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
                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (_state == IslandState.ThinLine)
                        {
                            TrimIdleWorkingSet(aggressive: true);
                        }
                    });
                });
            }
        };

        Deactivated += (_, _) =>
        {
            if (_isDragging || _isPinnedOpen) return;
            if (BtDeviceSelector.IsDropDownOpen || BtMicSelector.IsDropDownOpen || OtherMicSelector.IsDropDownOpen || _isAppRouteComboOpen) return;
            _collapseTimer.Stop();
            CollapseToThinLine();
        };

        StateChanged += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
            {
                WindowState = WindowState.Normal;
                EnsureTopmostNoActivate();
            }
        };

        Microsoft.Win32.SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        Microsoft.Win32.SystemEvents.PowerModeChanged += OnPowerModeChanged;

        Closed += (_, _) =>
        {
            Microsoft.Win32.SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
            Microsoft.Win32.SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            if (_foregroundHook != IntPtr.Zero)
            {
                UnhookWinEvent(_foregroundHook);
                _foregroundHook = IntPtr.Zero;
            }
            _winEventDelegate = null;
            _hwndSource?.RemoveHook(WndProc);
            _hwndSource = null;
            StopSpringLoop();
            _meterTimer.Stop();
            _collapseTimer.Stop();
            _refreshDebounceTimer.Stop();
            _telemetryTimer.Stop();
            _mediaProgressTimer.Stop();
            _pillVolumeHudTimer.Stop();
            FlushPendingBrightnessSave();
            DvdScreensaverCoordinator.WakeAll();
            if (_trayIcon != null)
            {
                _trayIcon.Visible = false;
                _trayIcon.Dispose();
                _trayIcon = null;
            }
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
            _appRouter.Dispose();
            _router.Dispose();
        };
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            _hwnd = hwnd;
            long style = GetWindowLongPtr64(hwnd, GwlExStyle).ToInt64();
            SetWindowLongPtr64(hwnd, GwlExStyle, new IntPtr(style | WsExToolWindow));

            _hwndSource = HwndSource.FromHwnd(hwnd);
            _hwndSource?.AddHook(WndProc);
            InstallForegroundHook();
            EnsureTopmostNoActivate();
        }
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
            0,
            0,
            WinEventOutOfContext | WinEventSkipOwnProcess);
    }

    private void OnForegroundWindowChanged(
        IntPtr hWinEventHook,
        uint eventType,
        IntPtr hwnd,
        int idObject,
        int idChild,
        uint dwEventThread,
        uint dwmsEventTime)
    {
        // Re-assert HWND_TOPMOST without stealing focus and debounce hidden-tray music app syncing.
        Dispatcher.BeginInvoke(() =>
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
        Dispatcher.BeginInvoke(() =>
        {
            SnapToCurrentScreenTopCenter(animate: false);
            EnsureTopmostNoActivate();
        });
    }

    private void OnPowerModeChanged(object? sender, Microsoft.Win32.PowerModeChangedEventArgs e)
    {
        if (e.Mode == Microsoft.Win32.PowerModes.Resume)
        {
            Dispatcher.BeginInvoke(() =>
            {
                SnapToCurrentScreenTopCenter(animate: false);
                EnsureTopmostNoActivate();
                if (_settings.ShowScreenBrightness)
                {
                    _ = RefreshDisplaysBrightnessAsync(restoreSaved: true);
                }
            });
        }
    }

    private void EnsureTopmostNoActivate()
    {
        if (!IsVisible || DvdScreensaverCoordinator.IsActive) return;
        if (WindowState == WindowState.Minimized)
        {
            WindowState = WindowState.Normal;
        }
        Topmost = true;
        if (_hwnd != IntPtr.Zero)
        {
            SetWindowPos(_hwnd, HwndTopmost, 0, 0, 0, 0, SwpNoMove | SwpNoSize | SwpNoActivate);
        }
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmSysCommand && (wParam.ToInt64() & 0xFFF0) == ScMinimize)
        {
            handled = true;
            Dispatcher.BeginInvoke(EnsureTopmostNoActivate);
            return IntPtr.Zero;
        }

        if (msg == WmDisplayChange || msg == WmDpiChanged)
        {
            Dispatcher.BeginInvoke(() =>
            {
                SnapToCurrentScreenTopCenter(animate: false);
                EnsureTopmostNoActivate();
                if (msg == WmDisplayChange && _settings.ShowScreenBrightness)
                {
                    _ = RefreshDisplaysBrightnessAsync(restoreSaved: true);
                }
            });
        }

        return IntPtr.Zero;
    }

    private void SetupTrayIcon()
    {
        IntPtr hIcon = IntPtr.Zero;
        try
        {
            var res = System.Windows.Application.GetResourceStream(new Uri("pack://application:,,,/Assets/AuxHop.ico"));
            if (res?.Stream != null)
            {
                using (res.Stream)
                {
                    hIcon = NativeTrayIcon.CreateIconFromIcoStream(res.Stream);
                }
            }
        }
        catch
        {
            // Fallback below
        }

        TrayMenuEntry?[] entries =
        [
            new("Open Audio Island", () => Dispatcher.Invoke(ExpandIslandFromWake)),
            new("Quick Swap (AUX <-> Bluetooth)", () => Dispatcher.Invoke(() => SwapButton_Click(this, new RoutedEventArgs()))),
            new("Sleep Screen (DVD)", () => Dispatcher.Invoke(LaunchDvdSleepMode)),
            null,
            new("Collapse to Top Line", () => Dispatcher.Invoke(CollapseToThinLine)),
            new("Recenter at Top", () => Dispatcher.Invoke(PositionTopCenter)),
            null,
            new("Uninstall AuxHop...", () => _ = Dispatcher.InvokeAsync(UninstallFromTrayAsync)),
            new("Exit AuxHop", () => Dispatcher.Invoke(Close))
        ];

        _trayIcon = new NativeTrayIcon(
            hIcon,
            ownsIcon: hIcon != IntPtr.Zero,
            tooltip: "AuxHop",
            menuEntries: entries,
            onLeftClick: () => Dispatcher.Invoke(() =>
            {
                if (_state == IslandState.ExpandedDeck)
                {
                    CollapseToThinLine();
                }
                else
                {
                    ExpandIslandFromWake();
                }
            }))
        {
            Visible = true
        };
    }



    public void ExpandIslandFromWake()
    {
        Topmost = true;
        ExpandToDeck();
    }

    private void PositionTopCenter()
    {
        _animateWindowPos = false;
        var workArea = SystemParameters.WorkArea;
        if (workArea.Width > 0 && !double.IsNaN(workArea.Left) && !double.IsNaN(workArea.Top))
        {
            Left = workArea.Left + (workArea.Width - Width) / 2.0;
            Top = workArea.Top;
        }
        _springWinLeft = new SpringValue { Value = Left, Target = Left };
        _springWinTop = new SpringValue { Value = Top, Target = Top };
        EnsureTopmostNoActivate();
    }

    private void SnapToCurrentScreenTopCenter(bool animate)
    {
        var hwnd = new WindowInteropHelper(this).Handle;
        IntPtr hMonitor = MonitorFromWindow(hwnd, MonitorDefaultToNearest);
        var mi = new NativeMonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };

        if (hMonitor == IntPtr.Zero || !GetMonitorInfoW(hMonitor, ref mi))
        {
            PositionTopCenter();
            return;
        }

        var dpi = VisualTreeHelper.GetDpi(this);
        double scaleX = dpi.DpiScaleX > 0 ? dpi.DpiScaleX : 1.0;
        double scaleY = dpi.DpiScaleY > 0 ? dpi.DpiScaleY : 1.0;

        int workW = mi.rcWork.Right - mi.rcWork.Left;
        int workH = mi.rcWork.Bottom - mi.rcWork.Top;
        if (workW <= 0 || workH <= 0)
        {
            PositionTopCenter();
            return;
        }

        double targetLeft = (mi.rcWork.Left / scaleX) + ((workW / scaleX) - Width) / 2.0;
        double targetTop = mi.rcWork.Top / scaleY;
        if (double.IsNaN(targetLeft) || double.IsInfinity(targetLeft) || double.IsNaN(targetTop) || double.IsInfinity(targetTop))
        {
            PositionTopCenter();
            return;
        }

        if (!animate || (Math.Abs(Left - targetLeft) < 2 && Math.Abs(Top - targetTop) < 2))
        {
            _animateWindowPos = false;
            Left = targetLeft;
            Top = targetTop;
            _springWinLeft = new SpringValue { Value = Left, Target = Left };
            _springWinTop = new SpringValue { Value = Top, Target = Top };
            return;
        }

        _springWinLeft.Value = Left;
        _springWinLeft.Target = targetLeft;
        _springWinTop.Value = Top;
        _springWinTop.Target = targetTop;
        _animateWindowPos = true;
        StartSpringLoop();
    }

    private void AnimateInitialLineEntrance()
    {
        ThinLineBar.Opacity = 0;
        IslandTranslate.Y = -8;
        var ease = new CubicEase { EasingMode = EasingMode.EaseOut };
        ThinLineBar.BeginAnimation(OpacityProperty, new DoubleAnimation(0, 0.94, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
        IslandTranslate.BeginAnimation(TranslateTransform.YProperty, new DoubleAnimation(-8, 0, TimeSpan.FromMilliseconds(260)) { EasingFunction = ease });
    }

    // --- 3-Stage VSync iOS Spring Dynamic Island Engine ---
    private void StartSpringLoop()
    {
        if (_springLoopHooked) return;
        _lastRenderTicks = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnSpringFrame;
        _springLoopHooked = true;
    }

    private void StopSpringLoop()
    {
        if (!_springLoopHooked) return;
        CompositionTarget.Rendering -= OnSpringFrame;
        _springLoopHooked = false;
    }

    private void OnSpringFrame(object? sender, EventArgs e)
    {
        long now = Stopwatch.GetTimestamp();
        double dt = (now - _lastRenderTicks) / (double)Stopwatch.Frequency;
        _lastRenderTicks = now;
        if (dt <= 0) dt = 1.0 / 60.0;
        dt = Math.Min(dt, 0.032);

        // Step springs in sub-steps for crisp stability at any refresh rate (60Hz / 120Hz / 144Hz)
        int subSteps = dt > 0.012 ? 2 : 1;
        double subDt = dt / subSteps;

        bool wDone = false, hDone = false, gDone = false, mDone = false, bDone = false;
        bool posDone = !_animateWindowPos;

        for (int i = 0; i < subSteps; i++)
        {
            wDone = _springW.Step(subDt, stiffness: 390, damping: 29.5);
            hDone = _springH.Step(subDt, stiffness: 370, damping: 30.5);
            gDone = _springGlass.Step(subDt, stiffness: 420, damping: 41.0);
            mDone = _springMarginTop.Step(subDt, stiffness: 400, damping: 40.0);
            bDone = _springBounce.Step(subDt, stiffness: 520, damping: 28.0);
            if (_animateWindowPos)
            {
                bool lx = _springWinLeft.Step(subDt, stiffness: 360, damping: 31.0);
                bool ty = _springWinTop.Step(subDt, stiffness: 360, damping: 31.0);
                posDone = lx && ty;
            }
        }

        double w = Math.Max(40, _springW.Value);
        double h = Math.Max(10, _springH.Value);
        IslandShell.Width = w;
        if (!double.IsNaN(IslandShell.Height))
        {
            IslandShell.Height = h;
        }

        double corner = _state == IslandState.ExpandedDeck
            ? 12.0
            : Math.Clamp(h * 0.28, 6.0, 10.0);
        IslandShell.CornerRadius = new CornerRadius(corner);
        IslandShell.Margin = new Thickness(0, Math.Max(0, _springMarginTop.Value), 0, 18);
        UpdateRoundedInnerClip(corner);

        double g = Math.Clamp(_springGlass.Value, 0, 1);
        GlassSurface.Opacity = g;
        GlassSheen.Opacity = 0;
        AmbientGlassGlow.Opacity = 0;
        TopSpecularSheen.Opacity = g;

        if (_state == IslandState.ThinLine)
        {
            ThinLineView.Visibility = Visibility.Visible;
            ThinLineView.Opacity = Math.Clamp(1.0 - g, 0, 1);
        }

        IslandScale.ScaleX = _springBounce.Value;
        IslandScale.ScaleY = _springBounce.Value;

        if (_animateWindowPos)
        {
            Left = _springWinLeft.Value;
            Top = _springWinTop.Value;
            if (posDone)
            {
                _animateWindowPos = false;
            }
        }

        if (wDone && hDone && gDone && mDone && bDone && posDone)
        {
            StopSpringLoop();
            if (_state == IslandState.ExpandedDeck)
            {
                IslandShell.Height = double.NaN;
            }
            else if (_state == IslandState.ThinLine)
            {
                ExpandedDeckView.Visibility = Visibility.Collapsed;
                CompactPillView.Visibility = Visibility.Collapsed;
                ThinLineView.Visibility = Visibility.Visible;
                ThinLineView.Opacity = 1.0;
                if (!_thinLineAudioActive && !_thinLineIdleBreathing) ThinLineBar.Opacity = 0.96;
                IslandShell.BorderThickness = new Thickness(0);
                EnsureTopmostNoActivate();
                UpdatePeakSamplerTargets();
                TrimIdleWorkingSet();
            }
        }
    }

    private void IslandContentGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double radius = _state == IslandState.ExpandedDeck ? 12 : IslandShell.CornerRadius.TopLeft;
        UpdateRoundedInnerClip(radius);
    }

    private void UpdateRoundedInnerClip(double outerCorner)
    {
        double cw = IslandContentGrid.ActualWidth;
        double ch = IslandContentGrid.ActualHeight;
        if (cw <= 0 || ch <= 0) return;

        double innerR = Math.Max(0, outerCorner - IslandShell.BorderThickness.Left);
        var innerRadius = new CornerRadius(innerR);
        GlassSurface.CornerRadius = innerRadius;
        GlassSheen.CornerRadius = innerRadius;
        AmbientGlassGlow.CornerRadius = innerRadius;
        IslandContentGrid.Clip = new RectangleGeometry(new Rect(0, 0, cw, ch), innerR, innerR);
    }

    private void IslandShell_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _collapseTimer.Stop();
        _isPillVolumePeek = false;
        if (_state == IslandState.ThinLine)
        {
            RevealCompactPill();
        }
    }

    private void IslandShell_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!ShouldStayVisible())
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private bool ShouldStayVisible()
    {
        if (_isPinnedOpen || _isDragging || _isPillVolumePeek) return true;
        if (IslandShell.IsMouseOver) return true;
        if (BtDeviceSelector.IsDropDownOpen || BtMicSelector.IsDropDownOpen || OtherMicSelector.IsDropDownOpen || _isAppRouteComboOpen) return true;
        if (Mouse.LeftButton == MouseButtonState.Pressed && Mouse.Captured != null) return true;
        return false;
    }

    private static DoubleAnimation SmoothAnim(double to, int ms, IEasingFunction? ease = null)
    {
        var anim = new DoubleAnimation(to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(anim, 120);
        return anim;
    }

    private static DoubleAnimation SmoothAnim(double from, double to, int ms, IEasingFunction? ease = null)
    {
        var anim = new DoubleAnimation(from, to, TimeSpan.FromMilliseconds(ms))
        {
            EasingFunction = ease ?? new CubicEase { EasingMode = EasingMode.EaseOut }
        };
        Timeline.SetDesiredFrameRate(anim, 120);
        return anim;
    }

    private void RevealCompactPill()
    {
        if (_state == IslandState.CompactPill || _state == IslandState.ExpandedDeck) return;
        _state = IslandState.CompactPill;
        _collapseTimer.Stop();
        UpdatePeakSamplerTargets();
        if (_settings.ShowPillBattery && (_settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries))
        {
            _ = RefreshTelemetryAsync();
        }

        double curH = double.IsNaN(IslandShell.Height) ? IslandShell.ActualHeight : IslandShell.Height;
        if (curH <= 0) curH = LineHeight;
        _springW.Value = IslandShell.ActualWidth > 0 ? IslandShell.ActualWidth : _springW.Value;
        _springH.Value = curH;
        IslandShell.Height = curH;

        IslandShell.BorderThickness = new Thickness(1);
        IslandShell.Background = PillHitSurfaceBrush;

        ThinLineView.Visibility = Visibility.Collapsed;
        ExpandedDeckView.Visibility = Visibility.Collapsed;
        CompactPillView.Visibility = Visibility.Visible;
        CompactPillView.BeginAnimation(OpacityProperty, SmoothAnim(0, 1, 140, new QuarticEase { EasingMode = EasingMode.EaseOut }));

        _springW.Target = PillWidth;
        _springH.Target = PillHeight;
        _springGlass.Target = 1.0;
        _springMarginTop.Target = 6.0;
        _springBounce.Velocity = 0.24;
        StartSpringLoop();
    }

    private void ExpandToDeck()
    {
        _isPillVolumePeek = false;
        if (_state == IslandState.ExpandedDeck) return;
        _state = IslandState.ExpandedDeck;
        _collapseTimer.Stop();
        Activate();
        UpdatePeakSamplerTargets();
        if (_activePage == IslandPage.Battery)
        {
            _ = RefreshTelemetryAsync();
        }

        IslandShell.BorderThickness = new Thickness(1);
        ThinLineView.Visibility = Visibility.Collapsed;
        CompactPillView.Visibility = Visibility.Collapsed;
        ExpandedDeckView.Visibility = Visibility.Visible;
        if (_activeAudioSubTab == AudioSubTab.Apps) RefreshAppRoutesPanel(reapplyPins: true);

        ExpandedDeckView.Measure(new Size(ExpandedWidth - 2, double.PositiveInfinity));
        double targetHeight = Math.Clamp(ExpandedDeckView.DesiredSize.Height + 6, 170, 520);
        UpdatePageIndicatorVisuals(animateSlide: false);
        UpdateSubTabIndicatorPosition(animate: false);

        double curH = double.IsNaN(IslandShell.Height) ? IslandShell.ActualHeight : IslandShell.Height;
        if (curH <= 0) curH = PillHeight;
        _springW.Value = IslandShell.ActualWidth > 0 ? IslandShell.ActualWidth : _springW.Value;
        _springH.Value = curH;
        IslandShell.Height = curH;

        _springW.Target = ExpandedWidth;
        _springH.Target = targetHeight;
        _springGlass.Target = 1.0;
        _springMarginTop.Target = 6.0;
        _springBounce.Velocity = 0.22;
        StartSpringLoop();

        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        ExpandedDeckView.BeginAnimation(OpacityProperty, SmoothAnim(0, 1, 175, quart));
        ExpandedSlide.BeginAnimation(TranslateTransform.YProperty, SmoothAnim(-10, 0, 200, quart));
    }

    private void CollapseToThinLine()
    {
        SnapToCurrentScreenTopCenter(animate: true);
        if (_isCustomizing) ToggleCustomizeView(false);
        if (_state == IslandState.ThinLine) return;
        _state = IslandState.ThinLine;
        _collapseTimer.Stop();
        UpdatePeakSamplerTargets();

        double curH = double.IsNaN(IslandShell.Height) ? IslandShell.ActualHeight : IslandShell.Height;
        if (curH <= 0) curH = PillHeight;
        _springW.Value = IslandShell.ActualWidth > 0 ? IslandShell.ActualWidth : _springW.Value;
        _springH.Value = curH;
        IslandShell.Height = curH;

        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        ExpandedDeckView.BeginAnimation(OpacityProperty, SmoothAnim(0, 95, quart));
        CompactPillView.BeginAnimation(OpacityProperty, SmoothAnim(0, 95, quart));

        _springW.Target = LineWidth;
        _springH.Target = LineHeight;
        _springGlass.Target = 0.0;
        _springMarginTop.Target = 2.0;
        _springBounce.Velocity = -0.14;
        StartSpringLoop();
    }

    private void UpdatePeakSamplerTargets()
    {
        UpdateThinLineSongVisuals();
        var activeOut = (_auxEndpoint is { IsDefaultPlayback: true } ? _auxEndpoint : null)
                        ?? (_selectedBtEndpoint is { IsDefaultPlayback: true } ? _selectedBtEndpoint : null)
                        ?? (_speakersEndpoint is { IsDefaultPlayback: true } ? _speakersEndpoint : null);
        string? outId = (activeOut is { IsActive: true, IsMuted: false }) ? activeOut.Id : null;

        if (_state == IslandState.ThinLine)
        {
            _telemetryTimer.Stop();
            _mediaProgressTimer.Stop();
            _pillVolumeHudTimer.Stop();
            if (_beaconRunning && Resources["BeaconPulseStoryboard"] is Storyboard pulse)
            {
                pulse.Stop(this);
                _beaconRunning = false;
            }

            bool screensaverActive = DvdScreensaverCoordinator.IsActive;
            bool hasAnyAudio = (_lastMedia.HasSession && _lastMedia.IsPlaying) || _peakSampler.HasRecentOutAudio;
            bool reactivePlaying = !screensaverActive && IsVisible && hasAnyAudio && SystemParameters.ClientAreaAnimation && outId != null;
            if (reactivePlaying)
            {
                if (!_meterTimer.IsEnabled) _meterTimer.Start();
                _peakSampler.SetTargets(outId, null, enabled: true, monitorLowPower: true);
            }
            else
            {
                _meterTimer.Stop();
                _peakSampler.SetTargets(outId, null, enabled: false, monitorLowPower: !screensaverActive && IsVisible && outId != null);
            }
            return;
        }

        if (!_meterTimer.IsEnabled)
        {
            _meterTimer.Start();
        }
        bool needsTelemetryTimer = _state == IslandState.ExpandedDeck && _activePage == IslandPage.Battery;
        if (needsTelemetryTimer && !_telemetryTimer.IsEnabled)
        {
            _telemetryTimer.Start();
        }
        else if (!needsTelemetryTimer && _telemetryTimer.IsEnabled)
        {
            _telemetryTimer.Stop();
        }
        UpdateMediaProgressState();
        if (!_beaconRunning && Resources["BeaconPulseStoryboard"] is Storyboard activePulse)
        {
            activePulse.Begin(this, true);
            _beaconRunning = true;
        }

        var activeMic = GetActiveCaptureEndpoint();
        string? micId = (activeMic is { IsActive: true, IsMuted: false }) ? activeMic.Id : null;
        _peakSampler.SetTargets(outId, micId, enabled: true, monitorLowPower: false);
    }

    private void OnOutputAudioActivityChanged()
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded || _state != IslandState.ThinLine) return;
            UpdatePeakSamplerTargets();
        });
    }

    private void OnAudioStateChanged()
    {
        SystemStatusService.InvalidateBluetoothBatteryCache();
        Dispatcher.BeginInvoke(() =>
        {
            _refreshDebounceTimer.Stop();
            _refreshDebounceTimer.Start();
        });
    }

    internal static string FormatVolumeHudBadge(int volumePercent, bool isMuted)
        => isMuted ? "MUTED · 0%" : $"VOL {Math.Clamp(volumePercent, 0, 100)}%";

    private void OnEndpointVolumeChanged(string deviceId, int volumePercent, bool isMuted)
    {
        Dispatcher.BeginInvoke(() =>
        {
            if (!IsLoaded) return;

            bool matched = false;
            bool affectedActiveOut = false;

            void ApplyTo(AudioEndpointInfo? ep)
            {
                if (ep == null || !string.Equals(ep.Id, deviceId, StringComparison.OrdinalIgnoreCase)) return;
                ep.VolumePercent = volumePercent;
                ep.IsMuted = isMuted;
                matched = true;
                if (ep.DataFlow == EDataFlow.Render && (ep.IsDefaultPlayback || _mirror.IsRunning))
                {
                    affectedActiveOut = true;
                }
            }

            ApplyTo(_auxEndpoint);
            ApplyTo(_selectedBtEndpoint);
            ApplyTo(_speakersEndpoint);
            ApplyTo(_auxMicEndpoint);
            ApplyTo(_selectedBtMicEndpoint);
            ApplyTo(_builtInMicEndpoint);
            ApplyTo(_selectedOtherMicEndpoint);
            foreach (var ep in _btEndpoints) ApplyTo(ep);
            foreach (var ep in _btMicEndpoints) ApplyTo(ep);
            foreach (var ep in _otherMicEndpoints) ApplyTo(ep);

            if (!matched)
            {
                OnAudioStateChanged();
                return;
            }

            _isUpdatingUi = true;
            try
            {
                UpdateAuxCard();
                UpdateBluetoothCard();
                UpdateSpeakersCard();
                UpdateAuxMicCard();
                UpdateBtMicCard();
                UpdateBuiltInMicCard();
                UpdateOtherMicCard();
            }
            finally
            {
                _isUpdatingUi = false;
            }

            if (affectedActiveOut)
            {
                _peakSampler.ApplyVolumeHint(deviceId, volumePercent / 100f, isMuted);
                if (isMuted || volumePercent == 0)
                {
                    _smoothedOutLevel = 0.0;
                }
                else
                {
                    double scaledTarget = _peakSampler.LatestOutPeak;
                    if (scaledTarget < _smoothedOutLevel)
                    {
                        _smoothedOutLevel = scaledTarget;
                    }
                }

                UpdatePeakSamplerTargets();
                RenderCurrentOutMeterVisuals();
                ShowPillVolumeHud(volumePercent, isMuted);
            }
        });
    }

    private void ShowPillVolumeHud(int volumePercent, bool isMuted)
    {
        _pillVolumeHudText = FormatVolumeHudBadge(volumePercent, isMuted);
        var tp = ThemeManager.Current;
        PillMicBadge.Text = _pillVolumeHudText;
        PillMicBadge.Foreground = isMuted ? tp.TextMutedBrush : tp.AccentBrush;
        PillBeaconDot.Background = !isMuted ? tp.AccentBrush : tp.StepIdleBrush;

        if (_state == IslandState.ThinLine && IsVisible)
        {
            _isPillVolumePeek = true;
            RevealCompactPill();
        }

        _pillVolumeHudTimer.Stop();
        _pillVolumeHudTimer.Start();
    }

    private void ClearPillVolumeHud(bool collapseIfPeek)
    {
        _pillVolumeHudTimer.Stop();
        _pillVolumeHudText = null;
        PillMicBadge.Foreground = ThemeManager.Current.TextMutedBrush;

        var activeMic = GetActiveCaptureEndpoint();
        string micLabel = activeMic == null
            ? "MIC OFF"
            : activeMic.Category switch
            {
                AudioCategory.AuxWired => "AUX MIC",
                AudioCategory.Bluetooth => $"MIC · {activeMic.ShortName}",
                AudioCategory.BuiltInSpeakers => "SPK",
                _ => "OUT"
            };
        PillMicBadge.Text = activeMic?.IsMuted == true ? $"{micLabel} · MUTED" : micLabel;

        bool wasPeek = _isPillVolumePeek;
        _isPillVolumePeek = false;
        if (collapseIfPeek && wasPeek && !ShouldStayVisible() && _state == IslandState.CompactPill)
        {
            CollapseToThinLine();
        }
    }

    private void RenderCurrentOutMeterVisuals()
    {
        if (_state == IslandState.ThinLine)
        {
            UpdateThinLineReactivePeak(_smoothedOutLevel);
            return;
        }

        if (_state == IslandState.CompactPill)
        {
            double level = _smoothedOutLevel;
            double s1 = 0.22 + Math.Min(0.78, level * 1.15);
            double s2 = 0.28 + Math.Min(0.72, Math.Pow(level, 0.85) * 1.05);
            double s3 = 0.20 + Math.Min(0.80, level * 0.92);
            if (Math.Abs(s1 - _lastEqBar1Y) >= 0.002) { _lastEqBar1Y = s1; EqBar1.ScaleY = s1; }
            if (Math.Abs(s2 - _lastEqBar2Y) >= 0.002) { _lastEqBar2Y = s2; EqBar2.ScaleY = s2; }
            if (Math.Abs(s3 - _lastEqBar3Y) >= 0.002) { _lastEqBar3Y = s3; EqBar3.ScaleY = s3; }
            return;
        }

        if (_activeAudioSubTab == AudioSubTab.Outputs)
        {
            double auxScale = (_auxEndpoint is { IsActive: true, IsDefaultPlayback: true, IsMuted: false }) ? _smoothedOutLevel : 0.0;
            double btScale = (_selectedBtEndpoint is { IsActive: true, IsDefaultPlayback: true, IsMuted: false }) ? _smoothedOutLevel : 0.0;
            if (Math.Abs(auxScale - _lastAuxMeterX) >= 0.002) { _lastAuxMeterX = auxScale; AuxMeterScale.ScaleX = auxScale; }
            if (Math.Abs(btScale - _lastBtMeterX) >= 0.002) { _lastBtMeterX = btScale; BtMeterScale.ScaleX = btScale; }
        }
    }

    private void MeterTimer_Tick(object? sender, EventArgs e)
    {
        if (!IsVisible) return;

        double rawOut = _peakSampler.LatestOutPeak;
        _smoothedOutLevel = SmoothLevel(_smoothedOutLevel, rawOut);

        if (_state == IslandState.ExpandedDeck && _activeAudioSubTab == AudioSubTab.Mics)
        {
            var activeMic = GetActiveCaptureEndpoint();
            double targetMic = _peakSampler.LatestMicPeak;
            _smoothedActiveMic = SmoothLevel(_smoothedActiveMic, targetMic);
            if (Math.Abs(_smoothedActiveMic - _lastMicMeterX) >= 0.002)
            {
                _lastMicMeterX = _smoothedActiveMic;
                ActiveMicMeterScale.ScaleX = _smoothedActiveMic;
            }
            string micText = activeMic == null
                ? "None"
                : activeMic.IsMuted
                    ? "Muted"
                    : $"{(int)Math.Round(_smoothedActiveMic * 100)}%";
            if (!string.Equals(micText, _lastMicDbText, StringComparison.Ordinal))
            {
                _lastMicDbText = micText;
                ActiveMicDbLabel.Text = micText;
            }
            return;
        }

        RenderCurrentOutMeterVisuals();
    }

    private static double SmoothLevel(double current, double target)
    {
        double factor = target > current ? 0.42 : 0.16;
        double next = current + (target - current) * factor;
        return next < 0.004 ? 0.0 : Math.Min(1.0, next);
    }

    private AudioEndpointInfo? GetActiveCaptureEndpoint()
    {
        if (_auxMicEndpoint is { IsDefaultPlayback: true }) return _auxMicEndpoint;
        if (_selectedBtMicEndpoint is { IsDefaultPlayback: true }) return _selectedBtMicEndpoint;
        if (_builtInMicEndpoint is { IsDefaultPlayback: true }) return _builtInMicEndpoint;
        if (_selectedOtherMicEndpoint is { IsDefaultPlayback: true }) return _selectedOtherMicEndpoint;

        return _btMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback)
               ?? _otherMicEndpoints.FirstOrDefault(e => e.IsDefaultPlayback);
    }

    private void RefreshDevices()
    {
        _isUpdatingUi = true;
        try
        {
            var renders = _router.GetRenderEndpoints();
            var captures = _router.GetCaptureEndpoints();

            LoadOutputs(renders);
            LoadMicrophones(captures);
            if (ExpandedDeckView.Visibility == Visibility.Visible && _activeAudioSubTab == AudioSubTab.Apps)
            {
                RefreshAppRoutesPanel(reapplyPins: true);
            }
            UpdateHeaderAndPill(renders, captures);
            UpdatePeakSamplerTargets();
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void LoadOutputs(IReadOnlyList<AudioEndpointInfo> all)
    {
        _auxEndpoint = all
            .Where(e => e.Category == AudioCategory.AuxWired)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .FirstOrDefault();

        _speakersEndpoint = all
            .Where(e => e.Category == AudioCategory.BuiltInSpeakers)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .FirstOrDefault();

        var rawBt = all
            .Where(e => e.Category == AudioCategory.Bluetooth)
            .OrderByDescending(e => e.IsActive)
            .ThenBy(e => e.IsHandsFree)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .ToList();

        var stereoBt = rawBt.Where(e => !e.IsHandsFree).ToList();
        _btEndpoints = stereoBt.Count > 0 ? stereoBt : rawBt;

        if (!string.IsNullOrEmpty(_preferredBtId))
        {
            _selectedBtEndpoint = _btEndpoints.FirstOrDefault(e => e.Id == _preferredBtId);
        }
        _selectedBtEndpoint ??= _btEndpoints.FirstOrDefault();
        if (_selectedBtEndpoint != null)
        {
            _preferredBtId = _selectedBtEndpoint.Id;
        }

        UpdateAuxCard();
        UpdateBluetoothCard();
        UpdateSpeakersCard();
        UpdateMultiOutputList(all);
    }

    private void UpdateMultiOutputList(IReadOnlyList<AudioEndpointInfo> all)
    {
        var candidates = all
            .Where(e => !e.IsVirtual && !(e.Category == AudioCategory.Bluetooth && e.IsHandsFree))
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .ToList();

        // Keep selected set synced with currently active endpoints if mirroring is active
        if (_mirror.IsRunning)
        {
            var activeIds = candidates.Where(c => c.IsActive).Select(c => c.Id).ToHashSet(StringComparer.OrdinalIgnoreCase);
            _multiSelectedIds.RemoveWhere(id => !activeIds.Contains(id));
            if (_multiSelectedIds.Count < 2)
            {
                _mirror.StopMirroring();
            }
        }
        else
        {
            _multiSelectedIds.Clear();
            var def = candidates.FirstOrDefault(c => c.IsActive && c.IsDefaultPlayback);
            if (def != null) _multiSelectedIds.Add(def.Id);
        }

        _multiOptions = candidates.Select(ep =>
        {
            string tag = ep.Category switch
            {
                AudioCategory.Bluetooth => "BT",
                AudioCategory.AuxWired => "AUX",
                AudioCategory.BuiltInSpeakers => "Speakers",
                _ => "Out"
            };

            string suffix = ep.IsActive
                ? (ep.IsDefaultPlayback ? " • Primary" : " • Ready")
                : (ep.Category == AudioCategory.Bluetooth ? " • Disconnected (1 BT A2DP limit / off)" : $" • {ep.StateLabel}");

            return new MultiOutputOption
            {
                Id = ep.Id,
                Category = ep.Category,
                ShortLabel = tag == "BT" ? ep.ShortName : tag,
                DisplayLabel = $"[{tag}] {ep.FriendlyName}{suffix}",
                IsCheckable = ep.IsActive,
                IsChecked = ep.IsActive && _multiSelectedIds.Contains(ep.Id),
                IsMuted = ep.IsMuted,
                TextBrush = ep.IsActive
                    ? ThemeManager.Current.TextPrimaryBrush
                    : ThemeManager.Current.TextMutedBrush
            };
        }).ToList();

        MultiOutputCard.Visibility = _settings.ShowMultiOutput ? Visibility.Visible : Visibility.Collapsed;
        MultiOutputItems.ItemsSource = _multiOptions;
        bool mirroring = _mirror.IsRunning;
        MultiBadge.Visibility = mirroring ? Visibility.Visible : Visibility.Collapsed;
        StopMultiBtn.Visibility = mirroring ? Visibility.Visible : Visibility.Collapsed;
        SyncDelayRow.Visibility = mirroring ? Visibility.Visible : Visibility.Collapsed;
        if (mirroring)
        {
            SyncDelaySlider.Value = _mirror.SyncDelayMs;
            SyncDelayLabel.Text = $"{_mirror.SyncDelayMs} ms";
        }
        MultiOutputCard.BorderBrush = mirroring
            ? ThemeManager.Current.AccentBrush
            : Brushes.Transparent;
    }

    private void LoadMicrophones(IReadOnlyList<AudioEndpointInfo> all)
    {
        _auxMicEndpoint = all
            .Where(e => e.Category == AudioCategory.AuxWired)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .FirstOrDefault();

        _builtInMicEndpoint = all
            .Where(e => e.Category == AudioCategory.BuiltInMic)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .FirstOrDefault();

        _btMicEndpoints = all
            .Where(e => e.Category == AudioCategory.Bluetooth)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .ToList();

        if (!string.IsNullOrEmpty(_preferredBtMicId))
        {
            _selectedBtMicEndpoint = _btMicEndpoints.FirstOrDefault(e => e.Id == _preferredBtMicId);
        }
        _selectedBtMicEndpoint ??= _btMicEndpoints.FirstOrDefault();
        if (_selectedBtMicEndpoint != null)
        {
            _preferredBtMicId = _selectedBtMicEndpoint.Id;
        }

        _otherMicEndpoints = all
            .Where(e => e.Category == AudioCategory.Other && !e.IsDisabled)
            .OrderByDescending(e => e.IsActive)
            .ThenByDescending(e => e.IsDefaultPlayback)
            .ToList();

        if (!string.IsNullOrEmpty(_preferredOtherMicId))
        {
            _selectedOtherMicEndpoint = _otherMicEndpoints.FirstOrDefault(e => e.Id == _preferredOtherMicId);
        }
        _selectedOtherMicEndpoint ??= _otherMicEndpoints.FirstOrDefault();
        if (_selectedOtherMicEndpoint != null)
        {
            _preferredOtherMicId = _selectedOtherMicEndpoint.Id;
        }

        UpdateAuxMicCard();
        UpdateBtMicCard();
        UpdateBuiltInMicCard();
        UpdateOtherMicCard();

        var activeMic = all.FirstOrDefault(e => e.IsDefaultPlayback);
        ActiveMicHeaderLabel.Text = activeMic != null
            ? $"Active Mic • {activeMic.FriendlyName}"
            : "No active microphone";
    }

    private void UpdateHeaderAndPill(IReadOnlyList<AudioEndpointInfo> renders, IReadOnlyList<AudioEndpointInfo> captures)
    {
        var outEp = renders.FirstOrDefault(e => e.IsDefaultPlayback);
        var micEp = captures.FirstOrDefault(e => e.IsDefaultPlayback);

        string outLabel = outEp == null ? "No Out" : outEp.Category switch
        {
            AudioCategory.Bluetooth => outEp.ShortName,
            AudioCategory.AuxWired => "AUX",
            AudioCategory.BuiltInSpeakers => "Speakers",
            _ => outEp.ShortName
        };

        string micLabel = micEp == null ? "No Mic" : micEp.Category switch
        {
            AudioCategory.Bluetooth => "BT Mic",
            AudioCategory.AuxWired => "AUX Mic",
            AudioCategory.BuiltInMic => "Laptop Mic",
            _ => micEp.ShortName
        };

        HeaderSubtitle.Text = _mirror.IsRunning
            ? $"Mirroring {_multiSelectedIds.Count} outputs  •  {micLabel}"
            : $"{outLabel}  •  {micLabel}";
        _lastRouteLabel = _mirror.IsRunning
            ? $"Mirror ({_multiSelectedIds.Count})"
            : (outEp?.IsMuted == true ? $"{outLabel} (Muted)" : outLabel);
        _lastRouteIcon = _mirror.IsRunning
            ? "MIX"
            : outEp?.Category switch
            {
                AudioCategory.Bluetooth => "BT",
                AudioCategory.AuxWired => "AUX",
                AudioCategory.BuiltInSpeakers => "SPK",
                _ => "OUT"
            };
        if (string.IsNullOrEmpty(_pillVolumeHudText))
        {
            PillMicBadge.Text = micEp?.IsMuted == true ? $"{micLabel} · MUTED" : micLabel;
            PillMicBadge.Foreground = ThemeManager.Current.TextMutedBrush;
        }
        MediaOutputRouteText.Text = _lastRouteLabel;

        var p = ThemeManager.Current;
        Color dotColor = _mirror.IsRunning
            ? p.AccentColor
            : outEp?.Category switch
            {
                AudioCategory.Bluetooth => p.TextPrimaryColor,
                AudioCategory.AuxWired => Color.FromRgb(0x22, 0xC5, 0x5E),
                AudioCategory.BuiltInSpeakers => p.TextSecondaryColor,
                _ => p.TextMutedColor
            };
        var ledColor = p.AccentColor;
        _currentAudioAccent = ledColor;
        PillBeaconDot.Background = outEp != null && !outEp.IsMuted ? p.AccentBrush : p.StepIdleBrush;
        SetThinLineRouteColor(dotColor);

        string iconKey = _mirror.IsRunning
            ? "IconMirror"
            : outEp?.Category switch
            {
                AudioCategory.Bluetooth => "IconBluetooth",
                AudioCategory.BuiltInSpeakers => "IconSpeaker",
                _ => "IconHeadphones"
            };
        if (System.Windows.Application.Current.TryFindResource(iconKey) is Geometry geo)
        {
            PillAudioIconPath.Data = geo;
            PillAudioIconPath.Fill = p.TextPrimaryBrush;
        }
        PillAudioBadge.Background = p.WellBrush;
        PillAudioBadge.BorderBrush = p.ControlBorderBrush;

        UpdateCompactPillMediaAndRoute();
        UpdateHeaderForPage();

        if (_trayIcon != null)
        {
            string tip = _mirror.IsRunning
                ? $"AuxHop • Mirroring {_multiSelectedIds.Count} | {micLabel}"
                : $"AuxHop • {outLabel} | {micLabel}";
            _trayIcon.UpdateTooltip(tip);
        }
    }

    private static Brush CardBorderBrush(bool isOn) =>
        isOn ? ThemeManager.Current.AccentBrush : ThemeManager.Current.DividerBrush;

    private void UpdateAuxCard()
    {
        if (_auxEndpoint == null)
        {
            AuxDeviceName.Text = "No AUX / Wired headphones found";
            AuxStatusText.Text = "Plug in a 3.5mm cable";
            AuxToggle.IsChecked = false;
            AuxToggle.IsEnabled = false;
            AuxMuteToggle.IsChecked = false;
            AuxMuteToggle.IsEnabled = false;
            AuxBadge.Visibility = Visibility.Collapsed;
            AuxVolumeRow.Visibility = Visibility.Collapsed;
            AuxMeterTrack.Visibility = Visibility.Collapsed;
            AuxCard.BorderBrush = CardBorderBrush(false);
            return;
        }

        bool isOn = _auxEndpoint.IsActive && _auxEndpoint.IsDefaultPlayback && !_auxEndpoint.IsMuted;
        AuxToggle.IsEnabled = true;
        AuxToggle.IsChecked = isOn;
        AuxMuteToggle.IsEnabled = _auxEndpoint.IsActive;
        AuxMuteToggle.IsChecked = _auxEndpoint.IsActive && _auxEndpoint.IsMuted;
        AuxDeviceName.Text = _auxEndpoint.FriendlyName;
        AuxStatusText.Text = _auxEndpoint.StateLabel;

        AuxBadge.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        AuxCard.BorderBrush = CardBorderBrush(isOn);

        AuxVolumeRow.Visibility = _auxEndpoint.IsActive ? Visibility.Visible : Visibility.Collapsed;
        AuxMeterTrack.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        if (_auxEndpoint.IsActive)
        {
            AuxVolumeSlider.Value = _auxEndpoint.VolumePercent;
            AuxVolumeLabel.Text = $"{_auxEndpoint.VolumePercent}%";
        }
    }

    private void UpdateBluetoothCard()
    {
        if (_btEndpoints.Count == 0 || _selectedBtEndpoint == null)
        {
            BtDeviceName.Visibility = Visibility.Visible;
            BtDeviceSelector.Visibility = Visibility.Collapsed;
            BtDeviceName.Text = "No Bluetooth audio devices paired";
            BtStatusText.Text = "Pair a Bluetooth headset in Windows";
            BtToggle.IsChecked = false;
            BtToggle.IsEnabled = true;
            BtMuteToggle.IsChecked = false;
            BtMuteToggle.IsEnabled = false;
            BtBadge.Visibility = Visibility.Collapsed;
            BtVolumeRow.Visibility = Visibility.Collapsed;
            BtMeterTrack.Visibility = Visibility.Collapsed;
            BtConnectSettingsBtn.Visibility = Visibility.Visible;
            BtCard.BorderBrush = CardBorderBrush(false);
            return;
        }

        if (_btEndpoints.Count > 1)
        {
            BtDeviceSelector.Visibility = Visibility.Visible;
            BtDeviceName.Visibility = Visibility.Collapsed;
            BtDeviceSelector.ItemsSource = _btEndpoints.Select(e =>
                $"{e.FriendlyName}{(e.IsActive ? " · Connected" : " · Disconnected")}").ToList();
            int idx = _btEndpoints.FindIndex(e => e.Id == _selectedBtEndpoint.Id);
            BtDeviceSelector.SelectedIndex = Math.Max(0, idx);
        }
        else
        {
            BtDeviceSelector.Visibility = Visibility.Collapsed;
            BtDeviceName.Visibility = Visibility.Visible;
            BtDeviceName.Text = _selectedBtEndpoint.FriendlyName;
        }

        bool isOn = _selectedBtEndpoint.IsActive && _selectedBtEndpoint.IsDefaultPlayback && !_selectedBtEndpoint.IsMuted;
        BtToggle.IsEnabled = true;
        BtToggle.IsChecked = isOn;
        BtMuteToggle.IsEnabled = _selectedBtEndpoint.IsActive;
        BtMuteToggle.IsChecked = _selectedBtEndpoint.IsActive && _selectedBtEndpoint.IsMuted;
        BtStatusText.Text = _selectedBtEndpoint.StateLabel;

        BtBadge.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        BtCard.BorderBrush = CardBorderBrush(isOn);

        BtVolumeRow.Visibility = _selectedBtEndpoint.IsActive ? Visibility.Visible : Visibility.Collapsed;
        BtMeterTrack.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        BtConnectSettingsBtn.Visibility = _selectedBtEndpoint.IsActive ? Visibility.Collapsed : Visibility.Visible;
        BtConnectSettingsBtn.Content = $"Connect {_selectedBtEndpoint.ShortName}";

        if (_selectedBtEndpoint.IsActive)
        {
            BtVolumeSlider.Value = _selectedBtEndpoint.VolumePercent;
            BtVolumeLabel.Text = $"{_selectedBtEndpoint.VolumePercent}%";
        }
    }

    private void UpdateSpeakersCard()
    {
        if (_speakersEndpoint == null || !_settings.ShowSpeakersCard)
        {
            SpeakersCard.Visibility = Visibility.Collapsed;
            return;
        }

        SpeakersCard.Visibility = Visibility.Visible;
        bool isOn = _speakersEndpoint.IsActive && _speakersEndpoint.IsDefaultPlayback && !_speakersEndpoint.IsMuted;
        SpeakersToggle.IsChecked = isOn;
        SpeakersToggle.IsEnabled = _speakersEndpoint.IsActive || _speakersEndpoint.IsDisabled;
        SpeakersMuteToggle.IsEnabled = _speakersEndpoint.IsActive;
        SpeakersMuteToggle.IsChecked = _speakersEndpoint.IsActive && _speakersEndpoint.IsMuted;
        SpeakersName.Text = _speakersEndpoint.FriendlyName;
        SpeakersStatus.Text = _speakersEndpoint.StateLabel;
        SpeakersCard.BorderBrush = CardBorderBrush(isOn);

        SpeakersVolumeRow.Visibility = _speakersEndpoint.IsActive ? Visibility.Visible : Visibility.Collapsed;
        if (_speakersEndpoint.IsActive)
        {
            SpeakersVolumeSlider.Value = _speakersEndpoint.VolumePercent;
            SpeakersVolumeLabel.Text = $"{_speakersEndpoint.VolumePercent}%";
        }
    }

    private void UpdateAuxMicCard()
    {
        // Hide phantom/subwoofer AUX jack mic unless user explicitly opts in or it is currently default
        bool shouldShow = _auxMicEndpoint != null &&
                          (ShowAuxMicCheck.IsChecked == true || _auxMicEndpoint.IsDefaultPlayback);
        if (!shouldShow || _auxMicEndpoint == null)
        {
            AuxMicCard.Visibility = Visibility.Collapsed;
            return;
        }

        AuxMicCard.Visibility = Visibility.Visible;
        bool isOn = _auxMicEndpoint.IsActive && _auxMicEndpoint.IsDefaultPlayback && !_auxMicEndpoint.IsMuted;
        AuxMicToggle.IsEnabled = _auxMicEndpoint.IsActive || _auxMicEndpoint.IsDisabled;
        AuxMicToggle.IsChecked = isOn;
        AuxMicMuteToggle.IsEnabled = _auxMicEndpoint.IsActive;
        AuxMicMuteToggle.IsChecked = _auxMicEndpoint.IsActive && _auxMicEndpoint.IsMuted;
        AuxMicName.Text = _auxMicEndpoint.FriendlyName;
        AuxMicStatus.Text = _auxMicEndpoint.StateLabel;
        AuxMicBadge.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        AuxMicCard.BorderBrush = CardBorderBrush(isOn);

        AuxMicVolumeRow.Visibility = _auxMicEndpoint.IsActive && _auxMicEndpoint.IsDefaultPlayback
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_auxMicEndpoint.IsActive)
        {
            AuxMicSlider.Value = _auxMicEndpoint.VolumePercent;
            AuxMicVolLabel.Text = $"{_auxMicEndpoint.VolumePercent}%";
        }
    }

    private void UpdateBtMicCard()
    {
        if (_btMicEndpoints.Count == 0 || _selectedBtMicEndpoint == null)
        {
            BtMicCard.Visibility = Visibility.Collapsed;
            return;
        }

        BtMicCard.Visibility = Visibility.Visible;
        if (_btMicEndpoints.Count > 1)
        {
            BtMicSelector.Visibility = Visibility.Visible;
            BtMicName.Visibility = Visibility.Collapsed;
            BtMicSelector.ItemsSource = _btMicEndpoints.Select(e =>
                $"{e.FriendlyName}{(e.IsActive ? " • Connected" : " • Disconnected")}").ToList();
            int idx = _btMicEndpoints.FindIndex(e => e.Id == _selectedBtMicEndpoint.Id);
            BtMicSelector.SelectedIndex = Math.Max(0, idx);
        }
        else
        {
            BtMicSelector.Visibility = Visibility.Collapsed;
            BtMicName.Visibility = Visibility.Visible;
            BtMicName.Text = _selectedBtMicEndpoint.FriendlyName;
        }

        bool isOn = _selectedBtMicEndpoint.IsActive && _selectedBtMicEndpoint.IsDefaultPlayback && !_selectedBtMicEndpoint.IsMuted;
        BtMicToggle.IsEnabled = _selectedBtMicEndpoint.IsActive || _selectedBtMicEndpoint.IsDisabled;
        BtMicToggle.IsChecked = isOn;
        BtMicMuteToggle.IsEnabled = _selectedBtMicEndpoint.IsActive;
        BtMicMuteToggle.IsChecked = _selectedBtMicEndpoint.IsActive && _selectedBtMicEndpoint.IsMuted;
        BtMicStatus.Text = _selectedBtMicEndpoint.IsActive
            ? _selectedBtMicEndpoint.StateLabel
            : "Connect Bluetooth headset first";
        BtMicBadge.Visibility = isOn ? Visibility.Visible : Visibility.Collapsed;
        BtMicCard.BorderBrush = CardBorderBrush(isOn);

        BtMicVolumeRow.Visibility = _selectedBtMicEndpoint.IsActive && _selectedBtMicEndpoint.IsDefaultPlayback
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_selectedBtMicEndpoint.IsActive)
        {
            BtMicSlider.Value = _selectedBtMicEndpoint.VolumePercent;
            BtMicVolLabel.Text = $"{_selectedBtMicEndpoint.VolumePercent}%";
        }
    }

    private void UpdateBuiltInMicCard()
    {
        if (_builtInMicEndpoint == null)
        {
            BuiltInMicCard.Visibility = Visibility.Collapsed;
            return;
        }

        BuiltInMicCard.Visibility = Visibility.Visible;
        bool isOn = _builtInMicEndpoint.IsActive && _builtInMicEndpoint.IsDefaultPlayback && !_builtInMicEndpoint.IsMuted;
        BuiltInMicToggle.IsChecked = isOn;
        BuiltInMicToggle.IsEnabled = _builtInMicEndpoint.IsActive || _builtInMicEndpoint.IsDisabled;
        BuiltInMicMuteToggle.IsEnabled = _builtInMicEndpoint.IsActive;
        BuiltInMicMuteToggle.IsChecked = _builtInMicEndpoint.IsActive && _builtInMicEndpoint.IsMuted;
        BuiltInMicName.Text = _builtInMicEndpoint.FriendlyName;
        BuiltInMicStatus.Text = _builtInMicEndpoint.StateLabel;
        BuiltInMicCard.BorderBrush = CardBorderBrush(isOn);

        BuiltInMicVolumeRow.Visibility = _builtInMicEndpoint.IsActive && _builtInMicEndpoint.IsDefaultPlayback
            ? Visibility.Visible
            : Visibility.Collapsed;
        if (_builtInMicEndpoint.IsActive)
        {
            BuiltInMicSlider.Value = _builtInMicEndpoint.VolumePercent;
            BuiltInMicVolLabel.Text = $"{_builtInMicEndpoint.VolumePercent}%";
        }
    }

    private void UpdateOtherMicCard()
    {
        if (_otherMicEndpoints.Count == 0 || _selectedOtherMicEndpoint == null)
        {
            OtherMicCard.Visibility = Visibility.Collapsed;
            return;
        }

        OtherMicCard.Visibility = Visibility.Visible;
        OtherMicSelector.ItemsSource = _otherMicEndpoints.Select(e => e.FriendlyName).ToList();
        int idx = _otherMicEndpoints.FindIndex(e => e.Id == _selectedOtherMicEndpoint.Id);
        OtherMicSelector.SelectedIndex = Math.Max(0, idx);

        bool isOn = _selectedOtherMicEndpoint.IsActive && _selectedOtherMicEndpoint.IsDefaultPlayback && !_selectedOtherMicEndpoint.IsMuted;
        OtherMicToggle.IsChecked = isOn;
        OtherMicToggle.IsEnabled = _selectedOtherMicEndpoint.IsActive;
        OtherMicMuteToggle.IsEnabled = _selectedOtherMicEndpoint.IsActive;
        OtherMicMuteToggle.IsChecked = _selectedOtherMicEndpoint.IsActive && _selectedOtherMicEndpoint.IsMuted;
        OtherMicCard.BorderBrush = isOn
            ? ThemeManager.Current.AccentBrush
            : Brushes.Transparent;
    }

    // --- Tab Switching Animations ---
    private void OutputTabBtn_Click(object sender, RoutedEventArgs e) => SwitchTab(AudioSubTab.Outputs);
    private void MicTabBtn_Click(object sender, RoutedEventArgs e) => SwitchTab(AudioSubTab.Mics);

    private void SwitchTab(AudioSubTab targetTab)
    {
        if (_activeAudioSubTab == targetTab) return;
        int direction = (int)targetTab > (int)_activeAudioSubTab ? 1 : -1;
        _activeAudioSubTab = targetTab;

        UpdateSubTabIndicatorPosition(animate: true);
        UpdateAudioSubTabVisuals();

        OutputsPanel.Visibility = targetTab == AudioSubTab.Outputs ? Visibility.Visible : Visibility.Collapsed;
        MicsPanel.Visibility = targetTab == AudioSubTab.Mics ? Visibility.Visible : Visibility.Collapsed;
        AppsPanel.Visibility = targetTab == AudioSubTab.Apps ? Visibility.Visible : Visibility.Collapsed;

        double fromX = direction * 20;
        if (targetTab == AudioSubTab.Outputs)
        {
            AnimatePanelEnter(OutputsPanel, OutputsPanelSlide, fromX: fromX);
        }
        else if (targetTab == AudioSubTab.Mics)
        {
            AnimatePanelEnter(MicsPanel, MicsPanelSlide, fromX: fromX);
        }
        else
        {
            RefreshAppRoutesPanel(reapplyPins: true);
            AnimatePanelEnter(AppsPanel, AppsPanelSlide, fromX: fromX);
        }
        SpringExpandedHeightToFit();
    }

    private static void AnimatePanelEnter(UIElement panel, TranslateTransform slide, double fromX)
    {
        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        panel.BeginAnimation(OpacityProperty, SmoothAnim(0.25, 1.0, 150, quart));
        slide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(fromX, 0, 155, quart));
    }

    // --- Output Actions ---
    private async void AuxToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _auxEndpoint == null) return;
        if (AuxToggle.IsChecked == true) await ActivateAuxAsync();
        else await TurnOffAuxAndRouteFallbackAsync();
    }

    private async void BtToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        if (BtToggle.IsChecked == true) await ActivateBluetoothAsync();
        else await TurnOffBluetoothAndRouteFallbackAsync();
    }

    private void SpeakersToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _speakersEndpoint == null) return;
        if (SpeakersToggle.IsChecked == true)
        {
            ActivateSpeakers();
            return;
        }

        var bt = _btEndpoints.FirstOrDefault(x => x.IsActive);
        if (bt != null) _ = ActivateBluetoothAsync();
        else if (_auxEndpoint is { IsActive: true }) _ = ActivateAuxAsync();
        else
        {
            _router.SetMute(_speakersEndpoint.Id, true);
            SetStatus("Laptop speakers muted.");
            RefreshDevices();
        }
    }

    private Task ActivateAuxAsync()
    {
        if (_auxEndpoint == null) return Task.CompletedTask;
        _mirror.StopMirroring();

        if (_auxEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_auxEndpoint.Id, true);
            RefreshDevices();
        }

        if (!_auxEndpoint.IsActive)
        {
            SetStatus("AUX jack is unplugged or unavailable.");
            RefreshDevices();
            return Task.CompletedTask;
        }

        var res = _router.SwitchToEndpoint(_auxEndpoint.Id, GetOutputMuteTargetsExcluding(_auxEndpoint.Id), unmuteTarget: true);
        SetStatus(res.Success ? $"Switched output to AUX ({_auxEndpoint.FriendlyName})." : res.Message);
        RefreshDevices();
        return Task.CompletedTask;
    }

    private async Task TurnOffAuxAndRouteFallbackAsync()
    {
        if (_auxEndpoint == null) return;
        _mirror.StopMirroring();

        var connectedBt = (_selectedBtEndpoint?.IsActive == true ? _selectedBtEndpoint : null)
                          ?? _btEndpoints.FirstOrDefault(b => b.IsActive && !b.IsHandsFree)
                          ?? _btEndpoints.FirstOrDefault(b => b.IsActive);

        AudioEndpointInfo? fallback = connectedBt ?? (_speakersEndpoint?.IsActive == true ? _speakersEndpoint : null);

        if (fallback == null && _selectedBtEndpoint is { IsUnplugged: true })
        {
            SetStatus($"AUX off requested, connecting {_selectedBtEndpoint.ShortName}...");
            var btConn = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            RefreshDevices();
            if (btConn.Success) fallback = _btEndpoints.FirstOrDefault(b => b.IsActive);
            else SetStatus(btConn.Message);
        }

        if (fallback != null)
        {
            var res = _router.SwitchToEndpoint(fallback.Id, new[] { _auxEndpoint.Id }, unmuteTarget: true);
            if (HardDisableAuxCheck.IsChecked == true)
            {
                var vis = _router.SetEndpointVisibility(_auxEndpoint.Id, false);
                SetStatus(vis.Success
                    ? $"AUX disabled in Windows • Playing on {fallback.FriendlyName}"
                    : $"{vis.Message} Playing on {fallback.FriendlyName}.");
            }
            else
            {
                SetStatus(res.Success ? $"AUX turned off (muted) • Playing on {fallback.FriendlyName}" : res.Message);
            }
        }
        else
        {
            _router.SetMute(_auxEndpoint.Id, true);
            if (HardDisableAuxCheck.IsChecked == true) _router.SetEndpointVisibility(_auxEndpoint.Id, false);
            SetStatus("AUX turned off (muted). No connected Bluetooth fallback found.");
        }

        RefreshDevices();
    }

    private async Task ActivateBluetoothAsync()
    {
        _mirror.StopMirroring();
        if (_selectedBtEndpoint == null)
        {
            SetStatus("No Bluetooth headset paired. Opening Windows Bluetooth settings...");
            OpenBluetoothSettings();
            RefreshDevices();
            return;
        }

        if (_selectedBtEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_selectedBtEndpoint.Id, true);
            RefreshDevices();
        }

        if (!_selectedBtEndpoint.IsActive)
        {
            SetStatus($"Connecting to {_selectedBtEndpoint.ShortName}...");
            BtToggle.IsEnabled = false;
            var conn = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            BtToggle.IsEnabled = true;

            await Task.Delay(500);
            RefreshDevices();

            if (!conn.Success && (_selectedBtEndpoint == null || !_selectedBtEndpoint.IsActive))
            {
                SetStatus(conn.Message);
                return;
            }
        }

        var target = _btEndpoints.FirstOrDefault(b => b.Id == _selectedBtEndpoint?.Id && b.IsActive)
                     ?? _btEndpoints.FirstOrDefault(b => b.IsActive && !b.IsHandsFree)
                     ?? _btEndpoints.FirstOrDefault(b => b.IsActive);

        if (target == null)
        {
            SetStatus("Bluetooth headset is not connected yet. Turn on the headset and click Connect.");
            RefreshDevices();
            return;
        }

        var res = _router.SwitchToEndpoint(target.Id, GetOutputMuteTargetsExcluding(target.Id), unmuteTarget: true);

        if (res.Success && HardDisableAuxCheck.IsChecked == true && _auxEndpoint is { IsActive: true })
        {
            var vis = _router.SetEndpointVisibility(_auxEndpoint.Id, false);
            SetStatus(vis.Success
                ? $"Bluetooth ON ({target.FriendlyName}) • AUX disabled"
                : $"Bluetooth ON ({target.FriendlyName}) • AUX muted");
        }
        else
        {
            SetStatus(res.Success ? $"Bluetooth ON ({target.FriendlyName}) • AUX off" : res.Message);
        }

        RefreshDevices();
    }

    private Task TurnOffBluetoothAndRouteFallbackAsync()
    {
        if (_selectedBtEndpoint == null) return Task.CompletedTask;
        _mirror.StopMirroring();

        if (_auxEndpoint != null && (_auxEndpoint.IsActive || _auxEndpoint.IsDisabled))
        {
            if (_auxEndpoint.IsDisabled)
            {
                _router.SetEndpointVisibility(_auxEndpoint.Id, true);
                RefreshDevices();
            }

            if (_auxEndpoint.IsActive)
            {
                _router.SwitchToEndpoint(_auxEndpoint.Id, new[] { _selectedBtEndpoint.Id }, unmuteTarget: true);
                SetStatus($"Bluetooth muted • Switched to AUX ({_auxEndpoint.FriendlyName})");
                RefreshDevices();
                return Task.CompletedTask;
            }
        }

        if (_speakersEndpoint is { IsActive: true })
        {
            _router.SwitchToEndpoint(_speakersEndpoint.Id, new[] { _selectedBtEndpoint.Id }, unmuteTarget: true);
            SetStatus($"Bluetooth muted • Switched to {_speakersEndpoint.FriendlyName}");
        }
        else
        {
            _router.SetMute(_selectedBtEndpoint.Id, true);
            SetStatus("Bluetooth muted.");
        }

        RefreshDevices();
        return Task.CompletedTask;
    }

    private void ActivateSpeakers()
    {
        if (_speakersEndpoint == null) return;
        _mirror.StopMirroring();
        if (_speakersEndpoint.IsDisabled)
        {
            _router.SetEndpointVisibility(_speakersEndpoint.Id, true);
            RefreshDevices();
        }

        var res = _router.SwitchToEndpoint(_speakersEndpoint.Id, GetOutputMuteTargetsExcluding(_speakersEndpoint.Id), unmuteTarget: true);
        SetStatus(res.Success ? $"Switched output to {_speakersEndpoint.FriendlyName}." : res.Message);
        RefreshDevices();
    }

    private IEnumerable<string> GetOutputMuteTargetsExcluding(string activeId)
    {
        if (AutoMuteCheck.IsChecked != true) return Array.Empty<string>();

        var pinned = new HashSet<string>(_appRouter.GetPinnedRenderEndpointIds(), StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        if (_auxEndpoint is { IsActive: true } && _auxEndpoint.Id != activeId && !pinned.Contains(_auxEndpoint.Id)) ids.Add(_auxEndpoint.Id);
        if (_speakersEndpoint is { IsActive: true } && _speakersEndpoint.Id != activeId && !pinned.Contains(_speakersEndpoint.Id)) ids.Add(_speakersEndpoint.Id);
        foreach (var bt in _btEndpoints.Where(b => b.IsActive && b.Id != activeId && !pinned.Contains(b.Id))) ids.Add(bt.Id);
        return ids;
    }

    private void MultiDeviceCheckBox_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;

        var checkedOptions = _multiOptions.Where(o => o.IsCheckable && o.IsChecked).ToList();
        _multiSelectedIds.Clear();
        foreach (var opt in checkedOptions)
        {
            _multiSelectedIds.Add(opt.Id);
        }

        if (checkedOptions.Count == 0)
        {
            _mirror.StopMirroring();
            SetStatus("Select at least 1 output device.");
            RefreshDevices();
            return;
        }

        if (checkedOptions.Count == 1)
        {
            _mirror.StopMirroring();
            var single = checkedOptions[0];
            _router.SwitchToEndpoint(single.Id, GetOutputMuteTargetsExcluding(single.Id), unmuteTarget: true);
            SetStatus($"Single output active: {single.ShortLabel}");
            RefreshDevices();
            return;
        }

        // Prioritize Bluetooth as Primary when mirroring BT + Wired so we can delay wired output to match BT latency
        var allRenders = _router.GetRenderEndpoints();
        var btChecked = checkedOptions.FirstOrDefault(o => o.Category == AudioCategory.Bluetooth);
        var currentDefault = allRenders.FirstOrDefault(r => r.IsDefaultPlayback && r.IsActive && _multiSelectedIds.Contains(r.Id));
        string primaryId = btChecked?.Id ?? currentDefault?.Id ?? checkedOptions[0].Id;
        bool primaryIsBt = btChecked != null;

        var secondaryOptions = checkedOptions
            .Where(o => !string.Equals(o.Id, primaryId, StringComparison.OrdinalIgnoreCase))
            .ToList();
        var secondaryIds = secondaryOptions.Select(o => o.Id).ToList();
        bool hasWiredSecondary = secondaryOptions.Any(o => o.Category is AudioCategory.AuxWired or AudioCategory.BuiltInSpeakers);

        _mirrorHasBtAndWired = primaryIsBt && hasWiredSecondary;
        int initialDelayMs = _mirrorHasBtAndWired ? _btWiredDelayMs : _wiredDelayMs;

        // Ensure primary is default & unmuted, secondaries are unmuted, and unchecked outputs are muted
        _router.SwitchToEndpoint(primaryId, Array.Empty<string>(), unmuteTarget: true);
        foreach (var secId in secondaryIds)
        {
            _router.SetMute(secId, false);
        }
        if (AutoMuteCheck.IsChecked == true)
        {
            foreach (var opt in _multiOptions.Where(o => o.IsCheckable && !_multiSelectedIds.Contains(o.Id)))
            {
                _router.SetMute(opt.Id, true);
            }
        }

        _mirror.StartMirroring(primaryId, secondaryIds, initialDelayMs);
        string names = string.Join(" + ", checkedOptions.Select(o => o.ShortLabel));
        SetStatus($"Mirroring ({names}) • Sync delay {initialDelayMs} ms (slide to fine-tune)");
        RefreshDevices();
    }

    private void StopMultiBtn_Click(object sender, RoutedEventArgs e)
    {
        _mirror.StopMirroring();
        var allRenders = _router.GetRenderEndpoints();
        var primary = allRenders.FirstOrDefault(r => r.IsDefaultPlayback && r.IsActive);
        if (primary != null)
        {
            _router.SwitchToEndpoint(primary.Id, GetOutputMuteTargetsExcluding(primary.Id), unmuteTarget: true);
            SetStatus($"Returned to single output: {primary.FriendlyName}");
        }
        RefreshDevices();
    }

    // --- Microphone Actions ---
    private void AuxMicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _auxMicEndpoint == null) return;
        if (AuxMicToggle.IsChecked == true) ActivateMic(_auxMicEndpoint, "AUX Mic");
        else TurnOffMicAndFallback(_auxMicEndpoint);
    }

    private void BtMicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _selectedBtMicEndpoint == null) return;
        if (BtMicToggle.IsChecked == true) ActivateMic(_selectedBtMicEndpoint, "Bluetooth Mic");
        else TurnOffMicAndFallback(_selectedBtMicEndpoint);
    }

    private void BuiltInMicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _builtInMicEndpoint == null) return;
        if (BuiltInMicToggle.IsChecked == true) ActivateMic(_builtInMicEndpoint, "Laptop Mic");
        else TurnOffMicAndFallback(_builtInMicEndpoint);
    }

    private void OtherMicToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || _selectedOtherMicEndpoint == null) return;
        if (OtherMicToggle.IsChecked == true) ActivateMic(_selectedOtherMicEndpoint, _selectedOtherMicEndpoint.FriendlyName);
        else TurnOffMicAndFallback(_selectedOtherMicEndpoint);
    }

    private void ActivateMic(AudioEndpointInfo target, string label)
    {
        if (target.IsDisabled)
        {
            _router.SetEndpointVisibility(target.Id, true);
            RefreshDevices();
        }

        if (!target.IsActive)
        {
            SetStatus($"{label} is disconnected or unavailable.");
            RefreshDevices();
            return;
        }

        var res = _router.SwitchToEndpoint(target.Id, GetMicMuteTargetsExcluding(target.Id), unmuteTarget: true);
        SetStatus(res.Success ? $"Mic switched to {target.FriendlyName}." : res.Message);
        RefreshDevices();
    }

    private void TurnOffMicAndFallback(AudioEndpointInfo turnedOff)
    {
        AudioEndpointInfo? fallback = new[]
        {
            _builtInMicEndpoint,
            _auxMicEndpoint,
            _btMicEndpoints.FirstOrDefault(m => m.IsActive),
            _otherMicEndpoints.FirstOrDefault(m => m.IsActive)
        }.FirstOrDefault(m => m != null && m.IsActive && m.Id != turnedOff.Id);

        if (fallback != null)
        {
            _router.SwitchToEndpoint(fallback.Id, new[] { turnedOff.Id }, unmuteTarget: true);
            SetStatus($"Muted {turnedOff.ShortName} • Switched mic to {fallback.FriendlyName}");
        }
        else
        {
            _router.SetMute(turnedOff.Id, true);
            SetStatus($"Muted {turnedOff.FriendlyName}.");
        }

        RefreshDevices();
    }

    private IEnumerable<string> GetMicMuteTargetsExcluding(string activeId)
    {
        if (AutoMuteCheck.IsChecked != true) return Array.Empty<string>();

        var pinned = new HashSet<string>(_appRouter.GetPinnedCaptureEndpointIds(), StringComparer.OrdinalIgnoreCase);
        var ids = new List<string>();
        if (_auxMicEndpoint is { IsActive: true } && _auxMicEndpoint.Id != activeId && !pinned.Contains(_auxMicEndpoint.Id)) ids.Add(_auxMicEndpoint.Id);
        if (_builtInMicEndpoint is { IsActive: true } && _builtInMicEndpoint.Id != activeId && !pinned.Contains(_builtInMicEndpoint.Id)) ids.Add(_builtInMicEndpoint.Id);
        foreach (var m in _btMicEndpoints.Where(x => x.IsActive && x.Id != activeId && !pinned.Contains(x.Id))) ids.Add(m.Id);
        foreach (var m in _otherMicEndpoints.Where(x => x.IsActive && x.Id != activeId && !pinned.Contains(x.Id))) ids.Add(m.Id);
        return ids;
    }

    // --- Header & Drag Controls ---
    private async void SwapButton_Click(object sender, RoutedEventArgs e)
    {
        bool auxIsCurrentlyOn = _auxEndpoint is { IsActive: true, IsDefaultPlayback: true, IsMuted: false };
        if (auxIsCurrentlyOn) await ActivateBluetoothAsync();
        else await ActivateAuxAsync();
    }

    private void PinButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinnedOpen = !_isPinnedOpen;
        PinButton.Foreground = _isPinnedOpen
            ? ThemeManager.Current.AccentBrush
            : ThemeManager.Current.TextMutedBrush;
        SetStatus(_isPinnedOpen ? "Dock locked open." : "Auto-collapse to top bar enabled.");
    }

    private void CollapseButton_Click(object sender, RoutedEventArgs e)
    {
        _isPinnedOpen = false;
        PinButton.Foreground = ThemeManager.Current.TextMutedBrush;
        CollapseToThinLine();
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void IslandShell_MouseWheel(object sender, MouseWheelEventArgs e)
    {
        // Let inner ScrollViewers (e.g. Multi-Output list) scroll normally
        if (e.OriginalSource is DependencyObject dep)
        {
            for (DependencyObject? cur = dep; cur != null; cur = VisualTreeHelper.GetParent(cur))
            {
                if (cur is ScrollViewer) return;
                if (cur == IslandShell) break;
            }
        }

        long now = Environment.TickCount64;
        if (now - _lastWheelSwipeTicks < 110) return;
        _lastWheelSwipeTicks = now;

        int dir = e.Delta < 0 ? 1 : -1;
        CycleIslandPage(dir);
        e.Handled = true;
    }

    private void PrevIslandBtn_Click(object sender, RoutedEventArgs e) => CycleIslandPage(-1);
    private void NextIslandBtn_Click(object sender, RoutedEventArgs e) => CycleIslandPage(1);
    private void NavAudioBtn_Click(object sender, RoutedEventArgs e) => SwitchIslandPage(IslandPage.Audio, 0);
    private void NavMediaBtn_Click(object sender, RoutedEventArgs e) => SwitchIslandPage(IslandPage.Media, 0);
    private void NavBatteryBtn_Click(object sender, RoutedEventArgs e) => SwitchIslandPage(IslandPage.Battery, 0);

    private List<IslandPage> GetEnabledPages()
    {
        var pages = new List<IslandPage> { IslandPage.Audio };
        if (_settings.ShowMediaPlayer) pages.Add(IslandPage.Media);
        if (_settings.ShowLaptopBattery || _settings.ShowScreenBrightness) pages.Add(IslandPage.Battery);
        return pages;
    }

    private void CycleIslandPage(int delta)
    {
        var pages = GetEnabledPages();
        if (pages.Count <= 1) return;
        int idx = pages.IndexOf(_activePage);
        if (idx < 0) idx = 0;
        int nextIdx = (idx + delta + pages.Count) % pages.Count;
        SwitchIslandPage(pages[nextIdx], delta);
    }

    private void SwitchIslandPage(IslandPage target, int explicitDir)
    {
        var pages = GetEnabledPages();
        if (!pages.Contains(target)) target = pages[0];
        if (target == _activePage && explicitDir == 0)
        {
            UpdatePageIndicatorVisuals();
            return;
        }

        int dir = explicitDir != 0 ? explicitDir : ((int)target > (int)_activePage ? 1 : -1);
        _activePage = target;

        PillAudioPage.Visibility = target == IslandPage.Audio ? Visibility.Visible : Visibility.Collapsed;
        PillMediaPage.Visibility = target == IslandPage.Media ? Visibility.Visible : Visibility.Collapsed;
        PillBatteryPage.Visibility = target == IslandPage.Battery ? Visibility.Visible : Visibility.Collapsed;

        AudioIslandPage.Visibility = target == IslandPage.Audio ? Visibility.Visible : Visibility.Collapsed;
        MediaIslandPage.Visibility = target == IslandPage.Media ? Visibility.Visible : Visibility.Collapsed;
        BatteryIslandPage.Visibility = target == IslandPage.Battery ? Visibility.Visible : Visibility.Collapsed;

        UpdatePageIndicatorVisuals();
        UpdateHeaderForPage();

        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        double offset = dir >= 0 ? 28 : -28;

        if (_state == IslandState.CompactPill)
        {
            PillCarouselHost.BeginAnimation(OpacityProperty, SmoothAnim(0.25, 1.0, 150, quart));
            PillCarouselSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(offset, 0, 175, quart));
        }
        else if (_state == IslandState.ExpandedDeck && !_isCustomizing)
        {
            MainDeckHost.BeginAnimation(OpacityProperty, SmoothAnim(0.25, 1.0, 165, quart));
            DeckCarouselSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(offset * 1.25, 0, 190, quart));
            SpringExpandedHeightToFit();
        }

        if (target == IslandPage.Battery)
        {
            _ = RefreshTelemetryAsync();
            if (_settings.ShowScreenBrightness)
            {
                _ = RefreshDisplaysBrightnessAsync();
            }
        }
        else if (target == IslandPage.Media)
        {
            UpdateMediaProgressVisuals();
        }
        UpdateMediaProgressState();
        UpdatePeakSamplerTargets();
    }

    private void SpringExpandedHeightToFit()
    {
        if (_state != IslandState.ExpandedDeck) return;
        ExpandedDeckView.Measure(new Size(ExpandedWidth - 2, double.PositiveInfinity));
        double targetHeight = Math.Clamp(ExpandedDeckView.DesiredSize.Height + 6, 170, 520);
        double curH = double.IsNaN(IslandShell.Height) ? IslandShell.ActualHeight : IslandShell.Height;
        if (curH <= 0) curH = targetHeight;
        _springH.Value = curH;
        IslandShell.Height = curH;
        _springH.Target = targetHeight;
        StartSpringLoop();
    }

    internal static double ComputeSegmentSlotOffset(
        int slotIndex,
        double actualCellWidth,
        double fallbackStripWidth,
        int visibleColumnCount)
    {
        int cols = Math.Max(1, visibleColumnCount);
        int slot = Math.Clamp(slotIndex, 0, cols - 1);
        double cellWidth = actualCellWidth > 1.0
            ? actualCellWidth
            : Math.Max(40.0, fallbackStripWidth / cols);
        return slot * cellWidth;
    }

    private void UpdateAudioSubTabVisuals()
    {
        var p = ThemeManager.Current;
        OutputTabBtn.Foreground = _activeAudioSubTab == AudioSubTab.Outputs ? p.TextPrimaryBrush : p.TextMutedBrush;
        MicTabBtn.Foreground = _activeAudioSubTab == AudioSubTab.Mics ? p.TextPrimaryBrush : p.TextMutedBrush;
        AppsTabBtn.Foreground = _activeAudioSubTab == AudioSubTab.Apps ? p.TextPrimaryBrush : p.TextMutedBrush;
    }

    private void UpdateSubTabIndicatorPosition(bool animate)
    {
        double settledCellW = Math.Abs(IslandShell.ActualWidth - ExpandedWidth) <= 1.5 && TabIndicator.ActualWidth > 1.0
            ? TabIndicator.ActualWidth
            : 0;
        double targetX = ComputeSegmentSlotOffset(
            (int)_activeAudioSubTab,
            settledCellW,
            ExpandedWidth - ExpandedStripHorizontalChrome,
            3);

        if (animate && TabIndicator.IsVisible && TabIndicator.ActualWidth > 1.0)
        {
            TabIndicatorSlide.BeginAnimation(
                TranslateTransform.XProperty,
                SmoothAnim(targetX, 165, new QuarticEase { EasingMode = EasingMode.EaseOut }));
        }
        else
        {
            TabIndicatorSlide.BeginAnimation(TranslateTransform.XProperty, null);
            TabIndicatorSlide.X = targetX;
        }
    }

    private void TabIndicator_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) <= 0.25) return;
        double x = ComputeSegmentSlotOffset(
            (int)_activeAudioSubTab,
            e.NewSize.Width,
            ExpandedWidth - ExpandedStripHorizontalChrome,
            3);
        TabIndicatorSlide.BeginAnimation(TranslateTransform.XProperty, null);
        TabIndicatorSlide.X = x;
    }

    private void IslandNavIndicator_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (Math.Abs(e.NewSize.Width - e.PreviousSize.Width) <= 0.25) return;
        var pages = GetEnabledPages();
        int visualSlot = Math.Max(0, pages.IndexOf(_activePage));
        double x = ComputeSegmentSlotOffset(
            visualSlot,
            e.NewSize.Width,
            ExpandedWidth - ExpandedStripHorizontalChrome,
            pages.Count);
        IslandNavSlide.BeginAnimation(TranslateTransform.XProperty, null);
        IslandNavSlide.X = x;
    }

    private void UpdatePageIndicatorVisuals(bool animateSlide = true)
    {
        var p = ThemeManager.Current;
        var activeFill = p.TextPrimaryBrush;
        var idleFill = p.StepIdleBrush;
        PillDot0.Fill = _activePage == IslandPage.Audio ? activeFill : idleFill;
        PillDot1.Fill = _activePage == IslandPage.Media ? activeFill : idleFill;
        PillDot2.Fill = _activePage == IslandPage.Battery ? activeFill : idleFill;

        var pages = GetEnabledPages();
        PillDot1.Visibility = pages.Contains(IslandPage.Media) ? Visibility.Visible : Visibility.Collapsed;
        PillDot2.Visibility = pages.Contains(IslandPage.Battery) ? Visibility.Visible : Visibility.Collapsed;

        NavMediaBtn.Visibility = pages.Contains(IslandPage.Media) ? Visibility.Visible : Visibility.Collapsed;
        NavBatteryBtn.Visibility = pages.Contains(IslandPage.Battery) ? Visibility.Visible : Visibility.Collapsed;

        int cols = pages.Count;
        if (IslandSwitcherStrip.Child is Grid navGrid && navGrid.ColumnDefinitions.Count == 3)
        {
            navGrid.ColumnDefinitions[1].Width = pages.Contains(IslandPage.Media) ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
            navGrid.ColumnDefinitions[2].Width = pages.Contains(IslandPage.Battery) ? new GridLength(1, GridUnitType.Star) : new GridLength(0);
        }

        int visualSlot = Math.Max(0, pages.IndexOf(_activePage));
        bool isSettledExpanded = ExpandedDeckView.IsVisible
                                 && IslandNavIndicator.ActualWidth > 1.0
                                 && Math.Abs(IslandShell.ActualWidth - ExpandedWidth) <= 1.5;
        double measuredCellW = isSettledExpanded ? IslandNavIndicator.ActualWidth : 0;
        double targetX = ComputeSegmentSlotOffset(
            visualSlot,
            measuredCellW,
            ExpandedWidth - ExpandedStripHorizontalChrome,
            cols);

        if (animateSlide && _state == IslandState.ExpandedDeck && IslandNavIndicator.IsVisible && IslandNavIndicator.ActualWidth > 1.0)
        {
            IslandNavSlide.BeginAnimation(
                TranslateTransform.XProperty,
                SmoothAnim(targetX, 175, new QuarticEase { EasingMode = EasingMode.EaseOut }));
        }
        else
        {
            IslandNavSlide.BeginAnimation(TranslateTransform.XProperty, null);
            IslandNavSlide.X = targetX;
        }

        var activeTxt = p.TextPrimaryBrush;
        var idleTxt = p.TextMutedBrush;
        NavAudioBtn.Foreground = _activePage == IslandPage.Audio ? activeTxt : idleTxt;
        NavMediaBtn.Foreground = _activePage == IslandPage.Media ? activeTxt : idleTxt;
        NavBatteryBtn.Foreground = _activePage == IslandPage.Battery ? activeTxt : idleTxt;
    }

    private void UpdateHeaderForPage()
    {
        var p = ThemeManager.Current;
        var accent = p.AccentColor;
        var neutral = p.TextPrimaryColor;
        if (_isCustomizing)
        {
            IslandTitleText.Text = "Customize Dock";
            SetHeaderBadge("IconSettings", accent);
            ApplyKeylineTint(accent);
            return;
        }

        switch (_activePage)
        {
            case IslandPage.Audio:
                IslandTitleText.Text = "Audio Dock";
                SetHeaderBadge("IconHeadphones", neutral);
                ApplyKeylineTint(neutral);
                break;
            case IslandPage.Media:
                IslandTitleText.Text = _lastMedia.HasSession ? _lastMedia.SourceApp : "Media";
                SetHeaderBadge("IconMusic", neutral);
                ApplyKeylineTint(neutral);
                break;
            case IslandPage.Battery:
                IslandTitleText.Text = "Power & System";
                SetHeaderBadge("IconBolt", accent);
                ApplyKeylineTint(accent);
                break;
        }
    }

    private void ApplyKeylineTint(Color accent)
    {
        AmbientGlowColorStop.Color = Color.FromArgb(0x00, accent.R, accent.G, accent.B);
        IslandShell.BorderBrush = ThemeManager.Current.ChassisBorderBrush;
    }

    private void SetHeaderBadge(string iconKey, Color accent)
    {
        if (System.Windows.Application.Current.TryFindResource(iconKey) is Geometry geo)
        {
            HeaderIconPath.Data = geo;
            if (_cachedHeaderBrush == null || _cachedHeaderAccent != accent)
            {
                _cachedHeaderBrush = CreateFrozenBrush(accent);
                _cachedHeaderAccent = accent;
            }
            HeaderIconPath.Fill = _cachedHeaderBrush;
        }
        var p = ThemeManager.Current;
        HeaderIconCircle.Background = p.ElevatedBrush;
        HeaderIconCircle.BorderBrush = p.ControlBorderBrush;
    }

    private void IslandShell_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ButtonState != MouseButtonState.Pressed) return;

        if (_state == IslandState.ThinLine)
        {
            if (e.ClickCount == 2)
            {
                PositionTopCenter();
                return;
            }
            ExpandToDeck();
            return;
        }

        if (_state == IslandState.CompactPill)
        {
            if (IsInteractiveControl(e.OriginalSource as DependencyObject, includeCheckBox: true)) return;
            _pillPressPoint = e.GetPosition(IslandShell);
            _pillPressTracking = true;
            _swipeTrackingDeck = false;
            _swipeDragMoved = false;
            IslandShell.CaptureMouse();
            return;
        }

        if (e.OriginalSource is DependencyObject dep)
        {
            // Dragging top header bar moves the floating Island across monitors
            if (IsDescendantOf(dep, ExpandedHeaderBar) && !IsInteractiveControl(dep, includeCheckBox: false))
            {
                _animateWindowPos = false;
                _isDragging = true;
                try { DragMove(); }
                catch { }
                finally { _isDragging = false; }
                return;
            }

            // Dragging anywhere inside the Expanded Island body (outside buttons/sliders/combos/checkboxes/scrubber) slides between Islands
            if (!_isCustomizing
                && !IsDescendantOf(dep, MediaProgressScrubber)
                && !IsInteractiveControl(dep, includeCheckBox: true))
            {
                _pillPressPoint = e.GetPosition(IslandShell);
                _pillPressTracking = true;
                _swipeTrackingDeck = true;
                _swipeDragMoved = false;
                IslandShell.CaptureMouse();
            }
        }
    }

    private void IslandShell_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_pillPressTracking || e.LeftButton != MouseButtonState.Pressed) return;

        var pt = e.GetPosition(IslandShell);
        double dx = pt.X - _pillPressPoint.X;
        double dy = pt.Y - _pillPressPoint.Y;

        if (!_swipeDragMoved)
        {
            if (Math.Abs(dx) < 6) return;
            if (_swipeTrackingDeck && Math.Abs(dx) < Math.Abs(dy) * 0.75) return;
            _swipeDragMoved = true;

            if (_swipeTrackingDeck)
            {
                DeckCarouselSlide.BeginAnimation(TranslateTransform.XProperty, null);
                MainDeckHost.BeginAnimation(OpacityProperty, null);
            }
            else
            {
                PillCarouselSlide.BeginAnimation(TranslateTransform.XProperty, null);
                PillCarouselHost.BeginAnimation(OpacityProperty, null);
            }
        }

        if (_swipeTrackingDeck)
        {
            DeckCarouselSlide.X = Math.Clamp(dx * 0.78, -92, 92);
            MainDeckHost.Opacity = Math.Max(0.38, 1.0 - Math.Abs(dx) / 145.0);
        }
        else
        {
            PillCarouselSlide.X = Math.Clamp(dx * 0.85, -72, 72);
            PillCarouselHost.Opacity = Math.Max(0.42, 1.0 - Math.Abs(dx) / 115.0);
        }
    }

    private void IslandShell_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_pillPressTracking) return;
        bool wasDeck = _swipeTrackingDeck;
        bool moved = _swipeDragMoved;
        _pillPressTracking = false;
        _swipeTrackingDeck = false;
        _swipeDragMoved = false;
        if (IslandShell.IsMouseCaptured)
        {
            IslandShell.ReleaseMouseCapture();
        }

        var releasePt = e.GetPosition(IslandShell);
        double dx = releasePt.X - _pillPressPoint.X;
        double threshold = wasDeck ? 28.0 : 20.0;

        if (Math.Abs(dx) >= threshold && GetEnabledPages().Count > 1)
        {
            CycleIslandPage(dx < 0 ? 1 : -1);
            return;
        }

        if (moved)
        {
            ResetCarouselSnapBack(wasDeck);
            return;
        }

        if (!wasDeck && _state == IslandState.CompactPill)
        {
            ExpandToDeck();
        }
    }

    private void IslandShell_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_pillPressTracking) return;
        bool wasDeck = _swipeTrackingDeck;
        _pillPressTracking = false;
        _swipeTrackingDeck = false;
        _swipeDragMoved = false;
        ResetCarouselSnapBack(wasDeck);
    }

    private void ResetCarouselSnapBack(bool deck)
    {
        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        if (deck)
        {
            MainDeckHost.BeginAnimation(OpacityProperty, SmoothAnim(1.0, 140, quart));
            DeckCarouselSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(0, 170, quart));
        }
        else
        {
            PillCarouselHost.BeginAnimation(OpacityProperty, SmoothAnim(1.0, 140, quart));
            PillCarouselSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(0, 170, quart));
        }
    }

    private static bool IsInteractiveControl(DependencyObject? leaf, bool includeCheckBox)
    {
        for (DependencyObject? cur = leaf; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur is ButtonBase or Slider or ComboBox)
            {
                return true;
            }
            if (includeCheckBox && cur is CheckBox)
            {
                return true;
            }
        }
        return false;
    }

    private static bool IsDescendantOf(DependencyObject? leaf, DependencyObject ancestor)
    {
        for (DependencyObject? cur = leaf; cur != null; cur = VisualTreeHelper.GetParent(cur))
        {
            if (cur == ancestor) return true;
        }
        return false;
    }

    private static void AttachContinuousDragSlider(Slider slider)
    {
        bool dragging = false;

        void SetFromPointer(System.Windows.Input.MouseEventArgs args)
        {
            double w = slider.ActualWidth;
            if (w <= 0) return;
            double x = Math.Clamp(args.GetPosition(slider).X, 0.0, w);
            double ratio = x / w;
            slider.Value = slider.Minimum + (slider.Maximum - slider.Minimum) * ratio;
        }

        slider.PreviewMouseLeftButtonDown += (_, e) =>
        {
            e.Handled = true;
            dragging = true;
            slider.CaptureMouse();
            SetFromPointer(e);
        };
        slider.PreviewMouseMove += (_, e) =>
        {
            if (!dragging || e.LeftButton != MouseButtonState.Pressed) return;
            e.Handled = true;
            SetFromPointer(e);
        };
        slider.PreviewMouseLeftButtonUp += (_, e) =>
        {
            if (!dragging) return;
            dragging = false;
            if (slider.IsMouseCaptured) slider.ReleaseMouseCapture();
            e.Handled = true;
            SetFromPointer(e);
        };
        slider.LostMouseCapture += (_, _) => dragging = false;
    }

    // --- Volume / Gain Sliders & Mutes ---
    private void ApplyLocalSliderOutputVolume(AudioEndpointInfo? endpoint, int pct, TextBlock label)
    {
        label.Text = $"{pct}%";
        if (endpoint is not { IsActive: true }) return;
        endpoint.VolumePercent = pct;
        _router.SetVolume(endpoint.Id, pct);
        if (pct > 0 && endpoint.IsMuted)
        {
            endpoint.IsMuted = false;
            _router.SetMute(endpoint.Id, false);
            SyncOutputMuteToggleUi(endpoint);
        }
        if (endpoint.IsDefaultPlayback || _mirror.IsRunning)
        {
            _peakSampler.ApplyVolumeHint(endpoint.Id, pct / 100f, endpoint.IsMuted);
            if (pct == 0) _smoothedOutLevel = 0.0;
            else _smoothedOutLevel = Math.Min(_smoothedOutLevel, _peakSampler.LatestOutPeak);
            RenderCurrentOutMeterVisuals();
        }
    }

    private void SyncOutputMuteToggleUi(AudioEndpointInfo endpoint)
    {
        bool prev = _isUpdatingUi;
        _isUpdatingUi = true;
        try
        {
            if (_auxEndpoint != null && string.Equals(_auxEndpoint.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase))
            {
                AuxMuteToggle.IsChecked = endpoint.IsMuted;
            }
            else if (_selectedBtEndpoint != null && string.Equals(_selectedBtEndpoint.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase))
            {
                BtMuteToggle.IsChecked = endpoint.IsMuted;
            }
            else if (_speakersEndpoint != null && string.Equals(_speakersEndpoint.Id, endpoint.Id, StringComparison.OrdinalIgnoreCase))
            {
                SpeakersMuteToggle.IsChecked = endpoint.IsMuted;
            }
        }
        finally
        {
            _isUpdatingUi = prev;
        }
    }

    private void AuxVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _auxEndpoint is not { IsActive: true }) return;
        ApplyLocalSliderOutputVolume(_auxEndpoint, (int)Math.Round(e.NewValue), AuxVolumeLabel);
    }

    private void BtVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _selectedBtEndpoint is not { IsActive: true }) return;
        ApplyLocalSliderOutputVolume(_selectedBtEndpoint, (int)Math.Round(e.NewValue), BtVolumeLabel);
    }

    private void AuxMicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _auxMicEndpoint is not { IsActive: true }) return;
        int pct = (int)Math.Round(e.NewValue);
        _auxMicEndpoint.VolumePercent = pct;
        AuxMicVolLabel.Text = $"{pct}%";
        _router.SetVolume(_auxMicEndpoint.Id, pct);
    }

    private void BtMicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _selectedBtMicEndpoint is not { IsActive: true }) return;
        int pct = (int)Math.Round(e.NewValue);
        _selectedBtMicEndpoint.VolumePercent = pct;
        BtMicVolLabel.Text = $"{pct}%";
        _router.SetVolume(_selectedBtMicEndpoint.Id, pct);
    }

    private void BuiltInMicSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _builtInMicEndpoint is not { IsActive: true }) return;
        int pct = (int)Math.Round(e.NewValue);
        _builtInMicEndpoint.VolumePercent = pct;
        BuiltInMicVolLabel.Text = $"{pct}%";
        _router.SetVolume(_builtInMicEndpoint.Id, pct);
    }

    private void SyncDelaySlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (!IsLoaded || _isUpdatingUi || SyncDelayLabel == null) return;
        int ms = (int)Math.Round(e.NewValue);
        if (_mirrorHasBtAndWired) _btWiredDelayMs = ms;
        else _wiredDelayMs = ms;
        _mirror.SyncDelayMs = ms;
        SyncDelayLabel.Text = $"{ms} ms";
    }

    private void SpeakersVolumeSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingUi || _speakersEndpoint is not { IsActive: true }) return;
        ApplyLocalSliderOutputVolume(_speakersEndpoint, (int)Math.Round(e.NewValue), SpeakersVolumeLabel);
    }

    private void ToggleEndpointMute(AudioEndpointInfo? endpoint, ToggleButton toggle, string label)
    {
        if (_isUpdatingUi || endpoint is not { IsActive: true }) return;
        bool mute = toggle.IsChecked == true;
        _router.SetMute(endpoint.Id, mute);
        SetStatus(mute ? $"Muted {label}." : $"Unmuted {label}.");
        RefreshDevices();
    }

    private void AuxMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_auxEndpoint, AuxMuteToggle, _auxEndpoint?.FriendlyName ?? "AUX");

    private void BtMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_selectedBtEndpoint, BtMuteToggle, _selectedBtEndpoint?.FriendlyName ?? "Bluetooth");

    private void SpeakersMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_speakersEndpoint, SpeakersMuteToggle, _speakersEndpoint?.FriendlyName ?? "Speakers");

    private void MultiRowMuteToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi || sender is not ToggleButton btn || btn.Tag is not string id) return;
        bool mute = btn.IsChecked == true;
        _router.SetMute(id, mute);
        var opt = _multiOptions.FirstOrDefault(o => o.Id == id);
        SetStatus(mute ? $"Muted {opt?.ShortLabel ?? "device"}." : $"Unmuted {opt?.ShortLabel ?? "device"}.");
        RefreshDevices();
    }

    private void AuxMicMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_auxMicEndpoint, AuxMicMuteToggle, _auxMicEndpoint?.FriendlyName ?? "AUX Mic");

    private void BtMicMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_selectedBtMicEndpoint, BtMicMuteToggle, _selectedBtMicEndpoint?.FriendlyName ?? "Bluetooth Mic");

    private void BuiltInMicMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_builtInMicEndpoint, BuiltInMicMuteToggle, _builtInMicEndpoint?.FriendlyName ?? "Laptop Mic");

    private void OtherMicMuteToggle_Click(object sender, RoutedEventArgs e) =>
        ToggleEndpointMute(_selectedOtherMicEndpoint, OtherMicMuteToggle, _selectedOtherMicEndpoint?.FriendlyName ?? "Other Mic");

    private void ShowAuxMicCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _settings.ShowAuxJackMic = ShowAuxMicCheck.IsChecked == true;
        _settings.Save();
        RefreshDevices();
    }

    private void AutoMuteCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _settings.MuteInactiveDevices = AutoMuteCheck.IsChecked == true;
        _settings.Save();
    }

    // --- Selectors ---
    private void BtDeviceSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        int idx = BtDeviceSelector.SelectedIndex;
        if (idx >= 0 && idx < _btEndpoints.Count)
        {
            _selectedBtEndpoint = _btEndpoints[idx];
            _preferredBtId = _selectedBtEndpoint.Id;
            RefreshDevices();
        }
    }

    private void BtMicSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        int idx = BtMicSelector.SelectedIndex;
        if (idx >= 0 && idx < _btMicEndpoints.Count)
        {
            _selectedBtMicEndpoint = _btMicEndpoints[idx];
            _preferredBtMicId = _selectedBtMicEndpoint.Id;
            RefreshDevices();
        }
    }

    private void OtherMicSelector_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_isUpdatingUi) return;
        int idx = OtherMicSelector.SelectedIndex;
        if (idx >= 0 && idx < _otherMicEndpoints.Count)
        {
            _selectedOtherMicEndpoint = _otherMicEndpoints[idx];
            _preferredOtherMicId = _selectedOtherMicEndpoint.Id;
            RefreshDevices();
        }
    }

    private void ComboBox_DropDownClosed(object? sender, EventArgs e)
    {
        if (!ShouldStayVisible())
        {
            _collapseTimer.Stop();
            _collapseTimer.Start();
        }
    }

    private async void BtConnectSettingsBtn_Click(object sender, RoutedEventArgs e)
    {
        if (_selectedBtEndpoint != null)
        {
            SetStatus($"Connecting {_selectedBtEndpoint.ShortName}...");
            var res = await _router.TryConnectBluetoothAudioAsync(_selectedBtEndpoint.ShortName);
            await Task.Delay(400);
            RefreshDevices();
            if (res.Success)
            {
                await ActivateBluetoothAsync();
                return;
            }
            SetStatus($"{res.Message} Opening Bluetooth settings...");
        }
        OpenBluetoothSettings();
    }

    private void HardDisableAuxCheck_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;
        _settings.HardDisableAux = HardDisableAuxCheck.IsChecked == true;
        _settings.Save();
        if (HardDisableAuxCheck.IsChecked == false && _auxEndpoint is { IsDisabled: true })
        {
            _router.SetEndpointVisibility(_auxEndpoint.Id, true);
            RefreshDevices();
            SetStatus("AUX endpoint re-enabled in Windows.");
        }
    }

    private async Task RefreshTelemetryAsync()
    {
        if (_telemetryRefreshInFlight) return;
        _telemetryRefreshInFlight = true;
        try
        {
            var snap = await Task.Run(() => _telemetry.CaptureSnapshot(includeBluetoothBattery: true));
            if (!IsLoaded) return;

            var p = ThemeManager.Current;
            var primary = p.TextPrimaryBrush;
            var secondary = p.TextSecondaryBrush;
            var accentBrush = p.AccentBrush;

            if (_settings.ShowLaptopBattery && snap.HasLaptopBattery)
            {
                LaptopRingCard.Visibility = Visibility.Visible;
                var laptopBrush = (snap.LaptopBatteryPercent <= 20 && !snap.IsPluggedIn) ? accentBrush : primary;

                DeckLaptopRing.Percent = snap.LaptopBatteryPercent;
                DeckLaptopRing.DisplayText = $"{snap.LaptopBatteryPercent}%";
                DeckLaptopRing.RingBrush = laptopBrush;
                DeckLaptopSubText.Text = snap.IsPluggedIn ? "Charging" : "Battery";

                PillLaptopRing.Percent = snap.LaptopBatteryPercent;
                PillLaptopRing.RingBrush = laptopBrush;
                PillLaptopPctText.Text = snap.IsPluggedIn ? $"+{snap.LaptopBatteryPercent}%" : $"{snap.LaptopBatteryPercent}%";
                if (System.Windows.Application.Current.TryFindResource(snap.IsPluggedIn ? "IconBolt" : "IconLaptop") is Geometry lg)
                {
                    DeckLaptopRing.GlyphData = lg;
                    PillLaptopRing.GlyphData = lg;
                }
            }
            else
            {
                LaptopRingCard.Visibility = Visibility.Collapsed;
            }

            if (_settings.ShowBluetoothBatteries && snap.BluetoothBatteries.Count > 0)
            {
                DeckBtBatteryRings.Visibility = Visibility.Visible;
                DeckBtBatteryRings.ItemsSource = snap.BluetoothBatteries
                    .Select(b => new BtRingItem
                    {
                        Name = b.DeviceName,
                        Percent = b.Percent,
                        PercentText = $"{b.Percent}%"
                    })
                    .ToList();

                var firstBt = snap.BluetoothBatteries[0];
                PillBtRingGroup.Visibility = _settings.ShowPillBattery ? Visibility.Visible : Visibility.Collapsed;
                PillBtRing.Percent = firstBt.Percent;
                PillBtRing.RingBrush = firstBt.Percent <= 20 ? accentBrush : secondary;
                PillBtPctText.Text = $"{firstBt.Percent}%";
            }
            else
            {
                DeckBtBatteryRings.ItemsSource = null;
                DeckBtBatteryRings.Visibility = Visibility.Collapsed;
                PillBtRingGroup.Visibility = Visibility.Collapsed;
            }

            if (_settings.ShowSystemStats)
            {
                DeckRamRing.Percent = snap.RamUsagePercent;
                DeckRamRing.DisplayText = $"{snap.RamUsagePercent}%";
                DeckCpuRing.Percent = snap.SystemCpuPercent;
                DeckCpuRing.DisplayText = $"{snap.SystemCpuPercent}%";
                DeckClockText.Text = DateTime.Now.ToString("h:mm tt");
                DeckDateText.Text = DateTime.Now.ToString("ddd, MMM d");
            }
        }
        finally
        {
            _telemetryRefreshInFlight = false;
        }
    }

    private async Task RefreshDisplaysBrightnessAsync(bool restoreSaved = false)
    {
        if (!_settings.ShowScreenBrightness)
        {
            DisplaysBrightnessCard.Visibility = Visibility.Collapsed;
            _displayRows = new List<DisplayBrightnessRow>();
            DisplaysBrightnessList.ItemsSource = null;
            return;
        }

        DisplaysBrightnessCard.Visibility = Visibility.Visible;
        if (_displayRefreshInFlight) return;
        _displayRefreshInFlight = true;
        try
        {
            var savedToRestore = restoreSaved && _settings.DisplayBrightnessLevels.Count > 0
                ? new Dictionary<string, int>(_settings.DisplayBrightnessLevels, StringComparer.OrdinalIgnoreCase)
                : null;
            var items = await Task.Run(() => _brightness.GetDisplays(savedToRestore));
            if (!IsLoaded || !_settings.ShowScreenBrightness) return;

            var rows = items.Select(d =>
            {
                var row = new DisplayBrightnessRow
                {
                    Id = d.Id,
                    Name = d.Name,
                    KindLabel = d.IsSoftware ? "Soft Dim" : (d.IsInternal ? "Built-in" : "External"),
                    IsSupported = d.IsSupported,
                    UnsupportedReason = d.UnsupportedReason
                };
                row.BrightnessPercent = d.BrightnessPercent;
                return row;
            }).ToList();

            _isUpdatingDisplaySliders = true;
            try
            {
                _displayRows = rows;
                DisplaysBrightnessList.ItemsSource = _displayRows;
                NoDisplaysText.Visibility = rows.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
                if (rows.Count == 0)
                {
                    NoDisplaysText.Text = "No adjustable displays detected.";
                }
            }
            finally
            {
                _isUpdatingDisplaySliders = false;
            }

            if (_activePage == IslandPage.Battery && _state == IslandState.ExpandedDeck && !_isCustomizing)
            {
                SpringExpandedHeightToFit();
            }
        }
        finally
        {
            _displayRefreshInFlight = false;
        }
    }

    private void RefreshDisplaysBtn_Click(object sender, RoutedEventArgs e)
    {
        _ = RefreshDisplaysBrightnessAsync();
    }

    private void DisplayBrightnessSlider_Loaded(object sender, RoutedEventArgs e)
    {
        if (sender is Slider slider && !_attachedDisplaySliders.TryGetValue(slider, out _))
        {
            _attachedDisplaySliders.Add(slider, new object());
            AttachContinuousDragSlider(slider);
        }
    }

    private void FlushPendingBrightnessSave()
    {
        _brightnessSaveDebounceTimer.Stop();
        if (!_hasPendingBrightnessSave) return;
        _hasPendingBrightnessSave = false;
        _settings.Save();
    }

    private void SleepDvdBtn_Click(object sender, RoutedEventArgs e)
    {
        LaunchDvdSleepMode();
    }

    private void LaunchDvdSleepMode()
    {
        _isPinnedOpen = false;
        PinButton.Foreground = ThemeManager.Current.TextMutedBrush;
        _collapseTimer.Stop();
        CollapseToThinLine();
        DvdScreensaverCoordinator.Start(onAfterWake: () => Dispatcher.BeginInvoke(() =>
        {
            UpdatePeakSamplerTargets();
            EnsureTopmostNoActivate();
        }));
        UpdatePeakSamplerTargets();
    }

    private void DisplayBrightnessSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        if (_isUpdatingDisplaySliders || _isUpdatingUi) return;
        if (sender is not Slider slider || slider.Tag is not string displayId || string.IsNullOrWhiteSpace(displayId)) return;

        int pct = (int)Math.Round(e.NewValue);
        var row = _displayRows.FirstOrDefault(r => string.Equals(r.Id, displayId, StringComparison.Ordinal));
        if (row != null)
        {
            row.BrightnessPercent = pct;
        }

        _settings.DisplayBrightnessLevels[displayId] = pct;
        _hasPendingBrightnessSave = true;
        _brightnessSaveDebounceTimer.Stop();
        _brightnessSaveDebounceTimer.Start();

        _brightness.QueueSetBrightness(displayId, pct, (_, ok, err) =>
        {
            if (!ok && !string.IsNullOrWhiteSpace(err))
            {
                Dispatcher.BeginInvoke(() => SetStatus($"Display brightness: {err}"));
            }
        });
    }

    private void UpdateMediaUi(MediaSessionSnapshot snap)
    {
        _lastMedia = snap;
        OnLyricsMediaChanged(snap);

        var activeKind = GetActiveOrPreferredMusicKind();
        string providerLabel = activeKind == MusicAppKind.YouTubeMusic ? "YouTube Music" : "Spotify";

        if (!snap.HasSession)
        {
            MediaSourceBadge.Visibility = Visibility.Collapsed;
            MediaStatusTag.Text = _isLaunchingMusicApp ? $"Starting {providerLabel}..." : "Ready";
            MediaTitleText.Text = $"Play {providerLabel}";
            MediaArtistText.Text = _isLaunchingMusicApp
                ? "Launching in hidden tray..."
                : "Click ▶ to launch & play";
            MediaAlbumArt.Visibility = Visibility.Collapsed;
            MediaFallbackIcon.Visibility = Visibility.Visible;
            PillMediaArt.Visibility = Visibility.Collapsed;
            PillMediaFallbackIcon.Visibility = Visibility.Visible;
            MediaPrevBtn.IsEnabled = false;
            MediaPlayPauseBtn.IsEnabled = !_isLaunchingMusicApp;
            MediaNextBtn.IsEnabled = false;
            PillPlayBtn.IsEnabled = !_isLaunchingMusicApp;
            SetPlayIcons(isPlaying: false);
        }
        else
        {
            MediaSourceBadge.Visibility = Visibility.Visible;
            MediaSourceText.Text = snap.SourceApp;
            bool isYtMusic = IsYouTubeMusicSource(snap.SourceApp);
            var tp = ThemeManager.Current;
            MediaSourceBadge.Background = tp.WellBrush;
            MediaSourceText.Foreground = isYtMusic ? tp.AccentBrush : tp.TextPrimaryBrush;

            MediaStatusTag.Text = snap.IsPlaying ? "PLAYING" : "PAUSED";
            MediaTitleText.Text = snap.Title;
            MediaArtistText.Text = string.IsNullOrWhiteSpace(snap.Artist) ? snap.SourceApp : snap.Artist;
            MediaPrevBtn.IsEnabled = true;
            MediaPlayPauseBtn.IsEnabled = true;
            MediaNextBtn.IsEnabled = true;
            PillPlayBtn.IsEnabled = true;
            SetPlayIcons(snap.IsPlaying);

            if (snap.Thumbnail != null)
            {
                MediaAlbumArt.Source = snap.Thumbnail;
                MediaAlbumArt.Visibility = Visibility.Visible;
                MediaFallbackIcon.Visibility = Visibility.Collapsed;
                PillMediaArt.Source = snap.Thumbnail;
                PillMediaArt.Visibility = Visibility.Visible;
                PillMediaFallbackIcon.Visibility = Visibility.Collapsed;
            }
            else
            {
                MediaAlbumArt.Visibility = Visibility.Collapsed;
                MediaFallbackIcon.Visibility = Visibility.Visible;
                PillMediaArt.Visibility = Visibility.Collapsed;
                PillMediaFallbackIcon.Visibility = Visibility.Visible;
            }
        }

        UpdateMusicWindowAndProviderUi();
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
        UpdateCompactPillMediaAndRoute();
        UpdateMediaProgressVisuals();
        UpdateMediaProgressState();
        UpdatePeakSamplerTargets();
        if (_activePage == IslandPage.Media)
        {
            UpdateHeaderForPage();
        }
    }

    private void UpdateMediaProgressState()
    {
        bool shouldTick = _state != IslandState.ThinLine
                          && _activePage == IslandPage.Media
                          && _lastMedia.HasSession
                          && _lastMedia.IsPlaying
                          && _lastMedia.Duration > TimeSpan.Zero;

        TimeSpan desiredInterval = _lyricsOpen && _lyricsResult is { Found: true, Synced: true }
            ? TimeSpan.FromMilliseconds(200)
            : TimeSpan.FromMilliseconds(500);
        if (_mediaProgressTimer.Interval != desiredInterval)
        {
            _mediaProgressTimer.Interval = desiredInterval;
        }

        if (shouldTick)
        {
            if (!_mediaProgressTimer.IsEnabled)
            {
                _mediaProgressTimer.Start();
            }
        }
        else if (_mediaProgressTimer.IsEnabled)
        {
            _mediaProgressTimer.Stop();
        }
    }

    private void UpdateMediaProgressVisuals()
    {
        var p = ThemeManager.Current;
        MediaProgressStart.Color = p.AccentColor;
        MediaProgressEnd.Color = p.TextPrimaryColor;
        PillMediaProgressFill.Background = p.AccentBrush;

        if (!_lastMedia.HasSession || _lastMedia.Duration <= TimeSpan.Zero)
        {
            MediaProgressScale.ScaleX = 0;
            PillMediaProgressScale.ScaleX = 0;
            MediaScrubThumbTranslate.X = 0;
            MediaScrubThumb.Opacity = 0;
            MediaElapsedText.Text = "0:00";
            MediaDurationText.Text = _lastMedia.HasSession ? "Live" : "--:--";
            return;
        }

        if (_isScrubbingMedia)
        {
            ApplyScrubberPreviewVisuals(_scrubPreviewRatio, _scrubPreviewPosition);
            return;
        }

        TimeSpan pos = MediaTimelineHelper.GetEffectivePosition(_lastMedia, DateTimeOffset.UtcNow);
        double ratio = Math.Clamp(pos.TotalSeconds / _lastMedia.Duration.TotalSeconds, 0.0, 1.0);
        MediaProgressScale.ScaleX = ratio;
        PillMediaProgressScale.ScaleX = ratio;
        MediaScrubThumbTranslate.X = MediaTimelineHelper.ComputeThumbOffsetX(ratio, MediaProgressScrubber.ActualWidth, MediaScrubThumb.Width);
        MediaElapsedText.Text = FormatMediaTime(pos);
        MediaDurationText.Text = FormatMediaTime(_lastMedia.Duration);
        UpdateLyricsHighlight(pos);
    }

    private void ApplyScrubberPreviewVisuals(double ratio, TimeSpan previewPos)
    {
        double clamped = Math.Clamp(ratio, 0.0, 1.0);
        MediaProgressScale.ScaleX = clamped;
        PillMediaProgressScale.ScaleX = clamped;
        MediaScrubThumbTranslate.X = MediaTimelineHelper.ComputeThumbOffsetX(clamped, MediaProgressScrubber.ActualWidth, MediaScrubThumb.Width);
        MediaElapsedText.Text = FormatMediaTime(previewPos);
        MediaDurationText.Text = FormatMediaTime(_lastMedia.Duration);
        UpdateLyricsHighlight(previewPos);
    }

    private void UpdateScrubberChromeState()
    {
        bool canScrub = _lastMedia.HasSession && _lastMedia.Duration > TimeSpan.Zero;
        bool active = canScrub && (_isHoveringMediaScrubber || _isScrubbingMedia);
        MediaProgressTrack.Height = active ? 4.5 : 3.0;
        MediaScrubThumb.Opacity = active ? 1.0 : 0.0;
    }

    private void MediaProgressScrubber_MouseEnter(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHoveringMediaScrubber = true;
        UpdateScrubberChromeState();
    }

    private void MediaProgressScrubber_MouseLeave(object sender, System.Windows.Input.MouseEventArgs e)
    {
        _isHoveringMediaScrubber = false;
        UpdateScrubberChromeState();
    }

    private void MediaProgressScrubber_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        double ratio = _isScrubbingMedia ? _scrubPreviewRatio : MediaProgressScale.ScaleX;
        MediaScrubThumbTranslate.X = MediaTimelineHelper.ComputeThumbOffsetX(ratio, MediaProgressScrubber.ActualWidth, MediaScrubThumb.Width);
    }

    private void MediaProgressScrubber_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        if (!_lastMedia.HasSession || _lastMedia.Duration <= TimeSpan.Zero) return;

        var pt = e.GetPosition(MediaProgressScrubber);
        var (ratio, pos) = MediaTimelineHelper.ComputeSeekPosition(pt.X, MediaProgressScrubber.ActualWidth, _lastMedia.Duration);
        _isScrubbingMedia = true;
        _scrubPreviewRatio = ratio;
        _scrubPreviewPosition = pos;
        MediaProgressScrubber.CaptureMouse();
        UpdateScrubberChromeState();
        ApplyScrubberPreviewVisuals(ratio, pos);
    }

    private void MediaProgressScrubber_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isScrubbingMedia || e.LeftButton != MouseButtonState.Pressed) return;
        e.Handled = true;

        if (!_lastMedia.HasSession || _lastMedia.Duration <= TimeSpan.Zero) return;
        var pt = e.GetPosition(MediaProgressScrubber);
        var (ratio, pos) = MediaTimelineHelper.ComputeSeekPosition(pt.X, MediaProgressScrubber.ActualWidth, _lastMedia.Duration);
        _scrubPreviewRatio = ratio;
        _scrubPreviewPosition = pos;
        ApplyScrubberPreviewVisuals(ratio, pos);
    }

    private async void MediaProgressScrubber_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (!_isScrubbingMedia) return;
        e.Handled = true;

        if (MediaProgressScrubber.IsMouseCaptured)
        {
            MediaProgressScrubber.ReleaseMouseCapture();
        }

        _isScrubbingMedia = false;
        UpdateScrubberChromeState();

        if (!_lastMedia.HasSession || _lastMedia.Duration <= TimeSpan.Zero) return;
        var pt = e.GetPosition(MediaProgressScrubber);
        var (ratio, targetPos) = MediaTimelineHelper.ComputeSeekPosition(pt.X, MediaProgressScrubber.ActualWidth, _lastMedia.Duration);
        _scrubPreviewRatio = ratio;
        _scrubPreviewPosition = targetPos;

        // Optimistically advance _lastMedia so visuals stay locked at target while SMTC settles.
        _lastMedia = _lastMedia with
        {
            Position = targetPos,
            LastUpdatedTime = DateTimeOffset.UtcNow,
            IsPlaying = true
        };
        ApplyScrubberPreviewVisuals(ratio, targetPos);
        SetPlayIcons(true);
        MediaStatusTag.Text = "PLAYING";
        UpdateMediaProgressState();

        bool sought = await _media.SeekPreferredAsync(_settings.UseYouTubeMusicDefault, targetPos);
        if (!sought)
        {
            UpdateMediaUi(_media.Current);
        }
    }

    private void MediaProgressScrubber_LostMouseCapture(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (!_isScrubbingMedia) return;
        _isScrubbingMedia = false;
        UpdateScrubberChromeState();
        UpdateMediaProgressVisuals();
    }

    private static string FormatMediaTime(TimeSpan ts)
    {
        if (ts.TotalHours >= 1.0)
        {
            return $"{(int)ts.TotalHours}:{ts.Minutes:D2}:{ts.Seconds:D2}";
        }
        return $"{(int)ts.TotalMinutes}:{ts.Seconds:D2}";
    }

    private void SetPlayIcons(bool isPlaying)
    {
        if (System.Windows.Application.Current.TryFindResource(isPlaying ? "IconPause" : "IconPlay") is Geometry geo)
        {
            MediaPlayPauseIcon.Data = geo;
            PillPlayIcon.Data = geo;
        }
    }

    private void UpdateCompactPillMediaAndRoute()
    {
        string provider = _settings.UseYouTubeMusicDefault ? "YouTube Music" : "Spotify";
        PillMediaTitle.Text = _lastMedia.HasSession ? _lastMedia.Title : $"Play {provider}";
        PillMediaArtist.Text = _lastMedia.HasSession
            ? (string.IsNullOrWhiteSpace(_lastMedia.Artist) ? _lastMedia.SourceApp : _lastMedia.Artist)
            : (_isLaunchingMusicApp ? "Starting..." : "Click ▶ to start");

        if (_settings.ShowPillMediaTitle && _lastMedia.HasSession && _lastMedia.IsPlaying && !_mirror.IsRunning)
        {
            PillRouteText.Text = _lastMedia.Title;
        }
        else
        {
            PillRouteText.Text = _lastRouteLabel;
        }
    }

    private void SyncCheckboxesFromSettings()
    {
        _isUpdatingUi = true;
        try
        {
            OptMediaPlayerCheck.IsChecked = _settings.ShowMediaPlayer;
            OptHideSpotifyTrayCheck.IsChecked = _settings.HideSpotifyToTray;
            OptLaptopBatCheck.IsChecked = _settings.ShowLaptopBattery;
            OptBtBatCheck.IsChecked = _settings.ShowBluetoothBatteries;
            OptSysStatsCheck.IsChecked = _settings.ShowSystemStats;
            OptBrightnessCheck.IsChecked = _settings.ShowScreenBrightness;
            OptSpeakersCheck.IsChecked = _settings.ShowSpeakersCard;
            OptMultiOutputCheck.IsChecked = _settings.ShowMultiOutput;
            OptPillEqCheck.IsChecked = _settings.ShowPillEqualizer;
            OptPillMediaCheck.IsChecked = _settings.ShowPillMediaTitle;
            OptPillBatCheck.IsChecked = _settings.ShowPillBattery;

            AutoMuteCheck.IsChecked = _settings.MuteInactiveDevices;
            HardDisableAuxCheck.IsChecked = _settings.HardDisableAux;
            ShowAuxMicCheck.IsChecked = _settings.ShowAuxJackMic;
        }
        finally
        {
            _isUpdatingUi = false;
        }
    }

    private void ApplySettingsToUi()
    {
        EqWrap1.Visibility = _settings.ShowPillEqualizer ? Visibility.Visible : Visibility.Collapsed;
        EqWrap2.Visibility = _settings.ShowPillEqualizer ? Visibility.Visible : Visibility.Collapsed;
        EqWrap3.Visibility = _settings.ShowPillEqualizer ? Visibility.Visible : Visibility.Collapsed;

        bool hasTelemetryContent = _settings.ShowLaptopBattery || _settings.ShowBluetoothBatteries || _settings.ShowSystemStats;
        BatteryTelemetryCard.Visibility = hasTelemetryContent ? Visibility.Visible : Visibility.Collapsed;
        DisplaysBrightnessCard.Visibility = _settings.ShowScreenBrightness ? Visibility.Visible : Visibility.Collapsed;
        if (_settings.ShowScreenBrightness)
        {
            bool restore = !_hasRestoredBrightnessOnBoot;
            _hasRestoredBrightnessOnBoot = true;
            _ = RefreshDisplaysBrightnessAsync(restoreSaved: restore);
        }

        var enabled = GetEnabledPages();
        if (!enabled.Contains(_activePage))
        {
            SwitchIslandPage(enabled[0], 0);
        }
        else
        {
            UpdatePageIndicatorVisuals();
        }

        UpdateCompactPillMediaAndRoute();
    }

    private void CustomizeBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleCustomizeView(!_isCustomizing);
    }

    private void CustomizeDoneBtn_Click(object sender, RoutedEventArgs e)
    {
        ToggleCustomizeView(false);
    }

    private void ToggleCustomizeView(bool show)
    {
        if (_isCustomizing == show) return;
        _isCustomizing = show;

        CustomizeBtn.Foreground = show
            ? ThemeManager.Current.AccentBrush
            : ThemeManager.Current.TextMutedBrush;

        var quart = new QuarticEase { EasingMode = EasingMode.EaseOut };
        if (show)
        {
            SyncCustomizeUpdateCard();
            IslandSwitcherStrip.Visibility = Visibility.Collapsed;
            MainDeckHost.Visibility = Visibility.Collapsed;
            CustomizePanel.Visibility = Visibility.Visible;
            CustomizePanel.BeginAnimation(OpacityProperty, SmoothAnim(0.2, 1.0, 160, quart));
            CustomizePanelSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(22, 0, 175, quart));
        }
        else
        {
            CustomizePanel.Visibility = Visibility.Collapsed;
            IslandSwitcherStrip.Visibility = Visibility.Visible;
            MainDeckHost.Visibility = Visibility.Visible;
            MainDeckHost.BeginAnimation(OpacityProperty, SmoothAnim(0.2, 1.0, 160, quart));
            DeckCarouselSlide.BeginAnimation(TranslateTransform.XProperty, SmoothAnim(-22, 0, 175, quart));
        }
        UpdateHeaderForPage();
        SpringExpandedHeightToFit();
    }

    private void CustomizeOption_Changed(object sender, RoutedEventArgs e)
    {
        if (_isUpdatingUi) return;

        _settings.ShowMediaPlayer = OptMediaPlayerCheck.IsChecked == true;
        _settings.HideSpotifyToTray = OptHideSpotifyTrayCheck.IsChecked == true;
        _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
        _settings.ShowLaptopBattery = OptLaptopBatCheck.IsChecked == true;
        _settings.ShowBluetoothBatteries = OptBtBatCheck.IsChecked == true;
        _settings.ShowSystemStats = OptSysStatsCheck.IsChecked == true;
        _settings.ShowScreenBrightness = OptBrightnessCheck.IsChecked == true;
        _settings.ShowSpeakersCard = OptSpeakersCheck.IsChecked == true;
        _settings.ShowMultiOutput = OptMultiOutputCheck.IsChecked == true;
        _settings.ShowPillEqualizer = OptPillEqCheck.IsChecked == true;
        _settings.ShowPillMediaTitle = OptPillMediaCheck.IsChecked == true;
        _settings.ShowPillBattery = OptPillBatCheck.IsChecked == true;

        _settings.Save();
        ApplySettingsToUi();
        RefreshDevices();
        _ = RefreshTelemetryAsync();
    }

    private void ResetCustomizeBtn_Click(object sender, RoutedEventArgs e)
    {
        _settings = new IslandSettings();
        _settings.Save();
        ApplyThemeFromSettings(save: false, refreshUi: true);
        SyncCheckboxesFromSettings();
        ApplySettingsToUi();
        RefreshDevices();
        _ = RefreshTelemetryAsync();
        SetStatus("Restored default AuxHop appearance and widgets.");
    }

    private void ThemePresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string raw) return;
        if (!Enum.TryParse<SurfaceTheme>(raw, out var theme)) return;
        _settings.Theme = theme;
        ApplyThemeFromSettings(save: true, refreshUi: true);
        SetStatus($"Theme: {FormatThemeName(theme)}");
    }

    private void AccentPresetBtn_Click(object sender, RoutedEventArgs e)
    {
        if (sender is not Button btn || btn.Tag is not string raw) return;
        if (!Enum.TryParse<AccentPreset>(raw, out var accent)) return;
        _settings.Accent = accent;
        ApplyThemeFromSettings(save: true, refreshUi: true);
        SetStatus($"Accent: {FormatAccentName(accent)}");
    }

    private void ApplyThemeFromSettings(bool save, bool refreshUi)
    {
        ThemeManager.Apply(System.Windows.Application.Current?.Resources, _settings.Theme, _settings.Accent);
        SyncAppearanceButtonsFromSettings();

        if (save)
        {
            _settings.Save();
        }

        if (!refreshUi) return;

        var p = ThemeManager.Current;
        CustomizeBtn.Foreground = _isCustomizing ? p.AccentBrush : p.TextMutedBrush;
        PinButton.Foreground = _isPinnedOpen ? p.AccentBrush : p.TextMutedBrush;
        UpdateAudioSubTabVisuals();
        UpdatePageIndicatorVisuals();
        UpdateHeaderForPage();
        UpdateMediaProgressVisuals();
        UpdateMusicWindowAndProviderUi();
        RefreshThinLineThemeColors();
        RefreshLyricsThemeColors();
        RefreshAppRoutesPanel(reapplyPins: false);
        RefreshDevices();
        _ = RefreshTelemetryAsync();
    }

    private void SyncAppearanceButtonsFromSettings()
    {
        var p = ThemeManager.Current;
        Button[] themeBtns = [ThemeObsidianBtn, ThemeOledBtn, ThemeBraunBtn, ThemeGraphiteBtn];
        foreach (var b in themeBtns)
        {
            bool active = string.Equals(b.Tag as string, _settings.Theme.ToString(), StringComparison.Ordinal);
            b.Background = active ? p.SegmentActiveBrush : p.WellBrush;
            b.BorderBrush = active ? p.AccentBrush : p.ControlBorderBrush;
            b.Foreground = active ? p.TextPrimaryBrush : p.TextMutedBrush;
        }

        Button[] accentBtns = [AccentVermilionBtn, AccentGreenBtn, AccentAmberBtn, AccentCobaltBtn, AccentMonoBtn];
        foreach (var b in accentBtns)
        {
            bool active = string.Equals(b.Tag as string, _settings.Accent.ToString(), StringComparison.Ordinal);
            b.Background = active ? p.SegmentActiveBrush : p.WellBrush;
            b.BorderBrush = active ? p.AccentBrush : p.ControlBorderBrush;
            b.BorderThickness = active ? new Thickness(1.5) : new Thickness(1);
        }
    }

    private static string FormatThemeName(SurfaceTheme theme) => theme switch
    {
        SurfaceTheme.PureOled => "Pure OLED",
        SurfaceTheme.WarmBraun => "Warm Braun Light",
        SurfaceTheme.GraphiteStudio => "Graphite Studio",
        _ => "Matte Obsidian"
    };

    private static string FormatAccentName(AccentPreset accent) => accent switch
    {
        AccentPreset.PhosphorGreen => "Phosphor Green",
        AccentPreset.Amber => "Amber",
        AccentPreset.Cobalt => "Cobalt",
        AccentPreset.Monochrome => "Monochrome",
        _ => "Vermilion"
    };

    private async void MediaPrevBtn_Click(object sender, RoutedEventArgs e) => await _media.PreviousPreferredAsync(_settings.UseYouTubeMusicDefault);
    private async void MediaPlayPauseBtn_Click(object sender, RoutedEventArgs e) => await HandlePlayPauseOrLaunchAsync();
    private async void MediaNextBtn_Click(object sender, RoutedEventArgs e) => await _media.NextPreferredAsync(_settings.UseYouTubeMusicDefault);

    private static bool IsYouTubeMusicSource(string? source)
    {
        if (string.IsNullOrWhiteSpace(source)) return false;
        return source.Contains("YouTube", StringComparison.OrdinalIgnoreCase);
    }

    private MusicAppKind GetActiveOrPreferredMusicKind()
    {
        if (_lastMedia.HasSession)
        {
            if (_lastMedia.SourceApp.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return MusicAppKind.Spotify;
            if (IsYouTubeMusicSource(_lastMedia.SourceApp) || _lastMedia.SourceApp.Equals("Brave", StringComparison.OrdinalIgnoreCase))
            {
                return MusicAppKind.YouTubeMusic;
            }
        }
        return _settings.UseYouTubeMusicDefault ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
    }

    private async void SpotifySelectBtn_Click(object sender, RoutedEventArgs e)
        => await SwitchMusicProviderAsync(MusicAppKind.Spotify, autoPlayOnSwitch: true);

    private async void YtMusicSelectBtn_Click(object sender, RoutedEventArgs e)
        => await SwitchMusicProviderAsync(MusicAppKind.YouTubeMusic, autoPlayOnSwitch: true);

    private async void PillProviderBtn_Click(object sender, RoutedEventArgs e)
    {
        var next = _settings.UseYouTubeMusicDefault ? MusicAppKind.Spotify : MusicAppKind.YouTubeMusic;
        await SwitchMusicProviderAsync(next, autoPlayOnSwitch: true);
    }

    private async Task SwitchMusicProviderAsync(MusicAppKind targetKind, bool autoPlayOnSwitch)
    {
        bool targetIsYt = targetKind == MusicAppKind.YouTubeMusic;
        HideMediaMissingAppPrompt();
        _settings.UseYouTubeMusicDefault = targetIsYt;
        _settings.Save();
        _media.SetPreferredProvider(targetIsYt);
        UpdateMusicWindowAndProviderUi();

        // Pause the other service seamlessly so Spotify and YouTube Music never talk over each other
        await _media.PauseCompetingSessionsAsync(targetIsYt);

        if (autoPlayOnSwitch)
        {
            if (await _media.TryPlayMatchingAsync(targetIsYt))
            {
                _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
                UpdateMediaUi(_media.Current);
                SetStatus(targetIsYt ? "Switched playback to YouTube Music." : "Switched playback to Spotify.");
                return;
            }

            if (_musicApp != null && !_isLaunchingMusicApp)
            {
                _isLaunchingMusicApp = true;
                UpdateMediaUi(_lastMedia);
                try
                {
                    var res = await _musicApp.LaunchAndPlayAsync(
                        targetKind,
                        _media,
                        _settings.HideSpotifyToTray,
                        msg => Dispatcher.BeginInvoke(() =>
                        {
                            MediaStatusTag.Text = msg;
                            PillMediaArtist.Text = msg;
                            SetStatus(msg);
                        }),
                        _settings.LastYtMusicWatchUrl,
                        resolvedUrl =>
                        {
                            _settings.LastYtMusicWatchUrl = resolvedUrl;
                            _settings.Save();
                        });
                    ApplyMusicLaunchOutcome(res);
                }
                finally
                {
                    _isLaunchingMusicApp = false;
                }
            }
        }

        UpdateMediaUi(_media.Current);
    }

    private string? _mediaPromptActionUrl;

    private void ApplyMusicLaunchOutcome(MusicLaunchOutcome outcome)
    {
        SetStatus(outcome.StatusMessage);
        if (outcome.Status is MusicLaunchStatus.NotInstalled or MusicLaunchStatus.Failed
            && !string.IsNullOrWhiteSpace(outcome.PromptTitle))
        {
            MediaMissingAppTitle.Text = outcome.PromptTitle;
            MediaMissingAppBody.Text = outcome.PromptBody ?? outcome.StatusMessage;
            MediaMissingAppActionBtn.Content = string.IsNullOrWhiteSpace(outcome.ActionLabel) ? "Download" : outcome.ActionLabel;
            _mediaPromptActionUrl = outcome.ActionUrl;
            MediaMissingAppActionBtn.Visibility = string.IsNullOrWhiteSpace(_mediaPromptActionUrl)
                ? Visibility.Collapsed
                : Visibility.Visible;
            MediaMissingAppCard.Visibility = Visibility.Visible;
            SpringExpandedHeightToFit();
        }
        else
        {
            HideMediaMissingAppPrompt();
        }
    }

    private void HideMediaMissingAppPrompt()
    {
        if (MediaMissingAppCard.Visibility != Visibility.Visible) return;
        MediaMissingAppCard.Visibility = Visibility.Collapsed;
        _mediaPromptActionUrl = null;
        SpringExpandedHeightToFit();
    }

    private void MediaMissingAppActionBtn_Click(object sender, RoutedEventArgs e)
    {
        string? url = _mediaPromptActionUrl;
        if (string.IsNullOrWhiteSpace(url)) return;
        try
        {
            Process.Start(new ProcessStartInfo(url) { UseShellExecute = true });
        }
        catch
        {
            SetStatus("Couldn't open browser link.");
        }
    }

    private void MediaMissingAppDismissBtn_Click(object sender, RoutedEventArgs e)
        => HideMediaMissingAppPrompt();

    private void MusicWindowBtn_Click(object sender, RoutedEventArgs e)
    {
        var kind = _settings.UseYouTubeMusicDefault ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        if (_musicApp != null)
        {
            var outcome = _musicApp.ToggleWindowVisibility(kind);
            ApplyMusicLaunchOutcome(outcome);
        }
        UpdateMusicWindowAndProviderUi();
    }

    private void UpdateMusicWindowAndProviderUi()
    {
        bool useYt = _settings.UseYouTubeMusicDefault;
        var p = ThemeManager.Current;

        SpotifySelectBtn.Background = useYt ? Brushes.Transparent : p.SegmentActiveBrush;
        SpotifySelectBtn.Foreground = useYt ? p.TextMutedBrush : p.TextPrimaryBrush;

        YtMusicSelectBtn.Background = useYt ? p.AccentBrush : Brushes.Transparent;
        YtMusicSelectBtn.Foreground = useYt ? p.AccentOnTextBrush : p.TextMutedBrush;

        PillProviderBtn.Content = useYt ? "YT" : "SP";
        PillProviderBtn.Foreground = useYt ? p.AccentBrush : p.TextPrimaryBrush;

        var kind = _settings.UseYouTubeMusicDefault ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        if (_musicApp == null || !_musicApp.IsAppRunning(kind))
        {
            MusicWindowBtn.Content = "Open";
        }
        else
        {
            MusicWindowBtn.Content = _musicApp.IsAnyWindowVisible(kind) ? "Hide" : "Show";
        }
    }

    private async Task HandlePlayPauseOrLaunchAsync()
    {
        bool targetIsYt = _settings.UseYouTubeMusicDefault;
        var kind = targetIsYt ? MusicAppKind.YouTubeMusic : MusicAppKind.Spotify;
        HideMediaMissingAppPrompt();

        if (_media.HasSessionForProvider(targetIsYt))
        {
            if (_media.IsProviderPlaying(targetIsYt))
            {
                // Pausing music must never pause unrelated browser/YouTube sessions or hold an exclusivity guard.
                _media.CancelExclusivityGuard();
            }
            else
            {
                await _media.PauseCompetingSessionsAsync(targetIsYt);
            }

            await _media.ToggleOrPlayPreferredAsync(targetIsYt);
            _musicApp?.SyncAllStates(_settings.HideSpotifyToTray);
            return;
        }

        if (_musicApp == null || _isLaunchingMusicApp) return;
        _isLaunchingMusicApp = true;
        UpdateMediaUi(_lastMedia);
        try
        {
            await _media.PauseCompetingSessionsAsync(targetIsYt);
            var res = await _musicApp.LaunchAndPlayAsync(
                kind,
                _media,
                _settings.HideSpotifyToTray,
                msg => Dispatcher.BeginInvoke(() =>
                {
                    MediaStatusTag.Text = msg;
                    PillMediaArtist.Text = msg;
                    SetStatus(msg);
                }),
                _settings.LastYtMusicWatchUrl,
                resolvedUrl =>
                {
                    _settings.LastYtMusicWatchUrl = resolvedUrl;
                    _settings.Save();
                });
            ApplyMusicLaunchOutcome(res);
        }
        finally
        {
            _isLaunchingMusicApp = false;
            UpdateMediaUi(_media.Current);
        }
    }

    private async Task UninstallFromTrayAsync()
    {
        var confirm = System.Windows.MessageBox.Show(
            "Remove AuxHop, all installed files, settings, shortcuts, and Windows startup entry?",
            "Uninstall AuxHop",
            MessageBoxButton.YesNo,
            MessageBoxImage.Question);
        if (confirm != MessageBoxResult.Yes) return;

        await InstallerService.UninstallAsync(scheduleDeferredSelfDelete: false);
        System.Windows.MessageBox.Show(
            "AuxHop and all its files have been uninstalled.",
            "AuxHop",
            MessageBoxButton.OK,
            MessageBoxImage.Information);
        InstallerService.ScheduleSelfDeleteIfRunningFromInstallDir();
        Close();
    }

    private static void OpenBluetoothSettings()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-settings:bluetooth") { UseShellExecute = true });
        }
        catch
        {
            // Ignore shell launch error
        }
    }

    private void SetStatus(string text) => StatusBanner.Text = text;
}
