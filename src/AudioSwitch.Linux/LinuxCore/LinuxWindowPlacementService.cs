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
            // Keep custom position inside the union of connected screen bounds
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
            // Best-effort compositor fallback; Avalonia Window.Position handles standard X11 desktops.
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
}
