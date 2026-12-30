using System.Diagnostics;
using System.Runtime.InteropServices;

namespace AudioSwitch.AudioCore;

internal sealed record SystemBoostPlan(
    int TotalSessionProcesses,
    int ProtectedProcesses,
    int TrimCandidates,
    int EcoQosCandidates,
    IReadOnlyList<string> CloseCandidates);

internal sealed record SystemBoostResult(
    int RamBeforePct,
    int RamAfterPct,
    int CpuBeforePct,
    int CpuAfterPct,
    long AvailRamGainedMb,
    long WorkingSetTrimmedMb,
    int TrimmedProcessCount,
    int ThrottledProcessCount,
    int ClosedProcessCount,
    IReadOnlyList<string> ClosedAppNames,
    string SummaryText);

/// <summary>
/// Safely reduces active RAM pressure and background CPU contention using Smart Safe Boost:
/// 1) Gracefully closes only curated non-essential background updaters, widgets, and crash helpers.
/// 2) Trims AuxHop's own managed heap plus cold working-set pages across non-critical user apps.
/// 3) Enables Windows Efficiency Mode (EcoQoS) on headless background helpers.
/// </summary>
internal sealed class SystemBoostService
{
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint ProcessSetInformation = 0x0200;
    private const uint ProcessSetQuota = 0x0100;
    private const int ProcessPowerThrottlingClass = 4;
    private const uint ProcessPowerThrottlingCurrentVersion = 1;
    private const uint ProcessPowerThrottlingExecutionSpeed = 0x1;

