# AuxHop Architecture

AuxHop solves desktop audio switching without kernel drivers or virtual audio cables across **Windows 10/11 (`.NET 8` pure Win32 Layered Window + GDI+ `NativeUi`)** and **Ubuntu / Debian Linux (`.NET 8 / Avalonia UI`)**.

---

## High-Level Components

```text
+-------------------------------------------------------------------+
| Top-Edge Dynamic Island Shell (IslandWindow / LayeredDibSurface)  |
|  - ThinLine  -> 156x14 px target; audio-reactive center->sides    |
|  - Pill      -> 312x44 px slideable route / active track / power  |
|  - Expanded  -> 384 px 3-page deck (Audio | Media | Power)        |
+-----------+---------------------------+---------------------------+
            |                           |
            v                           v
+-------------------------+   +-------------------------------------+
| Audio Routing Core      |   | Media, Lyrics & Telemetry Core      |
| - IPolicyConfig COM     |   | - Windows SMTC / Linux MPRIS2       |
| - AudioPolicyConfig PID |   | - Chromium History auto-resume      |
| - WASAPI Loopback FIFO  |   | - Multi-source & Genius lyrics bar  |
| - PipeWire pactl (Linux)|   | - PnP / BlueZ Battery1 & placement  |
+-------------------------+   +-------------------------------------+
```

---

## Core Subsystems

1. **Zero-Driver Endpoint Switching (`AudioRouterService` / `LinuxAudioService`)**:
   - Windows uses undocumented Core Audio `IPolicyConfig` (`eConsole`, `eMultimedia`, `eCommunications`) via COM interop, subscribing to `IMMNotificationClient` device events rather than polling.
   - Linux drives PipeWire / PulseAudio asynchronously through `pactl set-default-sink` and `pactl set-default-source`.

2. **Per-App Split Audio & Independent Volumes (`AppAudioRouterService`, `AudioRouterService`)**:
   - Routes specific apps (Spotify, Chrome, Brave, Edge, games) onto 3.5mm AUX while pinning communication apps (Discord, Teams, Zoom) and headset mics to Bluetooth using `Windows.Media.Internal.AudioPolicyConfig` propagated across child PID trees on Windows, or `pactl move-sink-input` / `move-source-output` on Linux.
   - Keeps independent device `VOL` sliders always visible simultaneously across all active outputs (`AUX`, `Bluetooth`, `Speakers`) plus per-app `ISimpleAudioVolume` (`pactl set-sink-input-volume` on Linux) sliders and mute toggles inside `Apps`, auto-unmuting when raising sliders above `0%` and protecting persisted app endpoints during `Auto-mute idle`.

3. **Multi-Output Mirroring (`AudioMirrorService`)**:
   - Captures primary playback via user-mode `WASAPI` loopback (`AUDCLNT_STREAMFLAGS_LOOPBACK`) and pushes samples through a `0-350 ms` ring-buffered FIFO delay compensator (`170 ms` default) so wired AUX speakers wait to align with Bluetooth A2DP latency. Linux creates `module-loopback` instances with matching `latency_msec`.

4. **Single-Player Media Handoff, Multi-Source Lyrics & Missing-Player Guard (`MusicAppControllerService`, `MediaPlayerService`, `LyricsService`)**:
   - Provider switching enforces mutual exclusivity between Spotify and YouTube Music using targeted SMTC session commands plus a 3.5-second post-switch guard (eliminating `WM_APPCOMMAND` shell broadcasting that wakes idle players). Pausing music immediately cancels any active guard and never pauses unrelated browser YouTube videos or media players.
   - `WinRtSmtcInterop` extracts `Title`, `Artist`, and `AlbumTitle` (slot `10`) from SMTC media properties.
   - YouTube Music auto-resumes from recent Chromium SQLite `History` (`winsqlite3.dll`) via `--app=https://music.youtube.com/watch?v=...` and UI Automation fallback, tucking windows cleanly off the taskbar via `ITaskbarList.DeleteTab`. If Spotify or YouTube Music is not installed locally, AuxHop displays a clear in-app install prompt instead of failing silently.
   - Clicking `Lyrics` first queries Stage 1 strict verified matching on `LRCLIB` (`api/get` with `album_name` + tight duration priority before `api/search`, parsing LRC `[offset:±ms]` tags, enforcing full-artist and version-tag parity across studio/live/acoustic/remix/slowed tracks). If no verified lyrics exist, AuxHop shows **`Show lyrics from the web`** (triggering Stage 2 across `LRCLIB`, `NetEase`, `Genius`, and strict-suggested `lyrics.ovh` without blind guesses), plus inline `-0.5s` / `+0.5s` sync offset buttons and a `Next` candidate switcher. `LyricsService` is strictly lazy-instantiated only when `Lyrics` is clicked (zero background `LRCLIB` prewarming or idle sockets).

