using System.Collections.Concurrent;
using System.Runtime.InteropServices;

namespace AudioSwitch.AudioCore;

internal sealed record DisplayBrightnessInfo(
    string Id,
    string Name,
    bool IsInternal,
    int BrightnessPercent,
    bool IsSupported,
    string? UnsupportedReason = null);

/// <summary>
/// Enumerates and adjusts per-display hardware brightness across internal laptop panels
/// (WMI root\wmi) and external monitors (Win32 dxva2.dll DDC/CI) with zero external dependencies.
/// </summary>
internal sealed class DisplayBrightnessService : IDisposable
{
    private const uint McCapsBrightness = 0x00000002;
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;

    private const uint OutputTechInternal = 0x80000000;
    private const uint OutputTechDisplayPortEmbedded = 11;
    private const uint OutputTechLvds = 6;

    private sealed class TargetMeta
    {
        public string GdiDevice { get; init; } = string.Empty;
        public string FriendlyName { get; init; } = string.Empty;
        public bool IsInternal { get; init; }
    }

    private sealed class PhysicalMonitorEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Name { get; init; } = string.Empty;
        public bool IsInternal { get; init; }
        public string? WmiInstanceName { get; init; }
        public IntPtr HMonitor { get; init; }
        public uint PhysicalIndex { get; init; }
        public uint MinValue { get; init; }
        public uint MaxValue { get; init; } = 100;
    }

    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, PhysicalMonitorEntry> _entries = new();
    private readonly ConcurrentDictionary<string, int> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, int> _inflightWorkers = new();
    private bool _disposed;

    public IReadOnlyList<DisplayBrightnessInfo> GetDisplays()
    {
        if (_disposed) return Array.Empty<DisplayBrightnessInfo>();

        var result = new List<DisplayBrightnessInfo>();
        var nextEntries = new Dictionary<string, PhysicalMonitorEntry>(StringComparer.OrdinalIgnoreCase);

        var pathMeta = QueryActiveDisplayMetadata();
        var wmiPanels = QueryWmiPanels();

        int internalIdx = 0;
        foreach (var panel in wmiPanels)
        {
            internalIdx++;
            string friendly = FindInternalDisplayName(pathMeta, internalIdx);
            string id = $"wmi:{panel.InstanceName}";
            var entry = new PhysicalMonitorEntry
            {
                Id = id,
                Name = friendly,
                IsInternal = true,
                WmiInstanceName = panel.InstanceName
            };
            nextEntries[id] = entry;
            result.Add(new DisplayBrightnessInfo(id, friendly, true, panel.Brightness, true));
        }

        // Enumerate external HMONITOR outputs via dxva2 DDC/CI, skipping internal panels handled by WMI
        var monitorHandles = EnumerateMonitors();
        int extCounter = 0;
        foreach (var (hMon, gdiName) in monitorHandles)
        {
            pathMeta.TryGetValue(gdiName, out var meta);
            if (meta?.IsInternal == true && wmiPanels.Count > 0)
            {
                continue;
            }

            if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
            {
                continue;
            }

            var physMonitors = new PhysicalMonitor[count];
            if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, physMonitors))
            {
                continue;
            }

            try
            {
                for (uint i = 0; i < count; i++)
                {
                    extCounter++;
                    IntPtr hPhys = physMonitors[i].hPhysicalMonitor;
                    string baseName = !string.IsNullOrWhiteSpace(meta?.FriendlyName)
                        ? meta.FriendlyName
                        : (!string.IsNullOrWhiteSpace(physMonitors[i].szPhysicalMonitorDescription)
                            ? physMonitors[i].szPhysicalMonitorDescription.Trim()
                            : $"Display {extCounter}");
                    string displayName = count > 1 ? $"{baseName} #{i + 1}" : baseName;
                    string id = $"dxva:{gdiName}:{i}";
                    bool isInternalFallback = meta?.IsInternal == true;

                    if (GetMonitorCapabilities(hPhys, out uint caps, out _) &&
                        (caps & McCapsBrightness) != 0 &&
                        GetMonitorBrightness(hPhys, out uint minVal, out uint curVal, out uint maxVal) &&
                        maxVal > minVal)
                    {
                        int pct = (int)Math.Round(((curVal - minVal) * 100.0) / (maxVal - minVal));
                        pct = Math.Clamp(pct, 0, 100);
                        nextEntries[id] = new PhysicalMonitorEntry
                        {
                            Id = id,
                            Name = displayName,
                            IsInternal = isInternalFallback,
                            HMonitor = hMon,
                            PhysicalIndex = i,
                            MinValue = minVal,
                            MaxValue = maxVal
                        };
                        result.Add(new DisplayBrightnessInfo(id, displayName, isInternalFallback, pct, true));
                    }
                    else
                    {
                        string reason = isInternalFallback
                            ? "Brightness interface unavailable"
                            : "DDC/CI disabled or unsupported";
                        result.Add(new DisplayBrightnessInfo(id, displayName, isInternalFallback, 0, false, reason));
                    }
                }
            }
            finally
            {
                DestroyPhysicalMonitors(count, physMonitors);
            }
        }

        lock (_sync)
        {
            _entries.Clear();
            foreach (var kv in nextEntries)
            {
                _entries[kv.Key] = kv.Value;
            }
        }

        return result;
    }

    public void QueueSetBrightness(string displayId, int percent, Action<string, bool, string?>? onComplete = null)
    {
        if (_disposed || string.IsNullOrWhiteSpace(displayId)) return;
        int clamped = Math.Clamp(percent, 0, 100);
        _pendingWrites[displayId] = clamped;

        if (_inflightWorkers.TryAdd(displayId, 1))
        {
            _ = Task.Run(() => DrainWriteWorker(displayId, onComplete));
        }
    }

    private void DrainWriteWorker(string displayId, Action<string, bool, string?>? onComplete)
    {
        try
        {
            while (!_disposed && _pendingWrites.TryRemove(displayId, out int targetPct))
            {
                bool ok = ApplyBrightnessCore(displayId, targetPct, out string? error);
                onComplete?.Invoke(displayId, ok, error);
                Thread.Sleep(25);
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

    public bool ApplyBrightnessCore(string displayId, int percent, out string? error)
    {
        error = null;
        if (!_entries.TryGetValue(displayId, out var entry))
        {
            error = "Display disconnected";
            return false;
        }

        int clamped = Math.Clamp(percent, 0, 100);
        if (!string.IsNullOrEmpty(entry.WmiInstanceName))
        {
            return SetWmiBrightness(entry.WmiInstanceName, clamped, out error);
        }

        return SetDxvaBrightness(entry, clamped, out error);
    }

    private static string FindInternalDisplayName(Dictionary<string, TargetMeta> meta, int internalIdx)
    {
        var internalMeta = meta.Values.FirstOrDefault(m => m.IsInternal);
        if (internalMeta != null && !string.IsNullOrWhiteSpace(internalMeta.FriendlyName))
        {
            return internalMeta.FriendlyName;
        }

        return internalIdx <= 1 ? "Built-in Display" : $"Built-in Display {internalIdx}";
    }

    private static List<(string InstanceName, int Brightness)> QueryWmiPanels()
    {
        var list = new List<(string, int)>();
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType == null) return list;

            dynamic? locator = Activator.CreateInstance(locatorType);
            if (locator == null) return list;

            dynamic? service = locator.ConnectServer(".", @"root\wmi");
            if (service == null) return list;

            dynamic? items = service.ExecQuery("SELECT InstanceName, CurrentBrightness, Active FROM WmiMonitorBrightness");
            if (items == null) return list;

            foreach (dynamic item in items)
            {
                string? inst = item.InstanceName as string;
                if (string.IsNullOrWhiteSpace(inst)) continue;

                bool active = true;
                try { active = Convert.ToBoolean(item.Active); } catch { }
                if (!active) continue;

                int brightness = Math.Clamp(Convert.ToInt32(item.CurrentBrightness), 0, 100);
                list.Add((inst, brightness));
            }
        }
        catch
        {
            // Desktop PCs without internal eDP/LVDS backlight controllers have no WmiMonitorBrightness instances.
        }
        return list;
    }

    private static bool SetWmiBrightness(string instanceName, int percent, out string? error)
    {
        error = null;
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType == null)
            {
                error = "WMI unavailable";
                return false;
            }

            dynamic? locator = Activator.CreateInstance(locatorType);
            dynamic? service = locator?.ConnectServer(".", @"root\wmi");
            dynamic? methods = service?.ExecQuery("SELECT InstanceName, Active FROM WmiMonitorBrightnessMethods");
            if (methods == null)
            {
                error = "WmiMonitorBrightnessMethods unavailable";
                return false;
            }

            foreach (dynamic methodObj in methods)
            {
                string? inst = methodObj.InstanceName as string;
                if (!string.Equals(inst, instanceName, StringComparison.OrdinalIgnoreCase)) continue;

                methodObj.WmiSetBrightness((uint)1, (byte)percent);
                return true;
            }

            error = "Internal panel not found";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return false;
        }
    }

    private static bool SetDxvaBrightness(PhysicalMonitorEntry entry, int percent, out string? error)
    {
        error = null;
        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(entry.HMonitor, out uint count) || count == 0 || entry.PhysicalIndex >= count)
        {
            error = "Monitor handle expired";
            return false;
        }

        var physMonitors = new PhysicalMonitor[count];
        if (!GetPhysicalMonitorsFromHMONITOR(entry.HMonitor, count, physMonitors))
        {
            error = "Could not open physical monitor";
            return false;
        }

        try
        {
            IntPtr hPhys = physMonitors[entry.PhysicalIndex].hPhysicalMonitor;
            uint raw = (uint)Math.Round(entry.MinValue + ((entry.MaxValue - entry.MinValue) * (percent / 100.0)));
            raw = Math.Clamp(raw, entry.MinValue, entry.MaxValue);
            if (!SetMonitorBrightness(hPhys, raw))
            {
                error = "DDC/CI write failed";
                return false;
            }
            return true;
        }
        finally
        {
            DestroyPhysicalMonitors(count, physMonitors);
        }
    }

    private static Dictionary<string, TargetMeta> QueryActiveDisplayMetadata()
    {
        var map = new Dictionary<string, TargetMeta>(StringComparer.OrdinalIgnoreCase);
        try
        {
            if (GetDisplayConfigBufferSizes(QdcOnlyActivePaths, out uint pathCount, out uint modeCount) != 0 || pathCount == 0)
            {
                return map;
            }

            var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
            var modes = new DISPLAYCONFIG_MODE_INFO[modeCount];
            if (QueryDisplayConfig(QdcOnlyActivePaths, ref pathCount, paths, ref modeCount, modes, IntPtr.Zero) != 0)
            {
                return map;
            }

            for (int i = 0; i < pathCount; i++)
            {
                var path = paths[i];
                var srcName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DisplayConfigDeviceInfoGetSourceName,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                        adapterId = path.sourceInfo.adapterId,
                        id = path.sourceInfo.id
                    }
                };
                if (DisplayConfigGetDeviceInfo(ref srcName) != 0 || string.IsNullOrWhiteSpace(srcName.viewGdiDeviceName))
                {
                    continue;
                }

                var tgtName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
                {
                    header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                    {
                        type = DisplayConfigDeviceInfoGetTargetName,
                        size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                        adapterId = path.targetInfo.adapterId,
                        id = path.targetInfo.id
                    }
                };
                string friendly = string.Empty;
                if (DisplayConfigGetDeviceInfo(ref tgtName) == 0 && !string.IsNullOrWhiteSpace(tgtName.monitorFriendlyDeviceName))
                {
                    friendly = tgtName.monitorFriendlyDeviceName.Trim();
                }

                uint tech = path.targetInfo.outputTechnology;
                bool isInternal = tech == OutputTechInternal
                    || tech == OutputTechDisplayPortEmbedded
                    || tech == OutputTechLvds;

                map[srcName.viewGdiDeviceName] = new TargetMeta
                {
                    GdiDevice = srcName.viewGdiDeviceName,
                    FriendlyName = friendly,
                    IsInternal = isInternal
                };
            }
        }
        catch
        {
            // Fallback gracefully to EnumDisplayMonitors names
        }
        return map;
    }

    private static List<(IntPtr HMonitor, string GdiDevice)> EnumerateMonitors()
    {
        var list = new List<(IntPtr, string)>();
        MonitorEnumProc callback = (IntPtr hMon, IntPtr _, ref Rect _, IntPtr _) =>
        {
            var info = new MonitorInfoEx { cbSize = (uint)Marshal.SizeOf<MonitorInfoEx>() };
            string dev = GetMonitorInfo(hMon, ref info) ? info.szDevice : string.Empty;
            list.Add((hMon, dev));
            return true;
        };
        EnumDisplayMonitors(IntPtr.Zero, IntPtr.Zero, callback, IntPtr.Zero);
        return list;
    }

    public void Dispose()
    {
        _disposed = true;
        _pendingWrites.Clear();
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(IntPtr hdc, IntPtr lprcClip, MonitorEnumProc lpfnEnum, IntPtr dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(IntPtr hMonitor, ref MonitorInfoEx lpmi);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(uint flags, out uint numPathArrayElements, out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(IntPtr hMonitor, out uint pdwNumberOfPhysicalMonitors);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetPhysicalMonitorsFromHMONITOR(
        IntPtr hMonitor,
        uint dwPhysicalMonitorArraySize,
        [Out] PhysicalMonitor[] pPhysicalMonitorArray);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorCapabilities(IntPtr hMonitor, out uint pdwMonitorCapabilities, out uint pdwSupportedColorTemperatures);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetMonitorBrightness(
        IntPtr hMonitor,
        out uint pdwMinimumBrightness,
        out uint pdwCurrentBrightness,
        out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PhysicalMonitor[] pPhysicalMonitorArray);

    [StructLayout(LayoutKind.Sequential)]
    private struct Rect
    {
        public int left, top, right, bottom;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MonitorInfoEx
    {
        public uint cbSize;
        public Rect rcMonitor;
        public Rect rcWork;
        public uint dwFlags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string szDevice;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PhysicalMonitor
    {
        public IntPtr hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;
        [MarshalAs(UnmanagedType.Bool)]
        public bool targetAvailable;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        public uint infoType;
        public uint id;
        public LUID adapterId;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 48)]
        public byte[] infoBytes;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public int type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }
}
