using System.Diagnostics;
using System.Runtime.InteropServices;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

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
            int sw = Math.Max(800, GetSystemMetrics(0));
            int sh = Math.Max(600, GetSystemMetrics(1));
            monitors.Add(new MonitorRect(0, 0, sw, sh));
        }

        for (int i = 0; i < monitors.Count; i++)
        {
            var win = new DvdScreensaverWindow(monitors[i], seedOffset: i, requestWake: WakeAll);
            ActiveWindows.Add(win);
        }

        for (int i = 0; i < ActiveWindows.Count; i++)
        {
            ActiveWindows[i].ShowWindowTopmost(activate: i == 0);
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

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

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

/// <summary>
/// Pure Win32 + GDI+ full-screen DVD sleep screensaver using minimal dirty-region blits (&lt;0.5% CPU).
/// </summary>
internal sealed class DvdScreensaverWindow
{
    private static readonly UiColor[] DvdPalette =
    [
        UiColor.FromRgb(255, 77, 41),   // Vermilion
        UiColor.FromRgb(0, 229, 255),   // Cyan
        UiColor.FromRgb(34, 197, 94),   // Phosphor Green
        UiColor.FromRgb(236, 72, 153),  // Neon Magenta
        UiColor.FromRgb(245, 158, 11),  // Amber Gold
        UiColor.FromRgb(59, 130, 246),  // Cobalt Blue
        UiColor.FromRgb(168, 85, 247)   // Violet
    ];

    private const uint WsPopup = 0x80000000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;
    private const int WmPaint = 0x000F;
    private const int WmEraseBkgnd = 0x0014;
    private const int WmSetCursor = 0x0020;
    private const int WmKeyDown = 0x0100;
    private const int WmSysKeyDown = 0x0104;
    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmRButtonDown = 0x0204;
    private const int WmMButtonDown = 0x0207;
    private const int WmDestroy = 0x0002;
    private const uint SwpShowWindow = 0x0040;
    private const uint SwpNoActivate = 0x0010;
    private static readonly IntPtr HwndTopmost = new(-1);

    private const double BaseLogoWidth = 178.0;
    private const double BaseLogoHeight = 88.0;
    private const long GracePeriodMs = 280;
    private const int Srccopy = 0x00CC0020;

    private static string? _className;
    private static IntPtr _blackBrush;
    private static readonly WndProcInstanceMap InstanceMap = new();

    private readonly DvdScreensaverCoordinator.MonitorRect _monitor;
    private readonly Action _requestWake;
    private readonly Stopwatch _clock = Stopwatch.StartNew();
    private readonly UiTimer _timer = new() { IntervalMs = 16 };
    private readonly Win32AppLoop.WndProcDelegate _wndProc;

    private IntPtr _hwnd;
    private DvdBounceState _physics;
    private double _lastFrameSec;
    private double _cornerFlashRemainingSec;
    private double _lastBadgeOpacity = -1.0;
    private int _mouseOriginX = int.MinValue;
    private int _mouseOriginY = int.MinValue;
    private bool _closedSilently;

    private int _prevLogoX;
    private int _prevLogoY;
    private int _prevLogoW;
    private int _prevLogoH;
    private bool _hasPrevLogo;
    private bool _badgeWasVisible;

    private IntPtr _scratchDc;
    private IntPtr _scratchBmp;
    private IntPtr _scratchOldBmp;
    private int _scratchW;
    private int _scratchH;

    public DvdScreensaverWindow(
        DvdScreensaverCoordinator.MonitorRect monitor,
        int seedOffset,
        Action requestWake)
    {
        _monitor = monitor;
        _requestWake = requestWake;
        EnsureClassRegistered();

        int w = Math.Max(320, monitor.Width);
        int h = Math.Max(240, monitor.Height);
        var rng = new Random(HashCode.Combine(Environment.TickCount, seedOffset));
        int startColor = (seedOffset * 2 + rng.Next(DvdPalette.Length)) % DvdPalette.Length;
        double vx = (rng.Next(2) == 0 ? 1 : -1) * 205.0;
        double vy = (rng.Next(2) == 0 ? 1 : -1) * 165.0;

        _physics = new DvdBounceState
        {
            X = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(420, w - BaseLogoWidth - 20)))),
            Y = Math.Max(20, rng.Next(40, Math.Max(60, (int)Math.Min(320, h - BaseLogoHeight - 20)))),
            Vx = vx,
            Vy = vy,
            Width = w,
            Height = h,
            LogoWidth = BaseLogoWidth,
            LogoHeight = BaseLogoHeight,
            ColorIndex = startColor
        };

        _wndProc = InstanceWndProc;
        _hwnd = Win32AppLoop.CreateWindowExW(
            WsExTopmost | WsExToolWindow,
            _className!,
            "AuxHop DVD Sleep",
            WsPopup,
            monitor.Left,
            monitor.Top,
            w,
            h,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);
        InstanceMap.Register(_hwnd, this);

        _timer.Tick += (_, _) => OnTick();
    }

    public void ShowWindowTopmost(bool activate)
    {
        if (_hwnd == IntPtr.Zero) return;
        _lastFrameSec = _clock.Elapsed.TotalSeconds;
        SetWindowPos(
            _hwnd,
            HwndTopmost,
            _monitor.Left,
            _monitor.Top,
            _monitor.Width,
            _monitor.Height,
            SwpShowWindow | (activate ? 0u : SwpNoActivate));
        if (activate)
        {
            SetFocus(_hwnd);
        }
        SetCursor(IntPtr.Zero);
        InvalidateRect(_hwnd, IntPtr.Zero, false);
        _timer.Start();
    }

    public void CloseSilently()
    {
        _closedSilently = true;
        _timer.Stop();
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        ReleaseScratchBuffer();
    }

    private void OnTick()
    {
        if (_hwnd == IntPtr.Zero) return;
        double nowSec = _clock.Elapsed.TotalSeconds;
        double dt = nowSec - _lastFrameSec;
        _lastFrameSec = nowSec;
        if (dt <= 0) return;

        var (_, cornerHit) = _physics.Advance(dt, DvdPalette.Length);
        if (cornerHit)
        {
            _cornerFlashRemainingSec = 1.4;
        }
        else if (_cornerFlashRemainingSec > 0)
        {
            _cornerFlashRemainingSec = Math.Max(0, _cornerFlashRemainingSec - dt);
        }

        double badgeOpacity = _cornerFlashRemainingSec > 0
            ? Math.Min(1.0, _cornerFlashRemainingSec / 0.5)
            : 0.0;

        IntPtr windowDc = GetDC(_hwnd);
        if (windowDc != IntPtr.Zero)
        {
            try
            {
                DrawLogoFrame(windowDc);
                bool badgeActive = badgeOpacity > 0.01;
                if (badgeActive || _badgeWasVisible || Math.Abs(badgeOpacity - _lastBadgeOpacity) > 0.01)
                {
                    DrawCornerBadge(windowDc, badgeOpacity);
                    _badgeWasVisible = badgeActive;
                    _lastBadgeOpacity = badgeOpacity;
                }
            }
            finally
            {
                ReleaseDC(_hwnd, windowDc);
            }
        }
    }

    private void DrawLogoFrame(IntPtr targetDc)
    {
        int newX = Math.Max(0, (int)Math.Floor(_physics.X) - 2);
        int newY = Math.Max(0, (int)Math.Floor(_physics.Y) - 2);
        int newW = (int)Math.Ceiling(_physics.LogoWidth) + 4;
        int newH = (int)Math.Ceiling(_physics.LogoHeight) + 4;

        int unionL = _hasPrevLogo ? Math.Min(_prevLogoX, newX) : newX;
        int unionT = _hasPrevLogo ? Math.Min(_prevLogoY, newY) : newY;
        int unionR = _hasPrevLogo ? Math.Max(_prevLogoX + _prevLogoW, newX + newW) : newX + newW;
        int unionB = _hasPrevLogo ? Math.Max(_prevLogoY + _prevLogoH, newY + newH) : newY + newH;
        int unionW = Math.Max(8, unionR - unionL);
        int unionH = Math.Max(8, unionB - unionT);

        // If movement wrapped far (should not happen), fall back cleanly.
        if (unionW > 420 || unionH > 260)
        {
            var clearRect = new NativeRect { Left = _prevLogoX, Top = _prevLogoY, Right = _prevLogoX + _prevLogoW, Bottom = _prevLogoY + _prevLogoH };
            FillRect(targetDc, ref clearRect, _blackBrush);
            unionL = newX;
            unionT = newY;
            unionW = newW;
            unionH = newH;
        }

        EnsureScratchBuffer(targetDc, unionW, unionH);
        var fullScratch = new NativeRect { Left = 0, Top = 0, Right = unionW, Bottom = unionH };
        FillRect(_scratchDc, ref fullScratch, _blackBrush);

        float localX = (float)(_physics.X - unionL);
        float localY = (float)(_physics.Y - unionT);
        RenderLogoToDc(_scratchDc, localX, localY);

        BitBlt(targetDc, unionL, unionT, unionW, unionH, _scratchDc, 0, 0, Srccopy);

        _prevLogoX = newX;
        _prevLogoY = newY;
        _prevLogoW = newW;
        _prevLogoH = newH;
        _hasPrevLogo = true;
    }

    private void RenderLogoToDc(IntPtr hdc, float ox, float oy)
    {
        GdiPlusNative.EnsureStarted();
        GdiPlusNative.GdipCreateFromHDC(hdc, out IntPtr graphics);
        if (graphics == IntPtr.Zero) return;
        GdiPlusNative.GdipSetSmoothingMode(graphics, 4);
        GdiPlusNative.GdipSetTextRenderingHint(graphics, 3);
        using var g = new GdiPlusContext(graphics);

        UiColor color = DvdPalette[_physics.ColorIndex % DvdPalette.Length];

        // Bold italic "DVD" headline
        g.DrawText("DVD", ox, oy - 2f, (float)BaseLogoWidth, 54f, 38f, color, bold: true, hAlign: 1, italic: true);

        // Disc silhouette (outer colored ellipse + inner black spindle hole)
        float discX = ox + 3f;
        float discY = oy + 50f;
        float discW = (float)BaseLogoWidth - 6f;
        float discH = 22f;
        g.FillEllipse(discX, discY, discW, discH, color);
        float holeW = 48f;
        float holeH = 7.2f;
        g.FillEllipse(discX + (discW - holeW) * 0.5f, discY + (discH - holeH) * 0.5f, holeW, holeH, UiColor.FromRgb(0, 0, 0));

        // Sub-caption
        g.DrawText("V I D E O", ox, oy + 72f, (float)BaseLogoWidth, 16f, 9f, color, bold: true, hAlign: 1);
    }

    private void DrawCornerBadge(IntPtr targetDc, double opacity)
    {
        const int bw = 116;
        const int bh = 28;
        int bx = Math.Max(16, (int)_physics.Width - 134);
        int by = 18;

        EnsureScratchBuffer(targetDc, bw, bh);
        var fullScratch = new NativeRect { Left = 0, Top = 0, Right = bw, Bottom = bh };
        FillRect(_scratchDc, ref fullScratch, _blackBrush);

        if (opacity > 0.01)
        {
            byte a = (byte)Math.Clamp((int)Math.Round(opacity * 255), 0, 255);
            UiColor accent = DvdPalette[_physics.ColorIndex % DvdPalette.Length].WithAlpha(a);
            UiColor bg = UiColor.FromArgb((byte)Math.Clamp((int)Math.Round(opacity * 200), 0, 255), 20, 20, 24);
            GdiPlusNative.EnsureStarted();
            GdiPlusNative.GdipCreateFromHDC(_scratchDc, out IntPtr graphics);
            if (graphics != IntPtr.Zero)
            {
                GdiPlusNative.GdipSetSmoothingMode(graphics, 4);
                GdiPlusNative.GdipSetTextRenderingHint(graphics, 3);
                using var g = new GdiPlusContext(graphics);
                g.FillRoundRect(1f, 1f, bw - 2f, bh - 2f, 5f, bg);
                g.DrawRoundRect(1f, 1f, bw - 2f, bh - 2f, 5f, accent, 1.2f);
                g.DrawText("CORNER HIT!", 0f, 1f, bw, bh - 2f, 9.5f, accent, bold: true, hAlign: 1);
            }
        }

        BitBlt(targetDc, bx, by, bw, bh, _scratchDc, 0, 0, Srccopy);
    }

    private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmEraseBkgnd:
                return new IntPtr(1);

            case WmPaint:
            {
                IntPtr hdc = BeginPaint(hwnd, out PaintStruct ps);
                try
                {
                    FillRect(hdc, ref ps.rcPaint, _blackBrush);
                    RenderLogoToDc(hdc, (float)_physics.X, (float)_physics.Y);
                    _prevLogoX = Math.Max(0, (int)Math.Floor(_physics.X) - 2);
                    _prevLogoY = Math.Max(0, (int)Math.Floor(_physics.Y) - 2);
                    _prevLogoW = (int)Math.Ceiling(_physics.LogoWidth) + 4;
                    _prevLogoH = (int)Math.Ceiling(_physics.LogoHeight) + 4;
                    _hasPrevLogo = true;
                }
                finally
                {
                    EndPaint(hwnd, ref ps);
                }
                return IntPtr.Zero;
            }

            case WmSetCursor:
                SetCursor(IntPtr.Zero);
                return new IntPtr(1);

            case WmKeyDown:
            case WmSysKeyDown:
            case WmLButtonDown:
            case WmRButtonDown:
            case WmMButtonDown:
                if (_clock.ElapsedMilliseconds >= GracePeriodMs)
                {
                    _requestWake();
                }
                return IntPtr.Zero;

            case WmMouseMove:
                if (_clock.ElapsedMilliseconds >= GracePeriodMs)
                {
                    int mx = unchecked((short)((long)lParam & 0xFFFF));
                    int my = unchecked((short)(((long)lParam >> 16) & 0xFFFF));
                    if (_mouseOriginX == int.MinValue)
                    {
                        _mouseOriginX = mx;
                        _mouseOriginY = my;
                    }
                    else
                    {
                        long dx = mx - _mouseOriginX;
                        long dy = my - _mouseOriginY;
                        if (dx * dx + dy * dy >= 144)
                        {
                            _requestWake();
                        }
                    }
                }
                return IntPtr.Zero;

            case WmDestroy:
                _timer.Stop();
                InstanceMap.Unregister(hwnd);
                if (!_closedSilently)
                {
                    _requestWake();
                }
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void EnsureScratchBuffer(IntPtr targetDc, int w, int h)
    {
        if (w <= _scratchW && h <= _scratchH && _scratchDc != IntPtr.Zero) return;
        ReleaseScratchBuffer();
        _scratchW = Math.Max(220, w);
        _scratchH = Math.Max(130, h);
        _scratchDc = CreateCompatibleDC(targetDc);
        _scratchBmp = CreateCompatibleBitmap(targetDc, _scratchW, _scratchH);
        _scratchOldBmp = SelectObject(_scratchDc, _scratchBmp);
    }

    private void ReleaseScratchBuffer()
    {
        if (_scratchDc != IntPtr.Zero && _scratchOldBmp != IntPtr.Zero)
        {
            SelectObject(_scratchDc, _scratchOldBmp);
            _scratchOldBmp = IntPtr.Zero;
        }
        if (_scratchBmp != IntPtr.Zero)
        {
            DeleteObject(_scratchBmp);
            _scratchBmp = IntPtr.Zero;
        }
        if (_scratchDc != IntPtr.Zero)
        {
            DeleteDC(_scratchDc);
            _scratchDc = IntPtr.Zero;
        }
        _scratchW = 0;
        _scratchH = 0;
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (InstanceMap.TryGet(hwnd, out DvdScreensaverWindow? inst) && inst != null)
        {
            return inst._wndProc(hwnd, msg, wParam, lParam);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static readonly Win32AppLoop.WndProcDelegate StaticProcRef = StaticWndProc;

    private static void EnsureClassRegistered()
    {
        if (_className != null) return;
        _className = "AuxHop_DvdSleep_" + Environment.ProcessId;
        _blackBrush = CreateSolidBrush(0);
        var wc = new Win32AppLoop.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<Win32AppLoop.WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(StaticProcRef),
            hInstance = Win32AppLoop.GetModuleHandleW(null),
            hbrBackground = _blackBrush,
            lpszClassName = _className
        };
        Win32AppLoop.RegisterClassExW(ref wc);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct PaintStruct
    {
        public IntPtr hdc;
        public int fErase;
        public NativeRect rcPaint;
        public int fRestore;
        public int fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[] rgbReserved;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);

    [DllImport("user32.dll")]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, bool bErase);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("user32.dll")]
    private static extern IntPtr BeginPaint(IntPtr hWnd, out PaintStruct lpPaint);

    [DllImport("user32.dll")]
    private static extern bool EndPaint(IntPtr hWnd, ref PaintStruct lpPaint);

    [DllImport("user32.dll")]
    private static extern int FillRect(IntPtr hDC, ref NativeRect lprc, IntPtr hbr);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleDC(IntPtr hdc);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateCompatibleBitmap(IntPtr hdc, int cx, int cy);

    [DllImport("gdi32.dll")]
    private static extern IntPtr SelectObject(IntPtr hdc, IntPtr h);

    [DllImport("gdi32.dll")]
    private static extern bool BitBlt(IntPtr hdc, int x, int y, int cx, int cy, IntPtr hdcSrc, int x1, int y1, int rop);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);
}