    private static readonly HashSet<string> CriticalSystemProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        "system", "idle", "registry", "memory compression",
        "smss", "csrss", "wininit", "winlogon", "services", "lsass", "lsm",
        "svchost", "dwm", "fontdrvhost", "audiodg", "sihost", "ctfmon",
        "conhost", "taskhostw", "runtimebroker", "dllhost", "wudfhost",
        "explorer", "shellexperiencehost", "startmenuexperiencehost",
        "searchhost", "searchindexer", "textinputhost", "applicationframehost",
        "securityhealthservice", "securityhealthsystray", "msmpeng", "nissrv",
        "spoolsv", "dashost", "wlanext", "lockapp", "logonui"
    };

    private static readonly HashSet<string> ProtectedAppProcesses = new(StringComparer.OrdinalIgnoreCase)
    {
        // Browsers & productivity shells (trim RAM only if idle, never kill/throttle)
        "chrome", "msedge", "brave", "firefox", "opera", "vivaldi", "arc", "waterfox",
        // IDEs, terminals & local dev toolchains
        "devenv", "code", "cursor", "antigravity", "windsurf",
        "rider64", "idea64", "pycharm64", "webstorm64", "clion64",
        "wt", "windowsterminal", "powershell", "pwsh", "cmd", "bash",
        "git", "node", "python", "python3", "dotnet", "msbuild", "obsidian",
        // Media players & communications
        "spotify", "youtube music", "ytmdesktop", "pear-desktop", "youtube music desktop app",
        "discord", "slack", "teams", "ms-teams", "zoom", "obs64", "vlc",
        // Audio & GPU/input vendor services
        "rtkaudioservice", "rtkauduservice64", "realtekaudiocontrol", "nahimicservice",
        "dolbydaxapi", "nvcontainer", "nvdisplay.container", "amdrsserv", "igfxem",
        "lghub_agent", "logioptionsplus_agent", "razer synapse service"
    };

    private static readonly HashSet<string> CuratedSafeCloseHelpers = new(StringComparer.OrdinalIgnoreCase)
    {
        "googleupdate", "googlecrashhandler", "googlecrashhandler64",
        "microsoftedgeupdate", "edgeupdate",
        "adobearm", "acrotray", "adobeipcbroker", "ccxprocess", "cclibrary", "coresync",
        "adobegcclient", "agsservice", "adobenotificationclient",
        "jusched", "jucheck",
        "widgets", "widgetservice", "gamebarpresencewriter", "xboxgamecallableui",
        "bingwallpaper", "bingnews", "cortana", "feedbackhub", "yourphone", "phoneexperiencehost",
        "onedrivesetup", "teams_updater", "slack_updater", "discord_updater", "opera_autoupdate"
    };

    public static SystemBoostPlan InspectBoostCandidates(
        IReadOnlySet<int>? extraProtectedPids = null,
        IReadOnlySet<string>? extraProtectedNames = null)
    {
        int selfPid = Environment.ProcessId;
        int selfSessionId;
        using (var selfProc = Process.GetCurrentProcess())
        {
            selfSessionId = selfProc.SessionId;
        }

        int foregroundPid = GetForegroundProcessId();
        var closeList = new List<string>();
        int totalSession = 0;
        int protectedCount = 0;
        int trimCount = 0;
        int ecoCount = 0;

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.SessionId != selfSessionId) continue;
                totalSession++;

                string name = proc.ProcessName;
                if (proc.Id == selfPid)
                {
                    protectedCount++;
                    continue;
                }

                if (CriticalSystemProcesses.Contains(name))
                {
                    protectedCount++;
                    continue;
                }

                bool isForeground = proc.Id == foregroundPid;
                bool isExtraProtected = (extraProtectedPids?.Contains(proc.Id) ?? false)
                    || (extraProtectedNames?.Contains(name) ?? false);
                bool hasWindow = proc.MainWindowHandle != IntPtr.Zero;

                if (isForeground || isExtraProtected || ProtectedAppProcesses.Contains(name))
                {
                    protectedCount++;
                    if (!isForeground) trimCount++;
                    continue;
                }

                if (CuratedSafeCloseHelpers.Contains(name) && !hasWindow)
                {
                    closeList.Add(name);
                    continue;
                }

                trimCount++;
                if (!hasWindow)
                {
                    ecoCount++;
                }
            }
            catch
            {
                // Ignore exited or inaccessible processes
            }
            finally
            {
                proc.Dispose();
            }
        }

        return new SystemBoostPlan(
            totalSession,
            protectedCount,
            trimCount,
            ecoCount,
            closeList.Distinct(StringComparer.OrdinalIgnoreCase).Take(12).ToArray());
    }

    public static SystemBoostResult RunSmartBoost(
        IReadOnlySet<int>? extraProtectedPids = null,
        IReadOnlySet<string>? extraProtectedNames = null)
    {
        var telemetry = new SystemStatusService();
        _ = telemetry.CaptureSnapshot(includeBluetoothBattery: false);
        Thread.Sleep(150);
        var beforeSnap = telemetry.CaptureSnapshot(includeBluetoothBattery: false);
        long availBeforeBytes = ReadAvailablePhysBytes();

        int selfPid = Environment.ProcessId;
        int selfSessionId;
        using (var selfProc = Process.GetCurrentProcess())
        {
            selfSessionId = selfProc.SessionId;
        }

        int foregroundPid = GetForegroundProcessId();
        var closedNames = new List<string>();
        int trimmedCount = 0;
        int throttledCount = 0;
        int closedCount = 0;
        long totalWsBefore = 0;
        long totalWsAfter = 0;

        // Compact AuxHop's own managed heap and working set first
        try
        {
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            GC.WaitForPendingFinalizers();
            GC.Collect(GC.MaxGeneration, GCCollectionMode.Aggressive, blocking: true, compacting: true);
            using var self = Process.GetCurrentProcess();
            if (K32EmptyWorkingSet(self.Handle))
            {
                trimmedCount++;
            }
        }
        catch
        {
        }

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.SessionId != selfSessionId || proc.Id == selfPid) continue;
                string name = proc.ProcessName;
                if (CriticalSystemProcesses.Contains(name)) continue;

                bool isForeground = proc.Id == foregroundPid;
                bool isExtraProtected = (extraProtectedPids?.Contains(proc.Id) ?? false)
                    || (extraProtectedNames?.Contains(name) ?? false);
                bool hasWindow = proc.MainWindowHandle != IntPtr.Zero;

                if (CuratedSafeCloseHelpers.Contains(name) && !isForeground && !isExtraProtected && !hasWindow)
                {
                    if (TryCloseIdleHelper(proc))
                    {
                        closedCount++;
                        closedNames.Add(name);
                    }
                    continue;
                }

                // Never trim/throttle active foreground window, and never EcoQoS browsers, IDEs, or media apps
                if (isForeground) continue;

                long wsBefore = SafeReadWorkingSet64(proc);
                bool protectFromThrottle = isExtraProtected || ProtectedAppProcesses.Contains(name) || hasWindow;

                IntPtr hProc = OpenProcess(
                    ProcessSetQuota | ProcessSetInformation | ProcessQueryLimitedInformation,
                    false,
                    (uint)proc.Id);

                if (hProc == IntPtr.Zero) continue;
                try
                {
                    if (K32EmptyWorkingSet(hProc))
                    {
                        trimmedCount++;
                        totalWsBefore += wsBefore;
                        proc.Refresh();
                        totalWsAfter += SafeReadWorkingSet64(proc);
                    }

                    if (!protectFromThrottle && TryEnableEcoQos(hProc))
                    {
                        throttledCount++;
                    }
                }
                finally
                {
                    CloseHandle(hProc);
                }
            }
            catch
            {
                // Protected, elevated, or already-exited process; skip safely
            }
            finally
            {
                proc.Dispose();
            }
        }

        // Allow OS standby lists and CPU delta window a short beat to settle before reading after-metrics
        Thread.Sleep(350);

        var afterSnap = telemetry.CaptureSnapshot(includeBluetoothBattery: false);
        long availAfterBytes = ReadAvailablePhysBytes();

        long availGainedMb = Math.Max(0, (availAfterBytes - availBeforeBytes) / (1024L * 1024L));
        long wsTrimmedMb = Math.Max(0, (totalWsBefore - totalWsAfter) / (1024L * 1024L));
        long displayRamMb = Math.Max(availGainedMb, wsTrimmedMb);

        string summary = FormatSummary(displayRamMb, trimmedCount, throttledCount, closedCount);

        return new SystemBoostResult(
            beforeSnap.RamUsagePercent,
            afterSnap.RamUsagePercent,
            beforeSnap.SystemCpuPercent,
            afterSnap.SystemCpuPercent,
            availGainedMb,
            wsTrimmedMb,
            trimmedCount,
            throttledCount,
            closedCount,
            closedNames.Distinct(StringComparer.OrdinalIgnoreCase).ToArray(),
            summary);
    }

    private static string FormatSummary(long ramMb, int trimmed, int throttled, int closed)
    {
        var parts = new List<string>(4);
        if (ramMb > 0) parts.Add($"Freed {ramMb} MB RAM");
        if (trimmed > 0) parts.Add($"{trimmed} trimmed");
        if (throttled > 0) parts.Add($"{throttled} EcoQoS");
        if (closed > 0) parts.Add($"{closed} closed");
        return parts.Count > 0 ? string.Join(" · ", parts) : "System already tuned";
    }

    private static long SafeReadWorkingSet64(Process proc)
    {
        try { return proc.WorkingSet64; }
        catch { return 0; }
    }

    private static bool TryCloseIdleHelper(Process proc)
    {
        try
        {
            if (proc.HasExited) return false;
            if (proc.MainWindowHandle != IntPtr.Zero && proc.CloseMainWindow())
            {
                if (proc.WaitForExit(350)) return true;
            }

            // Strictly called only for CuratedSafeCloseHelpers updaters/widgets without visible windows
            proc.Kill(entireProcessTree: false);
            return proc.WaitForExit(450) || proc.HasExited;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryEnableEcoQos(IntPtr hProcess)
    {
        var state = new ProcessPowerThrottlingState
        {
            Version = ProcessPowerThrottlingCurrentVersion,
            ControlMask = ProcessPowerThrottlingExecutionSpeed,
            StateMask = ProcessPowerThrottlingExecutionSpeed
        };

        return SetProcessInformation(
            hProcess,
            ProcessPowerThrottlingClass,
            ref state,
            Marshal.SizeOf<ProcessPowerThrottlingState>());
    }

    private static int GetForegroundProcessId()
    {
        IntPtr fg = GetForegroundWindow();
        if (fg == IntPtr.Zero) return 0;
        _ = GetWindowThreadProcessId(fg, out int pid);
        return pid;
    }

    private static long ReadAvailablePhysBytes()
    {
        var mem = new MemoryStatusEx { dwLength = (uint)Marshal.SizeOf<MemoryStatusEx>() };
        return GlobalMemoryStatusEx(ref mem) ? (long)mem.ullAvailPhys : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ProcessPowerThrottlingState
    {
        public uint Version;
        public uint ControlMask;
        public uint StateMask;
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

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern IntPtr OpenProcess(uint dwDesiredAccess, [MarshalAs(UnmanagedType.Bool)] bool bInheritHandle, uint dwProcessId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(IntPtr hObject);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool K32EmptyWorkingSet(IntPtr hProcess);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessInformation(
        IntPtr hProcess,
        int processInformationClass,
        ref ProcessPowerThrottlingState processInformation,
        int processInformationSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalMemoryStatusEx(ref MemoryStatusEx lpBuffer);
}
