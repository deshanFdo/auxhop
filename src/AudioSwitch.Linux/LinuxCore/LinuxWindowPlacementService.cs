using System.Runtime.InteropServices;
using Avalonia;
using Avalonia.Controls;

namespace AudioSwitch.Linux.LinuxCore;

internal enum LinuxDockAnchor
{
    TopCenter,
    TopLeft,
    TopRight,
    BottomCenter,
    Custom
}

internal static class LinuxWindowPlacementService
{
    private static readonly object Sync = new();
    private static string? _lastAppliedSignature;
    private static long _lastCompositorApplyTicks;
    private static bool _overrideRedirectApplied;

    public static LinuxDockAnchor ParseAnchor(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return LinuxDockAnchor.TopCenter;
        return raw.Trim().ToLowerInvariant() switch
        {
            "topleft" or "top-left" => LinuxDockAnchor.TopLeft,
            "topright" or "top-right" => LinuxDockAnchor.TopRight,
            "bottomcenter" or "bottom" or "bottom-center" => LinuxDockAnchor.BottomCenter,
            "custom" => LinuxDockAnchor.Custom,
            _ => LinuxDockAnchor.TopCenter
        };
    }

    public static string AnchorToSettingString(LinuxDockAnchor anchor) => anchor switch
    {
        LinuxDockAnchor.TopLeft => "TopLeft",
        LinuxDockAnchor.TopRight => "TopRight",
        LinuxDockAnchor.BottomCenter => "BottomCenter",
        LinuxDockAnchor.Custom => "Custom",
        _ => "TopCenter"
    };

    public static bool IsTilingWaylandCompositor()
    {
        return !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("SWAYSOCK"))
            || !string.IsNullOrWhiteSpace(Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE"));
    }

    public static PixelPoint? ComputeTargetPoint(
        Screens screens,
        double logicalWidth,
        double logicalHeight,
        LinuxDockAnchor anchor,
        int? customX,
        int? customY)
    {
        var screen = screens.Primary ?? screens.All.FirstOrDefault();
        if (screen == null) return null;

        var area = screen.WorkingArea.Width > 0 && screen.WorkingArea.Height > 0
            ? screen.WorkingArea
            : screen.Bounds;

        if (area.Width <= 0 || area.Height <= 0) return null;

        double scale = screen.Scaling > 0 ? screen.Scaling : 1.0;
        int physW = Math.Max(120, (int)Math.Round(logicalWidth * scale));
        int physH = Math.Max(14, (int)Math.Round(Math.Max(14, logicalHeight) * scale));
        int edgePad = (int)Math.Round(10 * scale);

        if (anchor == LinuxDockAnchor.Custom && customX.HasValue && customY.HasValue)
        {
            int minX = area.X;
            int minY = area.Y;
            int maxX = area.Right - physW;
            int maxY = area.Bottom - physH;
            foreach (var s in screens.All)
            {
                var b = s.Bounds;
                if (b.Width <= 0 || b.Height <= 0) continue;
                minX = Math.Min(minX, b.X);
                minY = Math.Min(minY, b.Y);
                maxX = Math.Max(maxX, b.Right - physW);
                maxY = Math.Max(maxY, b.Bottom - physH);
            }
            int cx = Math.Clamp(customX.Value, minX, Math.Max(minX, maxX));
            int cy = Math.Clamp(customY.Value, minY, Math.Max(minY, maxY));
            return new PixelPoint(cx, cy);
        }

        int x = anchor switch
        {
            LinuxDockAnchor.TopLeft => area.X + edgePad,
            LinuxDockAnchor.TopRight => Math.Max(area.X, area.Right - physW - edgePad),
            _ => area.X + (area.Width - physW) / 2
        };

        int y = anchor == LinuxDockAnchor.BottomCenter
            ? Math.Max(area.Y, area.Bottom - physH - edgePad)
            : area.Y;

        return new PixelPoint(x, y);
    }

    /// <summary>
    /// Applies X11 WM_NORMAL_HINTS and EWMH dock/sticky/above properties directly to the XID
    /// before initial mapping so GNOME Mutter, KDE KWin, XFCE, and XWayland never auto-center it.
    /// </summary>
    public static void PreparePreMapHints(IntPtr xid, PixelPoint target)
    {
        if (xid == IntPtr.Zero || !OperatingSystem.IsLinux()) return;
        if (IsTilingWaylandCompositor()) return;

        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                try
                {
                    ApplyEwmhHintsCore(display, xid, target);
                    X11Native.XMoveWindow(display, xid, target.X, target.Y);
                    X11Native.XFlush(display);
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
            // Ignore when running on non-X11 backends or without libX11.so.6.
        }
    }

