using System.Runtime.InteropServices;
using System.Text;

namespace AudioSwitch.AudioCore;

internal sealed record BluetoothBatteryInfo(string DeviceName, int Percent);

internal sealed record SystemTelemetrySnapshot(
    int LaptopBatteryPercent,
    bool HasLaptopBattery,
    bool IsPluggedIn,
    int RamUsagePercent,
    int SystemCpuPercent,
    IReadOnlyList<BluetoothBatteryInfo> BluetoothBatteries);

/// <summary>
/// Reads laptop power status, RAM/CPU utilization, and Bluetooth headset battery percentages
/// via standard Windows APIs (only queried while expanded; zero idle polling).
/// </summary>
internal sealed class SystemStatusService
{
    private const uint DigcfPresent = 0x00000002;
    private static readonly Guid GuidDevClassSystem = new("4D36E97D-E325-11CE-BFC1-08002BE10318");
    private static readonly Guid GuidDevClassBluetooth = new("E0CBF06C-CD8B-4647-BB8A-263B43F0F974");
    private static readonly Guid GuidDevClassMedia = new("4D36E96C-E325-11CE-BFC1-08002BE10318");

    private static readonly DevPropKey DevPkeyFriendlyName =
        new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private static readonly DevPropKey DevPkeyDeviceDesc =
        new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 2);

    private static readonly DevPropKey DevPkeyBluetoothBattery =
        new(new Guid("104EA319-6EE2-4701-BD47-8DDBF425BBE5"), 2);

    // DEVPKEY_Device_IsConnected (DEVPROP_TYPE_BOOLEAN = 17)
    private static readonly DevPropKey DevPkeyIsConnected =
        new(new Guid("83DA6326-97A6-4088-9453-A1923F573B29"), 15);

    // DEVPKEY_Device_ContainerId (DEVPROP_TYPE_GUID = 13)
    private static readonly DevPropKey DevPkeyContainerId =
        new(new Guid("8C7ED206-3F8A-4827-B3AB-AE9E1FAEFC6C"), 2);

    private const long BtBatteryCacheTtlMs = 10_000;
    private static readonly object BtBatteryCacheLock = new();
    private static IReadOnlyList<BluetoothBatteryInfo> _cachedBtBatteries = Array.Empty<BluetoothBatteryInfo>();
    private static long _cachedBtTimestampTicks;

    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevCpu;

    public static void InvalidateBluetoothBatteryCache()
    {
        lock (BtBatteryCacheLock)
        {
            _cachedBtTimestampTicks = 0;
        }
    }

    public SystemTelemetrySnapshot CaptureSnapshot(bool includeBluetoothBattery = true)
    {
        bool hasBattery = false;
        int batteryPct = 0;
        bool pluggedIn = false;
        if (GetSystemPowerStatus(out var power))
        {
            hasBattery = (power.BatteryFlag & 128) == 0 && power.BatteryLifePercent <= 100;
            batteryPct = hasBattery ? power.BatteryLifePercent : 0;
            pluggedIn = power.ACLineStatus == 1;
        }

        int ramPct = GetMemoryLoadPercent();
        int cpuPct = SampleSystemCpuPercent();

        IReadOnlyList<BluetoothBatteryInfo> btBatteries = includeBluetoothBattery
            ? ReadBluetoothBatteries()
            : Array.Empty<BluetoothBatteryInfo>();

        return new SystemTelemetrySnapshot(
            batteryPct,
            hasBattery,
            pluggedIn,
            ramPct,
            cpuPct,
            btBatteries);
    }

    private sealed record BluetoothBatteryCandidate(
        string CleanName,
        int Percent,
        bool IsDirectConnected,
        Guid ContainerId);

    public static IReadOnlyList<BluetoothBatteryInfo> ReadBluetoothBatteries(bool forceRefresh = false)
    {
        long now = Environment.TickCount64;
        if (!forceRefresh)
        {
            lock (BtBatteryCacheLock)
            {
                if (_cachedBtTimestampTicks != 0 && (now - _cachedBtTimestampTicks) < BtBatteryCacheTtlMs)
                {
                    return _cachedBtBatteries;
                }
            }
        }

        var results = new List<BluetoothBatteryInfo>();
        var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        // Windows 11 often marks the HFP AG battery sub-node IsConnected=False while A2DP audio is connected,
        // so also collect ContainerIds of connected Bluetooth/Media device nodes sharing the headset container.
        // Walk GuidDevClassBluetooth once for both connected containers and candidate battery values.
        var connectedContainers = new HashSet<Guid>();
        var btCandidates = new List<BluetoothBatteryCandidate>();
        ScanBluetoothClassUnified(connectedContainers, btCandidates);
        CollectConnectedContainerIds(GuidDevClassMedia, connectedContainers);

        foreach (var candidate in btCandidates)
        {
            bool connected = candidate.IsDirectConnected
                || (candidate.ContainerId != Guid.Empty && connectedContainers.Contains(candidate.ContainerId));
            if (connected && seenNames.Add(candidate.CleanName))
            {
                results.Add(new BluetoothBatteryInfo(candidate.CleanName, candidate.Percent));
            }
        }

        ScanClassForBattery(GuidDevClassSystem, connectedContainers, results, seenNames);

        IReadOnlyList<BluetoothBatteryInfo> snapshot = results.Count == 0
            ? Array.Empty<BluetoothBatteryInfo>()
            : results.ToArray();

        lock (BtBatteryCacheLock)
        {
            _cachedBtBatteries = snapshot;
            _cachedBtTimestampTicks = Environment.TickCount64;
        }

        return snapshot;
    }

    private static void ScanBluetoothClassUnified(
        HashSet<Guid> connectedContainers,
        List<BluetoothBatteryCandidate> candidates)
    {
        Guid classGuid = GuidDevClassBluetooth;
        IntPtr devInfo = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return;

        try
        {
            var devData = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            var batteryKey = DevPkeyBluetoothBattery;
            var connectedKey = DevPkeyIsConnected;
            var containerKey = DevPkeyContainerId;
            var nameKey = DevPkeyFriendlyName;
            var descKey = DevPkeyDeviceDesc;
            byte[] buf = new byte[512];

            for (uint index = 0; SetupDiEnumDeviceInfo(devInfo, index, ref devData); index++)
            {
                bool isConnected = IsDeviceConnected(devInfo, ref devData, ref connectedKey, buf);
                bool hasContainer = TryReadGuidProperty(devInfo, ref devData, ref containerKey, buf, out Guid cid)
                                    && cid != Guid.Empty;
                if (isConnected && hasContainer)
                {
                    connectedContainers.Add(cid);
                }

                if (!SetupDiGetDevicePropertyW(
                        devInfo,
                        ref devData,
                        ref batteryKey,
                        out uint propType,
                        buf,
                        (uint)buf.Length,
                        out uint reqSize,
                        0))
                {
                    continue;
                }

                int pct = -1;
                if (reqSize >= 1 && (propType == 3 || propType == 7 || propType == 6))
                {
                    pct = buf[0];
                }
                if (pct < 0 || pct > 100) continue;

                string? rawName = ReadStringProperty(devInfo, ref devData, ref nameKey, buf)
                                  ?? ReadStringProperty(devInfo, ref devData, ref descKey, buf);
                if (string.IsNullOrWhiteSpace(rawName)) continue;

                string cleanName = rawName
                    .Replace(" Hands-Free AG", "", StringComparison.OrdinalIgnoreCase)
                    .Replace(" Hands-Free", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();

                candidates.Add(new BluetoothBatteryCandidate(cleanName, pct, isConnected, hasContainer ? cid : Guid.Empty));
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static void CollectConnectedContainerIds(Guid classGuid, HashSet<Guid> connectedContainers)
    {
        IntPtr devInfo = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1)) return;

        try
        {
            var devData = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            var connectedKey = DevPkeyIsConnected;
            var containerKey = DevPkeyContainerId;
            byte[] buf = new byte[64];

            for (uint index = 0; SetupDiEnumDeviceInfo(devInfo, index, ref devData); index++)
            {
                if (!IsDeviceConnected(devInfo, ref devData, ref connectedKey, buf)) continue;
                if (TryReadGuidProperty(devInfo, ref devData, ref containerKey, buf, out Guid containerId)
                    && containerId != Guid.Empty)
                {
                    connectedContainers.Add(containerId);
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static void ScanClassForBattery(
        Guid classGuid,
        HashSet<Guid> connectedContainers,
        List<BluetoothBatteryInfo> results,
        HashSet<string> seenNames)
    {
        IntPtr devInfo = SetupDiGetClassDevsW(ref classGuid, IntPtr.Zero, IntPtr.Zero, DigcfPresent);
        if (devInfo == IntPtr.Zero || devInfo == new IntPtr(-1))
        {
            return;
        }

        try
        {
            var devData = new SpDevInfoData { cbSize = (uint)Marshal.SizeOf<SpDevInfoData>() };
            var batteryKey = DevPkeyBluetoothBattery;
            var connectedKey = DevPkeyIsConnected;
            var containerKey = DevPkeyContainerId;
            var nameKey = DevPkeyFriendlyName;
            var descKey = DevPkeyDeviceDesc;
            byte[] buf = new byte[512];

            for (uint index = 0; SetupDiEnumDeviceInfo(devInfo, index, ref devData); index++)
            {
                if (!SetupDiGetDevicePropertyW(
                        devInfo,
                        ref devData,
                        ref batteryKey,
                        out uint propType,
                        buf,
                        (uint)buf.Length,
                        out uint reqSize,
                        0))
                {
                    continue;
                }

                // DEVPROP_TYPE_BYTE = 3, DEVPROP_TYPE_UINT32 = 7
                int pct = -1;
                if (reqSize >= 1 && (propType == 3 || propType == 7 || propType == 6))
                {
                    pct = buf[0];
                }
                if (pct < 0 || pct > 100) continue;

                bool isConnected = IsDeviceConnected(devInfo, ref devData, ref connectedKey, buf)
                    || (TryReadGuidProperty(devInfo, ref devData, ref containerKey, buf, out Guid cid)
                        && cid != Guid.Empty
                        && connectedContainers.Contains(cid));
                if (!isConnected)
                {
                    continue;
                }

                string? rawName = ReadStringProperty(devInfo, ref devData, ref nameKey, buf)
                                  ?? ReadStringProperty(devInfo, ref devData, ref descKey, buf);
                if (string.IsNullOrWhiteSpace(rawName)) continue;

                string cleanName = rawName
                    .Replace(" Hands-Free AG", "", StringComparison.OrdinalIgnoreCase)
                    .Replace(" Hands-Free", "", StringComparison.OrdinalIgnoreCase)
                    .Trim();

                if (seenNames.Add(cleanName))
                {
                    results.Add(new BluetoothBatteryInfo(cleanName, pct));
                }
            }
        }
        finally
        {
            SetupDiDestroyDeviceInfoList(devInfo);
        }
    }

    private static bool IsDeviceConnected(
        IntPtr devInfo,
        ref SpDevInfoData devData,
        ref DevPropKey connectedKey,
        byte[] buf)
    {
        if (!SetupDiGetDevicePropertyW(
                devInfo,
                ref devData,
                ref connectedKey,
                out uint propType,
                buf,
                (uint)buf.Length,
                out uint reqSize,
                0))
        {
            return false;
        }

        // DEVPROP_TYPE_BOOLEAN = 0x11 (17)
        return reqSize >= 1 && (propType == 17 || propType == 3 || propType == 7) && buf[0] != 0;
    }

    private static bool TryReadGuidProperty(
        IntPtr devInfo,
        ref SpDevInfoData devData,
        ref DevPropKey key,
        byte[] buf,
        out Guid guid)
    {
        guid = Guid.Empty;
        if (!SetupDiGetDevicePropertyW(devInfo, ref devData, ref key, out uint propType, buf, (uint)buf.Length, out uint reqSize, 0))
        {
            return false;
        }
        // DEVPROP_TYPE_GUID = 13 (16 bytes)
        if (propType == 13 && reqSize >= 16)
        {
            guid = new Guid(buf.AsSpan(0, 16));
            return true;
        }
        return false;
    }

    private static string? ReadStringProperty(
        IntPtr devInfo,
        ref SpDevInfoData devData,
        ref DevPropKey key,
        byte[] buf)
    {
        if (!SetupDiGetDevicePropertyW(devInfo, ref devData, ref key, out _, buf, (uint)buf.Length, out uint reqSize, 0))
        {
            return null;
        }
        if (reqSize < 2) return null;
        return Encoding.Unicode.GetString(buf, 0, (int)Math.Min(reqSize, (uint)buf.Length)).TrimEnd('\0');
    }

    private static int GetMemoryLoadPercent()
    {
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref mem) ? (int)mem.dwMemoryLoad : 0;
    }

    private int SampleSystemCpuPercent()
    {
        if (!GetSystemTimes(out FileTime idleFt, out FileTime kernelFt, out FileTime userFt))
        {
            return 0;
        }

        ulong idle = idleFt.ToUInt64();
        ulong kernel = kernelFt.ToUInt64();
        ulong user = userFt.ToUInt64();

        if (!_hasPrevCpu)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevCpu = true;
            return 0;
        }

        ulong idleDiff = idle - _prevIdle;
        ulong totalDiff = (kernel - _prevKernel) + (user - _prevUser);

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        if (totalDiff == 0 || idleDiff > totalDiff) return 0;
        return (int)Math.Clamp(Math.Round((totalDiff - idleDiff) * 100.0 / totalDiff), 0, 100);
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DevPropKey
    {
        public Guid fmtid;
        public uint pid;

        public DevPropKey(Guid formatId, uint propertyId)
        {
            fmtid = formatId;
            pid = propertyId;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SpDevInfoData
    {
        public uint cbSize;
        public Guid ClassGuid;
        public uint DevInst;
        public IntPtr Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MemoryStatusEx
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct FileTime
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;

        public ulong ToUInt64() => ((ulong)dwHighDateTime << 32) | dwLowDateTime;
    }

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern IntPtr SetupDiGetClassDevsW(ref Guid classGuid, IntPtr enumerator, IntPtr hwndParent, uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiEnumDeviceInfo(IntPtr deviceInfoSet, uint memberIndex, ref SpDevInfoData deviceInfoData);

    [DllImport("setupapi.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern bool SetupDiGetDevicePropertyW(
        IntPtr deviceInfoSet,
        ref SpDevInfoData deviceInfoData,
        ref DevPropKey propertyKey,
        out uint propertyType,
        byte[]? propertyBuffer,
        uint propertyBufferSize,
        out uint requiredSize,
        uint flags);

    [DllImport("setupapi.dll", SetLastError = true)]
    private static extern bool SetupDiDestroyDeviceInfoList(IntPtr deviceInfoSet);

    [StructLayout(LayoutKind.Sequential)]
    private struct SystemPowerStatus
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetSystemPowerStatus(out SystemPowerStatus lpSystemPowerStatus);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern bool GetSystemTimes(out FileTime lpIdleTime, out FileTime lpKernelTime, out FileTime lpUserTime);
}
