using System.Collections.Concurrent;
using System.Globalization;
using System.Text.RegularExpressions;

namespace AudioSwitch.Linux.LinuxCore;

internal sealed record LinuxDisplayBrightnessInfo(
    string Id,
    string Name,
    bool IsInternal,
    int BrightnessPercent,
    bool IsSupported,
    string? UnsupportedReason = null,
    bool IsSoftware = false);

/// <summary>
/// Adjusts internal panel backlights (/sys/class/backlight + brightnessctl) and
/// external monitor brightness (ddcutil DDC/CI with safe X11 xrandr fallback).
/// </summary>
internal sealed class LinuxBrightnessService : IDisposable
{
    private const string SysBacklightRoot = "/sys/class/backlight";

    private sealed class LinuxDisplayTarget
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty; // "sysfs" | "ddcutil" | "xrandr"
        public string DeviceKey { get; init; } = string.Empty;
        public int MaxRaw { get; init; } = 100;
    }

    private readonly ConcurrentDictionary<string, LinuxDisplayTarget> _targets = new();
    private readonly ConcurrentDictionary<string, int> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, int> _inflightWorkers = new();
    private bool _disposed;

    public IReadOnlyList<LinuxDisplayBrightnessInfo> GetDisplays(IReadOnlyDictionary<string, int>? savedLevelsToRestore = null)
    {
        if (_disposed) return Array.Empty<LinuxDisplayBrightnessInfo>();

        var result = new List<LinuxDisplayBrightnessInfo>();
        var nextTargets = new Dictionary<string, LinuxDisplayTarget>(StringComparer.Ordinal);

        // 1. Built-in laptop panels via /sys/class/backlight
        bool hasInternal = false;
        if (Directory.Exists(SysBacklightRoot))
        {
            var dirs = Directory.GetDirectories(SysBacklightRoot)
                .OrderBy(d => BacklightPriority(Path.GetFileName(d)))
                .ThenBy(d => d, StringComparer.Ordinal)
                .ToArray();

            int idx = 0;
            foreach (string dir in dirs)
            {
                string dev = Path.GetFileName(dir);
                if (!TryReadInt(Path.Combine(dir, "max_brightness"), out int maxVal) || maxVal <= 0) continue;
                if (!TryReadInt(Path.Combine(dir, "brightness"), out int curVal)) continue;

                idx++;
                hasInternal = true;
                int pct = Math.Clamp((int)Math.Round((curVal * 100.0) / maxVal), 0, 100);
                string id = $"sysfs:{dev}";
                string label = idx == 1 ? $"Built-in Display ({dev})" : $"Built-in {idx} ({dev})";
                nextTargets[id] = new LinuxDisplayTarget
                {
                    Id = id,
                    Kind = "sysfs",
                    DeviceKey = dev,
                    MaxRaw = maxVal
                };
                result.Add(new LinuxDisplayBrightnessInfo(id, label, true, pct, true));
            }
        }

        // 2. External monitors via ddcutil (preferred) or xrandr software fallback on X11
        int workingDdcCount = 0;
        var failedDdc = new List<LinuxDisplayBrightnessInfo>();
        if (LinuxCommandRunner.CommandExists("ddcutil"))
        {
            var (code, outStr, _) = LinuxCommandRunner.Run("ddcutil", ["detect", "--brief"], 3500);
            if (code == 0 && !string.IsNullOrWhiteSpace(outStr))
            {
                foreach (var (dispNum, dispName) in ParseDdcutilDetect(outStr))
                {
                    string id = $"ddc:{dispNum}";
                    var (gc, gout, _) = LinuxCommandRunner.Run("ddcutil", ["--display", dispNum, "getvcp", "10", "--brief"], 2500);
                    if (gc == 0 && TryParseDdcGetVcp10(gout, out int cur, out int max) && max > 0)
                    {
                        workingDdcCount++;
                        int pct = Math.Clamp((int)Math.Round((cur * 100.0) / max), 0, 100);
                        nextTargets[id] = new LinuxDisplayTarget
                        {
                            Id = id,
                            Kind = "ddcutil",
                            DeviceKey = dispNum,
                            MaxRaw = max
                        };
                        result.Add(new LinuxDisplayBrightnessInfo(id, dispName, false, pct, true));
                    }
                    else
                    {
                        failedDdc.Add(new LinuxDisplayBrightnessInfo(id, dispName, false, 0, false, "Enable DDC/CI in monitor menu"));
                    }
                }
            }
        }

        bool addedXrandr = false;
        if (workingDdcCount == 0 && !LinuxMusicLauncherService.IsWaylandSession && LinuxCommandRunner.CommandExists("xrandr"))
        {
            var (code, outStr, _) = LinuxCommandRunner.Run("xrandr", ["--verbose"], 2500);
            if (code == 0 && !string.IsNullOrWhiteSpace(outStr))
            {
                foreach (var (outputName, pct) in ParseXrandrConnected(outStr))
                {
                    bool looksInternal = outputName.StartsWith("eDP", StringComparison.OrdinalIgnoreCase)
                        || outputName.StartsWith("LVDS", StringComparison.OrdinalIgnoreCase);
                    if (looksInternal && hasInternal) continue;

                    addedXrandr = true;
                    string id = $"xrandr:{outputName}";
                    nextTargets[id] = new LinuxDisplayTarget
                    {
                        Id = id,
                        Kind = "xrandr",
                        DeviceKey = outputName,
                        MaxRaw = 100
                    };
                    result.Add(new LinuxDisplayBrightnessInfo(id, outputName, looksInternal, pct, true, null, IsSoftware: true));
                }
            }
        }

        if (!addedXrandr && failedDdc.Count > 0)
        {
            result.AddRange(failedDdc);
        }

        _targets.Clear();
        foreach (var kv in nextTargets)
        {
            _targets[kv.Key] = kv.Value;
        }

        if (savedLevelsToRestore is { Count: > 0 })
        {
            for (int i = 0; i < result.Count; i++)
            {
                var info = result[i];
                if (!info.IsSupported) continue;
                if (!savedLevelsToRestore.TryGetValue(info.Id, out int savedPct)) continue;

                int clamped = Math.Clamp(savedPct, 0, 100);
                if (!info.IsSoftware && info.BrightnessPercent == clamped) continue;

                if (ApplyBrightnessCore(info.Id, clamped, out _))
                {
                    result[i] = info with { BrightnessPercent = clamped };
                }
            }
        }

        return result;
    }

    public void QueueSetBrightness(string displayId, int percent, Action<string, bool, string?>? onComplete = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(displayId)) return;
        _pendingWrites[displayId] = Math.Clamp(percent, 0, 100);

        if (_inflightWorkers.TryAdd(displayId, 1))
        {
            _ = Task.Run(() => DrainWriteWorker(displayId, onComplete));
        }
    }

    private void DrainWriteWorker(string displayId, Action<string, bool, string?>? onComplete)
    {
        try
        {
            while (!_disposed && _pendingWrites.TryRemove(displayId, out int pct))
            {
                bool ok = ApplyBrightnessCore(displayId, pct, out string? err);
                onComplete?.Invoke(displayId, ok, err);
                Thread.Sleep(30);
            }
        }
        finally
        {
            _inflightWorkers.TryRemove(displayId, out _);
            if (!_disposed && _pendingWrites.ContainsKey(displayId) && _inflightWorkers.TryAdd(displayId, 1))
            {
                _ = Task.Run(() => DrainWriteWorker(displayId, onComplete));
            }
        }
    }

    private bool ApplyBrightnessCore(string displayId, int percent, out string? error)
    {
        error = null;
        if (!_targets.TryGetValue(displayId, out var target))
        {
            error = "Display not found";
            return false;
        }

        int clamped = Math.Clamp(percent, 0, 100);
        if (target.Kind == "sysfs")
        {
            if (LinuxCommandRunner.CommandExists("brightnessctl"))
            {
                var (c, _, stderr) = LinuxCommandRunner.Run("brightnessctl", ["-d", target.DeviceKey, "set", $"{clamped}%"], 1500);
                if (c == 0) return true;
                error = string.IsNullOrWhiteSpace(stderr) ? "brightnessctl failed" : stderr.Trim();
            }

            try
            {
                int raw = Math.Clamp((int)Math.Round((target.MaxRaw * clamped) / 100.0), 0, target.MaxRaw);
                File.WriteAllText(Path.Combine(SysBacklightRoot, target.DeviceKey, "brightness"), raw.ToString(CultureInfo.InvariantCulture));
                return true;
            }
            catch (UnauthorizedAccessException)
            {
                error = "Install brightnessctl for non-root backlight control";
                return false;
            }
            catch (Exception ex)
            {
                error = ex.Message;
                return false;
            }
        }

        if (target.Kind == "ddcutil")
        {
            int raw = Math.Clamp((int)Math.Round((target.MaxRaw * clamped) / 100.0), 0, target.MaxRaw);
            var (c, _, stderr) = LinuxCommandRunner.Run("ddcutil", ["--display", target.DeviceKey, "setvcp", "10", raw.ToString(CultureInfo.InvariantCulture)], 2500);
            if (c == 0) return true;
            error = string.IsNullOrWhiteSpace(stderr) ? "ddcutil write failed" : stderr.Trim();
            return false;
        }

        if (target.Kind == "xrandr")
        {
            // Keep floor at 0.15 so software gamma never blanks the monitor completely
            double factor = Math.Clamp(clamped / 100.0, 0.15, 1.0);
            string formatted = factor.ToString("0.00", CultureInfo.InvariantCulture);
            var (c, _, stderr) = LinuxCommandRunner.Run("xrandr", ["--output", target.DeviceKey, "--brightness", formatted], 1500);
            if (c == 0) return true;
            error = string.IsNullOrWhiteSpace(stderr) ? "xrandr write failed" : stderr.Trim();
            return false;
        }

        return false;
    }

    private static int BacklightPriority(string devName) => devName.ToLowerInvariant() switch
    {
        var n when n.StartsWith("intel_", StringComparison.Ordinal) => 0,
        var n when n.StartsWith("amdgpu_", StringComparison.Ordinal) => 1,
        var n when n.StartsWith("nvidia", StringComparison.Ordinal) => 2,
        var n when n.StartsWith("acpi_video", StringComparison.Ordinal) => 4,
        _ => 3
    };

    private static bool TryReadInt(string path, out int value)
    {
        value = 0;
        try
        {
            if (!File.Exists(path)) return false;
            return int.TryParse(File.ReadAllText(path).Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out value);
        }
        catch
        {
            return false;
        }
    }

    private static List<(string DisplayNum, string Name)> ParseDdcutilDetect(string output)
    {
        var list = new List<(string, string)>();
        string? curDisp = null;
        string curName = string.Empty;

        foreach (string rawLine in output.Split('\n'))
        {
            string line = rawLine.Trim();
            var m = Regex.Match(line, @"^Display\s+(\d+)", RegexOptions.IgnoreCase);
            if (m.Success)
            {
                if (!string.IsNullOrEmpty(curDisp))
                {
                    list.Add((curDisp, string.IsNullOrWhiteSpace(curName) ? $"Display {curDisp}" : curName));
                }
                curDisp = m.Groups[1].Value;
                curName = $"Display {curDisp}";
                continue;
            }

            if (curDisp != null && line.StartsWith("Monitor:", StringComparison.OrdinalIgnoreCase))
            {
                string after = line["Monitor:".Length..].Trim();
                string[] parts = after.Split(':', StringSplitOptions.RemoveEmptyEntries);
                string candidate = parts.Length >= 2 ? parts[1].Trim() : after;
                if (!string.IsNullOrWhiteSpace(candidate))
                {
                    curName = candidate;
                }
            }
        }

        if (!string.IsNullOrEmpty(curDisp))
        {
            list.Add((curDisp, string.IsNullOrWhiteSpace(curName) ? $"Display {curDisp}" : curName));
        }

        return list;
    }

    private static bool TryParseDdcGetVcp10(string output, out int cur, out int max)
    {
        cur = 0;
        max = 0;
        var m = Regex.Match(output ?? string.Empty, @"VCP\s+10\s+\S+\s+(\d+)\s+(\d+)", RegexOptions.IgnoreCase);
        if (!m.Success) return false;
        return int.TryParse(m.Groups[1].Value, out cur) && int.TryParse(m.Groups[2].Value, out max);
    }

    private static List<(string OutputName, int Percent)> ParseXrandrConnected(string output)
    {
        var list = new List<(string, int)>();
        string? curOut = null;

        foreach (string rawLine in output.Split('\n'))
        {
            string trimmed = rawLine.Trim();
            var connMatch = Regex.Match(rawLine, @"^(\S+)\s+connected\b");
            if (connMatch.Success)
            {
                curOut = connMatch.Groups[1].Value;
                continue;
            }

            if (Regex.IsMatch(rawLine, @"^\S+\s+disconnected\b"))
            {
                curOut = null;
                continue;
            }

            if (curOut != null && trimmed.StartsWith("Brightness:", StringComparison.OrdinalIgnoreCase))
            {
                string numStr = trimmed["Brightness:".Length..].Trim();
                if (double.TryParse(numStr, NumberStyles.Float, CultureInfo.InvariantCulture, out double val))
                {
                    int pct = Math.Clamp((int)Math.Round(val * 100.0), 0, 100);
                    list.Add((curOut, pct));
                }
                curOut = null;
            }
        }

        return list;
    }

    public void Dispose()
    {
        _disposed = true;
        _pendingWrites.Clear();
    }
}
