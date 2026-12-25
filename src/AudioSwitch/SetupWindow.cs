using System.Runtime.InteropServices;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

namespace AudioSwitch;

/// <summary>
/// Pure Win32 + GDI+ layered setup/repair/uninstall dialog replacing WPF SetupWindow.xaml.
/// </summary>
internal sealed class SetupWindow : IDisposable
{
    private const uint WsPopup = 0x80000000;
    private const uint WsExLayered = 0x00080000;
    private const uint WsExAppWindow = 0x00040000;

    private const int WmMouseMove = 0x0200;
    private const int WmLButtonDown = 0x0201;
    private const int WmLButtonUp = 0x0202;
    private const int WmMouseLeave = 0x02A3;
    private const int WmSetCursor = 0x0020;
    private const int WmDestroy = 0x0002;
    private const int TmeLeave = 0x00000002;
    private const uint SwpNoZOrder = 0x0004;
    private const uint SwpNoSize = 0x0001;

    private const float LogicalWidth = 444f;
    private const float OuterMargin = 14f;

    private static string? _className;
    private static readonly WndProcInstanceMap InstanceMap = new();
    private static readonly Win32AppLoop.WndProcDelegate StaticProcRef = StaticWndProc;

    private readonly LayeredDibSurface _surface = new();
    private readonly UiHitTracker _hits = new();
    private readonly Win32AppLoop.WndProcDelegate _wndProc;

    private IntPtr _hwnd;
    private int _screenX;
    private int _screenY;
    private float _logicalHeight = 336f;
    private double _dpiScale = 1.0;

    private bool _startMenuChecked = true;
    private bool _desktopChecked = true;
    private bool _startupChecked = true;
    private bool _alreadyInstalled;
    private bool _isInstalledDone;
    private bool _isBusy;
    private bool _showProgress;
    private string _subtitleText;
    private string _primaryLabel;
    private string _cancelLabel = "Cancel";
    private string _progressText = "Installing...";
    private double _progressRatio = 0.05;

    private bool _trackingLeave;
    private bool _dragging;
    private int _dragStartCursorX;
    private int _dragStartCursorY;
    private int _dragStartWinX;
    private int _dragStartWinY;
    private bool _shutdownOnDestroy = true;
    private bool _disposed;

    public SetupWindow()
    {
        _alreadyInstalled = InstallerService.IsAlreadyInstalled();
        _subtitleText = _alreadyInstalled
            ? $"Update / Repair Installation · v{InstallerService.AppVersion}"
            : $"HARDWARE AUDIO DOCK · v{InstallerService.AppVersion} (WIN64)";
        _primaryLabel = _alreadyInstalled ? "Update & Launch" : "Install AuxHop";

        EnsureClassRegistered();
        _wndProc = InstanceWndProc;
        _hwnd = Win32AppLoop.CreateWindowExW(
            WsExLayered | WsExAppWindow,
            _className!,
            "AuxHop Setup",
            WsPopup,
            100, 100, 444, 340,
            IntPtr.Zero,
            IntPtr.Zero,
            Win32AppLoop.GetModuleHandleW(null),
            IntPtr.Zero);
        InstanceMap.Register(_hwnd, this);
    }

    public void ShowCentered()
    {
        if (_hwnd == IntPtr.Zero) return;
        _dpiScale = Win32AppLoop.GetDpiScale(_hwnd);
        UpdateLayoutHeight();

        int sw = GetSystemMetrics(0);
        int sh = GetSystemMetrics(1);
        int pxW = (int)Math.Ceiling(LogicalWidth * _dpiScale);
        int pxH = (int)Math.Ceiling(_logicalHeight * _dpiScale);
        _screenX = Math.Max(0, (sw - pxW) / 2);
        _screenY = Math.Max(0, (sh - pxH) / 2);

        Render();
        ShowWindow(_hwnd, 5);
        SetForegroundWindow(_hwnd);
    }

    public void Close(bool shutdownLoop = true)
    {
        _shutdownOnDestroy = shutdownLoop;
        if (_hwnd != IntPtr.Zero)
        {
            DestroyWindow(_hwnd);
            _hwnd = IntPtr.Zero;
        }
    }

    private void UpdateLayoutHeight()
    {
        // Base card chrome + header + target/options rack + button row + progress section when visible
        _logicalHeight = _showProgress ? 378f : 334f;
    }

