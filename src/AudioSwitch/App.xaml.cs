using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Threading;
using System.Windows;
using AudioSwitch.AudioCore;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace AudioSwitch;

public partial class App : System.Windows.Application
{
    private const string MutexName = "AudioSwitch_SingleInstance_Mutex_v2";
    private const string SmokeTestMutexName = "AudioSwitch_SmokeTest_Mutex_v1";
    private const string WakePipeName = "AudioSwitch_WakeWindow_Pipe_v2";

    private Mutex? _instanceMutex;
    private CancellationTokenSource? _wakeCts;

    [DllImport("kernel32.dll")]
    private static extern bool AttachConsole(int dwProcessId);

    protected override async void OnStartup(StartupEventArgs e)
    {
        if (e.Args.Contains("--diag", StringComparer.OrdinalIgnoreCase))
        {
            AttachConsole(-1);
            RunDiagnostics();
            Shutdown(0);
            return;
        }

        if (e.Args.Contains("--uninstall", StringComparer.OrdinalIgnoreCase))
        {
            bool silent = e.Args.Contains("--silent", StringComparer.OrdinalIgnoreCase);
            if (!silent)
            {
                var confirm = System.Windows.MessageBox.Show(
                    "Remove AuxHop, its shortcuts, and Windows startup entry?",
                    "Uninstall AuxHop",
                    MessageBoxButton.YesNo,
                    MessageBoxImage.Question);
                if (confirm != MessageBoxResult.Yes)
                {
                    Shutdown(0);
                    return;
                }
            }

            await InstallerService.UninstallAsync(scheduleDeferredSelfDelete: false);
            if (!silent)
            {
                System.Windows.MessageBox.Show(
                    "AuxHop and all its files have been uninstalled.",
                    "AuxHop",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }
            InstallerService.ScheduleSelfDeleteIfRunningFromInstallDir();
            Shutdown(0);
            return;
        }

        bool isSmokeTest = e.Args.Any(a => a.Equals("--smoke-test", StringComparison.OrdinalIgnoreCase));
        bool isDevBuildRun = isSmokeTest || InstallerService.IsDevOrBuildPath(Environment.ProcessPath);

        bool isUpdatedLaunch = e.Args.Any(a =>
            a.Equals("--updated", StringComparison.OrdinalIgnoreCase)
            || a.Equals("--expand", StringComparison.OrdinalIgnoreCase));

        string? cleanupOldPath = InstallerService.TryExtractCleanupOldPath(e.Args);

        if (e.Args.Contains("--apply-update", StringComparer.OrdinalIgnoreCase))
        {
            try
            {
                await InstallerService.ApplyUpdateAsync(cleanupOldPath, launchWithUpdatedBanner: true);
            }
            catch
            {
                // Never leave the user without a running app if the swap failed.
                try { InstallerService.LaunchInstalledApp("--updated"); } catch { }
            }
            Shutdown(0);
            return;
        }

        if (InstallerService.IsLaunchedAsSetup(e.Args))
        {
            base.OnStartup(e);
            var setupSettings = IslandSettings.Load();
            ThemeManager.Apply(Resources, setupSettings.Theme, setupSettings.Accent);
            var setupWindow = new SetupWindow();
            MainWindow = setupWindow;
            setupWindow.Show();
            return;
        }

        if (!isSmokeTest && !InstallerService.VerifyInstalledBinaryIntegrity())
        {
            var res = System.Windows.MessageBox.Show(
                "AuxHop detected that its installed binary was modified outside the installer (SHA-256 / DPAPI seal mismatch).\n\n" +
                "Continue launching anyway?",
                "AuxHop: File Integrity Warning",
                MessageBoxButton.YesNo,
                MessageBoxImage.Warning);
            if (res != MessageBoxResult.Yes)
            {
                Shutdown(1);
                return;
            }
        }

        Version currentVersion = UpdateService.CurrentVersion;
        if (!isDevBuildRun && InstallerService.NormalizeStandaloneExecutableNameIfLegacy(e.Args))
        {
            Shutdown(0);
            return;
        }
        bool hadInstalledEditionBeforeCleanup = !isDevBuildRun && InstallerService.HasAnyInstalledEdition();
        Version? preCleanupInstalledVer = hadInstalledEditionBeforeCleanup ? InstallerService.GetInstalledVersion() : null;
        string activeMutexName = isSmokeTest ? SmokeTestMutexName : MutexName;
        bool createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
        if (!createdNew && (isUpdatedLaunch || !string.IsNullOrWhiteSpace(cleanupOldPath)))
        {
            for (int attempt = 0; attempt < 15 && !createdNew; attempt++)
            {
                await Task.Delay(100);
                createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
            }
        }

        if (!createdNew)
        {
            if (isDevBuildRun)
            {
                // Never kill or delete a user's active AuxHop binary when running from a build/dist folder.
                Shutdown(0);
                return;
            }

            var (otherMaxVer, otherPaths) = InstallerService.GetOtherRunningInstances();
            if ((!InstallerService.IsRunningFromInstallDir() || isUpdatedLaunch)
                && otherMaxVer != null
                && (otherMaxVer < currentVersion || (isUpdatedLaunch && otherMaxVer <= currentVersion)))
            {
                // A newer AuxHop version was downloaded/launched while an older version is still running:
                // stop the older process, delete its binary, and take over cleanly.
                await InstallerService.StopOlderInstancesAsync();
                foreach (string oldPath in otherPaths)
                {
                    InstallerService.CleanupSupersededBinaries(currentVersion, oldPath);
                }

                createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                if (!createdNew)
                {
                    for (int attempt = 0; attempt < 10 && !createdNew; attempt++)
                    {
                        await Task.Delay(100);
                        createdNew = TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                    }
                    if (!createdNew)
                    {
                        Shutdown(0);
                        return;
                    }
                }
            }
            else
            {
                if (!isDevBuildRun && !InstallerService.IsRunningFromInstallDir())
                {
                    InstallerService.EnsureDefaultShortcuts(createStartMenu: true, createDesktop: true);
                    InstallerService.RepointShortcutsIfTargetMatches(Environment.ProcessPath, InstallerService.DefaultExePath);
                }

                try
                {
                    using var client = new NamedPipeClientStream(".", WakePipeName, PipeDirection.Out);
                    client.Connect(400);
                }
                catch
                {
                    // Ignore if existing instance is closing
                }

                if (!string.IsNullOrWhiteSpace(cleanupOldPath))
                {
                    await Task.Delay(400);
                    InstallerService.CleanupSupersededBinaries(currentVersion, cleanupOldPath, includeDefaultUserDirs: false);
                }

                Shutdown(0);
                return;
            }
        }

        // If launched from outside the managed install directory (e.g., Downloads), automatically install/upgrade
        // into LocalAppData, create Desktop & Start Menu shortcuts, and launch the installed copy directly.
        if (!isDevBuildRun && !InstallerService.IsRunningFromInstallDir())
        {
            bool installedExists = hadInstalledEditionBeforeCleanup || InstallerService.HasAnyInstalledEdition();
            Version? installedVer = installedExists ? (preCleanupInstalledVer ?? InstallerService.GetInstalledVersion()) : null;

            if (!installedExists || installedVer == null)
            {
                ReleaseInstanceMutexForHandoff();
                try
                {
                    await InstallerService.InstallAsync(
                        new InstallOptions(
                            CreateStartMenuShortcut: true,
                            CreateDesktopShortcut: true,
                            LaunchOnStartup: true,
                            LaunchAfterInstall: true));
                    InstallerService.RepointShortcutsIfTargetMatches(Environment.ProcessPath, InstallerService.DefaultExePath);
                    InstallerService.LaunchInstalledApp("--expand");
                    Shutdown(0);
                    return;
                }
                catch
                {
                    TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                }
            }
            else if (installedVer < currentVersion)
            {
                ReleaseInstanceMutexForHandoff();
                try
                {
                    await InstallerService.ApplyUpdateAsync(Environment.ProcessPath, launchWithUpdatedBanner: true);
                    Shutdown(0);
                    return;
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
                    Shutdown(0);
                    return;
                }
                catch
                {
                    TryAcquireInstanceMutex(activeMutexName, out _instanceMutex);
                }
            }
        }

        // Background cleanup of previous standalone executables, staging cache, and older Downloads copies (never in dev/smoke builds)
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

        base.OnStartup(e);

        var initialSettings = IslandSettings.Load();
        ThemeManager.Apply(Resources, initialSettings.Theme, initialSettings.Accent);

        var window = new MainWindow(expandOnLaunch: isUpdatedLaunch);
        MainWindow = window;
        window.Show();

        if (!isSmokeTest)
        {
            StartWakeListener(window);
        }
    }

    internal void ReleaseInstanceMutexForHandoff()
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

    private void StartWakeListener(MainWindow window)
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

                    _ = Dispatcher.BeginInvoke(() =>
                    {
                        if (window.WindowState == WindowState.Minimized)
                        {
                            window.WindowState = WindowState.Normal;
                        }
                        window.Show();
                        window.Activate();
                        window.ExpandIslandFromWake();
                    });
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

        var btBats = SystemStatusService.ReadBluetoothBatteries();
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

        Console.Out.Flush();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        _wakeCts?.Cancel();
        _wakeCts?.Dispose();
        try { _instanceMutex?.ReleaseMutex(); } catch { }
        _instanceMutex?.Dispose();
        base.OnExit(e);
    }
}
