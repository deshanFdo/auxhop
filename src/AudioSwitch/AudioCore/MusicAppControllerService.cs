using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Automation;
using System.Windows.Media;
using System.Windows.Threading;
using Microsoft.Win32;

namespace AudioSwitch.AudioCore;

internal enum MusicAppKind
{
    Spotify = 0,
    YouTubeMusic = 1
}

internal enum MusicLaunchStatus
{
    Playing = 0,
    OpenedWaiting = 1,
    NotInstalled = 2,
    Failed = 3
}

internal sealed record MusicLaunchOutcome(
    MusicLaunchStatus Status,
    string StatusMessage,
    string? PromptTitle = null,
    string? PromptBody = null,
    string? ActionLabel = null,
    string? ActionUrl = null);

/// <summary>
/// Unified event-driven controller that launches Spotify or YouTube Music on demand,
/// triggers SMTC / media-key playback, and tucks app windows off the taskbar into
/// dedicated Windows Hidden Tray Icons (^) with 0% idle CPU.
/// </summary>
internal sealed class MusicAppControllerService : IDisposable
{
    private const int SwHide = 0;
    private const int SwShow = 5;
    private const int SwRestore = 9;
    private const uint WmClose = 0x0010;
    private const uint WmAppCommand = 0x0319;
    private const int AppCommandMediaPlayPause = 14;
    private const int AppCommandMediaPlay = 46;
    private const ushort VkMediaPlayPause = 0xB3;
    private const uint InputKeyboard = 1;
    private const uint KeyeventfKeyup = 0x0002;
    private const int SqliteOpenReadOnly = 1;
    private const int SqliteRow = 100;

    private static readonly string[] ChromiumBrowserProcesses =
    [
        "brave", "chrome", "msedge", "chrome_proxy", "msedge_proxy"
    ];

    private static readonly string[] DedicatedYtMusicProcesses =
    [
        "youtube music", "ytmdesktop", "pear-desktop", "youtube music desktop app"
    ];

    private static readonly string[] MultiTabBrowserTitleSuffixes =
    [
        " - Brave", " - Google Chrome", " - Microsoft Edge", " - Mozilla Firefox", " - Opera"
    ];

    [ComImport]
    [Guid("56FDF344-FD6D-11d0-958A-006097C9A090")]
    [ClassInterface(ClassInterfaceType.None)]
    private class TaskbarListComObject { }