    private void Render()
    {
        if (_disposed || _hwnd == IntPtr.Zero) return;
        UpdateLayoutHeight();
        _dpiScale = Win32AppLoop.GetDpiScale(_hwnd);
        int pxW = (int)Math.Ceiling(LogicalWidth * _dpiScale);
        int pxH = (int)Math.Ceiling(_logicalHeight * _dpiScale);
        var p = ThemeManager.Current;

        _hits.Clear();
        using var g = _surface.BeginFrame(pxW, pxH, _dpiScale);

        float cx = OuterMargin;
        float cy = OuterMargin;
        float cw = LogicalWidth - OuterMargin * 2f;
        float ch = _logicalHeight - OuterMargin * 2f;

        // Soft drop shadow layers
        g.FillRoundRect(cx, cy + 4f, cw, ch + 2f, 13f, UiColor.FromArgb(46, 0, 0, 0));
        g.FillRoundRect(cx - 1f, cy + 2f, cw + 2f, ch + 1f, 13f, UiColor.FromArgb(30, 0, 0, 0));

        // Chassis
        g.FillRoundRect(cx, cy, cw, ch, 12f, p.ChassisColor);
        g.DrawRoundRect(cx, cy, cw, ch, 12f, p.ChassisBorderColor, 1f);

        float x = cx + 20f;
        float y = cy + 18f;
        float innerW = cw - 40f;

        // Header badge icon
        g.FillRoundRect(x, y, 38f, 38f, 6f, p.WellColor);
        g.DrawRoundRect(x, y, 38f, 38f, 6f, p.ChassisBorderColor, 1f);
        g.DrawGlyph(VectorGlyph.Headphones, x + 10f, y + 10f, 18f, p.TextPrimaryColor);
        g.FillRoundRect(x + 29f, y + 4f, 5f, 5f, 1.5f, p.AccentColor);

        g.DrawText("AUXHOP", x + 50f, y + 1f, innerW - 86f, 20f, 14f, p.TextPrimaryColor, bold: true);
        g.DrawText(_subtitleText, x + 50f, y + 20f, innerW - 86f, 16f, 9.5f, p.TextMutedColor);

        UiWidgets.DrawIconButton(
            g, _hits, "setup.close",
            x + innerW - 26f, y + 4f, 26f,
            VectorGlyph.Close,
            active: false,
            hovered: _hits.HoveredId == "setup.close",
            p,
            () => Close(true),
            "Close");

        y += 52f;

        // Rack panel (Install target + checkboxes)
        const float rackH = 148f;
        g.FillRoundRect(x, y, innerW, rackH, 8f, p.RackColor);
        g.DrawRoundRect(x, y, innerW, rackH, 8f, p.BorderColor, 1f);

        g.DrawText("INSTALL TARGET", x + 12f, y + 9f, innerW - 24f, 14f, 8.8f, p.TextMutedColor, bold: true);
        g.DrawText(InstallerService.DefaultInstallDir, x + 12f, y + 24f, innerW - 24f, 18f, 10.5f, p.TextPrimaryColor);

        g.DrawLine(x + 1f, y + 48f, x + innerW - 1f, y + 48f, p.DividerColor, 1f);

        float optY = y + 58f;
        UiWidgets.DrawCheckBox(
            g, _hits, "setup.startmenu",
            x + 12f, optY, innerW - 24f,
            "Add Start Menu shortcut",
            _startMenuChecked,
            _hits.HoveredId == "setup.startmenu",
            p,
            () => { if (!_isBusy) { _startMenuChecked = !_startMenuChecked; Render(); } });
        optY += 27f;

        UiWidgets.DrawCheckBox(
            g, _hits, "setup.desktop",
            x + 12f, optY, innerW - 24f,
            "Create Desktop shortcut",
            _desktopChecked,
            _hits.HoveredId == "setup.desktop",
            p,
            () => { if (!_isBusy) { _desktopChecked = !_desktopChecked; Render(); } });
        optY += 27f;

        UiWidgets.DrawCheckBox(
            g, _hits, "setup.startup",
            x + 12f, optY, innerW - 24f,
            "Start automatically with Windows (~0% idle CPU tray)",
            _startupChecked,
            _hits.HoveredId == "setup.startup",
            p,
            () => { if (!_isBusy) { _startupChecked = !_startupChecked; Render(); } });

        y += rackH + 14f;

        if (_showProgress)
        {
            g.DrawText(_progressText, x, y, innerW, 18f, 10.2f, p.TextSecondaryColor);
            float barY = y + 22f;
            g.FillRoundRect(x, barY, innerW, 4f, 2f, p.TrackBgColor);
            float fillW = Math.Max(8f, (float)(innerW * Math.Clamp(_progressRatio, 0.0, 1.0)));
            g.FillRoundRect(x, barY, fillW, 4f, 2f, p.AccentColor);
            y += 42f;
        }

        // Action row
        float btnH = 31f;
        UiWidgets.DrawKeycapButton(
            g, _hits, "setup.cancel",
            x, y, 76f, btnH,
            _cancelLabel,
            _hits.HoveredId == "setup.cancel",
            p,
            () => Close(true),
            enabled: !_isBusy);

        float rightEdge = x + innerW;
        float primaryW = 132f;
        UiWidgets.DrawKeycapButton(
            g, _hits, "setup.primary",
            rightEdge - primaryW, y, primaryW, btnH,
            _primaryLabel,
            _hits.HoveredId == "setup.primary",
            p,
            () => _ = HandlePrimaryActionAsync(),
            accentTint: true,
            enabled: !_isBusy);

        if (_alreadyInstalled)
        {
            float unW = 92f;
            UiWidgets.DrawKeycapButton(
                g, _hits, "setup.uninstall",
                rightEdge - primaryW - 8f - unW, y, unW, btnH,
                "Uninstall",
                _hits.HoveredId == "setup.uninstall",
                p,
                () => _ = HandleUninstallAsync(),
                accentTint: false,
                enabled: !_isBusy);
        }

        _surface.Present(_hwnd, _screenX, _screenY);
    }

