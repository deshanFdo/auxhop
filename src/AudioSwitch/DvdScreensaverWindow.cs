using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Shapes;

namespace AudioSwitch;

internal struct DvdBounceState
{
    public double X;
    public double Y;
    public double Vx;
    public double Vy;
    public double Width;
    public double Height;
    public double LogoWidth;
    public double LogoHeight;
    public int ColorIndex;

    public (bool HitEdge, bool CornerHit) Advance(double dtSeconds, int paletteCount)
    {
        if (Width <= 0 || Height <= 0 || paletteCount <= 0)
        {
            return (false, false);
        }

        double dt = Math.Clamp(dtSeconds, 0.0, 0.05);
        X += Vx * dt;
        Y += Vy * dt;

        double maxX = Math.Max(0.0, Width - LogoWidth);
        double maxY = Math.Max(0.0, Height - LogoHeight);

        bool hitX = false;
        bool hitY = false;

        if (X <= 0.0)
        {
            X = 0.0;
            Vx = Math.Abs(Vx);
            hitX = true;
        }
        else if (X >= maxX)
        {
            X = maxX;
            Vx = -Math.Abs(Vx);
            hitX = true;
        }

        if (Y <= 0.0)
        {
            Y = 0.0;
            Vy = Math.Abs(Vy);
            hitY = true;
        }
        else if (Y >= maxY)
        {
            Y = maxY;
            Vy = -Math.Abs(Vy);
            hitY = true;
        }

        bool nearXEdge = X <= 3.0 || (maxX - X) <= 3.0;
        bool nearYEdge = Y <= 3.0 || (maxY - Y) <= 3.0;
        bool cornerHit = (hitX && hitY) || (hitX && nearYEdge) || (hitY && nearXEdge);
        bool hitEdge = hitX || hitY;

        if (hitEdge)
        {
            int step = cornerHit && paletteCount > 2 ? 2 : 1;
            ColorIndex = (ColorIndex + step) % paletteCount;
        }

        return (hitEdge, cornerHit);
    }
}

internal static class DvdScreensaverCoordinator
{
    private static readonly List<DvdScreensaverWindow> ActiveWindows = new();
    private static int _waking;
    private static Action? _onWakeCallback;

    public static bool IsActive => ActiveWindows.Count > 0;

    public static void Start(Action? onBeforeShow = null, Action? onAfterWake = null)
    {
        if (IsActive) return;

        Interlocked.Exchange(ref _waking, 0);
        _onWakeCallback = onAfterWake;
        onBeforeShow?.Invoke();

        var monitors = EnumerateMonitors();
        if (monitors.Count == 0)
        {
            monitors.Add(new MonitorRect(
                0,
                0,
                Math.Max(800, (int)Math.Round(SystemParameters.PrimaryScreenWidth)),
                Math.Max(600, (int)Math.Round(SystemParameters.PrimaryScreenHeight))));
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            var win = new DvdScreensaverWindow(monitors[i], seedOffset: i, requestWake: WakeAll);
            ActiveWindows.Add(win);
        }

        for (int i = 0; i < ActiveWindows.Count; i++)
        {
            ActiveWindows[i].Show();
            if (i == 0)
            {
                ActiveWindows[i].Activate();
                ActiveWindows[i].Focus();
            }
        }
    }

    public static void WakeAll()
    {
        if (Interlocked.Exchange(ref _waking, 1) == 1) return;

        var copy = ActiveWindows.ToArray();
        ActiveWindows.Clear();

        foreach (var win in copy)
        {
            try
            {
                win.CloseSilently();
            }
            catch { }
        }

        var cb = _onWakeCallback;
        _onWakeCallback = null;
        cb?.Invoke();
    }

    internal readonly record struct MonitorRect(int Left, int Top, int Width, int Height);