    [ComImport]
    [Guid("56FDF342-FD6D-11d0-958A-006097C9A090")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface ITaskbarList
    {
        void HrInit();
        void AddTab(IntPtr hwnd);
        void DeleteTab(IntPtr hwnd);
        void ActivateTab(IntPtr hwnd);
        void SetActiveAlt(IntPtr hwnd);
    }

    private delegate bool EnumWindowsProc(IntPtr hWnd, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, IntPtr lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(IntPtr hWnd, out int lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(IntPtr hWnd, StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetWindowText(IntPtr hWnd, StringBuilder lpString, int nMaxCount);

    [DllImport("user32.dll")]
    private static extern int GetWindowTextLength(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsWindowVisible(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool IsIconic(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(IntPtr hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(IntPtr hWnd);

    [DllImport("user32.dll")]
    private static extern IntPtr GetForegroundWindow();

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool PostMessage(IntPtr hWnd, uint msg, IntPtr wParam, IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern IntPtr FindWindowEx(IntPtr hwndParent, IntPtr hwndChildAfter, string lpszClass, string? lpszWindow);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_open_v2(
        [MarshalAs(UnmanagedType.LPUTF8Str)] string filename,
        out IntPtr ppDb,
        int flags,
        IntPtr zVfs);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_prepare_v2(
        IntPtr db,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string zSql,
        int nByte,
        out IntPtr ppStmt,
        IntPtr pzTail);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_step(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern IntPtr sqlite3_column_text(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern long sqlite3_column_int64(IntPtr stmt, int iCol);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_finalize(IntPtr stmt);

    [DllImport("winsqlite3.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int sqlite3_close(IntPtr db);

    [StructLayout(LayoutKind.Sequential)]
    private struct INPUT
    {
        public uint type;
        public InputUnion u;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)] public KEYBDINPUT ki;
        [FieldOffset(0)] public MOUSEINPUT mi;
        [FieldOffset(0)] public HARDWAREINPUT hi;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KEYBDINPUT
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MOUSEINPUT
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public IntPtr dwExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HARDWAREINPUT
    {
        public uint uMsg;
        public ushort wParamL;
        public ushort wParamH;
    }

    private sealed class AppSlot
    {
        public required MusicAppKind Kind { get; init; }
        public required string DisplayName { get; init; }
        public HashSet<IntPtr> KnownHwnds { get; } = new();
        public NativeTrayIcon? TrayIcon { get; set; }
        public bool UserRequestedVisible { get; set; }
    }

    private readonly Dispatcher _dispatcher;
    private readonly Func<Task> _onTogglePlayPause;
    private readonly Func<Task> _onNextTrack;
    private readonly Func<Task> _onPreviousTrack;
    private readonly ITaskbarList? _taskbarList;
    private readonly Dictionary<MusicAppKind, AppSlot> _slots;

    private bool _launchInFlight;
    private bool _disposed;

    public MusicAppControllerService(
        Dispatcher dispatcher,
        Func<Task> onTogglePlayPause,
        Func<Task> onNextTrack,
        Func<Task> onPreviousTrack)
    {
        _dispatcher = dispatcher;
        _onTogglePlayPause = onTogglePlayPause;
        _onNextTrack = onNextTrack;
        _onPreviousTrack = onPreviousTrack;

        _slots = new Dictionary<MusicAppKind, AppSlot>
        {
            [MusicAppKind.Spotify] = new AppSlot { Kind = MusicAppKind.Spotify, DisplayName = "Spotify" },
            [MusicAppKind.YouTubeMusic] = new AppSlot { Kind = MusicAppKind.YouTubeMusic, DisplayName = "YouTube Music" }
        };

        try
        {
            _taskbarList = (ITaskbarList)new TaskbarListComObject();
            _taskbarList.HrInit();
        }
        catch
        {
            _taskbarList = null;
        }
    }

    public bool HasAnyTrayIcon
    {
        get
        {
            foreach (var slot in _slots.Values)
            {
                if (slot.TrayIcon != null) return true;
            }
            return false;
        }
    }

    public bool IsAppRunning(MusicAppKind kind)
    {
        var pidMap = BuildProcessPidSnapshot();
        return IsAppRunning(kind, pidMap);
    }

    private bool IsAppRunning(MusicAppKind kind, Dictionary<string, List<int>> pidMap)
    {
        if (kind == MusicAppKind.Spotify)
        {
            return pidMap.TryGetValue("Spotify", out var spotifyPids) && spotifyPids.Count > 0;
        }

        foreach (string procName in DedicatedYtMusicProcesses)
        {
            if (pidMap.TryGetValue(procName, out var pids) && pids.Count > 0)
            {
                return true;
            }
        }

        return FindMainWindows(MusicAppKind.YouTubeMusic, pidMap).Count > 0;
    }

    public bool IsAnyWindowVisible(MusicAppKind kind)
    {
        foreach (var hwnd in FindMainWindows(kind))
        {
            if (IsWindowVisible(hwnd) && !IsIconic(hwnd))
            {
                return true;
            }
        }
        return false;
    }

    public async Task<MusicLaunchOutcome> LaunchAndPlayAsync(
        MusicAppKind kind,
        MediaPlayerService media,
        bool hideToTray,
        Action<string>? progressStatus = null,
        string? savedYtMusicWatchUrl = null,
        Action<string>? onResolvedYtWatchUrl = null)
    {
        if (_launchInFlight)
        {
            return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, $"{_slots[kind].DisplayName} is starting...");
        }

        _launchInFlight = true;
        var slot = _slots[kind];
        bool preferYtMusic = kind == MusicAppKind.YouTubeMusic;

        try
        {
            if (await media.TryPlayMatchingAsync(preferYtMusic))
            {
                if (hideToTray)
                {
                    slot.UserRequestedVisible = false;
                    HideToTray(kind);
                }
                return new MusicLaunchOutcome(MusicLaunchStatus.Playing, $"Playing {slot.DisplayName}.");
            }

            string? resolvedHistoryUrl = null;
            if (preferYtMusic)
            {
                resolvedHistoryUrl = ReadLatestYtMusicHistoryUrl() ?? SanitizeYtMusicWatchUrl(savedYtMusicWatchUrl);
                if (!string.IsNullOrWhiteSpace(resolvedHistoryUrl))
                {
                    onResolvedYtWatchUrl?.Invoke(resolvedHistoryUrl);
                }
            }

            bool wasRunning = IsAppRunning(kind);
            var initialWindows = wasRunning ? FindMainWindows(kind) : new List<IntPtr>();

            // If a YouTube Music browser window is sitting idle on the Home page (no SMTC track active),
            // replace it cleanly with the user's latest YouTube Music watch URL from history so playback starts.
            if (preferYtMusic && wasRunning && (IsIdleYouTubeMusicHomeWindow(initialWindows) || !media.HasSessionForProvider(true)))
            {
                progressStatus?.Invoke("Resuming YouTube Music from history...");
                foreach (var hwnd in initialWindows)
                {
                    if (IsWindow(hwnd))
                    {
                        PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
                    }
                }
                slot.KnownHwnds.Clear();
                await Task.Delay(320);
                wasRunning = false;
            }

            if (!wasRunning)
            {
                slot.UserRequestedVisible = false;
                progressStatus?.Invoke($"Starting {slot.DisplayName}...");
                var startOutcome = StartAppProcess(kind, resolvedHistoryUrl);
                if (startOutcome.Status != MusicLaunchStatus.OpenedWaiting)
                {
                    return startOutcome;
                }
            }

            var sw = Stopwatch.StartNew();
            long firstWindowMs = -1;
            long lastNudgeMs = -2000;

            while (sw.ElapsedMilliseconds < 14000 && !_disposed)
            {
                await Task.Delay(280);

                var windows = FindMainWindows(kind);
                if (windows.Count > 0 && firstWindowMs < 0)
                {
                    firstWindowMs = sw.ElapsedMilliseconds;
                }

                // Keep Chromium off taskbar without minimizing/hiding until audio starts playing
                // (immediate SW_HIDE / minimize marks document.hidden=true and throttles autoplay JS).
                if (hideToTray && !slot.UserRequestedVisible && windows.Count > 0)
                {
                    foreach (var hwnd in windows)
                    {
                        if (!IsWindow(hwnd)) continue;
                        try { _taskbarList?.DeleteTab(hwnd); } catch { }
                        if (!preferYtMusic)
                        {
                            ShowWindow(hwnd, SwHide);
                        }
                    }
                    EnsureTrayIconVisible(slot);
                }

                if (await media.TryPlayMatchingAsync(preferYtMusic))
                {
                    if (hideToTray)
                    {
                        slot.UserRequestedVisible = false;
                        await Task.Delay(250);
                        HideToTray(kind);
                    }
                    return new MusicLaunchOutcome(
                        MusicLaunchStatus.Playing,
                        hideToTray ? $"Playing {slot.DisplayName} (hidden tray)." : $"Playing {slot.DisplayName}.");
                }

                bool readyToNudge = (windows.Count > 0 && sw.ElapsedMilliseconds - firstWindowMs >= 1400)
                                    || (wasRunning && sw.ElapsedMilliseconds >= 450);

                if (readyToNudge && sw.ElapsedMilliseconds - lastNudgeMs >= 2000)
                {
                    lastNudgeMs = sw.ElapsedMilliseconds;
                    if (preferYtMusic)
                    {
                        TryInvokePlayButtonViaAutomation(windows);
                    }
                    TriggerPlay(kind, windows);
                }
            }

            if (!IsAppRunning(kind))
            {
                return BuildMissingOrFailedOutcome(
                    kind,
                    kind == MusicAppKind.Spotify ? !IsSpotifyInstalled() : !IsYouTubeMusicAvailable());
            }

            if (hideToTray)
            {
                slot.UserRequestedVisible = false;
                HideToTray(kind);
                return new MusicLaunchOutcome(
                    MusicLaunchStatus.OpenedWaiting,
                    $"{slot.DisplayName} opened in hidden tray: pick a song to start.");
            }

            return new MusicLaunchOutcome(
                MusicLaunchStatus.OpenedWaiting,
                $"{slot.DisplayName} opened: pick a song or sign in.");
        }
        catch (Exception ex)
        {
            return new MusicLaunchOutcome(
                MusicLaunchStatus.Failed,
                $"Couldn't start {slot.DisplayName}: {ex.Message}",
                PromptTitle: $"Couldn't start {slot.DisplayName}",
                PromptBody: $"Error starting {slot.DisplayName}. Make sure it is installed and signed into your own account.",
                ActionLabel: kind == MusicAppKind.Spotify ? "Download Spotify" : "Open YT Music",
                ActionUrl: kind == MusicAppKind.Spotify ? SpotifyDownloadUrl : YtMusicHomeUrl);
        }
        finally
        {
            _launchInFlight = false;
        }
    }

    public void HideToTray(MusicAppKind kind)
    {
        var slot = _slots[kind];
        if (!IsAppRunning(kind))
        {
            RemoveTrayIcon(slot);
            return;
        }

        slot.UserRequestedVisible = false;
        HideWindows(slot, FindMainWindows(kind));
        EnsureTrayIconVisible(slot);
    }

    public MusicLaunchOutcome RestoreWindow(MusicAppKind kind)
    {
        var slot = _slots[kind];
        slot.UserRequestedVisible = true;
        var windows = FindMainWindows(kind);

        if (windows.Count == 0 && !IsAppRunning(kind))
        {
            return StartAppProcess(kind);
        }

        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd)) continue;
            ShowWindow(hwnd, IsIconic(hwnd) ? SwRestore : SwShow);
            try { _taskbarList?.AddTab(hwnd); } catch { }
            SetForegroundWindow(hwnd);
        }

        EnsureTrayIconVisible(slot);
        return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, $"Showing {slot.DisplayName}.");
    }

    public MusicLaunchOutcome ToggleWindowVisibility(MusicAppKind kind)
    {
        if (!IsAppRunning(kind))
        {
            _slots[kind].UserRequestedVisible = true;
            return StartAppProcess(kind);
        }

        if (IsAnyWindowVisible(kind))
        {
            HideToTray(kind);
            return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, $"Hid {_slots[kind].DisplayName} to tray.");
        }

        return RestoreWindow(kind);
    }

    public void SyncAllStates(bool hideToTray)
    {
        if (_disposed) return;
        if (!hideToTray && !HasAnyTrayIcon) return;

        var pidMap = BuildProcessPidSnapshot();
        SyncSlotState(_slots[MusicAppKind.Spotify], hideToTray, pidMap);
        SyncSlotState(_slots[MusicAppKind.YouTubeMusic], hideToTray, pidMap);
    }

    private void SyncSlotState(AppSlot slot, bool hideToTray, Dictionary<string, List<int>> pidMap)
    {
        if (!IsAppRunning(slot.Kind, pidMap))
        {
            slot.UserRequestedVisible = false;
            slot.KnownHwnds.Clear();
            RemoveTrayIcon(slot);
            return;
        }

        if (!hideToTray)
        {
            RemoveTrayIcon(slot);
            return;
        }

        EnsureTrayIconVisible(slot);

        var windows = FindMainWindows(slot.Kind, pidMap);
        if (windows.Count == 0) return;

        IntPtr fg = GetForegroundWindow();
        bool anyMinimized = windows.Any(IsIconic);
        bool fgIsTarget = windows.Contains(fg);

        if (anyMinimized || (!slot.UserRequestedVisible && !fgIsTarget))
        {
            slot.UserRequestedVisible = false;
            HideWindows(slot, windows);
        }
    }

    public void QuitApp(MusicAppKind kind)
    {
        var slot = _slots[kind];
        if (kind == MusicAppKind.Spotify)
        {
            KillProcessesByName("Spotify");
        }
        else
        {
            // Close tracked YouTube Music --app windows safely without killing unrelated browser tabs
            foreach (var hwnd in FindMainWindows(MusicAppKind.YouTubeMusic))
            {
                if (IsWindow(hwnd))
                {
                    PostMessage(hwnd, WmClose, IntPtr.Zero, IntPtr.Zero);
                }
            }
            foreach (string procName in DedicatedYtMusicProcesses)
            {
                KillProcessesByName(procName);
            }
        }

        slot.UserRequestedVisible = false;
        slot.KnownHwnds.Clear();
        RemoveTrayIcon(slot);
    }

    private void HideWindows(AppSlot slot, IReadOnlyCollection<IntPtr> windows)
    {
        if (windows.Count == 0) return;
        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd)) continue;
            try { _taskbarList?.DeleteTab(hwnd); } catch { }
            ShowWindow(hwnd, SwHide);
        }
        EnsureTrayIconVisible(slot);
    }

    private static void TriggerPlay(MusicAppKind kind, IReadOnlyCollection<IntPtr> windows)
    {
        // Never broadcast global media keys or toggle commands: an unhandled WM_APPCOMMAND bubbles to the
        // Windows shell, which forwards it to whichever player was last active and wakes the OTHER service.
        // Spotify handles APPCOMMAND_MEDIA_PLAY itself (play-only, never a toggle); YouTube Music is driven
        // exclusively through its own SMTC session or UI Automation.
        if (kind != MusicAppKind.Spotify) return;

        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd)) continue;
            PostMessage(hwnd, WmAppCommand, hwnd, (IntPtr)(AppCommandMediaPlay << 16));
        }
    }