    /// <summary>
    /// Moves the mapped window to target using native libX11 (XMoveWindow + _NET_MOVERESIZE_WINDOW).
    /// When allowOverrideRedirectFallback is true, checks actual mapped screen coordinates and engages
    /// X11 override_redirect + XMapRaised if a strict compositor still leaves the window off-target.
    /// </summary>
    public static void ApplyNativePlacement(IntPtr xid, PixelPoint target, bool allowOverrideRedirectFallback)
    {
        if (xid == IntPtr.Zero || !OperatingSystem.IsLinux()) return;
        if (IsTilingWaylandCompositor()) return;

        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                try
                {
                    ApplyEwmhHintsCore(display, xid, target);
                    X11Native.XMoveWindow(display, xid, target.X, target.Y);
                    SendNetMoveResizeWindow(display, xid, target);
                    X11Native.XFlush(display);

                    if (allowOverrideRedirectFallback && !_overrideRedirectApplied)
                    {
                        X11Native.XSync(display, false);
                        if (TryReadWindowScreenOrigin(display, xid, out int actualX, out int actualY))
                        {
                            if (Math.Abs(actualX - target.X) > 48 || Math.Abs(actualY - target.Y) > 48)
                            {
                                ForceOverrideRedirectPlacement(display, xid, target);
                                _overrideRedirectApplied = true;
                            }
                        }
                    }
                    else if (_overrideRedirectApplied)
                    {
                        X11Native.XMoveWindow(display, xid, target.X, target.Y);
                        X11Native.XRaiseWindow(display, xid);
                        X11Native.XFlush(display);
                    }
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
            // Fallback to compositor CLI workers below.
        }
    }

    public static void MoveX11WindowDirect(IntPtr xid, PixelPoint target)
    {
        if (xid == IntPtr.Zero || !OperatingSystem.IsLinux()) return;
        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                try
                {
                    X11Native.XMoveWindow(display, xid, target.X, target.Y);
                    if (!_overrideRedirectApplied)
                    {
                        SendNetMoveResizeWindow(display, xid, target);
                    }
                    X11Native.XFlush(display);
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
        }
    }

    public static bool TryGetPointerAndWindowOrigin(IntPtr xid, out PixelPoint pointerRoot, out PixelPoint windowOrigin)
    {
        pointerRoot = default;
        windowOrigin = default;
        if (xid == IntPtr.Zero || !OperatingSystem.IsLinux()) return false;

        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return false;
                try
                {
                    IntPtr root = X11Native.XDefaultRootWindow(display);
                    bool qOk = X11Native.XQueryPointer(
                        display,
                        root,
                        out _,
                        out _,
                        out int rx,
                        out int ry,
                        out _,
                        out _,
                        out _);
                    if (!qOk) return false;

                    if (!TryReadWindowScreenOrigin(display, xid, out int wx, out int wy)) return false;

                    pointerRoot = new PixelPoint(rx, ry);
                    windowOrigin = new PixelPoint(wx, wy);
                    return true;
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
            return false;
        }
    }

    public static void EnsureKeyboardFocusIfOverrideRedirect(IntPtr xid)
    {
        if (xid == IntPtr.Zero || !_overrideRedirectApplied || !OperatingSystem.IsLinux()) return;
        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return;
                try
                {
                    // RevertToParent (1), CurrentTime (0)
                    X11Native.XSetInputFocus(display, xid, 1, IntPtr.Zero);
                    X11Native.XFlush(display);
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
        }
    }

    public static bool TryReadCurrentScreenOrigin(IntPtr xid, out int actualX, out int actualY)
    {
        actualX = 0;
        actualY = 0;
        if (xid == IntPtr.Zero || !OperatingSystem.IsLinux()) return false;

        try
        {
            lock (Sync)
            {
                IntPtr display = X11Native.XOpenDisplay(IntPtr.Zero);
                if (display == IntPtr.Zero) return false;
                try
                {
                    return TryReadWindowScreenOrigin(display, xid, out actualX, out actualY);
                }
                finally
                {
                    X11Native.XCloseDisplay(display);
                }
            }
        }
        catch
        {
            return false;
        }
    }