    private static List<MonitorRect> EnumerateMonitors()
    {
        var list = new List<MonitorRect>();
        EnumDisplayMonitors(
            IntPtr.Zero,
            IntPtr.Zero,
            (IntPtr hMon, IntPtr _, ref NativeRect _, IntPtr _) =>
            {
                var mi = new NativeMonitorInfo { cbSize = (uint)Marshal.SizeOf<NativeMonitorInfo>() };
                if (GetMonitorInfoW(hMon, ref mi))
                {
                    int w = mi.rcMonitor.Right - mi.rcMonitor.Left;
                    int h = mi.rcMonitor.Bottom - mi.rcMonitor.Top;
                    if (w > 0 && h > 0)
                    {
                        list.Add(new MonitorRect(mi.rcMonitor.Left, mi.rcMonitor.Top, w, h));
                    }
                }
                return true;
            },
            IntPtr.Zero);
        return list;
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref NativeRect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref NativeMonitorInfo lpmi);

    [StructLayout(LayoutKind.Sequential)]
    internal struct NativeRect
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
}

internal sealed class DvdScreensaverWindow : Window
{
    private static readonly System.Windows.Media.Color[] DvdPalette =
    [
        System.Windows.Media.Color.FromRgb(255, 77, 41),   // Vermilion
        System.Windows.Media.Color.FromRgb(0, 229, 255),   // Cyan
        System.Windows.Media.Color.FromRgb(34, 197, 94),   // Phosphor Green
        System.Windows.Media.Color.FromRgb(236, 72, 153),  // Neon Magenta
        System.Windows.Media.Color.FromRgb(245, 158, 11),  // Amber Gold
        System.Windows.Media.Color.FromRgb(59, 130, 246),  // Cobalt Blue
        System.Windows.Media.Color.FromRgb(168, 85, 247)   // Violet
    ];

    private static readonly SolidColorBrush[] DvdPaletteBrushes = BuildFrozenBrushes();

    private static SolidColorBrush[] BuildFrozenBrushes()
    {
        var arr = new SolidColorBrush[DvdPalette.Length];
        for (int i = 0; i < DvdPalette.Length; i++)
        {
            var b = new SolidColorBrush(DvdPalette[i]);
            b.Freeze();
            arr[i] = b;
        }
        return arr;
    }

    private const double BaseLogoWidth = 178.0;
    private const double BaseLogoHeight = 88.0;
    private const long GracePeriodMs = 280;

    private readonly DvdScreensaverCoordinator.MonitorRect _monitor;
    private readonly Action _requestWake;
    private readonly Canvas _stage = new() { Background = System.Windows.Media.Brushes.Black };
    private readonly Grid _logoContainer = new() { Width = BaseLogoWidth, Height = BaseLogoHeight, IsHitTestVisible = false };
    private readonly TextBlock _dvdTitleText;
    private readonly Path _discPath;
    private readonly TextBlock _videoLabelText;
    private readonly Border _cornerBadge;
    private readonly TextBlock _cornerBadgeText;
    private readonly Stopwatch _clock = Stopwatch.StartNew();

    private DvdBounceState _physics;
    private double _lastFrameSec;
    private double _cornerFlashRemainingSec;
    private double _lastBadgeOpacity = -1.0;
    private Point? _mouseWakeOrigin;
    private bool _closedSilently;

    private static readonly IntPtr HwndTopmost = new(-1);
    private const uint SwpNoActivate = 0x0010;
    private const uint SwpShowWindow = 0x0040;

