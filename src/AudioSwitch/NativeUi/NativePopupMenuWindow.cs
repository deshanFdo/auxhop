using System.Runtime.InteropServices;
using AudioSwitch.AudioCore;

namespace AudioSwitch.NativeUi;

internal sealed record PopupMenuItem(string Text, Action OnClick, bool IsSelected = false);

/// <summary>
/// Custom-drawn themed Win32 popup window shared by Tray right-click menus and dock dropdown selectors.
/// Zero WPF ContextMenu / Popup allocation.
/// </summary>
internal sealed class NativePopupMenuWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExTopmost = 0x00000008;
    private const uint WsExToolWindow = 0x00000080;

    private const int WmMouseMove = 0x0200;
    private const int WmLButtonUp = 0x0202;
    private const int WmKeyDown = 0x0100;
    private const int WmKillFocus = 0x0008;
    private const int WmActivate = 0x0006;
    private const int WmMouseLeave = 0x02A3;
    private const int VkEscape = 0x1B;
    private const int TmeLeave = 0x00000002;

    private static string? _className;
    private static readonly WndProcInstanceMap InstanceMap = new();

    private readonly LayeredDibSurface _surface = new();
    private readonly List<PopupMenuItem?> _items = new();
    private readonly List<(UiRect Rect, PopupMenuItem Item)> _hitRows = new();
    private IntPtr _hwnd;
    private Win32AppLoop.WndProcDelegate? _wndProc;
    private int _hoveredIndex = -1;
    private int _logicalW;
    private int _logicalH;
    private int _screenX;
    private int _screenY;
    private double _dpiScale = 1.0;
    private bool _trackingLeave;
    private bool _disposed;

    public static NativePopupMenuWindow? ActivePopup { get; private set; }

    public NativePopupMenuWindow()
    {
        EnsureClassRegistered();
        _wndProc = InstanceWndProc;
        _hwnd = Win32AppLoop.CreateWindowExW(
            WsExLayered | WsExTopmost | WsExToolWindow,
            _className!,
            "AuxHopMenu",
            WsPopup,
            0, 0, 10, 10,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);
        InstanceMap.Register(_hwnd, this);
    }

    public void Show(int screenX, int screenY, IReadOnlyList<PopupMenuItem?> items, int minWidth = 180)
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;

        if (ActivePopup != null && !ReferenceEquals(ActivePopup, this))
        {
            ActivePopup.Hide();
        }
        ActivePopup = this;

        _items.Clear();
        _items.AddRange(items);
        _hoveredIndex = -1;
        _dpiScale = Win32AppLoop.GetDpiScale(_hwnd);

        float maxTextW = minWidth - 28f;
        using (var tmp = _surface.BeginFrame(8, 8, 1.0))
        {
            foreach (var it in _items)
            {
                if (it != null)
                {
                    var m = tmp.MeasureText(it.Text, 11.5f, 420f);
                    if (m.Width > maxTextW) maxTextW = m.Width;
                }
            }
        }

        _logicalW = Math.Clamp((int)Math.Ceiling(maxTextW + 34f), minWidth, 340);
        int totalH = 8;
        foreach (var it in _items)
        {
            totalH += it == null ? 9 : 26;
        }
        _logicalH = Math.Min(420, totalH);

        GetMonitorWorkAreaForPoint(screenX, screenY, out int waL, out int waT, out int waR, out int waB);
        int pxW = (int)Math.Ceiling(_logicalW * _dpiScale);
        int pxH = (int)Math.Ceiling(_logicalH * _dpiScale);
        _screenX = Math.Clamp(screenX, waL + 4, Math.Max(waL + 4, waR - pxW - 4));
        _screenY = screenY + pxH <= waB - 4
            ? Math.Max(waT + 4, screenY)
            : Math.Max(waT + 4, screenY - pxH);

        RenderFrame();
        ShowWindow(_hwnd, 5 /* SW_SHOW */);
        SetForegroundWindow(_hwnd);
    }

    public void Hide()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        ShowWindow(_hwnd, 0 /* SW_HIDE */);
        if (ReferenceEquals(ActivePopup, this))
        {
            ActivePopup = null;
        }
    }

    private void RenderFrame()
    {
        int pxW = Math.Max(1, (int)Math.Ceiling(_logicalW * _dpiScale));
        int pxH = Math.Max(1, (int)Math.Ceiling(_logicalH * _dpiScale));
        var p = ThemeManager.Current;
        _hitRows.Clear();

        using (var g = _surface.BeginFrame(pxW, pxH, _dpiScale))
        {
            g.FillRoundRect(0.5f, 0.5f, _logicalW - 1f, _logicalH - 1f, 7f, p.DeepWellColor);
            g.DrawRoundRect(0.5f, 0.5f, _logicalW - 1f, _logicalH - 1f, 7f, p.ChassisBorderColor, 1f);

            float y = 4f;
            int rowIdx = 0;
            foreach (var it in _items)
            {
                if (it == null)
                {
                    g.DrawLine(8f, y + 4f, _logicalW - 8f, y + 4f, p.DividerColor, 1f);
                    y += 9f;
                    continue;
                }

                var rowRect = new UiRect(4f, y, _logicalW - 8f, 25f);
                bool hovered = rowIdx == _hoveredIndex;
                if (hovered)
                {
                    g.FillRoundRect(rowRect.X, rowRect.Y, rowRect.Width, rowRect.Height, 4.5f, p.ControlHoverColor);
                    g.DrawRoundRect(rowRect.X, rowRect.Y, rowRect.Width, rowRect.Height, 4.5f, p.AccentColor, 1f);
                }

                if (it.IsSelected)
                {
                    g.DrawGlyph(VectorGlyph.Check, rowRect.X + 6f, rowRect.Y + 6.5f, 12f, p.AccentColor);
                }

                float textLeft = _items.Any(x => x?.IsSelected == true) ? rowRect.X + 22f : rowRect.X + 8f;
                g.DrawText(
                    it.Text,
                    textLeft,
                    rowRect.Y,
                    rowRect.Width - (textLeft - rowRect.X) - 6f,
                    rowRect.Height,
                    11f,
                    it.IsSelected ? p.AccentColor : p.TextPrimaryColor,
                    bold: it.IsSelected);

                _hitRows.Add((rowRect, it));
                rowIdx++;
                y += 26f;
            }
        }

        _surface.Present(_hwnd, _screenX, _screenY);
    }

    private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmMouseMove)
        {
            if (!_trackingLeave)
            {
                _trackingLeave = true;
                var tme = new TrackMouseEventStruct { cbSize = (uint)Marshal.SizeOf<TrackMouseEventStruct>(), dwFlags = TmeLeave, hwndTrack = hwnd };
                TrackMouseEvent(ref tme);
            }
            float lx = (short)(unchecked((long)lParam) & 0xFFFF) / (float)_dpiScale;
            float ly = (short)((unchecked((long)lParam) >> 16) & 0xFFFF) / (float)_dpiScale;
            int nextHover = -1;
            for (int i = 0; i < _hitRows.Count; i++)
            {
                if (_hitRows[i].Rect.Contains(lx, ly))
                {
                    nextHover = i;
                    break;
                }
            }
            if (nextHover != _hoveredIndex)
            {
                _hoveredIndex = nextHover;
                RenderFrame();
            }
            return IntPtr.Zero;
        }

        if (msg == WmMouseLeave)
        {
            _trackingLeave = false;
            if (_hoveredIndex != -1)
            {
                _hoveredIndex = -1;
                RenderFrame();
            }
            return IntPtr.Zero;
        }

        if (msg == WmLButtonUp)
        {
            float lx = (short)(unchecked((long)lParam) & 0xFFFF) / (float)_dpiScale;
            float ly = (short)((unchecked((long)lParam) >> 16) & 0xFFFF) / (float)_dpiScale;
            Action? clickAction = null;
            foreach (var row in _hitRows)
            {
                if (row.Rect.Contains(lx, ly))
                {
                    clickAction = row.Item.OnClick;
                    break;
                }
            }
            Hide();
            clickAction?.Invoke();
            return IntPtr.Zero;
        }

        if (msg == WmKeyDown && (int)wParam == VkEscape)
        {
            Hide();
            return IntPtr.Zero;
        }

        if (msg == WmKillFocus || (msg == WmActivate && ((int)wParam & 0xFFFF) == 0))
        {
            Hide();
            return IntPtr.Zero;
        }

        return Win32AppLoop.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EnsureClassRegistered()
    {
        if (_className != null) return;
        _className = "AuxHop_Popup_" + Environment.ProcessId;
        Win32AppLoop.WndProcDelegate router = StaticWndProc;
        GC.KeepAlive(router);
        _staticProc = router;
        var wc = new Win32AppLoop.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<Win32AppLoop.WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(router),
            hInstance = Win32AppLoop.GetModuleHandleW(null),
            hCursor = LoadCursorW(IntPtr.Zero, new IntPtr(32512)), // IDC_ARROW
            lpszClassName = _className
        };
        Win32AppLoop.RegisterClassExW(ref wc);
    }

    private static Win32AppLoop.WndProcDelegate? _staticProc;

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (InstanceMap.TryGet(hwnd, out var self))
        {
            return self.InstanceWndProc(hwnd, msg, wParam, lParam);
        }
        return Win32AppLoop.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void GetMonitorWorkAreaForPoint(int x, int y, out int left, out int top, out int right, out int bottom)
    {
        IntPtr mon = MonitorFromPoint(new Win32AppLoop.PointNative { X = x, Y = y }, 2);
        var mi = new MonitorInfoStruct { cbSize = (uint)Marshal.SizeOf<MonitorInfoStruct>() };
        if (mon != IntPtr.Zero && GetMonitorInfoW(mon, ref mi))
        {
            left = mi.rcWorkLeft;
            top = mi.rcWorkTop;
            right = mi.rcWorkRight;
            bottom = mi.rcWorkBottom;
            return;
        }
        left = 0; top = 0; right = 1920; bottom = 1040;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        if (_hwnd != IntPtr.Zero)
        {
            InstanceMap.Unregister(_hwnd);
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        _surface.Dispose();
        _wndProc = null;
    }

    private sealed class WndProcInstanceMap
    {
        private readonly Dictionary<IntPtr, NativePopupMenuWindow> _map = new();
        public void Register(IntPtr hwnd, NativePopupMenuWindow w) => _map[hwnd] = w;
        public void Unregister(IntPtr hwnd) => _map.Remove(hwnd);
        public bool TryGet(IntPtr hwnd, out NativePopupMenuWindow w) => _map.TryGetValue(hwnd, out w!);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TrackMouseEventStruct
    {
        public uint cbSize;
        public uint dwFlags;
        public IntPtr hwndTrack;
        public uint dwHoverTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MonitorInfoStruct
    {
        public uint cbSize;
        public int rcMonLeft, rcMonTop, rcMonRight, rcMonBottom;
        public int rcWorkLeft, rcWorkTop, rcWorkRight, rcWorkBottom;
        public uint dwFlags;
    }

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool TrackMouseEvent(ref TrackMouseEventStruct lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr MonitorFromPoint(Win32AppLoop.PointNative pt, uint dwFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetMonitorInfoW(IntPtr hMonitor, ref MonitorInfoStruct lpmi);
}