    public static void ApplyCompositorPlacementAsync(PixelPoint target, bool force)
    {
        long nowTicks = Environment.TickCount64;
        string signature = $"{target.X},{target.Y}";
        lock (Sync)
        {
            if (!force &&
                signature == _lastAppliedSignature &&
                nowTicks - _lastCompositorApplyTicks < 350)
            {
                return;
            }
            _lastAppliedSignature = signature;
            _lastCompositorApplyTicks = nowTicks;
        }

        int pid = Environment.ProcessId;
        _ = Task.Run(() => ApplyCompositorPlacementWorker(pid, target));
    }

    private static void ApplyEwmhHintsCore(IntPtr display, IntPtr xid, PixelPoint target)
    {
        var hints = new X11Native.XSizeHints
        {
            flags = (IntPtr)(X11Native.USPosition | X11Native.PPosition | X11Native.PWinGravity),
            x = target.X,
            y = target.Y,
            win_gravity = X11Native.StaticGravity
        };
        X11Native.XSetWMNormalHints(display, xid, ref hints);

        IntPtr atomType = X11Native.XInternAtom(display, "_NET_WM_WINDOW_TYPE", false);
        IntPtr atomDock = X11Native.XInternAtom(display, "_NET_WM_WINDOW_TYPE_DOCK", false);
        IntPtr atomAtom = (IntPtr)4; // XA_ATOM = 4
        if (atomType != IntPtr.Zero && atomDock != IntPtr.Zero)
        {
            IntPtr[] typeArr = { atomDock };
            X11Native.XChangeProperty(display, xid, atomType, atomAtom, 32, 0, typeArr, typeArr.Length);
        }

        IntPtr atomState = X11Native.XInternAtom(display, "_NET_WM_STATE", false);
        if (atomState != IntPtr.Zero)
        {
            IntPtr aAbove = X11Native.XInternAtom(display, "_NET_WM_STATE_ABOVE", false);
            IntPtr aSticky = X11Native.XInternAtom(display, "_NET_WM_STATE_STICKY", false);
            IntPtr aSkipTaskbar = X11Native.XInternAtom(display, "_NET_WM_STATE_SKIP_TASKBAR", false);
            IntPtr aSkipPager = X11Native.XInternAtom(display, "_NET_WM_STATE_SKIP_PAGER", false);
            IntPtr[] states = new[] { aAbove, aSticky, aSkipTaskbar, aSkipPager }.Where(a => a != IntPtr.Zero).ToArray();
            if (states.Length > 0)
            {
                X11Native.XChangeProperty(display, xid, atomState, atomAtom, 32, 0, states, states.Length);
            }
        }
    }

    private static void SendNetMoveResizeWindow(IntPtr display, IntPtr xid, PixelPoint target)
    {
        IntPtr root = X11Native.XDefaultRootWindow(display);
        IntPtr atomMoveResize = X11Native.XInternAtom(display, "_NET_MOVERESIZE_WINDOW", false);
        if (root == IntPtr.Zero || atomMoveResize == IntPtr.Zero) return;

        // flags: StaticGravity (10) | X specified (1<<8) | Y specified (1<<9) | source pager (2<<12)
        long flags = X11Native.StaticGravity | (1L << 8) | (1L << 9) | (2L << 12);
        var ev = new X11Native.XClientMessageEventBuffer
        {
            type = 33, // ClientMessage
            send_event = 1,
            display = display,
            window = xid,
            message_type = atomMoveResize,
            format = 32,
            l0 = (IntPtr)flags,
            l1 = (IntPtr)target.X,
            l2 = (IntPtr)target.Y,
            l3 = IntPtr.Zero,
            l4 = IntPtr.Zero
        };

        const long mask = (1L << 20) | (1L << 19); // SubstructureRedirectMask | SubstructureNotifyMask
        X11Native.XSendEvent(display, root, false, (IntPtr)mask, ref ev);
    }

    private static bool TryReadWindowScreenOrigin(IntPtr display, IntPtr xid, out int x, out int y)
    {
        x = 0;
        y = 0;
        IntPtr root = X11Native.XDefaultRootWindow(display);
        if (root == IntPtr.Zero) return false;
        return X11Native.XTranslateCoordinates(display, xid, root, 0, 0, out x, out y, out _);
    }

