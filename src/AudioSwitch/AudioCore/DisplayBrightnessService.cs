using System.Collections;
using System.Collections.Concurrent;
using System.Reflection;
using System.Runtime.InteropServices;

namespace AudioSwitch.AudioCore;

internal sealed record DisplayBrightnessInfo(
    string Id,
    string Name,
    bool IsInternal,
    int BrightnessPercent,
    bool IsSupported,
    string? UnsupportedReason = null,
    bool IsSoftware = false);

/// <summary>
/// Enumerates and adjusts per-display hardware brightness across internal laptop panels
/// (kernel \\.\LCD IOCTL + WMI root\wmi), external monitors (Win32 dxva2.dll DDC/CI and VCP 0x10),
/// and a per-display GDI gamma dimmer fallback when hardware DDC/CI is unavailable.
/// </summary>
internal sealed class DisplayBrightnessService : IDisposable
{
    private const uint QdcOnlyActivePaths = 0x00000002;
    private const int DisplayConfigDeviceInfoGetSourceName = 1;
    private const int DisplayConfigDeviceInfoGetTargetName = 2;

    private const uint OutputTechInternal = 0x80000000;
    private const uint OutputTechDisplayPortEmbedded = 11;
    private const uint OutputTechLvds = 6;

    private const uint GenericRead = 0x80000000;
    private const uint GenericWrite = 0x40000000;
    private const uint FileShareRead = 0x00000001;
    private const uint FileShareWrite = 0x00000002;
    private const uint OpenExisting = 3;
    private const uint IoctlVideoQueryDisplayBrightness = 0x00230498;
    private const uint IoctlVideoSetDisplayBrightness = 0x0023049C;

    private const byte VcpLuminance = 0x10;

    private sealed class TargetMeta
    {
        public string GdiDevice { get; init; } = string.Empty;
        public string FriendlyName { get; init; } = string.Empty;
        public bool IsInternal { get; init; }
    }

    private sealed class PhysicalMonitorEntry
    {
        public string Id { get; init; } = string.Empty;
        public string Kind { get; init; } = string.Empty; // "wmi" | "lcd" | "dxva" | "dxva-vcp" | "gamma"
        public bool IsInternal { get; init; }
        public string? WmiInstanceName { get; init; }
        public bool UseLcdIoctl { get; init; }
        public IntPtr HMonitor { get; init; }
        public uint PhysicalIndex { get; init; }
        public uint MinValue { get; init; }
        public uint MaxValue { get; init; } = 100;
        public string GdiDevice { get; init; } = string.Empty;
    }

    private readonly object _sync = new();
    private readonly ConcurrentDictionary<string, PhysicalMonitorEntry> _entries = new();
    private readonly ConcurrentDictionary<string, int> _pendingWrites = new();
    private readonly ConcurrentDictionary<string, int> _inflightWorkers = new();
    private readonly ConcurrentDictionary<string, ushort[]> _baselineGammaRamps = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, int> _softwarePercents = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;