    private async Task HandlePrimaryActionAsync()
    {
        if (_isBusy) return;

        if (_isInstalledDone)
        {
            InstallerService.LaunchInstalledApp();
            Close(true);
            return;
        }

        _isBusy = true;
        _showProgress = true;
        _progressText = "Preparing installation...";
        _progressRatio = 0.08;
        Render();

        var options = new InstallOptions(
            CreateStartMenuShortcut: _startMenuChecked,
            CreateDesktopShortcut: _desktopChecked,
            LaunchOnStartup: _startupChecked,
            LaunchAfterInstall: true);

        var progress = new Progress<(int Percent, string Step)>(st =>
        {
            Win32AppLoop.BeginInvoke(() =>
            {
                _progressText = st.Step;
                _progressRatio = Math.Clamp(st.Percent / 100.0, 0.05, 1.0);
                Render();
            });
        });

        try
        {
            await InstallerService.InstallAsync(options, progress);
            _isInstalledDone = true;
            _isBusy = false;
            _primaryLabel = "Launch AuxHop";
            _cancelLabel = "Close";
            _subtitleText = "Installed cleanly! Ready to run from Top Edge or System Tray.";
            _progressRatio = 1.0;
            Render();
        }
        catch (Exception ex)
        {
            _isBusy = false;
            _progressText = $"Install error: {ex.Message}";
            Render();
        }
    }

    private async Task HandleUninstallAsync()
    {
        if (_isBusy) return;
        bool confirmed = NativeDialogHelper.ConfirmYesNo(
            "Remove AuxHop, all installed files, settings, shortcuts, and Windows startup entry?",
            "Uninstall AuxHop",
            warning: false,
            owner: _hwnd);
        if (!confirmed) return;

        _isBusy = true;
        _showProgress = true;
        _progressText = "Removing all AuxHop files and shortcuts...";
        _progressRatio = 0.55;
        Render();

        try
        {
            await InstallerService.UninstallAsync(scheduleDeferredSelfDelete: true);
            _isBusy = false;
            _alreadyInstalled = false;
            _isInstalledDone = false;
            _progressRatio = 1.0;
            _progressText = "All AuxHop files, settings, and shortcuts removed.";
            _subtitleText = "Uninstalled cleanly.";
            _primaryLabel = "Install AuxHop";
            _cancelLabel = "Close";
            Render();
        }
        catch (Exception ex)
        {
            _isBusy = false;
            _progressText = $"Uninstall error: {ex.Message}";
            Render();
        }
    }