    internal const string SpotifyDownloadUrl = "https://www.spotify.com/download/windows/";
    internal const string YtMusicHomeUrl = "https://music.youtube.com";

    internal static bool IsSpotifyInstalled()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        if (File.Exists(Path.Combine(localAppData, "Microsoft", "WindowsApps", "Spotify.exe"))
            || File.Exists(Path.Combine(appData, "Spotify", "Spotify.exe"))
            || File.Exists(Path.Combine(localAppData, "Spotify", "Spotify.exe")))
        {
            return true;
        }

        try
        {
            using var packagesKey = Registry.CurrentUser.OpenSubKey(
                @"Software\Classes\Local Settings\Software\Microsoft\Windows\CurrentVersion\AppModel\Repository\Packages");
            if (packagesKey != null)
            {
                foreach (string name in packagesKey.GetSubKeyNames())
                {
                    if (name.StartsWith("SpotifyAB.SpotifyMusic", StringComparison.OrdinalIgnoreCase))
                    {
                        return true;
                    }
                }
            }
        }
        catch { }

        try
        {
            using var uninstallKey = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Uninstall\Spotify");
            if (uninstallKey != null) return true;
        }
        catch { }

        try
        {
            using var protoKey = Registry.CurrentUser.OpenSubKey(@"Software\Classes\spotify\shell\open\command");
            if (protoKey?.GetValue(null) is string cmd && !string.IsNullOrWhiteSpace(cmd))
            {
                return true;
            }
        }
        catch { }