    public IReadOnlyList<DisplayBrightnessInfo> GetDisplays(IReadOnlyDictionary<string, int>? savedLevelsToRestore = null)
    {
        if (_disposed) return Array.Empty<DisplayBrightnessInfo>();

        var result = new List<DisplayBrightnessInfo>();
        var nextEntries = new Dictionary<string, PhysicalMonitorEntry>(StringComparer.OrdinalIgnoreCase);

        var pathMeta = QueryActiveDisplayMetadata();
        var wmiPanels = QueryWmiPanels();
        bool lcdAvailable = TryQueryLcdIoctl(out int lcdPercent);
        bool addedInternal = false;

        int internalIdx = 0;
        foreach (var panel in wmiPanels)
        {
            internalIdx++;
            addedInternal = true;
            string friendly = FindInternalDisplayName(pathMeta, internalIdx);
            string id = $"wmi:{panel.InstanceName}";
            nextEntries[id] = new PhysicalMonitorEntry
            {
                Id = id,
                Kind = "wmi",
                IsInternal = true,
                WmiInstanceName = panel.InstanceName,
                UseLcdIoctl = lcdAvailable && wmiPanels.Count == 1
            };
            result.Add(new DisplayBrightnessInfo(id, friendly, true, panel.Brightness, true));
        }

        if (!addedInternal && lcdAvailable)
        {
            addedInternal = true;
            string friendly = FindInternalDisplayName(pathMeta, 1);
            const string id = "lcd:internal";
            nextEntries[id] = new PhysicalMonitorEntry
            {
                Id = id,
                Kind = "lcd",
                IsInternal = true,
                UseLcdIoctl = true
            };
            result.Add(new DisplayBrightnessInfo(id, friendly, true, lcdPercent, true));
        }

        var monitorHandles = EnumerateMonitors();
        int extCounter = 0;
        foreach (var (hMon, gdiName) in monitorHandles)
        {
            pathMeta.TryGetValue(gdiName, out var meta);
            if (meta?.IsInternal == true && addedInternal)
            {
                continue;
            }

            bool isInternalFallback = meta?.IsInternal == true;
            bool enumeratedPhysical = false;

            if (GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) && count > 0)
            {
                var physMonitors = new PhysicalMonitor[count];
                if (GetPhysicalMonitorsFromHMONITOR(hMon, count, physMonitors))
                {
                    enumeratedPhysical = true;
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
                                    : (isInternalFallback ? "Built-in Display" : $"Display {extCounter}"));
                            string displayName = count > 1 ? $"{baseName} #{i + 1}" : baseName;

                            // Many monitors return GetMonitorCapabilities=False (e.g. invalid cap string)
                            // even while GetMonitorBrightness and VCP 0x10 work normally.
                            if (GetMonitorBrightness(hPhys, out uint minVal, out uint curVal, out uint maxVal) && maxVal > minVal)
                            {
                                string id = $"dxva:{gdiName}:{i}";
                                int pct = Math.Clamp((int)Math.Round(((curVal - minVal) * 100.0) / (maxVal - minVal)), 0, 100);
                                nextEntries[id] = new PhysicalMonitorEntry
                                {
                                    Id = id,
                                    Kind = "dxva",
                                    IsInternal = isInternalFallback,
                                    HMonitor = hMon,
                                    PhysicalIndex = i,
                                    MinValue = minVal,
                                    MaxValue = maxVal,
                                    GdiDevice = gdiName
                                };
                                result.Add(new DisplayBrightnessInfo(id, displayName, isInternalFallback, pct, true));
                                continue;
                            }

                            if (GetVCPFeatureAndVCPFeatureReply(hPhys, VcpLuminance, out _, out uint vcpCur, out uint vcpMax) && vcpMax > 0)
                            {
                                string id = $"vcp:{gdiName}:{i}";
                                int pct = Math.Clamp((int)Math.Round((vcpCur * 100.0) / vcpMax), 0, 100);
                                nextEntries[id] = new PhysicalMonitorEntry
                                {
                                    Id = id,
                                    Kind = "dxva-vcp",
                                    IsInternal = isInternalFallback,
                                    HMonitor = hMon,
                                    PhysicalIndex = i,
                                    MinValue = 0,
                                    MaxValue = vcpMax,
                                    GdiDevice = gdiName
                                };
                                result.Add(new DisplayBrightnessInfo(id, displayName, isInternalFallback, pct, true));
                                continue;
                            }

                            if (TryAddGammaFallback(gdiName, displayName, isInternalFallback, nextEntries, result))
                            {
                                continue;
                            }

                            string fallbackId = $"unavail:{gdiName}:{i}";
                            result.Add(new DisplayBrightnessInfo(
                                fallbackId,
                                displayName,
                                isInternalFallback,
                                0,
                                false,
                                "Enable DDC/CI in monitor menu"));
                        }
                    }
                    finally
                    {
                        DestroyPhysicalMonitors(count, physMonitors);
                    }
                }
            }

            if (!enumeratedPhysical && !string.IsNullOrWhiteSpace(gdiName))
            {
                extCounter++;
                string fallbackName = !string.IsNullOrWhiteSpace(meta?.FriendlyName)
                    ? meta.FriendlyName
                    : (isInternalFallback ? "Built-in Display" : $"Display {extCounter}");

                if (!TryAddGammaFallback(gdiName, fallbackName, isInternalFallback, nextEntries, result))
                {
                    result.Add(new DisplayBrightnessInfo(
                        $"unavail:{gdiName}",
                        fallbackName,
                        isInternalFallback,
                        0,
                        false,
                        "Monitor interface unavailable"));
                }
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

    private bool TryAddGammaFallback(
        string gdiName,
        string displayName,
        bool isInternal,
        Dictionary<string, PhysicalMonitorEntry> nextEntries,
        List<DisplayBrightnessInfo> result)
    {
        if (string.IsNullOrWhiteSpace(gdiName) || !TryEnsureBaselineGamma(gdiName))
        {
            return false;
        }

        string id = $"gamma:{gdiName}";
        if (nextEntries.ContainsKey(id))
        {
            return true;
        }

        int pct = _softwarePercents.GetOrAdd(id, 100);
        nextEntries[id] = new PhysicalMonitorEntry
        {
            Id = id,
            Kind = "gamma",
            IsInternal = isInternal,
            GdiDevice = gdiName
        };
        result.Add(new DisplayBrightnessInfo(id, displayName, isInternal, pct, true, null, IsSoftware: true));
        return true;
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

        switch (entry.Kind)
        {
            case "lcd":
                return TrySetLcdIoctl(clamped, out error);

            case "wmi":
                if (entry.UseLcdIoctl && TrySetLcdIoctl(clamped, out _))
                {
                    return true;
                }
                return SetWmiBrightness(entry.WmiInstanceName!, clamped, out error);

            case "dxva":
            case "dxva-vcp":
                return SetDxvaBrightness(entry, clamped, out error);

            case "gamma":
                return SetGammaBrightness(displayId, entry.GdiDevice, clamped, out error);

            default:
                error = "Unsupported display backend";
                return false;
        }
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

    private static bool TryQueryLcdIoctl(out int percent)
    {
        percent = 0;
        IntPtr h = OpenLcdDevice();
        if (h == new IntPtr(-1)) return false;

        try
        {
            byte[] outBuf = new byte[4];
            if (!DeviceIoControl(h, IoctlVideoQueryDisplayBrightness, null, 0, outBuf, (uint)outBuf.Length, out uint bytesReturned, IntPtr.Zero) || bytesReturned < 3)
            {
                return false;
            }

            // DISPLAY_BRIGHTNESS: byte 0 = ucDisplayPolicy, byte 1 = ucACBrightness, byte 2 = ucDCBrightness
            percent = Math.Clamp((int)outBuf[1], 0, 100);
            return true;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static bool TrySetLcdIoctl(int percent, out string? error)
    {
        error = null;
        IntPtr h = OpenLcdDevice();
        if (h == new IntPtr(-1))
        {
            error = "Internal display device unavailable";
            return false;
        }

        try
        {
            byte level = (byte)Math.Clamp(percent, 0, 100);
            // Policy 0x03 updates both AC and DC active brightness policies cleanly
            byte[] inBuf = { 0x03, level, level };
            if (!DeviceIoControl(h, IoctlVideoSetDisplayBrightness, inBuf, (uint)inBuf.Length, null, 0, out _, IntPtr.Zero))
            {
                error = $"IOCTL error {Marshal.GetLastWin32Error()}";
                return false;
            }
            return true;
        }
        finally
        {
            CloseHandle(h);
        }
    }

    private static IntPtr OpenLcdDevice()
    {
        IntPtr h = CreateFile(@"\\.\LCD", GenericRead | GenericWrite, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        if (h == new IntPtr(-1))
        {
            h = CreateFile(@"\\.\LCD", GenericRead, FileShareRead | FileShareWrite, IntPtr.Zero, OpenExisting, 0, IntPtr.Zero);
        }
        return h;
    }

    private static List<(string InstanceName, int Brightness)> QueryWmiPanels()
    {
        var list = new List<(string, int)>();
        try
        {
            Type? locatorType = Type.GetTypeFromProgID("WbemScripting.SWbemLocator");
            if (locatorType == null) return list;

            object? locator = Activator.CreateInstance(locatorType);
            if (locator == null) return list;

            object? service = locatorType.InvokeMember(
                "ConnectServer",
                BindingFlags.InvokeMethod,
                null,
                locator,
                new object[] { ".", @"root\wmi" });
            if (service == null) return list;

            object? items = service.GetType().InvokeMember(
                "ExecQuery",
                BindingFlags.InvokeMethod,
                null,
                service,
                new object[] { "SELECT InstanceName, CurrentBrightness, Active FROM WmiMonitorBrightness" });
            if (items is not IEnumerable enumerable) return list;

            foreach (object item in enumerable)
            {
                string? inst = ReadSwbemProperty(item, "InstanceName") as string;
                if (string.IsNullOrWhiteSpace(inst)) continue;

                object? activeObj = ReadSwbemProperty(item, "Active");
                bool active = activeObj == null || Convert.ToBoolean(activeObj);
                if (!active) continue;

                object? curObj = ReadSwbemProperty(item, "CurrentBrightness");
                int brightness = curObj != null ? Math.Clamp(Convert.ToInt32(curObj), 0, 100) : 100;
                list.Add((inst, brightness));
            }
        }
        catch
        {
            // Desktop PCs or drivers without WmiMonitorBrightness fall back to \\.\LCD IOCTL or dxva2/gamma.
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

            object? locator = Activator.CreateInstance(locatorType);
            if (locator == null)
            {
                error = "WMI unavailable";
                return false;
            }

            object? service = locatorType.InvokeMember(
                "ConnectServer",
                BindingFlags.InvokeMethod,
                null,
                locator,
                new object[] { ".", @"root\wmi" });
            if (service == null)
            {
                error = "WMI namespace unavailable";
                return false;
            }

            object? methods = service.GetType().InvokeMember(
                "ExecQuery",
                BindingFlags.InvokeMethod,
                null,
                service,
                new object[] { "SELECT * FROM WmiMonitorBrightnessMethods" });
            if (methods is not IEnumerable enumerable)
            {
                error = "WmiMonitorBrightnessMethods unavailable";
                return false;
            }

            foreach (object methodObj in enumerable)
            {
                string? inst = ReadSwbemProperty(methodObj, "InstanceName") as string;
                if (!string.Equals(inst, instanceName, StringComparison.OrdinalIgnoreCase)) continue;

                // Use SWbemObject.ExecMethod_ with InParameters so COM Automation does not hit DISP_E_TYPEMISMATCH.
                object? methodsSet = methodObj.GetType().InvokeMember("Methods_", BindingFlags.GetProperty, null, methodObj, null);
                object? methodDef = methodsSet?.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, methodsSet, new object[] { "WmiSetBrightness" });
                object? inProto = methodDef?.GetType().InvokeMember("InParameters", BindingFlags.GetProperty, null, methodDef, null);
                object? inParams = inProto?.GetType().InvokeMember("SpawnInstance_", BindingFlags.InvokeMethod, null, inProto, null);
                if (inParams == null)
                {
                    error = "Could not build WMI parameters";
                    return false;
                }

                WriteSwbemProperty(inParams, "Timeout", 1);
                WriteSwbemProperty(inParams, "Brightness", (byte)percent);
                methodObj.GetType().InvokeMember("ExecMethod_", BindingFlags.InvokeMethod, null, methodObj, new object[] { "WmiSetBrightness", inParams });
                return true;
            }

            error = "Internal panel not found";
            return false;
        }
        catch (Exception ex)
        {
            error = ex.InnerException?.Message ?? ex.Message;
            return false;
        }
    }

    private static object? ReadSwbemProperty(object swbemObj, string propName)
    {
        try
        {
            return swbemObj.GetType().InvokeMember(propName, BindingFlags.GetProperty, null, swbemObj, null);
        }
        catch
        {
            object? props = swbemObj.GetType().InvokeMember("Properties_", BindingFlags.GetProperty, null, swbemObj, null);
            object? prop = props?.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, props, new object[] { propName });
            return prop?.GetType().InvokeMember("Value", BindingFlags.GetProperty, null, prop, null);
        }
    }

    private static void WriteSwbemProperty(object swbemObj, string propName, object value)
    {
        try
        {
            swbemObj.GetType().InvokeMember(propName, BindingFlags.SetProperty, null, swbemObj, new[] { value });
        }
        catch
        {
            object? props = swbemObj.GetType().InvokeMember("Properties_", BindingFlags.GetProperty, null, swbemObj, null);
            object? prop = props?.GetType().InvokeMember("Item", BindingFlags.InvokeMethod, null, props, new object[] { propName });
            prop?.GetType().InvokeMember("Value", BindingFlags.SetProperty, null, prop, new[] { value });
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

            if (entry.Kind == "dxva")
            {
                if (SetMonitorBrightness(hPhys, raw) || SetVCPFeature(hPhys, VcpLuminance, raw))
                {
                    return true;
                }
            }
            else if (SetVCPFeature(hPhys, VcpLuminance, raw) || SetMonitorBrightness(hPhys, raw))
            {
                return true;
            }

            error = "DDC/CI write rejected";
            return false;
        }
        finally
        {
            DestroyPhysicalMonitors(count, physMonitors);
        }
    }

    private bool TryEnsureBaselineGamma(string gdiDevice)
    {
        if (_baselineGammaRamps.ContainsKey(gdiDevice))
        {
            return true;
        }

        IntPtr hdc = CreateDC(null, gdiDevice, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero) return false;
        try
        {
            ushort[] ramp = new ushort[256 * 3];
            if (!GetDeviceGammaRamp(hdc, ramp))
            {
                return false;
            }

            _baselineGammaRamps.TryAdd(gdiDevice, ramp);
            return true;
        }
        finally
        {
            DeleteDC(hdc);
        }
    }

    private bool SetGammaBrightness(string displayId, string gdiDevice, int percent, out string? error)
    {
        error = null;
        if (!TryEnsureBaselineGamma(gdiDevice) || !_baselineGammaRamps.TryGetValue(gdiDevice, out ushort[]? baseline))
        {
            error = "Software gamma dimmer unavailable";
            return false;
        }

        IntPtr hdc = CreateDC(null, gdiDevice, null, IntPtr.Zero);
        if (hdc == IntPtr.Zero)
        {
            error = "Display DC unavailable";
            return false;
        }

        try
        {
            // WDDM rejects overly compressed gamma ramps; start at 0.50..1.00 and step up if driver enforces higher slope.
            double baseScale = 0.50 + 0.50 * (percent / 100.0);
            for (int step = 0; step <= 10; step++)
            {
                double scale = Math.Min(1.0, baseScale + step * 0.05);
                ushort[] scaled = BuildScaledRamp(baseline, scale);
                if (SetDeviceGammaRamp(hdc, scaled))
                {
                    _softwarePercents[displayId] = percent;
                    return true;
                }
                if (scale >= 1.0) break;
            }

            error = "Gamma driver rejected update";
            return false;
        }
        finally
        {
            DeleteDC(hdc);
        }
    }

    private static ushort[] BuildScaledRamp(ushort[] baseline, double scale)
    {
        var ramp = new ushort[baseline.Length];
        for (int i = 0; i < baseline.Length; i++)
        {
            int val = (int)Math.Round(baseline[i] * scale);
            ramp[i] = (ushort)Math.Clamp(val, 0, 65535);
        }
        return ramp;
    }

    private void RestoreModifiedGammaRamps()
    {
        foreach (var kv in _softwarePercents)
        {
            if (kv.Value == 100) continue;
            if (!kv.Key.StartsWith("gamma:", StringComparison.OrdinalIgnoreCase)) continue;
            string gdiDevice = kv.Key["gamma:".Length..];
            if (!_baselineGammaRamps.TryGetValue(gdiDevice, out ushort[]? baseline)) continue;

            IntPtr hdc = CreateDC(null, gdiDevice, null, IntPtr.Zero);
            if (hdc == IntPtr.Zero) continue;
            try
            {
                SetDeviceGammaRamp(hdc, baseline);
            }
            catch
            {
                // Best-effort restore during shutdown
            }
            finally
            {
                DeleteDC(hdc);
            }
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
        if (_disposed) return;
        _disposed = true;
        _pendingWrites.Clear();
        RestoreModifiedGammaRamps();
    }

    private delegate bool MonitorEnumProc(IntPtr hMonitor, IntPtr hdcMonitor, ref Rect lprcMonitor, IntPtr dwData);

    [DllImport("kernel32.dll", SetLastError = true, CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateFile(
        string lpFileName,
        uint dwDesiredAccess,
        uint dwShareMode,
        IntPtr lpSecurityAttributes,
        uint dwCreationDisposition,
        uint dwFlagsAndAttributes,
        IntPtr hTemplateFile);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool DeviceIoControl(
        IntPtr hDevice,
        uint dwIoControlCode,
        byte[]? lpInBuffer,
        uint nInBufferSize,
        byte[]? lpOutBuffer,
        uint nOutBufferSize,
        out uint lpBytesReturned,
        IntPtr lpOverlapped);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("gdi32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr CreateDC(string? lpszDriver, string lpszDevice, string? lpszOutput, IntPtr lpInitData);

    [DllImport("gdi32.dll")]
    private static extern bool DeleteDC(IntPtr hdc);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool GetDeviceGammaRamp(IntPtr hdc, [Out] ushort[] lpRamp);

    [DllImport("gdi32.dll", SetLastError = true)]
    private static extern bool SetDeviceGammaRamp(IntPtr hdc, [In] ushort[] lpRamp);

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
    private static extern bool GetMonitorBrightness(
        IntPtr hMonitor,
        out uint pdwMinimumBrightness,
        out uint pdwCurrentBrightness,
        out uint pdwMaximumBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetMonitorBrightness(IntPtr hMonitor, uint dwNewBrightness);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool GetVCPFeatureAndVCPFeatureReply(
        IntPtr hMonitor,
        byte bVCPCode,
        out uint pvct,
        out uint pdwCurrentValue,
        out uint pdwMaximumValue);

    [DllImport("dxva2.dll", SetLastError = true)]
    private static extern bool SetVCPFeature(IntPtr hMonitor, byte bVCPCode, uint dwNewValue);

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