    public DvdScreensaverWindow(
        DvdScreensaverCoordinator.MonitorRect monitor,
        int seedOffset,
        Action requestWake)
    {
        _monitor = monitor;
        _requestWake = requestWake;

        Title = "AuxHop DVD Sleep";
        WindowStyle = WindowStyle.None;
        ResizeMode = ResizeMode.NoResize;
        AllowsTransparency = false;
        Background = System.Windows.Media.Brushes.Black;
        ShowInTaskbar = false;
        Topmost = true;
        Cursor = Cursors.None;
        WindowStartupLocation = WindowStartupLocation.Manual;
        Left = monitor.Left;
        Top = monitor.Top;
        Width = Math.Max(320, monitor.Width);
        Height = Math.Max(240, monitor.Height);

        var logoStack = new StackPanel
        {
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            VerticalAlignment = System.Windows.VerticalAlignment.Center
        };

        _dvdTitleText = new TextBlock
        {
            Text = "DVD",
            FontFamily = new System.Windows.Media.FontFamily("Arial Black, Segoe UI, sans-serif"),
            FontSize = 54,
            FontWeight = FontWeights.Black,
            FontStyle = FontStyles.Italic,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(-6, -8, 0, -10),
            RenderTransformOrigin = new Point(0.5, 0.5)
        };

        var discGeometry = new GeometryGroup { FillRule = FillRule.EvenOdd };
        discGeometry.Children.Add(new EllipseGeometry(new Point(86, 12), 84, 11.5));
        discGeometry.Children.Add(new EllipseGeometry(new Point(86, 12), 25, 3.8));

        _discPath = new Path
        {
            Width = 172,
            Height = 24,
            Data = discGeometry,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        };

        _videoLabelText = new TextBlock
        {
            Text = "V I D E O",
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI, sans-serif"),
            FontSize = 11.5,
            FontWeight = FontWeights.Bold,
            HorizontalAlignment = System.Windows.HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        };

        logoStack.Children.Add(_dvdTitleText);
        logoStack.Children.Add(_discPath);
        logoStack.Children.Add(_videoLabelText);
        _logoContainer.Children.Add(logoStack);

        _cornerBadgeText = new TextBlock
        {
            Text = "CORNER HIT!",
            FontFamily = new System.Windows.Media.FontFamily("Consolas, Segoe UI, monospace"),
            FontSize = 11,
            FontWeight = FontWeights.Bold,
            Foreground = System.Windows.Media.Brushes.White
        };

        _cornerBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 4, 10, 4),
            BorderThickness = new Thickness(1.2),
            Background = new SolidColorBrush(System.Windows.Media.Color.FromArgb(200, 20, 20, 24)),
            Child = _cornerBadgeText,
            Opacity = 0,
            IsHitTestVisible = false
        };

        _stage.Children.Add(_logoContainer);
        _stage.Children.Add(_cornerBadge);
        Content = _stage;

        var rng = new Random(HashCode.Combine(Environment.TickCount, seedOffset));
        int startColor = (seedOffset * 2 + rng.Next(DvdPalette.Length)) % DvdPalette.Length;
        double vx = (rng.Next(2) == 0 ? 1 : -1) * 205.0;
        double vy = (rng.Next(2) == 0 ? 1 : -1) * 165.0;

        _physics = new DvdBounceState
        {
            X = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(420, Width - BaseLogoWidth - 20)))),
            Y = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(320, Height - BaseLogoHeight - 20)))),
            Vx = vx,
            Vy = vy,
            Width = Width,
            Height = Height,
            LogoWidth = BaseLogoWidth,
            LogoHeight = BaseLogoHeight,
            ColorIndex = startColor
        };

        ApplyCurrentColor();
        UpdateVisualPositions();

        Loaded += (_, _) =>
        {
            SyncStageSizeToMonitorBounds();
            _lastFrameSec = _clock.Elapsed.TotalSeconds;
            CompositionTarget.Rendering += OnRenderFrame;
        };

        PreviewKeyDown += OnWakeInput;
        PreviewMouseDown += OnWakeInput;
        PreviewMouseMove += OnPreviewMouseMove;
        Closed += (_, _) =>
        {
            CompositionTarget.Rendering -= OnRenderFrame;
            if (!_closedSilently)
            {
                _requestWake();
            }
        };
    }

    public void CloseSilently()
    {
        _closedSilently = true;
        CompositionTarget.Rendering -= OnRenderFrame;
        if (IsVisible || IsLoaded)
        {
            Close();
        }
    }

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);
        var hwnd = new WindowInteropHelper(this).Handle;
        if (hwnd != IntPtr.Zero)
        {
            SetWindowPos(
                hwnd,
                HwndTopmost,
                _monitor.Left,
                _monitor.Top,
                _monitor.Width,
                _monitor.Height,
                SwpShowWindow);
        }
    }

    private void SyncStageSizeToMonitorBounds()
    {
        double w = ActualWidth > 0 ? ActualWidth : Width;
        double h = ActualHeight > 0 ? ActualHeight : Height;
        _physics.Width = Math.Max(BaseLogoWidth + 20, w);
        _physics.Height = Math.Max(BaseLogoHeight + 20, h);
        _physics.X = Math.Clamp(_physics.X, 0, Math.Max(0, _physics.Width - _physics.LogoWidth));
        _physics.Y = Math.Clamp(_physics.Y, 0, Math.Max(0, _physics.Height - _physics.LogoHeight));
        Canvas.SetLeft(_cornerBadge, Math.Max(16, _physics.Width - 132));
        Canvas.SetTop(_cornerBadge, 18);
    }

    private void OnRenderFrame(object? sender, EventArgs e)
    {
        double nowSec = _clock.Elapsed.TotalSeconds;
        double dt = nowSec - _lastFrameSec;
        _lastFrameSec = nowSec;
        if (dt <= 0) return;

        if (_stage.ActualWidth > 0 && Math.Abs(_stage.ActualWidth - _physics.Width) > 2.0)
        {
            SyncStageSizeToMonitorBounds();
        }

        var (hitEdge, cornerHit) = _physics.Advance(dt, DvdPalette.Length);
        if (hitEdge)
        {
            ApplyCurrentColor();
        }

        if (cornerHit)
        {
            _cornerFlashRemainingSec = 1.4;
        }
        else if (_cornerFlashRemainingSec > 0)
        {
            _cornerFlashRemainingSec = Math.Max(0, _cornerFlashRemainingSec - dt);
        }

        double targetOpacity = _cornerFlashRemainingSec > 0
            ? Math.Min(1.0, _cornerFlashRemainingSec / 0.5)
            : 0.0;
        if (Math.Abs(targetOpacity - _lastBadgeOpacity) > 0.002)
        {
            _lastBadgeOpacity = targetOpacity;
            _cornerBadge.Opacity = targetOpacity;
        }

        UpdateVisualPositions();
    }

    private void ApplyCurrentColor()
    {
        var brush = DvdPaletteBrushes[_physics.ColorIndex % DvdPaletteBrushes.Length];
        _dvdTitleText.Foreground = brush;
        _discPath.Fill = brush;
        _videoLabelText.Foreground = brush;
        _cornerBadge.BorderBrush = brush;
        _cornerBadgeText.Foreground = brush;
    }

    private void UpdateVisualPositions()
    {
        Canvas.SetLeft(_logoContainer, _physics.X);
        Canvas.SetTop(_logoContainer, _physics.Y);
    }

    private void OnWakeInput(object sender, RoutedEventArgs e)
    {
        if (_clock.ElapsedMilliseconds < GracePeriodMs) return;
        e.Handled = true;
        _requestWake();
    }

    private void OnPreviewMouseMove(object sender, MouseEventArgs e)
    {
        if (_clock.ElapsedMilliseconds < GracePeriodMs) return;

        Point pos = e.GetPosition(this);
        if (_mouseWakeOrigin == null)
        {
            _mouseWakeOrigin = pos;
            return;
        }

        double dx = pos.X - _mouseWakeOrigin.Value.X;
        double dy = pos.Y - _mouseWakeOrigin.Value.Y;
        if ((dx * dx) + (dy * dy) >= 144.0) // > 12px deliberate move
        {
            e.Handled = true;
            _requestWake();
        }
    }

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(
        IntPtr hWnd,
        IntPtr hWndInsertAfter,
        int x,
        int y,
        int cx,
        int cy,
        uint uFlags);
}
