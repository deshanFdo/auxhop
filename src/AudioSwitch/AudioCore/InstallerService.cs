using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Runtime.InteropServices.ComTypes;
using System.Security.Cryptography;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;

namespace AudioSwitch.AudioCore;

internal sealed record InstallOptions(
    bool CreateStartMenuShortcut,
    bool CreateDesktopShortcut,
    bool LaunchOnStartup,
    bool LaunchAfterInstall);

internal static class InstallerService
{
    public const string AppDisplayName = "AuxHop";
    public const string AppVersion = "1.9.2";
    public const string PublisherName = "AuxHop Labs";
    public const string RepoUrl = "https://github.com/deshanFdo/auxhop";

    private static readonly byte[] InstallSealEntropy =
        Encoding.UTF8.GetBytes("AudioSwitch::InstallSeal::v1");

    private const string UninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AuxHop";
    private const string WaveDockUninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\WaveDock";
    private const string LegacyUninstallRegKey = @"Software\Microsoft\Windows\CurrentVersion\Uninstall\AudioSwitch";
    private const string RunRegKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string RunValueName = "AuxHop";
    private const string WaveDockRunValueName = "WaveDock";
    private const string LegacyRunValueName = "AudioSwitch";

    public static string DefaultInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AuxHop");

    public static string SettingsDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AuxHop");

