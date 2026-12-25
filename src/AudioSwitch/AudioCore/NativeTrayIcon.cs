using System.IO;
using System.Runtime.InteropServices;
using AudioSwitch.NativeUi;

namespace AudioSwitch.AudioCore;

internal sealed record TrayMenuEntry(string Text, Action OnClick);

/// <summary>
/// Pure Win32 Shell_NotifyIconW + NativePopupMenuWindow tray host (zero WPF, zero System.Windows.Forms dependency).
/// </summary>
internal sealed class NativeTrayIcon : IDisposable
{
    private const uint NimAdd = 0x00000000;
    private const uint NimModify = 0x00000001;
    private const uint NimDelete = 0x00000002;

    private const uint NifMessage = 0x00000001;
    private const uint NifIcon = 0x00000002;
    private const uint NifTip = 0x00000004;

    private const int WmNull = 0x0000;
    private const int WmApp = 0x8000;
    private const int WmTrayCallback = WmApp + 101;
    private const int WmLButtonUp = 0x0202;
    private const int WmRButtonUp = 0x0205;
    private const int WmContextMenu = 0x007B;

    private const uint ImageIcon = 1;
    private const uint LrDefaultColor = 0x00000000;
    private const uint LrShared = 0x00008000;
    private const int IdiApplication = 32512;

    private static uint _nextId = 1;
    private static readonly uint TaskbarCreatedMsg = RegisterWindowMessage("TaskbarCreated");
    private static string? _trayClassName;
    private static Win32AppLoop.WndProcDelegate? _staticProc;
    private static readonly Dictionary<IntPtr, NativeTrayIcon> ActiveHosts = new();

    private readonly uint _id;
    private readonly IntPtr _hwnd;
    private readonly IntPtr _hIcon;
    private readonly bool _ownsIcon;
    private string _tooltip;
    private readonly IReadOnlyList<TrayMenuEntry?> _entries;
    private readonly Action? _onLeftClick;
    private NativePopupMenuWindow? _popup;
    private bool _visible;
    private bool _added;
    private bool _disposed;

    public NativeTrayIcon(
        IntPtr hIcon,
        bool ownsIcon,
        string tooltip,
        IReadOnlyList<TrayMenuEntry?> menuEntries,
        Action? onLeftClick)
    {
        _id = _nextId++;
        _hIcon = hIcon != IntPtr.Zero ? hIcon : LoadDefaultAppIcon();
        _ownsIcon = hIcon != IntPtr.Zero && ownsIcon;
        _tooltip = TrimTooltip(tooltip);
        _entries = menuEntries;
        _onLeftClick = onLeftClick;

        EnsureClassRegistered();
        _hwnd = Win32AppLoop.CreateWindowExW(
            0,
            _trayClassName!,
            $"AuxHop_Tray_{_id}",
            0,
            0, 0, 0, 0,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);
        if (_hwnd != IntPtr.Zero)
        {
            ActiveHosts[_hwnd] = this;
        }
    }

    public bool Visible
    {
        get => _visible;
        set
        {
            if (_disposed || _visible == value) return;
            _visible = value;
            if (value)
            {
                AddOrModifyIcon(NimAdd);
                _added = true;
            }
            else if (_added)
            {
                RemoveIcon();
                _added = false;
            }
        }
    }

    public void UpdateTooltip(string tooltip)
    {
        if (_disposed) return;
        string trimmed = TrimTooltip(tooltip);
        if (string.Equals(_tooltip, trimmed, StringComparison.Ordinal)) return;
        _tooltip = trimmed;
        if (_visible && _added)
        {
            AddOrModifyIcon(NimModify);
        }
    }

    private static string TrimTooltip(string tooltip)
    {
        if (string.IsNullOrEmpty(tooltip)) return "AuxHop";
        return tooltip.Length <= 127 ? tooltip : tooltip[..127];
    }

    private void AddOrModifyIcon(uint command)
    {
        if (_hwnd == IntPtr.Zero) return;
        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = _id,
            uFlags = NifMessage | NifIcon | NifTip,
            uCallbackMessage = WmTrayCallback,
            hIcon = _hIcon,
            szTip = _tooltip,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        Shell_NotifyIconW(command, ref data);
    }