        return false;
    }

    internal static bool IsYouTubeMusicAvailable()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);

        string[] checkPaths =
        [
            Path.Combine(localAppData, "Programs", "YouTube Music", "YouTube Music.exe"),
            Path.Combine(localAppData, "Programs", "youtube-music", "YouTube Music.exe"),
            Path.Combine(localAppData, "Programs", "pear-desktop", "Pear Desktop.exe"),
            Path.Combine(appData, "YouTube Music Desktop App", "YouTube Music Desktop App.exe"),
            Path.Combine(progFiles, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
            Path.Combine(progFiles, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(progFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
            Path.Combine(progFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
            Path.Combine(progFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
        ];

        if (checkPaths.Any(File.Exists)) return true;
        return !string.IsNullOrWhiteSpace(ReadDefaultHttpsProgId());
    }

    internal static MusicLaunchOutcome BuildMissingOrFailedOutcome(MusicAppKind kind, bool notInstalled)
    {
        if (kind == MusicAppKind.Spotify)
        {
            return notInstalled
                ? new MusicLaunchOutcome(
                    MusicLaunchStatus.NotInstalled,
                    "Spotify is not installed on this PC.",
                    PromptTitle: "Spotify isn't installed",
                    PromptBody: "You need Spotify installed to play or control tracks here. Download it free and sign into your own Spotify account.",
                    ActionLabel: "Download Spotify",
                    ActionUrl: SpotifyDownloadUrl)
                : new MusicLaunchOutcome(
                    MusicLaunchStatus.Failed,
                    "Couldn't launch Spotify.",
                    PromptTitle: "Couldn't open Spotify",
                    PromptBody: "Spotify did not respond when launched. Try opening it once manually or reinstalling Spotify.",
                    ActionLabel: "Get Spotify",
                    ActionUrl: SpotifyDownloadUrl);
        }

        return notInstalled
            ? new MusicLaunchOutcome(
                MusicLaunchStatus.NotInstalled,
                "YouTube Music app or supported browser not found.",
                PromptTitle: "YouTube Music unavailable",
                PromptBody: "Install a supported browser (Chrome, Edge, Brave) or YouTube Music desktop app and sign in to your own account.",
                ActionLabel: "Open YT Music",
                ActionUrl: YtMusicHomeUrl)
            : new MusicLaunchOutcome(
                MusicLaunchStatus.Failed,
                "Couldn't launch YouTube Music.",
                PromptTitle: "Couldn't open YouTube Music",
                PromptBody: "YouTube Music couldn't start automatically. Open it in your browser and sign into your own account.",
                ActionLabel: "Open YT Music",
                ActionUrl: YtMusicHomeUrl);
    }

    private static MusicLaunchOutcome StartAppProcess(MusicAppKind kind, string? ytWatchUrl = null)
    {
        return kind == MusicAppKind.Spotify ? StartSpotify() : StartYouTubeMusic(ytWatchUrl);
    }

    private static MusicLaunchOutcome StartSpotify()
    {
        if (!IsSpotifyInstalled())
        {
            return BuildMissingOrFailedOutcome(MusicAppKind.Spotify, notInstalled: true);
        }

        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);

        string[] exeCandidates =
        [
            Path.Combine(localAppData, "Microsoft", "WindowsApps", "Spotify.exe"),
            Path.Combine(appData, "Spotify", "Spotify.exe"),
            Path.Combine(localAppData, "Spotify", "Spotify.exe")
        ];

        foreach (string exe in exeCandidates)
        {
            if (File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Minimized
                    });
                    return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting Spotify...");
                }
                catch { }
            }
        }

        try
        {
            string explorer = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                "explorer.exe");
            Process.Start(new ProcessStartInfo(explorer, @"shell:AppsFolder\SpotifyAB.SpotifyMusic_zpdnekdrzrea0!Spotify")
            {
                UseShellExecute = true
            });
            return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting Spotify...");
        }
        catch { }

        try
        {
            Process.Start(new ProcessStartInfo("spotify:") { UseShellExecute = true });
            return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting Spotify...");
        }
        catch
        {
            return BuildMissingOrFailedOutcome(MusicAppKind.Spotify, notInstalled: false);
        }
    }

    private static MusicLaunchOutcome StartYouTubeMusic(string? ytWatchUrl = null)
    {
        if (!IsYouTubeMusicAvailable())
        {
            return BuildMissingOrFailedOutcome(MusicAppKind.YouTubeMusic, notInstalled: true);
        }

        string targetUrl = SanitizeYtMusicWatchUrl(ytWatchUrl)
                           ?? ReadLatestYtMusicHistoryUrl()
                           ?? YtMusicHomeUrl;
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        string progFiles = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles);
        string progFilesX86 = Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86);
        // A resolved watch URL means we can resume the last song directly; Home-only shortcuts would just open an idle page.
        bool hasWatchUrl = targetUrl.Contains("/watch?v=", StringComparison.OrdinalIgnoreCase);

        // 1. Standalone YouTube Music desktop apps (th-ch / YouTube Music Desktop App)
        string[] desktopApps =
        [
            Path.Combine(localAppData, "Programs", "YouTube Music", "YouTube Music.exe"),
            Path.Combine(localAppData, "Programs", "youtube-music", "YouTube Music.exe"),
            Path.Combine(localAppData, "Programs", "pear-desktop", "Pear Desktop.exe"),
            Path.Combine(appData, "YouTube Music Desktop App", "YouTube Music Desktop App.exe")
        ];
        foreach (string exe in hasWatchUrl ? Array.Empty<string>() : desktopApps)
        {
            if (File.Exists(exe))
            {
                try
                {
                    Process.Start(new ProcessStartInfo(exe)
                    {
                        UseShellExecute = true,
                        WindowStyle = ProcessWindowStyle.Minimized
                    });
                    return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting YouTube Music...");
                }
                catch { }
            }
        }

        // 2. Installed Start Menu / Desktop YouTube Music PWA shortcut
        string[] shortcutRoots =
        [
            Path.Combine(appData, "Microsoft", "Windows", "Start Menu", "Programs"),
            Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory)
        ];
        foreach (string root in hasWatchUrl ? Array.Empty<string>() : shortcutRoots)
        {
            if (!Directory.Exists(root)) continue;
            try
            {
                string? lnk = Directory.EnumerateFiles(root, "*YouTube Music*.lnk", SearchOption.AllDirectories).FirstOrDefault();
                if (!string.IsNullOrWhiteSpace(lnk))
                {
                    Process.Start(new ProcessStartInfo(lnk) { UseShellExecute = true });
                    return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting YouTube Music...");
                }
            }
            catch { }
        }

        // 3. Dedicated --app=https://music.youtube.com window in signed-in Chromium browser
        var browserCandidates = new List<(string Exe, string UserData, string ProgIdHint)>
        {
            (Path.Combine(progFiles, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"), "BraveHTML"),
            (Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "Application", "brave.exe"),
                Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"), "BraveHTML"),
            (Path.Combine(progFiles, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(localAppData, "Google", "Chrome", "User Data"), "ChromeHTML"),
            (Path.Combine(progFilesX86, "Google", "Chrome", "Application", "chrome.exe"),
                Path.Combine(localAppData, "Google", "Chrome", "User Data"), "ChromeHTML"),
            (Path.Combine(progFilesX86, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), "MSEdgeHTM"),
            (Path.Combine(progFiles, "Microsoft", "Edge", "Application", "msedge.exe"),
                Path.Combine(localAppData, "Microsoft", "Edge", "User Data"), "MSEdgeHTM")
        };

        string? defaultProgId = ReadDefaultHttpsProgId();
        string? bestBrowserExe = browserCandidates
            .Where(c => File.Exists(c.Exe))
            .OrderByDescending(c => HasYouTubeMusicSiteData(c.UserData))
            .ThenByDescending(c => !string.IsNullOrEmpty(defaultProgId) && defaultProgId.Contains(c.ProgIdHint, StringComparison.OrdinalIgnoreCase))
            .Select(c => c.Exe)
            .FirstOrDefault();

        if (!string.IsNullOrEmpty(bestBrowserExe))
        {
            try
            {
                var psi = new ProcessStartInfo(bestBrowserExe)
                {
                    UseShellExecute = false
                };
                psi.ArgumentList.Add($"--app={targetUrl}");
                psi.ArgumentList.Add("--autoplay-policy=no-user-gesture-required");
                psi.ArgumentList.Add("--force-renderer-accessibility");
                Process.Start(psi);
                return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Starting YouTube Music...");
            }
            catch { }
        }

        // 4. Last fallback: default browser URL
        try
        {
            Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
            return new MusicLaunchOutcome(MusicLaunchStatus.OpenedWaiting, "Opening YouTube Music in browser...");
        }
        catch
        {
            return BuildMissingOrFailedOutcome(MusicAppKind.YouTubeMusic, notInstalled: false);
        }
    }

    private static bool IsIdleYouTubeMusicHomeWindow(IReadOnlyCollection<IntPtr> windows)
    {
        if (windows.Count == 0) return false;
        foreach (var hwnd in windows)
        {
            int len = GetWindowTextLength(hwnd);
            if (len <= 0) continue;
            var sb = new StringBuilder(len + 1);
            GetWindowText(hwnd, sb, sb.Capacity);
            string title = sb.ToString().Trim();
            // When playing/paused on a track, title is "Track Name - YouTube Music"; Home screen is just "YouTube Music"
            if (title.Equals("YouTube Music", StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static void TryInvokePlayButtonViaAutomation(IReadOnlyCollection<IntPtr> windows)
    {
        foreach (var hwnd in windows)
        {
            if (!IsWindow(hwnd)) continue;
            try
            {
                var root = AutomationElement.FromHandle(hwnd);
                if (root == null) continue;

                var btnCond = new PropertyCondition(AutomationElement.ControlTypeProperty, ControlType.Button);
                var buttons = root.FindAll(TreeScope.Descendants, btnCond);
                foreach (AutomationElement btn in buttons)
                {
                    string name = btn.Current.Name ?? string.Empty;
                    if (name.Equals("Play", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Resume", StringComparison.OrdinalIgnoreCase)
                        || name.Equals("Play all", StringComparison.OrdinalIgnoreCase)
                        || name.StartsWith("Play ", StringComparison.OrdinalIgnoreCase))
                    {
                        if (btn.TryGetCurrentPattern(InvokePattern.Pattern, out object? pat) && pat is InvokePattern invoke)
                        {
                            invoke.Invoke();
                            return;
                        }
                    }
                }
            }
            catch { }
        }
    }

    public static string? ReadLatestYtMusicHistoryUrl()
    {
        string localAppData = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
        string[] userDataRoots =
        [
            Path.Combine(localAppData, "BraveSoftware", "Brave-Browser", "User Data"),
            Path.Combine(localAppData, "Google", "Chrome", "User Data"),
            Path.Combine(localAppData, "Microsoft", "Edge", "User Data")
        ];

        string? bestUrl = null;
        long bestTs = -1;

        foreach (string root in userDataRoots)
        {
            if (!Directory.Exists(root)) continue;

            var profileDirs = new List<string> { root };
            try
            {
                profileDirs.AddRange(Directory.EnumerateDirectories(root, "Default"));
                profileDirs.AddRange(Directory.EnumerateDirectories(root, "Profile *"));
            }
            catch { }

            foreach (string dir in profileDirs)
            {
                string histPath = Path.Combine(dir, "History");
                if (!File.Exists(histPath)) continue;

                string tmpDb = Path.Combine(Path.GetTempPath(), $"auxhop_hist_{Guid.NewGuid():N}.db");
                IntPtr db = IntPtr.Zero;
                IntPtr stmt = IntPtr.Zero;
                try
                {
                    using (var src = new FileStream(histPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
                    using (var dst = new FileStream(tmpDb, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        src.CopyTo(dst);
                    }

                    if (sqlite3_open_v2(tmpDb, out db, SqliteOpenReadOnly, IntPtr.Zero) != 0 || db == IntPtr.Zero)
                    {
                        continue;
                    }

                    const string sql =
                        "SELECT url, last_visit_time FROM urls " +
                        "WHERE url LIKE 'https://music.youtube.com/watch?v=%' " +
                        "ORDER BY last_visit_time DESC LIMIT 8;";

                    if (sqlite3_prepare_v2(db, sql, -1, out stmt, IntPtr.Zero) != 0 || stmt == IntPtr.Zero)
                    {
                        continue;
                    }

                    while (sqlite3_step(stmt) == SqliteRow)
                    {
                        IntPtr ptr = sqlite3_column_text(stmt, 0);
                        long ts = sqlite3_column_int64(stmt, 1);
                        string? rawUrl = ptr != IntPtr.Zero ? Marshal.PtrToStringUTF8(ptr) : null;
                        string? clean = SanitizeYtMusicWatchUrl(rawUrl);
                        if (clean != null && ts > bestTs)
                        {
                            bestTs = ts;
                            bestUrl = clean;
                            break;
                        }
                    }
                }
                catch { }
                finally
                {
                    if (stmt != IntPtr.Zero) { try { sqlite3_finalize(stmt); } catch { } }
                    if (db != IntPtr.Zero) { try { sqlite3_close(db); } catch { } }
                    try { if (File.Exists(tmpDb)) File.Delete(tmpDb); } catch { }
                }
            }
        }

        return bestUrl;
    }

    internal static string? SanitizeYtMusicWatchUrl(string? rawUrl)
    {
        if (string.IsNullOrWhiteSpace(rawUrl)) return null;
        if (!Uri.TryCreate(rawUrl.Trim(), UriKind.Absolute, out var uri)) return null;
        if (!uri.Scheme.Equals(Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase)) return null;
        if (!uri.Host.Equals("music.youtube.com", StringComparison.OrdinalIgnoreCase)) return null;
        if (!uri.AbsolutePath.Equals("/watch", StringComparison.OrdinalIgnoreCase)) return null;

        string? videoId = null;
        string? listId = null;
        foreach (string part in uri.Query.TrimStart('?').Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq <= 0) continue;
            string k = part[..eq];
            string v = part[(eq + 1)..];
            if (k == "v" && Regex.IsMatch(v, "^[A-Za-z0-9_-]{8,20}$"))
            {
                videoId = v;
            }
            else if (k == "list" && Regex.IsMatch(v, "^[A-Za-z0-9_-]{6,64}$"))
            {
                listId = v;
            }
        }

        if (string.IsNullOrEmpty(videoId)) return null;
        return string.IsNullOrEmpty(listId)
            ? $"https://music.youtube.com/watch?v={videoId}"
            : $"https://music.youtube.com/watch?v={videoId}&list={listId}";
    }

    private static string? ReadDefaultHttpsProgId()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\Shell\Associations\UrlAssociations\https\UserChoice");
            return key?.GetValue("ProgId") as string;
        }
        catch
        {
            return null;
        }
    }

    private static bool HasYouTubeMusicSiteData(string userDataDir)
    {
        if (!Directory.Exists(userDataDir)) return false;
        try
        {
            return Directory.EnumerateDirectories(userDataDir, "*music.youtube.com*", SearchOption.AllDirectories).Any();
        }
        catch
        {
            return false;
        }
    }

    private List<IntPtr> FindMainWindows(MusicAppKind kind, Dictionary<string, List<int>>? pidMap = null)
    {
        var slot = _slots[kind];
        var result = new List<IntPtr>();
        var seen = new HashSet<IntPtr>();

        slot.KnownHwnds.RemoveWhere(h => !IsWindow(h));
        foreach (var h in slot.KnownHwnds)
        {
            if (seen.Add(h)) result.Add(h);
        }

        pidMap ??= BuildProcessPidSnapshot();

        if (kind == MusicAppKind.Spotify)
        {
            if (!pidMap.TryGetValue("Spotify", out var pidList) || pidList.Count == 0) return result;
            var pids = new HashSet<int>(pidList);

            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out int pid);
                if (!pids.Contains(pid)) return true;

                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                if (!cls.ToString().Equals("Chrome_WidgetWin_1", StringComparison.Ordinal)) return true;

                if (GetWindowTextLength(hwnd) > 0)
                {
                    slot.KnownHwnds.Add(hwnd);
                    if (seen.Add(hwnd)) result.Add(hwnd);
                }
                return true;
            }, IntPtr.Zero);
        }
        else
        {
            var dedicatedPids = new HashSet<int>();
            foreach (string name in DedicatedYtMusicProcesses)
            {
                if (pidMap.TryGetValue(name, out var list))
                {
                    foreach (int pid in list) dedicatedPids.Add(pid);
                }
            }

            var browserPids = new HashSet<int>();
            foreach (string name in ChromiumBrowserProcesses)
            {
                if (pidMap.TryGetValue(name, out var list))
                {
                    foreach (int pid in list) browserPids.Add(pid);
                }
            }

            if (dedicatedPids.Count == 0 && browserPids.Count == 0) return result;

            EnumWindows((hwnd, _) =>
            {
                GetWindowThreadProcessId(hwnd, out int pid);
                bool isDedicated = dedicatedPids.Contains(pid);
                bool isBrowser = browserPids.Contains(pid);
                if (!isDedicated && !isBrowser) return true;

                var cls = new StringBuilder(64);
                GetClassName(hwnd, cls, cls.Capacity);
                if (!cls.ToString().StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) return true;

                int len = GetWindowTextLength(hwnd);
                if (len <= 0) return true;

                var titleSb = new StringBuilder(len + 1);
                GetWindowText(hwnd, titleSb, titleSb.Capacity);
                string title = titleSb.ToString();

                if (isDedicated)
                {
                    slot.KnownHwnds.Add(hwnd);
                    if (seen.Add(hwnd)) result.Add(hwnd);
                    return true;
                }

                // Only target dedicated --app / PWA YouTube Music windows, never multi-tab browsers
                bool isStandaloneYtMusicTitle =
                    title.Contains("YouTube Music", StringComparison.OrdinalIgnoreCase) &&
                    !MultiTabBrowserTitleSuffixes.Any(s => title.EndsWith(s, StringComparison.OrdinalIgnoreCase));

                if (isStandaloneYtMusicTitle)
                {
                    slot.KnownHwnds.Add(hwnd);
                    if (seen.Add(hwnd)) result.Add(hwnd);
                }
                return true;
            }, IntPtr.Zero);
        }

        return result;
    }

    private static Dictionary<string, List<int>> BuildProcessPidSnapshot()
    {
        var map = new Dictionary<string, List<int>>(StringComparer.OrdinalIgnoreCase);
        Process[] all = [];
        try
        {
            all = Process.GetProcesses();
            foreach (var p in all)
            {
                try
                {
                    string name = p.ProcessName;
                    if (!map.TryGetValue(name, out var list))
                    {
                        list = new List<int>(2);
                        map[name] = list;
                    }
                    list.Add(p.Id);
                }
                catch { }
            }
        }
        catch { }
        finally
        {
            foreach (var p in all)
            {
                try { p.Dispose(); } catch { }
            }
        }
        return map;
    }

    private static bool HasNamedProcess(string name)
    {
        try
        {
            var procs = Process.GetProcessesByName(name);
            bool any = procs.Length > 0;
            foreach (var p in procs) p.Dispose();
            return any;
        }
        catch
        {
            return false;
        }
    }

    private static void KillProcessesByName(string name)
    {
        try
        {
            foreach (var p in Process.GetProcessesByName(name))
            {
                try { p.Kill(); } catch { }
                finally { p.Dispose(); }
            }
        }
        catch { }
    }

    private void EnsureTrayIconVisible(AppSlot slot)
    {
        if (_disposed) return;

        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => EnsureTrayIconVisible(slot));
            return;
        }

        if (slot.TrayIcon != null)
        {
            slot.TrayIcon.Visible = true;
            return;
        }

        TrayMenuEntry?[] entries =
        [
            new("Play / Pause", () => _ = _dispatcher.InvokeAsync(_onTogglePlayPause)),
            new("Next Track", () => _ = _dispatcher.InvokeAsync(_onNextTrack)),
            new("Previous Track", () => _ = _dispatcher.InvokeAsync(_onPreviousTrack)),
            null,
            new($"Show / Hide {slot.DisplayName}", () => _dispatcher.BeginInvoke(() => ToggleWindowVisibility(slot.Kind))),
            new($"Quit {slot.DisplayName}", () => _dispatcher.BeginInvoke(() => QuitApp(slot.Kind)))
        ];

        IntPtr hIcon = CreateTrayIcon(slot.Kind);
        slot.TrayIcon = new NativeTrayIcon(
            hIcon,
            ownsIcon: true,
            tooltip: $"{slot.DisplayName} (Hidden Tray \u2014 Click to Show/Hide)",
            menuEntries: entries,
            onLeftClick: () => _dispatcher.BeginInvoke(() => ToggleWindowVisibility(slot.Kind)))
        {
            Visible = true
        };
    }

    private void RemoveTrayIcon(AppSlot slot)
    {
        if (!_dispatcher.CheckAccess())
        {
            _dispatcher.BeginInvoke(() => RemoveTrayIcon(slot));
            return;
        }

        if (slot.TrayIcon != null)
        {
            slot.TrayIcon.Visible = false;
            slot.TrayIcon.Dispose();
            slot.TrayIcon = null;
        }
    }

    private static IntPtr CreateTrayIcon(MusicAppKind kind)
    {
        var visual = new DrawingVisual();
        using (var dc = visual.RenderOpen())
        {
            if (kind == MusicAppKind.Spotify)
            {
                var bgBrush = new SolidColorBrush(Color.FromRgb(29, 185, 84));
                bgBrush.Freeze();
                dc.DrawEllipse(bgBrush, null, new Point(16, 16), 15, 15);

                var strokeBrush = new SolidColorBrush(Color.FromRgb(11, 15, 25));
                strokeBrush.Freeze();
                var pen = new Pen(strokeBrush, 2.7)
                {
                    StartLineCap = PenLineCap.Round,
                    EndLineCap = PenLineCap.Round
                };
                pen.Freeze();

                DrawArc(dc, pen, new Point(7.5, 12.2), new Point(24.5, 12.6), new Size(16, 7));
                DrawArc(dc, pen, new Point(9.2, 16.8), new Point(22.8, 17.2), new Size(13, 6));
                DrawArc(dc, pen, new Point(11.0, 21.3), new Point(21.0, 21.6), new Size(10, 5));
            }
            else
            {
                var bgBrush = new SolidColorBrush(Color.FromRgb(239, 68, 68));
                bgBrush.Freeze();
                dc.DrawEllipse(bgBrush, null, new Point(16, 16), 15, 15);

                var whiteBrush = Brushes.White;
                var ringPen = new Pen(whiteBrush, 2.0);
                ringPen.Freeze();
                dc.DrawEllipse(null, ringPen, new Point(16, 16), 11, 11);

                var tri = new StreamGeometry();
                using (var ctx = tri.Open())
                {
                    ctx.BeginFigure(new Point(13.5, 10.5), true, true);
                    ctx.LineTo(new Point(22.0, 16.0), true, false);
                    ctx.LineTo(new Point(13.5, 21.5), true, false);
                }
                tri.Freeze();
                dc.DrawGeometry(whiteBrush, null, tri);
            }
        }

        return NativeTrayIcon.CreateIconFromVisual(visual, 32, 32);
    }

    private static void DrawArc(DrawingContext dc, Pen pen, Point start, Point end, Size radius)
    {
        var g = new StreamGeometry();
        using (var ctx = g.Open())
        {
            ctx.BeginFigure(start, false, false);
            ctx.ArcTo(end, radius, 0, false, SweepDirection.Clockwise, true, false);
        }
        g.Freeze();
        dc.DrawGeometry(null, pen, g);
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        foreach (var slot in _slots.Values)
        {
            if (slot.TrayIcon != null)
            {
                slot.TrayIcon.Visible = false;
                slot.TrayIcon.Dispose();
                slot.TrayIcon = null;
            }
        }
    }
}