    private static string WaveDockInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "WaveDock");

    private static string WaveDockSettingsDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "WaveDock");

    private static string LegacyInstallDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Programs", "AudioSwitch");

    private static string LegacySettingsDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "AudioSwitch");

    public static string InstallSealPath => Path.Combine(SettingsDataDir, "install.sig");

    public static string DefaultExePath => Path.Combine(DefaultInstallDir, "AuxHop.exe");

    private static string WaveDockExePath => Path.Combine(WaveDockInstallDir, "WaveDock.exe");

    private static string LegacyExePath => Path.Combine(LegacyInstallDir, "AudioSwitch.exe");

    public static string StartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "AuxHop.lnk");

    public static string DesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "AuxHop.lnk");

    private static string WaveDockStartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "WaveDock.lnk");

    private static string WaveDockDesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "WaveDock.lnk");

    private static string LegacyStartMenuShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs", "Audio Switch.lnk");

    private static string LegacyDesktopShortcutPath =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory), "Audio Switch.lnk");

    public static bool IsAlreadyInstalled() => File.Exists(DefaultExePath);

    public static bool HasAnyInstalledEdition() =>
        IsAlreadyInstalled() || File.Exists(WaveDockExePath) || File.Exists(LegacyExePath);

    public static Version? GetInstalledVersion()
    {
        Version? best = null;
        foreach (string candidate in new[] { DefaultExePath, WaveDockExePath, LegacyExePath })
        {
            Version? ver = GetExecutableVersion(candidate);
            if (ver != null && (best == null || ver > best))
            {
                best = ver;
            }
        }
        return best;
    }

    public static bool IsPortableMode(string[]? args = null)
    {
        if (args != null && args.Any(a => a.Equals("--portable", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        try
        {
            string? exeDir = Path.GetDirectoryName(Environment.ProcessPath);
            if (!string.IsNullOrWhiteSpace(exeDir) && File.Exists(Path.Combine(exeDir, "auxhop.portable")))
            {
                return true;
            }
        }
        catch { }

        return false;
    }

    public static bool IsLaunchedAsSetup(string[] args)
    {
        if (args.Any(a => a.Equals("--install", StringComparison.OrdinalIgnoreCase)
                       || a.Equals("--setup", StringComparison.OrdinalIgnoreCase)))
        {
            return true;
        }

        string? procPath = Environment.ProcessPath;
        if (!string.IsNullOrWhiteSpace(procPath))
        {
            string fileName = Path.GetFileNameWithoutExtension(procPath);
            if (fileName.Contains("Setup", StringComparison.OrdinalIgnoreCase)
                || fileName.Contains("Installer", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    public static async Task InstallAsync(InstallOptions options, IProgress<(int Percent, string Step)>? progress = null)
    {
        string sourceExe = Environment.ProcessPath
            ?? throw new InvalidOperationException("Cannot locate running executable path.");

        progress?.Report((15, "Stopping any running AuxHop instance..."));
        await StopOtherAudioSwitchInstancesAsync().ConfigureAwait(false);

        progress?.Report((35, "Copying application to LocalAppData..."));
        Directory.CreateDirectory(DefaultInstallDir);

        string targetExe = DefaultExePath;
        if (!string.Equals(Path.GetFullPath(sourceExe), Path.GetFullPath(targetExe), StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                ClearReadOnly(targetExe);
                for (int attempt = 0; attempt < 10; attempt++)
                {
                    try
                    {
                        File.Copy(sourceExe, targetExe, overwrite: true);
                        return;
                    }
                    catch (IOException) when (attempt < 9)
                    {
                        Thread.Sleep(250);
                    }
                }
                File.Copy(sourceExe, targetExe, overwrite: true);
            }).ConfigureAwait(false);
        }

        SealInstalledBinary(targetExe);
        CleanupSupersededBinaries(
            Version.TryParse(AppVersion, out var curVer) ? curVer : new Version(0, 0, 0),
            additionalScanDirs: null);

        progress?.Report((65, "Creating shortcuts..."));
        foreach (string oldShortcut in new[] { WaveDockStartMenuShortcutPath, WaveDockDesktopShortcutPath, LegacyStartMenuShortcutPath, LegacyDesktopShortcutPath })
        {
            try { if (File.Exists(oldShortcut)) File.Delete(oldShortcut); } catch { }
        }
        if (options.CreateStartMenuShortcut)
        {
            CreateShortcut(StartMenuShortcutPath, targetExe, DefaultInstallDir, "AuxHop Dynamic Island Audio Switcher");
        }
        else if (File.Exists(StartMenuShortcutPath))
        {
            File.Delete(StartMenuShortcutPath);
        }

        if (options.CreateDesktopShortcut)
        {
            CreateShortcut(DesktopShortcutPath, targetExe, DefaultInstallDir, "AuxHop Dynamic Island Audio Switcher");
        }
        else if (File.Exists(DesktopShortcutPath))
        {
            File.Delete(DesktopShortcutPath);
        }

        progress?.Report((82, "Registering Windows Apps & Startup..."));
        long sizeKb = Math.Max(1024, new FileInfo(targetExe).Length / 1024);
        using (var uninstallKey = Registry.CurrentUser.CreateSubKey(UninstallRegKey))
        {
            uninstallKey.SetValue("DisplayName", AppDisplayName);
            uninstallKey.SetValue("DisplayVersion", AppVersion);
            uninstallKey.SetValue("Publisher", PublisherName);
            uninstallKey.SetValue("DisplayIcon", targetExe);
            uninstallKey.SetValue("InstallLocation", DefaultInstallDir);
            uninstallKey.SetValue("UninstallString", $"\"{targetExe}\" --uninstall");
            uninstallKey.SetValue("QuietUninstallString", $"\"{targetExe}\" --uninstall --silent");
            uninstallKey.SetValue("URLInfoAbout", RepoUrl);
            uninstallKey.SetValue("NoModify", 1, RegistryValueKind.DWord);
            uninstallKey.SetValue("NoRepair", 1, RegistryValueKind.DWord);
            uninstallKey.SetValue("EstimatedSize", (int)Math.Min(int.MaxValue, sizeKb), RegistryValueKind.DWord);
        }

        using (var runKey = Registry.CurrentUser.CreateSubKey(RunRegKey))
        {
            runKey.DeleteValue(WaveDockRunValueName, throwOnMissingValue: false);
            runKey.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
            if (options.LaunchOnStartup)
            {
                runKey.SetValue(RunValueName, $"\"{targetExe}\"");
            }
            else
            {
                runKey.DeleteValue(RunValueName, throwOnMissingValue: false);
            }
        }
        try { Registry.CurrentUser.DeleteSubKeyTree(WaveDockUninstallRegKey, throwOnMissingSubKey: false); } catch { }
        try { Registry.CurrentUser.DeleteSubKeyTree(LegacyUninstallRegKey, throwOnMissingSubKey: false); } catch { }

        progress?.Report((100, "Installation complete!"));
    }

    public static async Task UninstallAsync(bool scheduleDeferredSelfDelete = true)
    {
        await StopOtherAudioSwitchInstancesAsync().ConfigureAwait(false);

        foreach (string shortcut in new[] { StartMenuShortcutPath, DesktopShortcutPath, WaveDockStartMenuShortcutPath, WaveDockDesktopShortcutPath, LegacyStartMenuShortcutPath, LegacyDesktopShortcutPath })
        {
            try { if (File.Exists(shortcut)) File.Delete(shortcut); } catch { }
        }

        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegKey, writable: true);
            runKey?.DeleteValue(RunValueName, throwOnMissingValue: false);
            runKey?.DeleteValue(WaveDockRunValueName, throwOnMissingValue: false);
            runKey?.DeleteValue(LegacyRunValueName, throwOnMissingValue: false);
        }
        catch { }

        try
        {
            Registry.CurrentUser.DeleteSubKeyTree(UninstallRegKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(WaveDockUninstallRegKey, throwOnMissingSubKey: false);
            Registry.CurrentUser.DeleteSubKeyTree(LegacyUninstallRegKey, throwOnMissingSubKey: false);
        }
        catch { }

        foreach (string legacyDir in new[] { WaveDockSettingsDataDir, WaveDockInstallDir, LegacySettingsDataDir, LegacyInstallDir })
        {
            try
            {
                if (Directory.Exists(legacyDir))
                {
                    ClearReadOnlyRecursive(legacyDir);
                    Directory.Delete(legacyDir, recursive: true);
                }
            }
            catch { }
        }

        // Remove saved settings folder (%LocalAppData%\AudioSwitch)
        try
        {
            if (Directory.Exists(SettingsDataDir))
            {
                ClearReadOnlyRecursive(SettingsDataDir);
                Directory.Delete(SettingsDataDir, recursive: true);
            }
        }
        catch { }

        string installDir = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\');
        ClearReadOnlyRecursive(installDir);
        if (IsRunningFromInstallDir())
        {
            // Release CWD handle immediately so cmd.exe rmdir can delete the directory cleanly after exit
            try { Environment.CurrentDirectory = Path.GetTempPath(); } catch { }

            // Delete any extra files inside installDir right away
            DeleteNonLockedFilesInDirectory(installDir);

            if (scheduleDeferredSelfDelete)
            {
                ScheduleSelfDeleteIfRunningFromInstallDir();
            }
        }
        else if (Directory.Exists(installDir))
        {
            for (int attempt = 0; attempt < 8; attempt++)
            {
                try
                {
                    Directory.Delete(installDir, recursive: true);
                    break;
                }
                catch (IOException) when (attempt < 7)
                {
                    await Task.Delay(250).ConfigureAwait(false);
                }
                catch
                {
                    break;
                }
            }
            CleanupSingleFileExtractionCache();
        }
    }

    public static bool IsRunningFromInstallDir()
    {
        string installDir = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\') + Path.DirectorySeparatorChar;
        string? curExe = Environment.ProcessPath;
        return !string.IsNullOrWhiteSpace(curExe)
            && Path.GetFullPath(curExe).StartsWith(installDir, StringComparison.OrdinalIgnoreCase);
    }

    public static void ScheduleSelfDeleteIfRunningFromInstallDir()
    {
        if (!IsRunningFromInstallDir()) return;

        string installDir = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\');
        string settingsDir = Path.GetFullPath(SettingsDataDir).TrimEnd('\\');
        string bundleCache = Path.Combine(Path.GetTempPath(), ".net", "AuxHop").TrimEnd('\\');

        static bool IsSafeCmdPath(string p) =>
            !string.IsNullOrWhiteSpace(p)
            && p.IndexOfAny(['"', '&', '|', '>', '<', '^', '%', '\r', '\n']) < 0;

        if (!IsSafeCmdPath(installDir) || !IsSafeCmdPath(settingsDir) || !IsSafeCmdPath(bundleCache))
        {
            return;
        }

        string batchPath = Path.Combine(Path.GetTempPath(), $"audioswitch_cleanup_{Guid.NewGuid():N}.cmd");
        try { Environment.CurrentDirectory = Path.GetTempPath(); } catch { }

        string script = string.Join("\r\n",
        [
            "@echo off",
            "for /L %%i in (1,1,25) do (",
            $"  if exist \"{settingsDir}\" (attrib -r -s -h \"{settingsDir}\\*.*\" /s /d >nul 2>&1 & rmdir /s /q \"{settingsDir}\" >nul 2>&1)",
            $"  if exist \"{installDir}\" (attrib -r -s -h \"{installDir}\\*.*\" /s /d >nul 2>&1 & rmdir /s /q \"{installDir}\" >nul 2>&1)",
            $"  if not exist \"{installDir}\" if not exist \"{settingsDir}\" goto :done",
            "  ping -n 2 127.0.0.1 >nul",
            ")",
            ":done",
            "ping -n 2 127.0.0.1 >nul",
            $"if exist \"{bundleCache}\" rmdir /s /q \"{bundleCache}\" >nul 2>&1",
            "del /f /q \"%~f0\" >nul 2>&1"
        ]);
        File.WriteAllText(batchPath, script, Encoding.ASCII);

        Process.Start(new ProcessStartInfo
        {
            FileName = "cmd.exe",
            Arguments = $"/c \"\"{batchPath}\"\"",
            WorkingDirectory = Path.GetTempPath(),
            WindowStyle = ProcessWindowStyle.Hidden,
            CreateNoWindow = true,
            UseShellExecute = false
        });
    }

    private static void DeleteNonLockedFilesInDirectory(string dir)
    {
        if (!Directory.Exists(dir)) return;
        string? selfExe = Environment.ProcessPath != null ? Path.GetFullPath(Environment.ProcessPath) : null;
        try
        {
            foreach (string file in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                if (selfExe != null && string.Equals(Path.GetFullPath(file), selfExe, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                try { File.Delete(file); } catch { }
            }
        }
        catch { }
    }

    private static void CleanupSingleFileExtractionCache()
    {
        foreach (string name in new[] { "AuxHop", "WaveDock", "AudioSwitch" })
        {
            try
            {
                string bundleCache = Path.Combine(Path.GetTempPath(), ".net", name);
                if (Directory.Exists(bundleCache))
                {
                    Directory.Delete(bundleCache, recursive: true);
                }
            }
            catch { }
        }
    }

    /// <summary>
    /// Seals the installed executable SHA-256 under Windows DPAPI and sets ReadOnly attributes
    /// so external edits after installation are blocked or detected at launch.
    /// </summary>
    public static void SealInstalledBinary(string exePath)
    {
        try
        {
            if (!File.Exists(exePath)) return;
            string payload = ComputeBinaryDigestPayload(exePath);
            byte[]? sealedBytes = IslandSettings.ProtectWithEntropy(
                Encoding.UTF8.GetBytes(payload), InstallSealEntropy);

            if (sealedBytes != null)
            {
                Directory.CreateDirectory(SettingsDataDir);
                ClearReadOnly(InstallSealPath);
                File.WriteAllBytes(InstallSealPath, sealedBytes);
                SetReadOnly(InstallSealPath);
            }

            SetReadOnly(exePath);
        }
        catch { }
    }

    public static bool VerifyInstalledBinaryIntegrity()
    {
        if (!IsRunningFromInstallDir()) return true;
        if (!File.Exists(InstallSealPath)) return true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return true;

            byte[] sealedBytes = File.ReadAllBytes(InstallSealPath);
            byte[]? plain = IslandSettings.UnprotectWithEntropy(sealedBytes, InstallSealEntropy);
            if (plain == null) return false;

            string expected = Encoding.UTF8.GetString(plain);
            string actual = ComputeBinaryDigestPayload(exePath);
            return string.Equals(expected, actual, StringComparison.Ordinal);
        }
        catch
        {
            return false;
        }
    }

    private static string ComputeBinaryDigestPayload(string path)
    {
        using var fs = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite);
        byte[] hash = SHA256.HashData(fs);
        return $"{Convert.ToHexString(hash)}|{fs.Length}";
    }

    private static void ClearReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            if ((attrs & FileAttributes.ReadOnly) != 0)
            {
                File.SetAttributes(path, attrs & ~FileAttributes.ReadOnly);
            }
        }
        catch { }
    }

    private static void SetReadOnly(string path)
    {
        try
        {
            if (!File.Exists(path)) return;
            var attrs = File.GetAttributes(path);
            File.SetAttributes(path, attrs | FileAttributes.ReadOnly);
        }
        catch { }
    }

    private static void ClearReadOnlyRecursive(string dir)
    {
        try
        {
            if (!Directory.Exists(dir)) return;
            foreach (string f in Directory.EnumerateFiles(dir, "*", SearchOption.AllDirectories))
            {
                ClearReadOnly(f);
            }
        }
        catch { }
    }

    public static void LaunchInstalledApp(string? arguments = null)
    {
        if (!File.Exists(DefaultExePath)) return;
        Process.Start(new ProcessStartInfo
        {
            FileName = DefaultExePath,
            Arguments = arguments ?? string.Empty,
            WorkingDirectory = DefaultInstallDir,
            UseShellExecute = true
        });
    }

    internal static void EnsureDefaultShortcuts(bool createStartMenu = true, bool createDesktop = true)
    {
        if (!File.Exists(DefaultExePath)) return;
        if (createStartMenu && !File.Exists(StartMenuShortcutPath))
        {
            try
            {
                CreateShortcut(StartMenuShortcutPath, DefaultExePath, DefaultInstallDir, "AuxHop Dynamic Island Audio Switcher");
            }
            catch { }
        }
        if (createDesktop && !File.Exists(DesktopShortcutPath))
        {
            try
            {
                CreateShortcut(DesktopShortcutPath, DefaultExePath, DefaultInstallDir, "AuxHop Dynamic Island Audio Switcher");
            }
            catch { }
        }
    }

    /// <summary>
    /// Silent in-place upgrade used by the in-app updater: keeps the user's existing shortcut/startup choices and
    /// settings, replaces the installed binary with the (already SHA-256 verified) running exe, removes superseded
    /// older binaries, then relaunches.
    /// </summary>
    public static async Task ApplyUpdateAsync(string? previousExePath = null, bool launchWithUpdatedBanner = true)
    {
        bool startMenu = File.Exists(StartMenuShortcutPath)
                      || File.Exists(WaveDockStartMenuShortcutPath)
                      || File.Exists(LegacyStartMenuShortcutPath);
        bool desktop = File.Exists(DesktopShortcutPath)
                    || File.Exists(WaveDockDesktopShortcutPath)
                    || File.Exists(LegacyDesktopShortcutPath);
        if (!startMenu && !desktop)
        {
            startMenu = true;
            desktop = true;
        }
        bool startup = false;
        try
        {
            using var runKey = Registry.CurrentUser.OpenSubKey(RunRegKey);
            if (runKey != null)
            {
                startup = runKey.GetValue(RunValueName) != null
                       || runKey.GetValue(WaveDockRunValueName) != null
                       || runKey.GetValue(LegacyRunValueName) != null;
            }
        }
        catch
        {
            startup = false;
        }

        await InstallAsync(new InstallOptions(startMenu, desktop, startup, LaunchAfterInstall: true)).ConfigureAwait(false);
        Version curVer = Version.TryParse(AppVersion, out var parsed) ? parsed : new Version(0, 0, 0);
        RepointShortcutsIfTargetMatches(previousExePath, DefaultExePath);
        CleanupSupersededBinaries(curVer, previousExePath);
        LaunchInstalledApp(launchWithUpdatedBanner ? "--updated" : null);
        ScheduleStagedUpdateCleanup();
    }

    private static readonly Regex VersionedExeRegex = new(
        @"^(?:AuxHop|WaveDock|AudioSwitch)-(\d+\.\d+\.\d+(?:\.\d+)?)(?:\s*\(\d+\))?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LegacyWaveDockExeRegex = new(
        @"^WaveDock(?:-\d+\.\d+\.\d+(?:\.\d+)?)?(?:\s*\(\d+\))?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static readonly Regex LegacyAudioSwitchExeRegex = new(
        @"^AudioSwitch(?:-\d+\.\d+\.\d+(?:\.\d+)?)?(?:\s*\(\d+\))?\.exe$",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    private static bool IsLegacyBrandedExecutable(string fileName) =>
        LegacyWaveDockExeRegex.IsMatch(fileName) || LegacyAudioSwitchExeRegex.IsMatch(fileName);

    /// <summary>
    /// If a standalone copy outside the managed install/build directories is still named
    /// WaveDock*.exe or AudioSwitch*.exe, copies it to AuxHop-&lt;AppVersion&gt;.exe beside itself,
    /// launches the normalized executable with --cleanup-old, and lets the legacy process exit.
    /// </summary>
    internal static bool NormalizeStandaloneExecutableNameIfLegacy(string[] args)
    {
        try
        {
            string? selfExe = Environment.ProcessPath != null ? Path.GetFullPath(Environment.ProcessPath) : null;
            if (string.IsNullOrWhiteSpace(selfExe) || !File.Exists(selfExe)) return false;
            if (IsRunningFromInstallDir() || IsDevOrBuildPath(selfExe)) return false;

            string fileName = Path.GetFileName(selfExe);
            if (!IsLegacyBrandedExecutable(fileName)) return false;

            string? dir = Path.GetDirectoryName(selfExe);
            if (string.IsNullOrWhiteSpace(dir)) return false;

            string targetPath = Path.GetFullPath(Path.Combine(dir, $"AuxHop-{AppVersion}.exe"));
            if (string.Equals(selfExe, targetPath, StringComparison.OrdinalIgnoreCase)) return false;

            try
            {
                File.Copy(selfExe, targetPath, overwrite: true);
            }
            catch (IOException) when (File.Exists(targetPath) && FilesHaveIdenticalSha256(selfExe, targetPath))
            {
                // AuxHop-<AppVersion>.exe is already present (possibly running); hand off and delete self.
            }
            catch
            {
                return false;
            }

            var psi = new ProcessStartInfo
            {
                FileName = targetPath,
                UseShellExecute = false,
                WorkingDirectory = dir
            };

            for (int i = 0; i < args.Length; i++)
            {
                string arg = args[i];
                if (arg.Equals("--cleanup-old", StringComparison.OrdinalIgnoreCase))
                {
                    if (i + 1 < args.Length) i++;
                    continue;
                }
                if (arg.StartsWith("--cleanup-old=", StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }
                psi.ArgumentList.Add(arg);
            }
            psi.ArgumentList.Add("--cleanup-old");
            psi.ArgumentList.Add(selfExe);

            Process? child = Process.Start(psi);
            return child != null;
        }
        catch
        {
            return false;
        }
    }

    private static bool FilesHaveIdenticalSha256(string leftPath, string rightPath)
    {
        try
        {
            using var s1 = File.OpenRead(leftPath);
            using var s2 = File.OpenRead(rightPath);
            byte[] h1 = SHA256.HashData(s1);
            byte[] h2 = SHA256.HashData(s2);
            return CryptographicOperations.FixedTimeEquals(h1, h2);
        }
        catch
        {
            return false;
        }
    }

    internal static string? TryExtractCleanupOldPath(string[] args)
    {
        for (int i = 0; i < args.Length; i++)
        {
            string a = args[i];
            if (a.Equals("--cleanup-old", StringComparison.OrdinalIgnoreCase) && i + 1 < args.Length)
            {
                return args[i + 1];
            }
            const string prefix = "--cleanup-old=";
            if (a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return a[prefix.Length..].Trim('"');
            }
        }
        return null;
    }

    internal static bool TryParseInstallerFileVersion(string? fileName, out Version version)
    {
        version = new Version(0, 0, 0);
        if (string.IsNullOrWhiteSpace(fileName)) return false;

        var m = VersionedExeRegex.Match(Path.GetFileName(fileName.Trim()));
        return m.Success && Version.TryParse(m.Groups[1].Value, out version!);
    }

    internal static bool IsDevOrBuildPath(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        string normalized = path.Replace('/', '\\');
        string[] protectedSegments = ["\\src\\", "\\bin\\", "\\obj\\", "\\dist\\", "\\dist-linux\\", "\\artifacts\\", "\\.git\\"];
        foreach (string seg in protectedSegments)
        {
            if (normalized.Contains(seg, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    internal static Version? GetExecutableVersion(string exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath) || !File.Exists(exePath)) return null;

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            string? raw = !string.IsNullOrWhiteSpace(info.ProductVersion) ? info.ProductVersion : info.FileVersion;
            if (!string.IsNullOrWhiteSpace(raw))
            {
                int plusIdx = raw.IndexOf('+');
                if (plusIdx > 0) raw = raw[..plusIdx];
                if (Version.TryParse(raw.Trim(), out var parsed) && (parsed.Major > 0 || parsed.Minor > 0 || parsed.Build > 0))
                {
                    return parsed;
                }
            }
        }
        catch { }

        return TryParseInstallerFileVersion(Path.GetFileName(exePath), out var fromName) ? fromName : null;
    }

    internal static bool IsKnownAuxHopProcessName(string? processName)
    {
        if (string.IsNullOrWhiteSpace(processName)) return false;
        return processName.Equals("AuxHop", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("AuxHop-", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("WaveDock", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("WaveDock-", StringComparison.OrdinalIgnoreCase)
            || processName.Equals("AudioSwitch", StringComparison.OrdinalIgnoreCase)
            || processName.StartsWith("AudioSwitch-", StringComparison.OrdinalIgnoreCase);
    }

    internal static (Version? MaxVersion, List<string> ExePaths) GetOtherRunningInstances()
    {
        int myPid = Environment.ProcessId;
        string installDirPrefix = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\') + Path.DirectorySeparatorChar;
        Version? maxVer = null;
        var paths = new List<string>();

        foreach (var proc in Process.GetProcesses())
        {
            try
            {
                if (proc.Id == myPid) continue;

                bool isKnownInstance = IsKnownAuxHopProcessName(proc.ProcessName);

                string? path = null;
                try { path = proc.MainModule?.FileName; } catch { }

                if (!isKnownInstance && !string.IsNullOrWhiteSpace(path))
                {
                    isKnownInstance = Path.GetFullPath(path).StartsWith(installDirPrefix, StringComparison.OrdinalIgnoreCase);
                }

                if (!isKnownInstance) continue;

                Version? ver = null;
                if (!string.IsNullOrWhiteSpace(path))
                {
                    paths.Add(path);
                    ver = GetExecutableVersion(path);
                }
                else if (TryParseInstallerFileVersion(proc.ProcessName + ".exe", out var parsedFromProc))
                {
                    ver = parsedFromProc;
                }

                if (ver != null && (maxVer == null || ver > maxVer))
                {
                    maxVer = ver;
                }
            }
            catch { }
            finally
            {
                proc.Dispose();
            }
        }

        return (maxVer, paths);
    }

    internal static int CleanupSupersededBinaries(
        Version currentVersion,
        string? explicitPreviousExe = null,
        IEnumerable<string>? additionalScanDirs = null,
        bool includeDefaultUserDirs = true,
        string? protectedInstallExe = null)
    {
        int deleted = 0;
        string? selfExe = Environment.ProcessPath != null ? Path.GetFullPath(Environment.ProcessPath) : null;
        if (IsDevOrBuildPath(selfExe)) return 0;
        string managedInstallExe = Path.GetFullPath(protectedInstallExe ?? DefaultExePath);

        // 1. Delete explicit previous running executable if passed via --cleanup-old and safe
        if (!string.IsNullOrWhiteSpace(explicitPreviousExe))
        {
            TryDeleteIfSuperseded(explicitPreviousExe, currentVersion, selfExe, managedInstallExe, allowUnversionedIfLegacyOrExplicit: true, ref deleted);
        }

        if (includeDefaultUserDirs)
        {
            // 2. Clean %TEMP%\AuxHop-Update and %TEMP%\WaveDock-Update staging artifacts (leave self if currently executing from there)
            foreach (string stagingName in new[] { "AuxHop-Update", "WaveDock-Update" })
            {
                try
                {
                    string stagingDir = Path.GetFullPath(Path.Combine(Path.GetTempPath(), stagingName));
                    if (Directory.Exists(stagingDir))
                    {
                        foreach (string file in Directory.EnumerateFiles(stagingDir, "*", SearchOption.TopDirectoryOnly))
                        {
                            if (selfExe != null && string.Equals(Path.GetFullPath(file), selfExe, StringComparison.OrdinalIgnoreCase))
                            {
                                continue;
                            }
                            if (TryDeleteFileWithRetries(file, attempts: 6)) deleted++;
                        }
                        if (!Directory.EnumerateFileSystemEntries(stagingDir).Any())
                        {
                            try { Directory.Delete(stagingDir, recursive: false); } catch { }
                        }
                    }
                }
                catch { }
            }

            // 3. Remove legacy WaveDock and AudioSwitch install dirs if still present
            foreach (string oldDir in new[] { WaveDockInstallDir, LegacyInstallDir })
            {
                try
                {
                    if (Directory.Exists(oldDir))
                    {
                        ClearReadOnlyRecursive(oldDir);
                        Directory.Delete(oldDir, recursive: true);
                    }
                }
                catch { }
            }
        }

        // 4. Sweep Downloads & standalone folder (plus any caller-specified scan dirs) for strictly older releases
        var scanDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        if (additionalScanDirs != null)
        {
            foreach (string d in additionalScanDirs)
            {
                if (!string.IsNullOrWhiteSpace(d)) scanDirs.Add(Path.GetFullPath(d));
            }
        }

        if (includeDefaultUserDirs)
        {
            string? downloads = GetDownloadsDirectory();
            if (!string.IsNullOrWhiteSpace(downloads)) scanDirs.Add(Path.GetFullPath(downloads));

            string? selfDir = !string.IsNullOrWhiteSpace(selfExe) ? Path.GetDirectoryName(selfExe) : null;
            if (!string.IsNullOrWhiteSpace(selfDir)
                && !string.Equals(Path.GetFullPath(selfDir).TrimEnd('\\'), Path.GetFullPath(DefaultInstallDir).TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)
                && !IsDevOrBuildPath(selfDir + Path.DirectorySeparatorChar))
            {
                scanDirs.Add(Path.GetFullPath(selfDir));
            }
        }

        foreach (string dir in scanDirs)
        {
            if (!Directory.Exists(dir) || IsDevOrBuildPath(dir + Path.DirectorySeparatorChar)) continue;

            try
            {
                foreach (string file in Directory.EnumerateFiles(dir, "*.exe", SearchOption.TopDirectoryOnly))
                {
                    TryDeleteIfSuperseded(file, currentVersion, selfExe, managedInstallExe, allowUnversionedIfLegacyOrExplicit: false, ref deleted);
                }
            }
            catch { }
        }

        return deleted;
    }

    private static void TryDeleteIfSuperseded(
        string candidatePath,
        Version currentVersion,
        string? selfExe,
        string managedInstallExe,
        bool allowUnversionedIfLegacyOrExplicit,
        ref int deletedCount)
    {
        try
        {
            string full = Path.GetFullPath(candidatePath);
            if (!File.Exists(full)) return;
            if (selfExe != null && string.Equals(full, selfExe, StringComparison.OrdinalIgnoreCase)) return;
            // Managed install binary is upgraded atomically by InstallAsync/ApplyUpdateAsync, never deleted prematurely.
            if (string.Equals(full, managedInstallExe, StringComparison.OrdinalIgnoreCase)) return;
            if (IsDevOrBuildPath(full)) return;

            string fileName = Path.GetFileName(full);
            bool isLegacyBranded = IsLegacyBrandedExecutable(fileName);
            bool isSuperseded = false;
            if (TryParseInstallerFileVersion(fileName, out var nameVer))
            {
                isSuperseded = isLegacyBranded ? nameVer <= currentVersion : nameVer < currentVersion;
            }
            else if (isLegacyBranded)
            {
                Version? peVer = GetExecutableVersion(full);
                isSuperseded = peVer == null || peVer <= currentVersion;
            }
            else if (allowUnversionedIfLegacyOrExplicit &&
                     fileName.Equals("AuxHop.exe", StringComparison.OrdinalIgnoreCase))
            {
                Version? peVer = GetExecutableVersion(full);
                isSuperseded = peVer != null && peVer < currentVersion;
            }

            if (!isSuperseded) return;

            string? replacementTarget = File.Exists(managedInstallExe)
                ? managedInstallExe
                : (selfExe != null && !IsStagingExecutable(selfExe) ? selfExe : null);
            if (!string.IsNullOrWhiteSpace(replacementTarget))
            {
                RepointShortcutsIfTargetMatches(full, replacementTarget);
            }

            if (TryDeleteFileWithRetries(full, attempts: 12))
            {
                deletedCount++;
            }
        }
        catch { }
    }

    private static bool TryDeleteFileWithRetries(string path, int attempts)
    {
        for (int i = 0; i < attempts; i++)
        {
            try
            {
                ClearReadOnly(path);
                File.Delete(path);
                return !File.Exists(path);
            }
            catch (IOException) when (i < attempts - 1)
            {
                Thread.Sleep(200);
            }
            catch (UnauthorizedAccessException) when (i < attempts - 1)
            {
                Thread.Sleep(200);
            }
            catch
            {
                return false;
            }
        }
        return false;
    }

    private static string? GetDownloadsDirectory()
    {
        try
        {
            string userProfile = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            if (!string.IsNullOrWhiteSpace(userProfile))
            {
                return Path.Combine(userProfile, "Downloads");
            }
        }
        catch { }
        return null;
    }

    internal static async Task StopOlderInstancesAsync() => await StopOtherAudioSwitchInstancesAsync().ConfigureAwait(false);

    private static void ScheduleStagedUpdateCleanup()
    {
        try
        {
            string? self = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(self) || IsRunningFromInstallDir()) return;
            string full = Path.GetFullPath(self);
            bool inStaging = false;
            foreach (string stagingName in new[] { "AuxHop-Update", "WaveDock-Update" })
            {
                string stagingRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), stagingName)).TrimEnd('\\') + Path.DirectorySeparatorChar;
                if (full.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase))
                {
                    inStaging = true;
                    break;
                }
            }
            if (!inStaging || full.IndexOfAny(['"', '&', '|', '>', '<', '^', '%', '\r', '\n']) >= 0) return;

            Process.Start(new ProcessStartInfo
            {
                FileName = "cmd.exe",
                Arguments = $"/c ping 127.0.0.1 -n 5 >nul & del /f /q \"{full}\"",
                CreateNoWindow = true,
                UseShellExecute = false,
                WindowStyle = ProcessWindowStyle.Hidden
            });
        }
        catch { }
    }

    private static async Task StopOtherAudioSwitchInstancesAsync()
    {
        int myPid = Environment.ProcessId;
        string installDirPrefix = Path.GetFullPath(DefaultInstallDir).TrimEnd('\\') + Path.DirectorySeparatorChar;

        foreach (var proc in Process.GetProcesses())
        {
            if (proc.Id == myPid)
            {
                proc.Dispose();
                continue;
            }

            bool isAudioSwitch = false;
            try
            {
                if (IsKnownAuxHopProcessName(proc.ProcessName))
                {
                    isAudioSwitch = true;
                }
                else
                {
                    string? path = proc.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(path) &&
                        Path.GetFullPath(path).StartsWith(installDirPrefix, StringComparison.OrdinalIgnoreCase))
                    {
                        isAudioSwitch = true;
                    }
                }
            }
            catch
            {
                // Protected/system process
            }

            if (isAudioSwitch)
            {
                try
                {
                    proc.Kill(entireProcessTree: true);
                    await proc.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(4)).ConfigureAwait(false);
                }
                catch { }
            }

            proc.Dispose();
        }
        await Task.Delay(300).ConfigureAwait(false);
    }

    private static bool IsStagingExecutable(string? exePath)
    {
        if (string.IsNullOrWhiteSpace(exePath)) return false;
        string full = Path.GetFullPath(exePath);
        foreach (string stagingName in new[] { "AuxHop-Update", "WaveDock-Update" })
        {
            string stagingRoot = Path.GetFullPath(Path.Combine(Path.GetTempPath(), stagingName)).TrimEnd('\\') + Path.DirectorySeparatorChar;
            if (full.StartsWith(stagingRoot, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static void RepointShortcutsIfTargetMatches(string? oldExePath, string newExePath)
    {
        if (string.IsNullOrWhiteSpace(newExePath) || !File.Exists(newExePath) || IsStagingExecutable(newExePath))
        {
            return;
        }

        string fullNew = Path.GetFullPath(newExePath);
        string? fullOld = !string.IsNullOrWhiteSpace(oldExePath) ? Path.GetFullPath(oldExePath) : null;
        if (fullOld != null && string.Equals(fullOld, fullNew, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        string? newWorkDir = Path.GetDirectoryName(fullNew);
        string[] roots =
        [
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory),
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
        ];

        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;
            IEnumerable<string> links;
            try
            {
                links = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
            }
            catch
            {
                continue;
            }

            foreach (string lnk in links)
            {
                try
                {
                    var link = (IShellLinkW)new ShellLinkCoClass();
                    var persist = (IPersistFile)link;
                    persist.Load(lnk, 2); // STGM_READWRITE

                    var targetBuf = new StringBuilder(520);
                    link.GetPath(targetBuf, targetBuf.Capacity, IntPtr.Zero, 0);
                    string target = targetBuf.ToString().Trim();
                    if (string.IsNullOrWhiteSpace(target)) continue;

                    string fullTarget = Path.GetFullPath(target);
                    bool matchesExplicit = fullOld != null
                        && string.Equals(fullTarget, fullOld, StringComparison.OrdinalIgnoreCase);
                    bool matchesSupersededSameDir = fullOld == null
                        && TryParseInstallerFileVersion(Path.GetFileName(fullTarget), out var lnkVer)
                        && Version.TryParse(AppVersion, out var curVer)
                        && lnkVer < curVer;

                    if (!matchesExplicit && !matchesSupersededSameDir) continue;

                    link.SetPath(fullNew);
                    if (!string.IsNullOrWhiteSpace(newWorkDir))
                    {
                        link.SetWorkingDirectory(newWorkDir);
                    }
                    link.SetIconLocation(fullNew, 0);
                    persist.Save(lnk, true);
                }
                catch { }
            }
        }
    }

    private static void CreateShortcut(string shortcutPath, string targetExe, string workingDir, string description)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(shortcutPath)!);
        var link = (IShellLinkW)new ShellLinkCoClass();
        link.SetPath(targetExe);
        link.SetWorkingDirectory(workingDir);
        link.SetDescription(description);
        link.SetIconLocation(targetExe, 0);

        var file = (IPersistFile)link;
        file.Save(shortcutPath, true);
    }

    [ComImport]
    [Guid("00021401-0000-0000-C000-000000000046")]
    private class ShellLinkCoClass
    {
    }

    [ComImport]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    [Guid("000214F9-0000-0000-C000-000000000046")]
    private interface IShellLinkW
    {
        void GetPath([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszFile, int cchMaxPath, IntPtr pfd, int fFlags);
        void GetIDList(out IntPtr ppidl);
        void SetIDList(IntPtr pidl);
        void GetDescription([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszName, int cchMaxName);
        void SetDescription([MarshalAs(UnmanagedType.LPWStr)] string pszName);
        void GetWorkingDirectory([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszDir, int cchMaxPath);
        void SetWorkingDirectory([MarshalAs(UnmanagedType.LPWStr)] string pszDir);
        void GetArguments([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszArgs, int cchMaxPath);
        void SetArguments([MarshalAs(UnmanagedType.LPWStr)] string pszArgs);
        void GetHotkey(out short pwHotkey);
        void SetHotkey(short wHotkey);
        void GetShowCmd(out int piShowCmd);
        void SetShowCmd(int iShowCmd);
        void GetIconLocation([Out, MarshalAs(UnmanagedType.LPWStr)] StringBuilder pszIconPath, int cchIconPath, out int piIcon);
        void SetIconLocation([MarshalAs(UnmanagedType.LPWStr)] string pszIconPath, int iIcon);
        void SetRelativePath([MarshalAs(UnmanagedType.LPWStr)] string pszPathRel, int dwReserved);
        void Resolve(IntPtr hwnd, int fFlags);
        void SetPath([MarshalAs(UnmanagedType.LPWStr)] string pszFile);
    }
}