    private IntPtr InstanceWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        switch (msg)
        {
            case WmMouseMove:
            {
                if (!_trackingLeave)
                {
                    var tme = new TrackMouseEventStruct
                    {
                        cbSize = (uint)Marshal.SizeOf<TrackMouseEventStruct>(),
                        dwFlags = TmeLeave,
                        hwndTrack = hwnd
                    };
                    TrackMouseEvent(ref tme);
                    _trackingLeave = true;
                }

                if (_dragging)
                {
                    GetCursorPos(out PointStruct pt);
                    _screenX = _dragStartWinX + (pt.x - _dragStartCursorX);
                    _screenY = _dragStartWinY + (pt.y - _dragStartCursorY);
                    SetWindowPos(hwnd, IntPtr.Zero, _screenX, _screenY, 0, 0, SwpNoSize | SwpNoZOrder);
                    return IntPtr.Zero;
                }

                float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
                float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);
                var hit = _hits.HitTest(lx, ly);
                string? nextHover = hit?.Id;
                if (!string.Equals(_hits.HoveredId, nextHover, StringComparison.Ordinal))
                {
                    _hits.HoveredId = nextHover;
                    Render();
                }
                return IntPtr.Zero;
            }

            case WmMouseLeave:
                _trackingLeave = false;
                if (_hits.HoveredId != null)
                {
                    _hits.HoveredId = null;
                    Render();
                }
                return IntPtr.Zero;

            case WmLButtonDown:
            {
                float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
                float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);
                var hit = _hits.HitTest(lx, ly);
                if (hit == null)
                {
                    _dragging = true;
                    GetCursorPos(out PointStruct pt);
                    _dragStartCursorX = pt.x;
                    _dragStartCursorY = pt.y;
                    _dragStartWinX = _screenX;
                    _dragStartWinY = _screenY;
                    SetCapture(hwnd);
                }
                return IntPtr.Zero;
            }

            case WmLButtonUp:
            {
                if (_dragging)
                {
                    _dragging = false;
                    ReleaseCapture();
                    return IntPtr.Zero;
                }

                float lx = (float)(unchecked((short)((long)lParam & 0xFFFF)) / _dpiScale);
                float ly = (float)(unchecked((short)(((long)lParam >> 16) & 0xFFFF)) / _dpiScale);
                var hit = _hits.HitTest(lx, ly);
                hit?.OnClick?.Invoke();
                return IntPtr.Zero;
            }

            case WmSetCursor:
                SetCursor(LoadCursorW(IntPtr.Zero, _hits.HoveredId != null ? new IntPtr(32649) : new IntPtr(32512)));
                return new IntPtr(1);

            case WmDestroy:
                InstanceMap.Unregister(hwnd);
                if (_shutdownOnDestroy)
                {
                    Win32AppLoop.Shutdown(0);
                }
                return IntPtr.Zero;
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Close(shutdownLoop: false);
        _surface.Dispose();
    }

    private static IntPtr StaticWndProc(IntPtr hwnd, uint msg, IntPtr wParam, IntPtr lParam)
    {
        if (InstanceMap.TryGet(hwnd, out SetupWindow? inst) && inst != null)
        {
            return inst._wndProc(hwnd, msg, wParam, lParam);
        }
        return DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    private static void EnsureClassRegistered()
    {
        if (_className != null) return;
        _className = "AuxHop_SetupWin_" + Environment.ProcessId;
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

    [DllImport("user32.dll")]
    private static extern IntPtr DefWindowProcW(IntPtr hWnd, uint Msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool DestroyWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool GetCursorPos(out PointStruct lpPoint);

    [DllImport("user32.dll")]
    private static extern bool SetWindowPos(IntPtr hWnd, IntPtr hWndInsertAfter, int x, int y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCapture(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ReleaseCapture();

    [DllImport("user32.dll")]
    private static extern bool TrackMouseEvent(ref TrackMouseEventStruct lpEventTrack);

    [DllImport("user32.dll")]
    private static extern IntPtr LoadCursorW(IntPtr hInstance, IntPtr lpCursorName);

    [DllImport("user32.dll")]
    private static extern IntPtr SetCursor(IntPtr hCursor);
}