5. **Pure Win32 + GDI+ Native Engine (`NativeUi`), Multi-DE Top-Edge Anchoring & Idle Trimming (`IslandWindow`, `LinuxWindowPlacementService`)**:
   - On Windows (`v1.9.7`), AuxHop eliminates `PresentationFramework`, `wpfgfx`, and DirectX GPU driver dependencies (`UseWPF=false`), rendering directly into reusable 32-bit `PARGB` `DIBSection` surfaces via native ClearType typography (`DrawTextW`) + `gdiplus.dll` + `UpdateLayeredWindow`. Child controls (`NativeEditOverlay` Win32 `EDIT` for in-app lyrics search and `NativePopupMenuWindow` for tray/route menus) load on demand, shrinking the single-file binary from `49.3 MB` down to `29.5 MB` with zero WPF/DirectX DLLs loaded at runtime (`46` OS modules vs `115+`), plus pitch-black Apple Dynamic Island styling (`328x46` pill, `396px` dock), `120ms` hover dwell + `450ms` post-collapse cooldown, mouse-leave & volume-peek auto-collapse (`280ms`), full pill swapping (`<` / `>`, drag swipe without release-expand, mouse wheel), and Multi-Output active card mirroring.
   - On Linux, `WindowStartupLocation="Manual"`, pre-map `libX11.so.6` hints (`WM_NORMAL_HINTS` `USPosition | PPosition`, `_NET_WM_WINDOW_TYPE_DOCK`, `_NET_WM_STATE_ABOVE/STICKY/SKIP_TASKBAR/SKIP_PAGER`), post-map `XMoveWindow` + `_NET_MOVERESIZE_WINDOW` ClientMessage, automatic `override_redirect = 1` + `XMapRaised` fallback if `XTranslateCoordinates` shows center-screen placement, compositor IPC (`wmctrl`, `xdotool`, `swaymsg`, `hyprctl`), pointer-capture header dragging, and saved edge presets (`TopCenter`, `TopLeft`, `TopRight`, `BottomCenter`, `Custom`) keep the Dynamic Island properly anchored across GNOME, KDE, XFCE, Sway, and Hyprland instead of spawning in center-screen.
   - When resting in `ThinLine` while music plays, `AlbumColorExtractor` extracts the dominant saturated hue from the active album artwork (`24`-bucket stack-allocated HSV histogram over `GdiPlusThumbnail` `BGRA32` pixels) and `BackgroundPeakSampler` (`IAudioMeterInformation.GetPeakValue`) scales the center-origin beam outward toward both left and right sides in sync with live sound.
   - The moment audio pauses, playback stops, DVD Sleep mode activates, or reduced motion is active, `_peakSampler` parks on a `ManualResetEventSlim`, `_telemetryTimer` only ticks when Power/System telemetry is active, idle `SetupAPI` Bluetooth battery scans are merged and cached (`10s` TTL), foreground hooks (`SetWinEventHook` / `WM_POWERBROADCAST`) debounce music tray syncs (`120ms`) with single-pass process snapshots, `.NET 8` runtime GC memory conservation (`System.GC.ConserveMemory=9`, `RetainVM=false`, `Server=false`) compacts heaps aggressively, and `TrimIdleWorkingSet` triggers Gen-2 compaction + working-set trim on `ThinLine` settle so idle RAM drops cleanly.

