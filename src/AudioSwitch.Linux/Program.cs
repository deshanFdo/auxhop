using System.Reflection;
using Avalonia;
using AudioSwitch.Linux.LinuxCore;

namespace AudioSwitch.Linux;

internal static class Program
{
    private static readonly string AppVersion = ResolveAppVersion();

    [STAThread]
    public static int Main(string[] args)
    {
        if (args.Any(a => a.Equals("--version", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("-v", StringComparison.OrdinalIgnoreCase)))
        {
            Console.WriteLine($"AuxHop Linux v{AppVersion}");
            return 0;
        }

        if (args.Any(a => a.Equals("--help", StringComparison.OrdinalIgnoreCase) ||
                          a.Equals("-h", StringComparison.OrdinalIgnoreCase)))
        {
            PrintUsage();
            return 0;
        }

        if (args.Any(a => a.Equals("--diag", StringComparison.OrdinalIgnoreCase)))
        {
            RunDiagnostics();
            return 0;
        }

        if (args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)))
        {
            LinuxInstallerService.InstallUserLocal(autostart: true);
            Console.WriteLine($"Installed AuxHop to {LinuxInstallerService.UserInstallDir}");
            return 0;
        }

        if (args.Any(a => a.Equals("--uninstall", StringComparison.OrdinalIgnoreCase)))
        {
            LinuxInstallerService.UninstallAll();
            Console.WriteLine("AuxHop uninstalled cleanly.");
            return 0;
        }

        bool isPortable = args.Any(a => a.Equals("--portable", StringComparison.OrdinalIgnoreCase));
        if (!isPortable)
        {
            try
            {
                string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
                if (!string.IsNullOrWhiteSpace(exeDir) && File.Exists(Path.Combine(exeDir, "auxhop.portable")))
                {
                    isPortable = true;
                }
            }
            catch { }
        }

        if (!isPortable && !LinuxInstallerService.VerifyInstalledIntegrity())
        {
            Console.Error.WriteLine("AuxHop integrity check failed: installed binary was modified outside the installer.");
            return 1;
        }

        if (args.Contains("--smoke-test", StringComparer.OrdinalIgnoreCase))
        {
            Console.WriteLine($"AuxHop Linux v{AppVersion} smoke-test ok (portable={isPortable})");
            return 0;
        }

        bool lockSupported = false;
        using var instanceLock = isPortable
            ? null
            : TryAcquireInstanceLock(out lockSupported);
        if (!isPortable && lockSupported && instanceLock == null)
        {
            // Silently ignore duplicate openings when AuxHop is already running.
            return 0;
        }

        BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        return 0;
    }

    private static FileStream? TryAcquireInstanceLock(out bool lockSupported)
    {
        try
        {
            Directory.CreateDirectory(LinuxSettings.ConfigDir);
            string lockPath = Path.Combine(LinuxSettings.ConfigDir, ".instance.lock");
            var fs = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None);
            lockSupported = true;
            return fs;
        }
        catch (IOException)
        {
            lockSupported = true;
            return null;
        }
        catch
        {
            lockSupported = false;
            return null;
        }
    }

    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            .WithInterFont()
            .LogToTrace();

    private static string ResolveAppVersion()
    {
        var v = typeof(Program).Assembly.GetName().Version;
        if (v is { Major: > 0 })
            return $"{v.Major}.{v.Minor}.{Math.Max(0, v.Build)}";
        return "1.8.8";
    }

    private static void PrintUsage()
    {
        Console.WriteLine($"AuxHop Linux v{AppVersion}");
        Console.WriteLine("Usage: auxhop [option]");
        Console.WriteLine("  (no args)    Launch the Dynamic Island UI and tray icon");
        Console.WriteLine("  --portable   Run standalone without writing install entries or lock files");
        Console.WriteLine("  --diag       Print PipeWire/PulseAudio, Bluetooth battery & MPRIS diagnostics");
        Console.WriteLine("  --install    Install user-local binary and desktop/autostart entries");
        Console.WriteLine("  --uninstall  Remove user-local installation cleanly");
        Console.WriteLine("  --version    Show version and exit");
        Console.WriteLine("  --help       Show this help message and exit");
    }

    private static void RunDiagnostics()
    {
        string session = Environment.GetEnvironmentVariable("XDG_SESSION_TYPE") ?? "unknown";
        string disp = Environment.GetEnvironmentVariable("DISPLAY") ?? "unset";
        string wayland = Environment.GetEnvironmentVariable("WAYLAND_DISPLAY") ?? "unset";
        string desktop = Environment.GetEnvironmentVariable("XDG_CURRENT_DESKTOP") ?? "unknown";
        var linuxSettings = LinuxSettings.Load();
        Console.WriteLine($"AuxHop Linux v{AppVersion} | Session={session} | Desktop={desktop} | DISPLAY={disp} | WAYLAND={wayland} | DockAnchor={linuxSettings.DockAnchor}");

        var audio = new PipeWireAudioService();
        var sinks = audio.GetSinks();
        Console.WriteLine($"Detected {sinks.Count} PipeWire/PulseAudio sinks (outputs):");
        foreach (var s in sinks)
        {
            Console.WriteLine($"  [{s.Category}] {s.FriendlyName} ({s.Name}) | Default={s.IsDefault} | Muted={s.IsMuted} | Vol={s.VolumePercent}%");
        }

        var sources = audio.GetSources();
        Console.WriteLine($"Detected {sources.Count} capture sources (mics):");
        foreach (var src in sources)
        {
            Console.WriteLine($"  [{src.Category}] {src.FriendlyName} ({src.Name}) | Default={src.IsDefault} | Muted={src.IsMuted} | Vol={src.VolumePercent}%");
        }

        var bats = LinuxTelemetryService.ReadConnectedBluetoothBatteries(forceRefresh: true);
        Console.WriteLine($"Detected {bats.Count} connected Bluetooth batteries:");
        foreach (var b in bats)
        {
            Console.WriteLine($"  {b.DeviceName}: {b.Percent}%");
        }

        using var mpris = new MprisMediaService();
        var buses = mpris.ListMprisBusNames();
        Console.WriteLine($"Detected {buses.Count} active MPRIS players: {string.Join(", ", buses)}");

        using var dispSvc = new LinuxBrightnessService();
        var displays = dispSvc.GetDisplays();
        Console.WriteLine($"Detected {displays.Count} displays for brightness control:");
        foreach (var d in displays)
        {
            string typeTag = d.IsSoftware ? "Soft Dim" : (d.IsInternal ? "Built-in" : "External");
            string status = d.IsSupported ? $"{d.BrightnessPercent}%" : $"Unsupported ({d.UnsupportedReason ?? "unknown"})";
            Console.WriteLine($"  [{typeTag}] {d.Name} ({d.Id}) | {status}");
        }
    }
}
