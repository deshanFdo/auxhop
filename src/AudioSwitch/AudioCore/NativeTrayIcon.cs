using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Media.Imaging;

namespace AudioSwitch.AudioCore;

internal sealed record TrayMenuEntry(string Text, Action OnClick);

/// <summary>
/// Lightweight Win32 Shell_NotifyIconW + WPF ContextMenu tray host (zero System.Windows.Forms / System.Drawing dependency).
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

    private readonly uint _id;
    private readonly HwndSource _hwndSource;
    private readonly IntPtr _hIcon;
    private readonly bool _ownsIcon;
    private string _tooltip;
    private readonly IReadOnlyList<TrayMenuEntry?> _entries;
    private readonly Action? _onLeftClick;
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

        var parameters = new HwndSourceParameters($"AuxHop_Tray_{_id}")
        {
            Width = 0,
            Height = 0,
            PositionX = 0,
            PositionY = 0,
            WindowStyle = 0
        };
        _hwndSource = new HwndSource(parameters);
        _hwndSource.AddHook(WndProc);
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
        if (_hwndSource.Handle == IntPtr.Zero) return;
        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwndSource.Handle,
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
        if (_hwndSource.Handle == IntPtr.Zero) return;
        var data = new NotifyIconData
        {
            cbSize = (uint)Marshal.SizeOf<NotifyIconData>(),
            hWnd = _hwndSource.Handle,
            uID = _id,
            szTip = string.Empty,
            szInfo = string.Empty,
            szInfoTitle = string.Empty
        };
        Shell_NotifyIconW(NimDelete, ref data);
    }

    private IntPtr WndProc(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (_disposed) return IntPtr.Zero;

        if (TaskbarCreatedMsg != 0 && (uint)msg == TaskbarCreatedMsg && _visible)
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
                handled = true;
            }
            else if (code == WmRButtonUp || code == WmContextMenu)
            {
                ShowThemedContextMenu();
                handled = true;
            }
        }

        return IntPtr.Zero;
    }

    private void ShowThemedContextMenu()
    {
        var palette = ThemeManager.Current;
        var menu = BuildStyledContextMenu(palette, _entries);
        SetForegroundWindow(_hwndSource.Handle);
        menu.IsOpen = true;
        PostMessage(_hwndSource.Handle, WmNull, IntPtr.Zero, IntPtr.Zero);
    }

    private static ContextMenu BuildStyledContextMenu(ThemePalette p, IReadOnlyList<TrayMenuEntry?> entries)
    {
        var menuStyle = new Style(typeof(ContextMenu));
        menuStyle.Setters.Add(new Setter(Control.BackgroundProperty, p.DeepWellBrush));
        menuStyle.Setters.Add(new Setter(Control.BorderBrushProperty, p.ChassisBorderBrush));
        menuStyle.Setters.Add(new Setter(Control.BorderThicknessProperty, new Thickness(1)));
        menuStyle.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(3, 4, 3, 4)));

        var rootBorderFactory = new FrameworkElementFactory(typeof(Border));
        rootBorderFactory.SetValue(Border.BackgroundProperty, p.DeepWellBrush);
        rootBorderFactory.SetValue(Border.BorderBrushProperty, p.ChassisBorderBrush);
        rootBorderFactory.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        rootBorderFactory.SetValue(Border.CornerRadiusProperty, new CornerRadius(6));
        rootBorderFactory.SetValue(Border.PaddingProperty, new Thickness(3, 4, 3, 4));
        var itemsPresenter = new FrameworkElementFactory(typeof(ItemsPresenter));
        rootBorderFactory.AppendChild(itemsPresenter);
        menuStyle.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(ContextMenu))
        {
            VisualTree = rootBorderFactory
        }));

        var itemStyle = BuildMenuItemStyle(p);
        var sepStyle = BuildSeparatorStyle(p);

        var menu = new ContextMenu
        {
            Style = menuStyle,
            Placement = PlacementMode.MousePoint,
            HasDropShadow = true
        };

        foreach (var entry in entries)
        {
            if (entry == null)
            {
                menu.Items.Add(new Separator { Style = sepStyle });
                continue;
            }

            var item = new MenuItem
            {
                Header = entry.Text,
                Style = itemStyle
            };
            var callback = entry.OnClick;
            item.Click += (_, _) => callback();
            menu.Items.Add(item);
        }

        return menu;
    }

    private static Style BuildMenuItemStyle(ThemePalette p)
    {
        var style = new Style(typeof(MenuItem));
        style.Setters.Add(new Setter(Control.ForegroundProperty, p.TextPrimaryBrush));
        style.Setters.Add(new Setter(Control.FontSizeProperty, 12.0));
        style.Setters.Add(new Setter(Control.PaddingProperty, new Thickness(10, 5, 14, 5)));

        var border = new FrameworkElementFactory(typeof(Border), "ItemBd");
        border.SetValue(Border.BackgroundProperty, Brushes.Transparent);
        border.SetValue(Border.BorderBrushProperty, Brushes.Transparent);
        border.SetValue(Border.BorderThicknessProperty, new Thickness(1));
        border.SetValue(Border.CornerRadiusProperty, new CornerRadius(4));
        border.SetValue(Border.PaddingProperty, new Thickness(10, 5, 14, 5));

        var content = new FrameworkElementFactory(typeof(ContentPresenter));
        content.SetValue(ContentPresenter.ContentSourceProperty, "Header");
        content.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        border.AppendChild(content);

        var tpl = new ControlTemplate(typeof(MenuItem)) { VisualTree = border };
        var hoverTrigger = new Trigger { Property = MenuItem.IsHighlightedProperty, Value = true };
        hoverTrigger.Setters.Add(new Setter(Border.BackgroundProperty, p.ControlHoverBrush, "ItemBd"));
        hoverTrigger.Setters.Add(new Setter(Border.BorderBrushProperty, p.AccentBrush, "ItemBd"));
        tpl.Triggers.Add(hoverTrigger);

        style.Setters.Add(new Setter(Control.TemplateProperty, tpl));
        return style;
    }

    private static Style BuildSeparatorStyle(ThemePalette p)
    {
        var style = new Style(typeof(Separator));
        var line = new FrameworkElementFactory(typeof(Border));
        line.SetValue(FrameworkElement.HeightProperty, 1.0);
        line.SetValue(FrameworkElement.MarginProperty, new Thickness(6, 3, 6, 3));
        line.SetValue(Border.BackgroundProperty, p.DividerBrush);
        style.Setters.Add(new Setter(Control.TemplateProperty, new ControlTemplate(typeof(Separator)) { VisualTree = line }));
        return style;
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

    /// <summary>Renders a WPF DrawingVisual directly into a 32-bit transparent Win32 HICON (replaces System.Drawing.Bitmap.GetHicon).</summary>
    public static IntPtr CreateIconFromVisual(DrawingVisual visual, int width, int height)
    {
        var rtb = new RenderTargetBitmap(width, height, 96, 96, PixelFormats.Pbgra32);
        rtb.Render(visual);
        int stride = width * 4;
        byte[] pixels = new byte[stride * height];
        rtb.CopyPixels(pixels, stride, 0);

        IntPtr hColor = IntPtr.Zero;
        IntPtr hMask = IntPtr.Zero;
        try
        {
            var bmi = new BitmapInfoHeader
            {
                biSize = (uint)Marshal.SizeOf<BitmapInfoHeader>(),
                biWidth = width,
                biHeight = -height, // Top-down DIB matching WPF pixel row order
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0 // BI_RGB
            };

            IntPtr hdc = GetDC(IntPtr.Zero);
            try
            {
                hColor = CreateDIBSection(hdc, ref bmi, 0, out IntPtr bits, IntPtr.Zero, 0);
                if (hColor == IntPtr.Zero || bits == IntPtr.Zero) return IntPtr.Zero;
                Marshal.Copy(pixels, 0, bits, pixels.Length);
            }
            finally
            {
                if (hdc != IntPtr.Zero) ReleaseDC(IntPtr.Zero, hdc);
            }

            byte[] maskBytes = new byte[((width + 15) / 16) * 2 * height];
            IntPtr maskPtr = Marshal.AllocHGlobal(maskBytes.Length);
            try
            {
                Marshal.Copy(maskBytes, 0, maskPtr, maskBytes.Length);
                hMask = CreateBitmap(width, height, 1, 1, maskPtr);
            }
            finally
            {
                Marshal.FreeHGlobal(maskPtr);
            }

            if (hMask == IntPtr.Zero) return IntPtr.Zero;

            var ii = new IconInfo
            {
                fIcon = true,
                xHotspot = 0,
                yHotspot = 0,
                hbmMask = hMask,
                hbmColor = hColor
            };
            return CreateIconIndirect(ref ii);
        }
        finally
        {
            if (hColor != IntPtr.Zero) DeleteObject(hColor);
            if (hMask != IntPtr.Zero) DeleteObject(hMask);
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

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        try
        {
            if (_added)
            {
                RemoveIcon();
                _added = false;
            }
        }
        catch { }

        try
        {
            _hwndSource.RemoveHook(WndProc);
            _hwndSource.Dispose();
        }
        catch { }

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

    [StructLayout(LayoutKind.Sequential)]
    private struct BitmapInfoHeader
    {
        public uint biSize;
        public int biWidth;
        public int biHeight;
        public ushort biPlanes;
        public ushort biBitCount;
        public uint biCompression;
        public uint biSizeImage;
        public int biXPelsPerMeter;
        public int biYPelsPerMeter;
        public uint biClrUsed;
        public uint biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IconInfo
    {
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIcon;
        public int xHotspot;
        public int yHotspot;
        public IntPtr hbmMask;
        public IntPtr hbmColor;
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr LoadImageW(IntPtr hInst, IntPtr name, uint type, int cx, int cy, uint fuLoad);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconFromResourceEx(IntPtr presbits, uint dwResSize, [MarshalAs(UnmanagedType.Bool)] bool fIcon, uint dwVer, int cxDesired, int cyDesired, uint Flags);

    [DllImport("user32.dll")]
    private static extern IntPtr CreateIconIndirect(ref IconInfo piconinfo);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DestroyIcon(IntPtr hIcon);

    [DllImport("user32.dll")]
    private static extern IntPtr GetDC(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern int ReleaseDC(IntPtr hWnd, IntPtr hDC);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateDIBSection(IntPtr hdc, ref BitmapInfoHeader pbmi, uint usage, out IntPtr ppvBits, IntPtr hSection, uint offset);

    [DllImport("gdi32.dll")]
    private static extern IntPtr CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, IntPtr lpBits);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool DeleteObject(IntPtr hObject);
}
