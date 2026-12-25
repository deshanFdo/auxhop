using System.Runtime.InteropServices;
using System.Text;
using AudioSwitch.AudioCore;

namespace AudioSwitch.NativeUi;

/// <summary>
/// On-demand native Win32 EDIT window layered cleanly over the Lyrics Search box only when active,
/// providing full keyboard input, clipboard paste, selection, and Enter submission without WPF TextBox.
/// </summary>
internal sealed class NativeEditOverlay : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsChild = 0x40000000;
    private const uint EsAutoHScroll = 0x0080;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WmSetFont = 0x0030;
    private const uint WmKeyDown = 0x0100;
    private const uint WmSetText = 0x000C;
    private const uint WmGetText = 0x000D;
    private const uint WmGetTextLength = 0x000E;
    private const int VkReturn = 0x0D;
    private const int VkEscape = 0x1B;
    private const int GwlWndProc = -4;

    private IntPtr _hwnd;
    private IntPtr _hFont;
    private IntPtr _hBgBrush;
    private UiColor _lastBg;
    private IntPtr _origProc;
    private Win32AppLoop.WndProcDelegate? _subProc;
    private bool _visible;
    private bool _disposed;

    public event Action? EnterPressed;
    public event Action? EscapePressed;

    public bool IsVisible => _visible;

    public string Text
    {
        get
        {
            if (_hwnd == IntPtr.Zero) return string.Empty;
            int len = (int)SendMessageW(_hwnd, WmGetTextLength, IntPtr.Zero, IntPtr.Zero);
            if (len <= 0) return string.Empty;
            var sb = new StringBuilder(len + 1);
            SendMessageW(_hwnd, WmGetText, new IntPtr(sb.Capacity), sb);
            return sb.ToString();
        }
        set
        {
            if (_hwnd == IntPtr.Zero) return;
            SendMessageW(_hwnd, WmSetText, IntPtr.Zero, value ?? string.Empty);
        }
    }

    public IntPtr Handle => _hwnd;

    public void EnsureCreated(IntPtr ownerHwnd)
    {
        if (_disposed || _hwnd != IntPtr.Zero) return;
        _hwnd = Win32AppLoop.CreateWindowExW(
            WsExToolWindow,
            "EDIT",
            string.Empty,
            WsChild | EsAutoHScroll,
            0, 0, 120, 20,
            ownerHwnd,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);

        if (_hwnd != IntPtr.Zero)
        {
            _subProc = EditSubProc;
            _origProc = SetWindowLongPtrW(_hwnd, GwlWndProc, Marshal.GetFunctionPointerForDelegate(_subProc));
            ApplyTheme(ThemeManager.Current, Win32AppLoop.GetDpiScale(ownerHwnd));
        }
    }

    public void ApplyTheme(ThemePalette p, double dpiScale)
    {
        if (_hwnd == IntPtr.Zero) return;
        if (_hBgBrush == IntPtr.Zero || _lastBg != p.DeepWellColor)
        {
            if (_hBgBrush != IntPtr.Zero) DeleteObject(_hBgBrush);
            _hBgBrush = CreateSolidBrush(p.DeepWellColor.ToColorRef());
            _lastBg = p.DeepWellColor;
        }

        if (_hFont == IntPtr.Zero)
        {
            int px = -(int)Math.Round(10.5 * dpiScale);
            _hFont = CreateFontW(px, 0, 0, 0, 400, 0, 0, 0, 1, 0, 0, 5, 0, "Segoe UI");
            if (_hFont != IntPtr.Zero)
            {
                SendMessageW(_hwnd, WmSetFont, _hFont, new IntPtr(1));
            }
        }

        InvalidateRect(_hwnd, IntPtr.Zero, true);
    }

    public IntPtr HandleCtlColorEdit(IntPtr hdc, ThemePalette p)
    {
        SetTextColor(hdc, p.TextPrimaryColor.ToColorRef());
        SetBkColor(hdc, p.DeepWellColor.ToColorRef());
        if (_hBgBrush == IntPtr.Zero)
        {
            _hBgBrush = CreateSolidBrush(p.DeepWellColor.ToColorRef());
            _lastBg = p.DeepWellColor;
        }
        return _hBgBrush;
    }

    public void ShowAt(IntPtr ownerHwnd, int x, int y, int w, int h, ThemePalette p, double dpiScale, bool focus = false)
    {
        EnsureCreated(ownerHwnd);
        if (_hwnd == IntPtr.Zero) return;
        ApplyTheme(p, dpiScale);
        MoveWindow(_hwnd, x, y, Math.Max(40, w), Math.Max(16, h), true);
        ShowWindow(_hwnd, 5 /* SW_SHOW */);
        _visible = true;
        if (focus)
        {
            SetFocus(_hwnd);
        }
    }

    public void Hide()
    {
        if (!_visible || _hwnd == IntPtr.Zero) return;
        ShowWindow(_hwnd, 0 /* SW_HIDE */);
        _visible = false;
    }

    private IntPtr EditSubProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (msg == WmKeyDown)
        {
            int vk = (int)wParam;
            if (vk == VkReturn)
            {
                EnterPressed?.Invoke();
                return IntPtr.Zero;
            }
            if (vk == VkEscape)
            {
                EscapePressed?.Invoke();
                return IntPtr.Zero;
            }
        }
        return CallWindowProcW(_origProc, hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
        if (_hFont != IntPtr.Zero) { DeleteObject(_hFont); _hFont = IntPtr.Zero; }
        if (_hBgBrush != IntPtr.Zero) { DeleteObject(_hBgBrush); _hBgBrush = IntPtr.Zero; }
        _subProc = null;
    }

    [DllImport("user32.dll")]
    private static extern IntPtr SetWindowLongPtrW(IntPtr hWnd, int nIndex, IntPtr dwNewLong);

    [DllImport("user32.dll")]
    private static extern IntPtr CallWindowProcW(IntPtr lpPrevWndFunc, IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool MoveWindow(IntPtr hWnd, int X, int Y, int nWidth, int nHeight, [MarshalAs(UnmanagedType.Bool)] bool bRepaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern IntPtr SetFocus(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool InvalidateRect(IntPtr hWnd, IntPtr lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, StringBuilder lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr SendMessageW(IntPtr hWnd, uint Msg, IntPtr wParam, string lParam);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateSolidBrush(uint color);

    [DllImport("gdi32.dll")]
    private static extern uint SetTextColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    private static extern uint SetBkColor(IntPtr hdc, uint color);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr ho);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFontW(
        int cHeight, int cWidth, int cEscapement, int cOrientation, int cWeight,
        uint bItalic, uint bUnderline, uint bStrikeOut, uint iCharSet,
        uint iOutPrecision, uint iClipPrecision, uint iQuality, uint iPitchAndFamily, string pszFaceName);
}