    private void RemoveIcon()
    {
        if (_hwnd == IntPtr.Zero) return;
        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwnd,
            uID = _id,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (_disposed) return Win32AppLoop.DefWindowProcW(hwnd, msg, wParam, lParam);

        if (TaskbarCreatedMsg != 0 && msg == TaskbarCreatedMsg && _visible)
        {
            AddOrModifyIcon(NimAdd);
            _added = true;
            return IntPtr.Zero;
        }

        if (msg == WmTrayCallback)
        {
            int code = unchecked((int)(long)lParam) & 0xFFFF;
            if (code == WmLButtonUp)
            {
                _onLeftClick?.Invoke();
                return IntPtr.Zero;
            }
            if (code == WmRButtonUp || code == WmContextMenu)
            {
                ShowThemedContextMenu();
                return IntPtr.Zero;
            }
        }

        return Win32AppLoop.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private void ShowThemedContextMenu()
    {
        _popup ??= new NativePopupMenuWindow();
        GetCursorPos(out var pt);

        var items = new List<PopupMenuItem?>(_entries.Count);
        foreach (var e in _entries)
        {
            items.Add(e == null ? null : new PopupMenuItem(e.Text, e.OnClick));
        }

        SetForegroundWindow(_hwnd);
        _popup.Show(pt.X, pt.Y, items, minWidth: 196);
        PostMessage(_hwnd, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    /// <summary>Loads the best matching icon frame from a .ico stream as a Win32 HICON.</summary>
    public static IntPtr CreateIconFromIcoStream(Stream stream, int desiredSize = 32)
    {
        try
        {
            using var ms = new MemoryStream();
            stream.CopyTo(ms);
            byte[] raw = ms.ToArray();
            if (raw.Length < 22) return IntPtr.Zero;

            int count = BitConverter.ToUInt16(raw, 4);
            int bestIdx = -1;
            int bestScore = int.MaxValue;
            for (int i = 0; i < count; i++)
            {
                int entryOffset = 6 + i * 16;
                if (entryOffset + 16 > raw.Length) break;
                int w = raw[entryOffset] == 0 ? 256 : raw[entryOffset];
                int h = raw[entryOffset + 1] == 0 ? 256 : raw[entryOffset + 1];
                int score = Math.Abs(w - desiredSize) + Math.Abs(h - desiredSize);
                if (score < bestScore)
                {
                    bestScore = score;
                    bestIdx = i;
                }
            }

            if (bestIdx < 0) return IntPtr.Zero;
            int off = 6 + bestIdx * 16;
            int bytesInRes = BitConverter.ToInt32(raw, off + 8);
            int imageOffset = BitConverter.ToInt32(raw, off + 12);
            if (bytesInRes <= 0 || imageOffset < 0 || imageOffset + bytesInRes > raw.Length) return IntPtr.Zero;

            IntPtr pinned = Marshal.AllocHGlobal(bytesInRes);
            try
            {
                Marshal.Copy(raw, imageOffset, pinned, bytesInRes);
                return CreateIconFromResourceEx(pinned, (uint)bytesInRes, true, 0x00030000, desiredSize, desiredSize, LrDefaultColor);
            }
            finally
            {
                Marshal.FreeHGlobal(pinned);
            }
        }
        catch
        {
            return IntPtr.Zero;
        }
    }

    public static void DestroyNativeIcon(IntPtr hIcon)
    {
        if (hIcon != IntPtr.Zero)
        {
            DestroyIcon(hIcon);
        }
    }

    private static IntPtr LoadDefaultAppIcon() =>
        LoadImageW(IntPtr.Zero, new IntPtr(IdiApplication), ImageIcon, 0, 0, LrShared);

    private static void EnsureClassRegistered()
    {
        if (_trayClassName != null) return;
        _trayClassName = "AuxHop_TrayHost_" + Environment.ProcessId;
        _staticProc = StaticWndProc;
        var wc = new Win32AppLoop.WndClassEx
        {
            cbSize = (uint)Marshal.SizeOf<Win32AppLoop.WndClassEx>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_staticProc),
            hInstance = Win32AppLoop.GetModuleHandleW(null),
            lpszClassName = _trayClassName
        };
        Win32AppLoop.RegisterClassExW(ref wc);
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (ActiveHosts.TryGetValue(hwnd, out var self))
        {
            return self.InstanceWndProc(hwnd, msg, wParam, lParam);
        }
        return Win32AppLoop.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try { _popup?.Dispose(); _popup = null; } catch { }

        try
        {
            if (_added)
            {
                RemoveIcon();
                _added = false;
            }
        }
        catch { }

        if (_hwnd != IntPtr.Zero)
        {
            ActiveHosts.Remove(_hwnd);
            DestroyWindow(_hwnd);
        }

        if (_ownsIcon && _hIcon != IntPtr.Zero)
        {
            DestroyIcon(_hIcon);
        }
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NotifyIconData
    {
        public uint cbSize;
        public IntPtr hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public IntPtr hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public IntPtr hBalloonIcon;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Shell_NotifyIconW(uint dwMessage, ref NotifyIconData lpData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterWindowMessage(string lpString);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool PostMessage(IntPtr hWnd, int Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out Win32AppLoop.PointNative lpPoint);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(IntPtr presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint Flags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyWindow(IntPtr hWnd);
}
