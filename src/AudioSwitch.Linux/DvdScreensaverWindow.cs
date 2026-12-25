using System.Diagnostics;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Shapes;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;

namespace AudioSwitch.Linux;

internal struct LinuxDvdBounceState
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

internal static class LinuxDvdScreensaverCoordinator
{
    private static readonly List<DvdScreensaverWindow> ActiveWindows = new();
    private static int _waking;

    public static bool IsActive => ActiveWindows.Count > 0;

    public static void Start(Window ownerWindow, Action? onAfterWake = null)
    {
        if (IsActive) return;
        Interlocked.Exchange(ref _waking, 0);

        var screens = ownerWindow.Screens?.All;
        if (screens == null || screens.Count == 0)
        {
            var win = new DvdScreensaverWindow(new PixelRect(0, 0, 1280, 720), 1.0, 0, () => WakeAll(onAfterWake));
            ActiveWindows.Add(win);
            win.Show();
            win.Activate();
            return;
        }

        for (int i = 0; i < screens.Count; i++)
        {
            var s = screens[i];
            var win = new DvdScreensaverWindow(s.Bounds, Math.Max(1.0, s.Scaling), i, () => WakeAll(onAfterWake));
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

    public static void WakeAll(Action? onAfterWake = null)
    {
        if (Interlocked.Exchange(ref _waking, 1) == 1) return;

        var copy = ActiveWindows.ToArray();
        ActiveWindows.Clear();

        foreach (var win in copy)
        {
            try { win.CloseSilently(); } catch { }
        }

        onAfterWake?.Invoke();
    }
}

internal sealed class DvdScreensaverWindow : Window
{
    private static readonly Color[] DvdPalette =
    [
        Color.FromRgb(255, 77, 41),
        Color.FromRgb(0, 229, 255),
        Color.FromRgb(34, 197, 94),
        Color.FromRgb(236, 72, 153),
        Color.FromRgb(245, 158, 11),
        Color.FromRgb(59, 130, 246),
        Color.FromRgb(168, 85, 247)
    ];

    private static readonly SolidColorBrush[] DvdPaletteBrushes = BuildPaletteBrushes();

    private static SolidColorBrush[] BuildPaletteBrushes()
    {
        var arr = new SolidColorBrush[DvdPalette.Length];
        for (int i = 0; i < DvdPalette.Length; i++)
        {
            arr[i] = new SolidColorBrush(DvdPalette[i]);
        }
        return arr;
    }

    private const double BaseLogoWidth = 178.0;
    private const double BaseLogoHeight = 88.0;
    private const long GracePeriodMs = 280;

    private readonly Action _requestWake;
    private readonly Canvas _stage = new() { Background = Brushes.Black };
    private readonly Grid _logoContainer = new() { Width = BaseLogoWidth, Height = BaseLogoHeight, IsHitTestVisible = false };
    private readonly TextBlock _dvdTitleText;
    private readonly Ellipse _discOuter;
    private readonly Ellipse _discInner;
    private readonly TextBlock _videoLabelText;
    private readonly Border _cornerBadge;
    private readonly TextBlock _cornerBadgeText;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly DispatcherTimer _frameTimer = new();

    private LinuxDvdBounceState _physics;
    private double _lastFrameSec;
    private double _cornerFlashRemainingSec;
    private Point? _mouseWakeOrigin;
    private bool _closedSilently;

    public DvdScreensaverWindow(PixelRect bounds, double scaling, int seedOffset, Action requestWake)
    {
        _requestWake = requestWake;

        Title = "AuxHop DVD Sleep";
        SystemDecorations = SystemDecorations.None;
        CanResize = false;
        ShowInTaskbar = false;
        Topmost = true;
        Background = Brushes.Black;
        Cursor = new Cursor(StandardCursorType.None);
        WindowStartupLocation = WindowStartupLocation.Manual;
        Position = bounds.Position;

        double dipW = Math.Max(320.0, bounds.Width / scaling);
        double dipH = Math.Max(240.0, bounds.Height / scaling);
        Width = dipW;
        Height = dipH;

        var logoStack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center
        };

        _dvdTitleText = new TextBlock
        {
            Text = "DVD",
            FontFamily = new FontFamily("Arial Black, DejaVu Sans, sans-serif"),
            FontSize = 52,
            FontWeight = FontWeight.Black,
            FontStyle = FontStyle.Italic,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(-4, -6, 0, -6)
        };

        var discGrid = new Grid
        {
            Width = 172,
            Height = 24,
            HorizontalAlignment = HorizontalAlignment.Center
        };
        _discOuter = new Ellipse { Width = 168, Height = 22 };
        _discInner = new Ellipse { Width = 50, Height = 7.5, Fill = Brushes.Black };
        discGrid.Children.Add(_discOuter);
        discGrid.Children.Add(_discInner);

        _videoLabelText = new TextBlock
        {
            Text = "V I D E O",
            FontFamily = new FontFamily("DejaVu Sans Mono, monospace"),
            FontSize = 11,
            FontWeight = FontWeight.Bold,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 2, 0, 0)
        };

        logoStack.Children.Add(_dvdTitleText);
        logoStack.Children.Add(discGrid);
        logoStack.Children.Add(_videoLabelText);
        _logoContainer.Children.Add(logoStack);

        _cornerBadgeText = new TextBlock
        {
            Text = "CORNER HIT!",
            FontFamily = new FontFamily("DejaVu Sans Mono, monospace"),
            FontSize = 11,
            FontWeight = FontWeight.Bold
        };

        _cornerBadge = new Border
        {
            CornerRadius = new CornerRadius(5),
            Padding = new Thickness(10, 4),
            BorderThickness = new Thickness(1.2),
            Background = new SolidColorBrush(Color.FromArgb(200, 20, 20, 24)),
            Child = _cornerBadgeText,
            Opacity = 0,
            IsHitTestVisible = false
        };

        _stage.Children.Add(_logoContainer);
        _stage.Children.Add(_cornerBadge);
        Content = _stage;

        var rng = new Random(HashCode.Combine(Environment.TickCount, seedOffset));
        _physics = new LinuxDvdBounceState
        {
            X = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(420, dipW - BaseLogoWidth - 20)))),
            Y = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(320, dipH - BaseLogoHeight - 20)))),
            Vx = (rng.Next(2) == 0 ? 1 : -1) * 205.0,
            Vy = (rng.Next(2) == 0 ? 1 : -1) * 165.0,
            Width = dipW,
            Height = dipH,
            LogoWidth = BaseLogoWidth,
            LogoHeight = BaseLogoHeight,
            ColorIndex = (seedOffset * 2 + rng.Next(DvdPalette.Length)) % DvdPalette.Length
        };

        ApplyCurrentColor();
        Canvas.SetLeft(_cornerBadge, Math.Max(16, dipW - 132));
        Canvas.SetTop(_cornerBadge, 18);
        UpdateVisualPositions();

        _frameTimer.Interval = TimeSpan.FromMilliseconds(16);
        _frameTimer.Tick += (_, _) => OnTick();

        Opened += (_, _) =>
        {
            _lastFrameSec = _clock.Elapsed.TotalSeconds;
            _frameTimer.Start();
        };

        KeyDown += (_, e) =>
        {
            if (_clock.ElapsedMilliseconds < GracePeriodMs) return;
            e.Handled = true;
            _requestWake();
        };

        PointerPressed += (_, e) =>
        {
            if (_clock.ElapsedMilliseconds < GracePeriodMs) return;
            e.Handled = true;
            _requestWake();
        };

        PointerMoved += (_, e) =>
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
            if ((dx * dx) + (dy * dy) >= 144.0)
            {
                e.Handled = true;
                _requestWake();
            }
        };

        Closed += (_, _) =>
        {
            _frameTimer.Stop();
            if (!_closedSilently)
            {
                _requestWake();
            }
        };
    }

    public void CloseSilently()
    {
        _closedSilently = true;
        _frameTimer.Stop();
        if (IsVisible)
        {
            Close();
        }
    }

    private double _lastBadgeOpacity = -1.0;

    private void OnTick()
    {
        double now = _clock.Elapsed.TotalSeconds;
        double dt = now - _lastFrameSec;
        _lastFrameSec = now;
        if (dt <= 0) return;

        var (hitEdge, cornerHit) = _physics.Advance(dt, DvdPalette.Length);
        if (hitEdge) ApplyCurrentColor();
        if (cornerHit) _cornerFlashRemainingSec = 1.4;
        else if (_cornerFlashRemainingSec > 0) _cornerFlashRemainingSec = Math.Max(0, _cornerFlashRemainingSec - dt);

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
        _discOuter.Fill = brush;
        _videoLabelText.Foreground = brush;
        _cornerBadge.BorderBrush = brush;
        _cornerBadgeText.Foreground = brush;
    }

    private void UpdateVisualPositions()
    {
        Canvas.SetLeft(_logoContainer, _physics.X);
        Canvas.SetTop(_logoContainer, _physics.Y);
    }
}