    private static void ForceOverrideRedirectPlacement(IntPtr display, IntPtr xid, PixelPoint target)
    {
        X11Native.XUnmapWindow(display, xid);
        var attrs = new X11Native.XSetWindowAttributesBuffer { override_redirect = 1 };
        const long cwOverrideRedirect = 1L << 9;
        X11Native.XChangeWindowAttributes(display, xid, (IntPtr)cwOverrideRedirect, ref attrs);
        X11Native.XMoveWindow(display, xid, target.X, target.Y);
        X11Native.XMapRaised(display, xid);
        X11Native.XFlush(display);
    }

    private static void ApplyCompositorPlacementWorker(int pid, PixelPoint target)
    {
        try
        {
            string? swaySock = Environment.GetEnvironmentVariable("SWAYSOCK");
            if (!string.IsNullOrWhiteSpace(swaySock) && LinuxCommandRunner.CommandExists("swaymsg"))
            {
                string criteria = $"[pid={pid}] floating enable, sticky enable, border none, move position {target.X} px {target.Y} px";
                var (code, _, _) = LinuxCommandRunner.Run("swaymsg", [criteria], 1500);
                if (code != 0)
                {
                    LinuxCommandRunner.Run(
                        "swaymsg",
                        [$"[title=\"^AuxHop$\"] floating enable, sticky enable, border none, move position {target.X} px {target.Y} px"],
                        1500);
                }
                return;
            }

            string? hyprSig = Environment.GetEnvironmentVariable("HYPRLAND_INSTANCE_SIGNATURE");
            if (!string.IsNullOrWhiteSpace(hyprSig) && LinuxCommandRunner.CommandExists("hyprctl"))
            {
                string pidSelector = $"pid:{pid}";
                var (code, _, _) = LinuxCommandRunner.Run("hyprctl", ["dispatch", "setfloating", pidSelector], 1500);
                string selector = code == 0 ? pidSelector : "title:^AuxHop$";
                if (code != 0)
                {
                    LinuxCommandRunner.Run("hyprctl", ["dispatch", "setfloating", selector], 1500);
                }
                LinuxCommandRunner.Run("hyprctl", ["dispatch", "pin", selector], 1500);
                LinuxCommandRunner.Run("hyprctl", ["dispatch", "movewindowpixel", $"exact {target.X} {target.Y},{selector}"], 1500);
                return;
            }

            if (LinuxCommandRunner.CommandExists("wmctrl"))
            {
                string? wid = FindOwnX11WindowId(pid);
                if (!string.IsNullOrWhiteSpace(wid))
                {
                    LinuxCommandRunner.Run("wmctrl", ["-i", "-r", wid, "-b", "add,above,sticky,skip_taskbar,skip_pager"], 1500);
                    LinuxCommandRunner.Run("wmctrl", ["-i", "-r", wid, "-e", $"0,{target.X},{target.Y},-1,-1"], 1500);
                    return;
                }
            }

            if (LinuxCommandRunner.CommandExists("xdotool"))
            {
                var (code, outStr, _) = LinuxCommandRunner.Run("xdotool", ["search", "--pid", pid.ToString()], 1500);
                if (code == 0 && !string.IsNullOrWhiteSpace(outStr))
                {
                    foreach (string line in outStr.Split('\n', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
                    {
                        LinuxCommandRunner.Run("xdotool", ["windowmove", line, target.X.ToString(), target.Y.ToString()], 1500);
                    }
                }
            }
        }
        catch
        {
            // Best-effort compositor fallback.
        }
    }

    private static string? FindOwnX11WindowId(int pid)
    {
        var (code, outStr, _) = LinuxCommandRunner.Run("wmctrl", ["-l", "-p"], 1500);
        if (code != 0 || string.IsNullOrWhiteSpace(outStr)) return null;

        string pidStr = pid.ToString();
        string? titleFallback = null;
        foreach (string rawLine in outStr.Split('\n', StringSplitOptions.RemoveEmptyEntries))
        {
            string line = rawLine.Trim();
            string[] parts = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 4) continue;
            if (!parts[0].StartsWith("0x", StringComparison.OrdinalIgnoreCase)) continue;

            if (string.Equals(parts[2], pidStr, StringComparison.Ordinal))
            {
                return parts[0];
            }

            string title = string.Join(' ', parts.Skip(4));
            if (string.Equals(title, "AuxHop", StringComparison.Ordinal))
            {
                titleFallback = parts[0];
            }
        }
        return titleFallback;
    }

    private static class X11Native
    {
        private const string LibX11 = "libX11.so.6";
        public const long USPosition = 1L << 0;
        public const long PPosition = 1L << 2;
        public const long PWinGravity = 1L << 9;
        public const int StaticGravity = 10;

        [StructLayout(LayoutKind.Sequential)]
        public struct XSizeHints
        {
            public IntPtr flags;
            public int x, y;
            public int width, height;
            public int min_width, min_height;
            public int max_width, max_height;
            public int width_inc, height_inc;
            public int min_aspect_x, min_aspect_y;
            public int max_aspect_x, max_aspect_y;
            public int base_width, base_height;
            public int win_gravity;
        }

        [StructLayout(LayoutKind.Explicit, Size = 192)]
        public struct XClientMessageEventBuffer
        {
            [FieldOffset(0)] public int type;
            [FieldOffset(8)] public IntPtr serial;
            [FieldOffset(16)] public int send_event;
            [FieldOffset(24)] public IntPtr display;
            [FieldOffset(32)] public IntPtr window;
            [FieldOffset(40)] public IntPtr message_type;
            [FieldOffset(48)] public int format;
            [FieldOffset(56)] public IntPtr l0;
            [FieldOffset(64)] public IntPtr l1;
            [FieldOffset(72)] public IntPtr l2;
            [FieldOffset(80)] public IntPtr l3;
            [FieldOffset(88)] public IntPtr l4;
        }

        [StructLayout(LayoutKind.Explicit, Size = 112)]
        public struct XSetWindowAttributesBuffer
        {
            [FieldOffset(88)] public int override_redirect;
        }

        [DllImport(LibX11)] public static extern IntPtr XOpenDisplay(IntPtr displayName);
        [DllImport(LibX11)] public static extern int XCloseDisplay(IntPtr display);
        [DllImport(LibX11)] public static extern IntPtr XDefaultRootWindow(IntPtr display);
        [DllImport(LibX11)] public static extern IntPtr XInternAtom(IntPtr display, string atomName, bool onlyIfExists);
        [DllImport(LibX11)] public static extern int XChangeProperty(IntPtr display, IntPtr w, IntPtr property, IntPtr type, int format, int mode, IntPtr[] data, int nelements);
        [DllImport(LibX11)] public static extern void XSetWMNormalHints(IntPtr display, IntPtr w, ref XSizeHints hints);
        [DllImport(LibX11)] public static extern int XMoveWindow(IntPtr display, IntPtr w, int x, int y);
        [DllImport(LibX11)] public static extern int XRaiseWindow(IntPtr display, IntPtr w);
        [DllImport(LibX11)] public static extern int XUnmapWindow(IntPtr display, IntPtr w);
        [DllImport(LibX11)] public static extern int XMapRaised(IntPtr display, IntPtr w);
        [DllImport(LibX11)] public static extern int XChangeWindowAttributes(IntPtr display, IntPtr w, IntPtr valueMask, ref XSetWindowAttributesBuffer attributes);
        [DllImport(LibX11)] public static extern int XSendEvent(IntPtr display, IntPtr w, bool propagate, IntPtr eventMask, ref XClientMessageEventBuffer eventSend);
        [DllImport(LibX11)] public static extern bool XTranslateCoordinates(IntPtr display, IntPtr srcW, IntPtr destW, int srcX, int srcY, out int destX, out int destY, out IntPtr child);
        [DllImport(LibX11)] public static extern bool XQueryPointer(IntPtr display, IntPtr w, out IntPtr rootReturn, out IntPtr childReturn, out int rootX, out int rootY, out int winX, out int winY, out uint maskReturn);
        [DllImport(LibX11)] public static extern int XSetInputFocus(IntPtr display, IntPtr focus, int revertTo, IntPtr time);
        [DllImport(LibX11)] public static extern int XFlush(IntPtr display);
        [DllImport(LibX11)] public static extern int XSync(IntPtr display, bool discard);
    }
}