6. **Opt-In Per-Display Screen Brightness, Smart Safe Boost & Bouncing DVD Sleep (`DisplayBrightnessService`, `SystemBoostService`, `LinuxBrightnessService`, `DvdScreensaverWindow`)**:
   - **Smart Safe Boost (`SystemBoostService` on Windows)**: Exposed as an accent `Boost` keycap button inside both the **Power** compact pill (`pill.boost` with `2200ms` inline feedback HUD) and the **Power & System** card (`pwr.boost` beside `DVD Sleep`). Runs three isolated-telemetry stages off the UI thread: gracefully closes curated headless idle updaters/widgets (`CuratedSafeCloseHelpers`), trims cold RAM working sets (`K32EmptyWorkingSet`) after compacting AuxHop's managed heap, and enables Windows Efficiency Mode (`SetProcessInformation(ProcessPowerThrottling)` `EcoQoS`) on non-windowed background helpers while strictly protecting core Windows processes, foreground windows, browsers, IDEs, terminals, and active audio/media PIDs.
   - Disabled (`ShowScreenBrightness = false`) by default in Customize / Settings. Both the toggle and per-display brightness slider percentages (`DisplayBrightnessLevels`) persist atomically inside encrypted settings (`settings.dat` + `.bak` fallback) and automatically re-apply on startup, resume, and display hotplug (`WmDisplayChange`).
   - Windows uses kernel `\\.\LCD` IOCTL + explicit COM `ExecMethod_` (`root\wmi`: `WmiMonitorBrightness` / `WmiMonitorBrightnessMethods`) for internal laptop panels, Win32 `dxva2.dll` (`GetMonitorBrightness` / VCP `0x10` without gating on `GetMonitorCapabilities`) + `QueryDisplayConfig` display metadata for external monitors, and a per-display GDI `SetDeviceGammaRamp` dimmer fallback (`Dispose()` restores modified baseline ramps) whenever hardware DDC/CI is unavailable.
   - Linux uses `/sys/class/backlight/*` (`brightnessctl` or sysfs) for laptop backlights plus `ddcutil` or automatic X11 `xrandr --brightness` software fallback (`>= 0.15`) for external screens that do not expose DDC/CI.
   - Clicking `DVD Sleep` on Power & System (or `Sleep Screen (DVD)` in the tray menu) collapses the dock and spawns pure-black fullscreen overlays across every connected monitor (`EnumDisplayMonitors` / Avalonia `Screens.All`), bouncing a color-cycling retro `DVD` emblem at 60 FPS with corner-hit celebration while music keeps playing, waking on click, keypress, or deliberate pointer movement after a `280ms` grace period.

7. **Offline-by-Default Updater, `--portable` Standalone Mode & Single-Instance Lock (`UpdateService` / `InstallerService` / `App.xaml.cs` / `Program.cs`)**:
   - Checks `api.github.com/repos/deshanFdo/auxhop/releases/latest` **only** when the user explicitly clicks **Customize (`⚙`) -> Check** (`UpdateService` lazy-initialized on demand, zero background WiFi polls). Downloads over pinned HTTPS GitHub hosts, verifies exact byte length + `SHA-256`, upgrades in-place via `--apply-update` with automatic relaunch, and registers Desktop + Start Menu shortcuts on first run unless launched with `--portable` (or sidecar `auxhop.portable`), which runs standalone out of any folder with zero install side effects.
   - Enforces strict single-instance locking on Windows (`AudioSwitch_SingleInstance_Mutex_v2` held across install handoff without wake/re-expand) and Linux (`~/.config/AuxHop/.instance.lock` via `FileShare.None`, bypassed safely in `--portable`) so subsequent double-clicks are silently ignored while only one instance stays open.
