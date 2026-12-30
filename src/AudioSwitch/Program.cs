using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using AudioSwitch.AudioCore;
using AudioSwitch.NativeUi;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AudioSwitch;

internal static class Program
{
    private const string MutexName = "AudioSwitch_SingleInstance_Mutex_v2";
    private const string SmokeTestMutexName = "AudioSwitch_SmokeTest_Mutex_v1";
    private const string WakePipeName = "AudioSwitch_WakeWindow_Pipe_v2";

    private static Mutex? _instanceMutex;
    private static CancellationTokenSource? _wakeCts;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    [STAThread]
    private static int Main(string[] args)
    {
        Win32AppLoop.EnsureDpiAwareness();

        if (args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase)))
        {
            AttachConsole(-1);
            RunDiagnostics();
            return 0;
        }

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            bool silent = args.Any(a => a.Equals("--silent", StringComparison.OrdinalIgnoreCase));
            if (!silent)
            {
                bool confirmed = NativeDialogHelper.ConfirmYesNo(
                    "Remove AuxHop, its shortcuts, and Windows startup entry?",
                    "Uninstall AuxHop");
                if (!confirmed)
                {
                    return 0;
                }
            }

            InstallerService.UninstallAsync(scheduleDeferredSelfDelete: false).GetAwaiter().GetResult();
            if (!silent)
            {
                NativeDialogHelper.ShowInfo("AuxHop and all its files have been uninstalled.", "AuxHop");
            }
            InstallerService.ScheduleSelfDeleteIfRunningFromInstallDir();
            return 0;
        }

        bool isSmokeTest = args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        bool isPortable = InstallerService.IsPortableMode(args);
        bool isDevBuildRun = isSmokeTest || isPortable || InstallerService.IsDevOrBuildPath(Environment.ProcessPath);
        bool isUpdatedLaunch = args.Any(a =>
            a.Equals("--updated", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--expand", StringComparison.OrdinalIgnoreCase));
        string? cleanupOldPath = InstallerService.TryExtractCleanupOldPath(args);

        if (args.Any(a => a.Equals("--apply-update", StringComparison.OrdinalIgnoreCase)))
        {
            try
            {
                InstallerService.ApplyUpdateAsync(cleanupOldPath, launchWithUpdatedBanner: true).GetAwaiter().GetResult();
            }
            catch
            {
                try { InstallerService.LaunchInstalledApp("--updated"); } catch { }
            }
            return 0;
        }

        if (!isSmokeTest && !isPortable)
        {
            InstallerService.CleanupLegacyInstallSeal();
        }

        Version currentVersion = UpdateService.CurrentVersion;
        if (!isDevBuildRun && InstallerService.NormalizeStandaloneExecutableNameIfLegacy(args))
        {
            return 0;
        }

        bool hadInstalledEditionBeforeCleanup = !isDevBuildRun && InstallerService.HasAnyInstalledEdition();
        Version? preCleanupInstalledVer = hadInstalledEditionBeforeCleanup ? InstallerService.GetInstalledVersion() : null;
        string activeMutexName = isSmokeTest ? SmokeTestMutexName : MutexName;
        bool createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);

        if (!createdNew && (isUpdatedLaunch || !string.IsNullOrWhiteSpace(cleanupOldPath)))
        {
            for (int attempt = 0; attempt < 15 && !createdNew; attempt++)
            {
                Thread.Sleep(100);
                createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
            }
        }

        if (!createdNew)
        {
            if (isDevBuildRun)
            {
                return 0;
            }

            var (otherMaxVer, otherPaths) = InstallerService.GetOtherRunningInstances();
            if ((!InstallerService.IsRunningFromInstallDir() || isUpdatedLaunch)
                && otherMaxVer != null
                && otherMaxVer < currentVersion)
            {
                InstallerService.StopOlderInstancesAsync().GetAwaiter().GetResult();
                foreach (string oldPath in otherPaths)
                {
                    InstallerService.CleanupSupersededBinaries(currentVersion, oldPath);
                }

                createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                for (int attempt = 0; attempt < 10 && !createdNew; attempt++)
                {
                    Thread.Sleep(100);
                    createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                }
                if (!createdNew)
                {
                    return 0;
                }
            }
            else
            {
                if (!isDevBuildRun && !InstallerService.IsRunningFromInstallDir())
                {
                    InstallerService.EnsureDefaultShortcuts(createStartMenu: true, createDesktop: true);
                    InstallerService.RepointShortcutsIfTargetMatches(Environment.ProcessPath, InstallerService.DefaultExePath);
                }

                if (!string.IsNullOrWhiteSpace(cleanupOldPath))
                {
                    Thread.Sleep(400);
                    InstallerService.CleanupSupersededBinaries(currentVersion, cleanupOldPath, includeDefaultUserDirs: false);
                }

                return 0;
            }
        }

        try
        {
            if (!isPortable && InstallerService.IsLaunchedAsSetup(args))
            {
                Win32AppLoop.Initialize();
                var setupSettings = IslandSettings.Load();
                ThemeManager.Apply(setupSettings.Theme, setupSettings.Accent);
                using var setupWindow = new SetupWindow();
                setupWindow.ShowCentered();
                return Win32AppLoop.Run();
            }

            if (!isDevBuildRun && !InstallerService.IsRunningFromInstallDir())
            {
                bool installedExists = hadInstalledEditionBeforeCleanup || InstallerService.HasAnyInstalledEdition();
                Version? installedVer = installedExists ? (preCleanupInstalledVer ?? InstallerService.GetInstalledVersion()) : null;

                if (!installedExists || installedVer == null)
                {
                    try
                    {
                        InstallerService.InstallAsync(
                            new InstallOptions(
                                CreateStartMenuShortcut: true,
                                CreateDesktopShortcut: true,
                                LaunchOnStartup: true,
                                LaunchAfterInstall: true)).GetAwaiter().GetResult();
                        InstallerService.RepointShortcutsIfTargetMatches(Environment.ProcessPath, InstallerService.DefaultExePath);
                        ReleaseInstanceMutexForHandoff();
                        InstallerService.LaunchInstalledApp("--expand");
                        return 0;
                    }
                    catch
                    {
                        if (_instanceMutex == null) TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                    }
                }
                else if (installedVer < currentVersion)
                {
                    ReleaseInstanceMutexForHandoff();
                    try
                    {
                        InstallerService.ApplyUpdateAsync(Environment.ProcessPath, launchWithUpdatedBanner: true).GetAwaiter().GetResult();
                        return 0;
                    }
                    catch
                    {
                        TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                    }
                }
                else if (File.Exists(InstallerService.DefaultExePath))
                {
                    InstallerService.EnsureDefaultShortcuts(createStartMenu: true, createDesktop: true);
                    InstallerService.RepointShortcutsIfTargetMatches(Environment.ProcessPath, InstallerService.DefaultExePath);
                    ReleaseInstanceMutexForHandoff();
                    try
                    {
                        InstallerService.LaunchInstalledApp("--expand");
                        return 0;
                    }
                    catch
                    {
                        TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                    }
                }
            }

            if (!isDevBuildRun)
            {
                _ = Task.Run(async () =>
                {
                    if (!string.IsNullOrWhiteSpace(cleanupOldPath))
                    {
                        await Task.Delay(700);
                    }
                    InstallerService.CleanupSupersededBinaries(currentVersion, cleanupOldPath);
                });
            }

            Win32AppLoop.Initialize();

            var initialSettings = IslandSettings.Load();
            ThemeManager.Apply(initialSettings.Theme, initialSettings.Accent);

            using var window = new IslandWindow(expandOnLaunch: isUpdatedLaunch);
            window.ShowInitial();
            StartWakeListener();

            UiTimer? smokeTimer = null;
            if (isSmokeTest)
            {
                AttachConsole(-1);
                int pIdx = Array.FindIndex(args, a => a.Equals("--preview-dir", StringComparison.OrdinalIgnoreCase));
                if (pIdx >= 0 && pIdx + 1 < args.Length)
                {
                    window.RenderAllStatesToPngs(args[pIdx + 1]);
                }
                smokeTimer = new UiTimer { IntervalMs = 700 };
                smokeTimer.Tick += (_, _) =>
                {
                    smokeTimer.Stop();
                    Console.WriteLine($"AuxHop v{currentVersion} smoke-test ok (portable={isPortable})");
                    Console.Out.Flush();
                    Win32AppLoop.Shutdown(0);
                };
                smokeTimer.Start();
            }

            int exitCode = Win32AppLoop.Run();
            smokeTimer?.Dispose();
            return exitCode;
        }
        finally
        {
            _wakeCts?.Cancel();
            _wakeCts?.Dispose();
            _wakeCts = null;
            ReleaseInstanceMutexForHandoff();
        }
    }

    internal static void ReleaseInstanceMutexForHandoff()
    {
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        _instanceMutex = null;
    }

    private static bool TryAcquireInstanceMutex(string mutexName, out Mutex? mutex)
    {
        var m = new Mutex(false, mutexName);
        try
        {
            if (m.WaitOne(0, false))
            {
                mutex = m;
                return true;
            }
        }
        catch (AbandonedMutexException)
        {
            mutex = m;
            return true;
        }
        m.Dispose();
        mutex = null;
        return false;
    }

    private static void StartWakeListener()
    {
        _wakeCts = new CancellationTokenSource();
        var token = _wakeCts.Token;

        _ = Task.Run(async () =>
        {
            while (!token.IsCancellationRequested)
            {
                try
                {
                    var pipeSecurity = new PipeSecurity();
                    var currentUser = WindowsIdentity.GetCurrent().User;
                    if (currentUser != null)
                    {
                        pipeSecurity.AddAccessRule(new PipeAccessRule(
                            currentUser,
                            PipeAccessRights.FullControl,
                            AccessControlType.Allow));
                    }

                    using var server = NamedPipeServerStreamAcl.Create(
                        WakePipeName,
                        PipeDirection.In,
                        1,
                        PipeTransmissionMode.Byte,
                        PipeOptions.Asynchronous,
                        0,
                        0,
                        pipeSecurity);

                    await server.WaitForConnectionAsync(token);
                }
                catch (OperationCanceledException)
                {
                    break;
                }
                catch
                {
                    await Task.Delay(250, token);
                }
            }
        }, token);
    }

    private static void RunDiagnostics()
    {
        var policy = new PolicyConfigClient();
        Console.WriteLine($"PolicyConfig COM interfaces: {policy.ProbeSupportedInterface()}");
        using var router = new AudioRouterService();

        var renders = router.GetRenderEndpoints();
        Console.WriteLine($"Detected {renders.Count} render (output) endpoints:");
        foreach (var ep in renders)
        {
            Console.WriteLine(
                $"  [{ep.Category}] {ep.FriendlyName} | State={ep.State} | Default={ep.IsDefaultPlayback} | " +
                $"Muted={ep.IsMuted} | Vol={ep.VolumePercent}% | Enum={ep.EnumeratorName} | FF={ep.FormFactor}");
        }

        var captures = router.GetCaptureEndpoints();
        Console.WriteLine($"Detected {captures.Count} capture (mic) endpoints:");
        foreach (var ep in captures)
        {
            Console.WriteLine(
                $"  [{ep.Category}] {ep.FriendlyName} | State={ep.State} | Default={ep.IsDefaultPlayback} | " +
                $"Muted={ep.IsMuted} | Vol={ep.VolumePercent}% | Enum={ep.EnumeratorName} | FF={ep.FormFactor}");
        }

        var btBats = SystemStatusService.ReadBluetoothBatteries(forceRefresh: true);
        Console.WriteLine($"Detected {btBats.Count} Bluetooth batteries:");
        foreach (var b in btBats)
        {
            Console.WriteLine($"  {b.DeviceName}: {b.Percent}%");
        }

        Console.WriteLine($"Latest YTM History Watch URL: {(MusicAppControllerService.ReadLatestYtMusicHistoryUrl() != null ? "Found (sanitized)" : "None")}");

        using var appRouter = new AppAudioRouterService();
        bool appSupported = appRouter.IsSupported;
        Console.WriteLine($"AppAudioPolicy interface: {appRouter.ActiveInterfaceName} (Supported={appSupported})");
        if (appSupported && renders.Count > 0)
        {
            uint selfPid = (uint)Environment.ProcessId;
            string testEndpointId = renders[0].Id;
            var swd = AppAudioRouterService.FormatSwdDeviceId(testEndpointId, EDataFlow.Render);
            try
            {
                var probe = appRouter.ProbePidRoundTrip(selfPid, testEndpointId);
                Console.WriteLine(
                    $"AppAudioPolicy probe: SetHr=0x{probe.SetHr:X8} | SWD={swd} | Match={probe.Match} | Cleared={probe.Cleared} | ReadBack={probe.ReadBack ?? "<null>"}");
            }
            catch (Exception ex)
            {
                Console.WriteLine($"AppAudioPolicy probe threw: {ex.Message}");
            }
        }

        var apps = appRouter.GetRunningAudioApps();
        Console.WriteLine($"Detected {apps.Count} running audio apps:");
        foreach (var app in apps)
        {
            Console.WriteLine(
                $"  {app.DisplayName} ({app.ProcessName}.exe) | PIDs={app.ProcessIds.Count} | Active={app.IsAudioActive} | RoutedOut={app.RoutedRenderEndpointId ?? "Default"} | RoutedMic={app.RoutedCaptureEndpointId ?? "Default"}");
        }

        using var dispSvc = new DisplayBrightnessService();
        var displays = dispSvc.GetDisplays();
        Console.WriteLine($"Detected {displays.Count} displays for brightness control:");
        foreach (var d in displays)
        {
            string typeTag = d.IsSoftware ? "Soft Dim" : (d.IsInternal ? "Built-in" : "External");
            string status = d.IsSupported ? $"{d.BrightnessPercent}%" : $"Unsupported ({d.UnsupportedReason ?? "unknown"})";
            Console.WriteLine($"  [{typeTag}] {d.Name} ({d.Id}) | {status}");
        }

        var boostPlan = SystemBoostService.InspectBoostCandidates();
        Console.WriteLine(
            $"BoostDryRun: SessionProcs={boostPlan.TotalSessionProcesses} | Protected={boostPlan.ProtectedProcesses} | " +
            $"TrimCandidates={boostPlan.TrimCandidates} | EcoQosCandidates={boostPlan.EcoQosCandidates} | " +
            $"CloseCandidates=[{string.Join(", ", boostPlan.CloseCandidates)}]");

        Console.Out.Flush();
    }
}
