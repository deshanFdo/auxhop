# AuxHop: Dynamic Island Audio & Media Control for Windows & Linux

[![CI](https://github.com/deshanFdo/auxhop/actions/workflows/ci.yml/badge.svg)](https://github.com/deshanFdo/auxhop/actions/workflows/ci.yml)

> **Still unplugging your 3.5mm AUX cable just to hear an already-connected Bluetooth headset?**  
> Don't. AuxHop docks an iOS-inspired Dynamic Island at the top edge of your screen so you can switch AUX, Bluetooth headsets, speakers, and microphones in a single click, without touching a cable.

- **Live Website & Download:** https://auxhop.vercel.app
- **Windows Download (`v1.9.7`, Self-Contained Win32 + ClearType + GDI+, 29.5 MB):** https://auxhop.vercel.app/download
- **Ubuntu / Debian `.deb` (`v1.9.7`, Self-Contained, 36.3 MB):** https://auxhop.vercel.app/download-deb
- **Linux Generic `.tar.gz` (`v1.9.7`):** https://auxhop.vercel.app/download-linux
- **Architecture Deep Dive:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- **Feature Requests & Bug Reports:** Need a new feature or caught a bug? Let me know at [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feature%20Request%20or%20Bug) or [open an issue](https://github.com/deshanFdo/auxhop/issues).

---

## Features

- **3-Stage Tactile Top-Edge Dock + Audio-Reactive Resting Bar**
  - **Rest (`~0%` idle CPU when paused):** Top-edge bar adopts your active song's album-art dominant color and expands outward from center toward both sides in sync with live audio peaks (`IAudioMeterInformation`), parking at `~0%` CPU the instant playback pauses.
  - **Hover (`328×46 px` Apple Dynamic Island pill):** Crisp pitch-black floating pill with left/right (`‹` `›`) arrows, horizontal drag-swipe, mouse-wheel page switching across Audio/Media/Power, glowing status beacon, live 5-bar waveform, mini battery gauges, and active track progress.
  - **Click / Leave (`396 px` rounded rack dock):** Borderless frosted inner cards with iOS pill toggles, quick **Swap** and **Lock** pin controls, auto-collapse on pointer leave (~`280 ms` when unpinned), Multi-Output **MIRROR** device badges, dynamic **Open / Hide** media control, and pointer-capture drag-to-reposition / edge anchor presets (`Center`, `Left`, `Right`, `Bottom`) on Linux (direct `libX11.so.6` dock hints, post-map `XMoveWindow`, auto `override_redirect` fallback, plus Wayland/X11 compositor IPC via `wmctrl`/`xdotool`/`swaymsg`/`hyprctl`).
- **Customizable Surface Themes & Signal Accents (`Customize ⚙`):** Switch live between **Matte Obsidian**, **Pure OLED**, **Warm Braun (Light)**, and **Graphite Studio** finishes with **Vermilion**, **Phosphor Green**, **Amber**, **Cobalt**, or **Monochrome** accents across the dock, setup UI, and tray menu.
- **Zero-Unplug Output & Microphone Switching**
  - Sub-millisecond playback and capture switching between **3.5mm AUX Wired Headphones**, **Bluetooth Headsets**, and **Laptop Speakers** (`IPolicyConfig` Core Audio COM on Windows; PipeWire/PulseAudio `pactl` on Linux) with optional idle-device auto-mute and always-visible independent per-device **VOL** sliders across all active outputs simultaneously.
- **Per-App Split Audio & App Volumes (`Apps` tab):** Play songs through wired AUX while games and Discord calls stay on your Bluetooth headset and microphone simultaneously (`AudioPolicyConfig` across child PIDs on Windows; `sink-inputs` / `source-outputs` routing on Linux), and adjust individual app **VOL** sliders + mute toggles (`ISimpleAudioVolume` / `pactl set-sink-input-volume`) per app row.
- **Multi-Output Mirroring with Sync Delay (`0–350 ms`):** Mirror primary playback simultaneously to AUX and Bluetooth via user-mode WASAPI loopback FIFO or PipeWire `module-loopback` (`170 ms` default delay compensation).
- **Single-Player Media Switcher, Synced Lyrics & Hidden Tray**
  - Switch cleanly between **Spotify** and **YouTube Music** with targeted single-player exclusivity (`Spotify <-> YouTube Music` only, so pausing music or watching normal browser YouTube videos is never interrupted), Chromium watch-history auto-resume, auto-launch on Play (with a guided install prompt if Spotify or YT Music isn't installed), Windows **Hidden Icons `^`** / Linux `MPRIS2`, and **two-stage in-app lyrics** (`Lyrics` button queries Stage 1 album-aware `LRCLIB` exact/tight timing with LRC `[offset:]` support, full-artist + studio/live/acoustic/remix version parity, inline `-0.5s`/`+0.5s` sync nudge, and `Next` match switcher; if missing, shows an explicit **`Show lyrics from the web`** button + editable search bar across `LRCLIB`, `NetEase`, `Genius`, and `lyrics.ovh`).
- **Zero-WiFi Offline Runtime, Standalone `--portable` Mode, Auto Shortcuts & Low-Memory Architecture**
  - **100% Zero Background WiFi & Pure Win32 + ClearType Engine (Windows `v1.9.7`):** AuxHop Windows (`29.5 MB`) removes WPF and DirectX/GPU driver overhead in favor of a pure `.NET 8` Win32 Layered Window + Apple Dynamic Island ClearType/GDI+ UI (`~9.4-23.6 MB` working set, `0` loaded WPF/DirectX/Intel DX9 DLLs, `~0%` idle CPU). `HttpClient` sockets stay completely unallocated until you explicitly click **Customize -> Check** (updates) or **Lyrics / Show lyrics from the web**. Configured `.NET 8` runtime GC memory conservation (`System.GC.ConserveMemory=9`, `RetainVM=false`), debounced foreground hooks, single-pass process snapshots, cached album-art decoding, stack-allocated color histograms, and settled Gen-2 compaction keep RAM and CPU minimal.
  - **Standalone + `--portable` Zero-Install:** First run automatically creates Desktop & Start Menu shortcuts on Windows; pass `--portable` (or place an empty `auxhop.portable` file beside the binary on Windows/Linux) to run standalone out of any folder with zero install writes. Duplicate launches are silently ignored, manual updates verify `SHA-256` and auto-relaunch, and uninstalls cleanly via Windows **Installed Apps**, `sudo apt purge auxhop`, or `--uninstall`.
- **Connected-Only Bluetooth Battery Rings, Persistent Screen Brightness & DVD Sleep Mode**
  - Shows circular gauges strictly for actively connected Bluetooth headsets (`DEVPKEY_Device_IsConnected` + ContainerId matching on Windows; `org.bluez.Battery1` + UPower on Linux) alongside laptop battery, RAM, CPU, and clock.
  - **Opt-In Per-Display Screen Brightness (Saved Across Reboots):** Turn on **Screen Brightness Sliders** in Customize / Settings (default OFF) to reveal per-screen hardware sliders inside Power & System for built-in laptop panels (`\\.\LCD` IOCTL + `root\wmi` / `/sys/class/backlight` + `brightnessctl`) and external monitors (`dxva2.dll` DDC/CI + VCP `0x10` / `ddcutil`), with automatic per-display software gamma (`SetDeviceGammaRamp`) / X11 `xrandr` fallback. Both the toggle and per-display brightness percentages persist atomically and restore automatically on startup and display wake.
  - **One-Click Smart Safe Boost (Windows):** Click **Boost** inside either the **Power** compact pill or the **Power & System** card (beside **DVD Sleep**) to compact AuxHop's heap, trim cold RAM working sets (`K32EmptyWorkingSet`), apply Windows Efficiency Mode (`EcoQoS`) to headless background helpers, and gracefully close curated idle updaters/widgets (`WidgetService`, `GoogleUpdate`, crash handlers, Adobe/Edge/Office helpers), while strictly protecting OS core processes, browsers, IDEs, terminals, your active foreground window, and active Spotify/YouTube Music playback. Shows live freed MB RAM and trimmed/EcoQoS/closed counts inline.
  - **Multi-Monitor Bouncing DVD Sleep Screensaver:** Click **DVD Sleep** inside Power & System (or **Sleep Screen (DVD)** in the tray menu) to dim every connected monitor into a cursor-hidden pure-black screensaver with a classic color-changing bouncing DVD emblem while Spotify / YouTube Music keeps playing in the background. Click, press any key, or move the mouse to wake.

---

## Feedback, Bugs & Feature Requests

If you need a new feature, headset/app quirk fix, or caught a bug anywhere in AuxHop, let me know:

- **Email:** [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feedback%20%2F%20Bug%20Report)
- **GitHub Issues:** https://github.com/deshanFdo/auxhop/issues
- *(Optional for device/battery bugs)* Run `.\AuxHop-1.9.7.exe --diag` (Windows) or `AuxHop --diag` (Linux) and paste the output in your email or issue. Pass `--portable` (or keep `auxhop.portable` next to the binary) to run strictly standalone without installing.
- **Note on Linux Support:** I work exclusively on Windows (`10/11`) and don't have a personal Linux machine to test every distro, PipeWire, or X11/Wayland environment directly. I built the dedicated `.deb` / `.tar.gz` Linux build specifically for Linux users, so if you catch any errors on Linux, please let me know!

---

## Project Layout

| Path | Responsibility |
| --- | --- |
| [`src/AudioSwitch/`](src/AudioSwitch) | Windows pure `.NET 8` Win32 Layered Window + GDI+ desktop app (`UseWPF=false`: `NativeUi` 2D canvas, Core Audio COM, WASAPI loopback, SMTC + LRCLIB lyrics, PnP Bluetooth battery, updater & Setup UI) |
| [`src/AudioSwitch.Linux/`](src/AudioSwitch.Linux) | Linux `.NET 8` + Avalonia UI desktop app (PipeWire/PulseAudio `pactl`, `MPRIS2` via `gdbus`, `BlueZ Battery1`/UPower, tray host) |
| [`packaging/linux/`](packaging/linux) | `install.sh`, `uninstall.sh`, and `build_packages.py` generating `.deb` and `.tar.gz` archives |

---

## Build from Source

### Windows (`x64`)

```powershell
dotnet publish src/AudioSwitch/AudioSwitch.csproj -c Release -r win-x64 -o dist
.\dist\AuxHop-1.9.7.exe --diag
.\dist\AuxHop-1.9.7.exe --portable --smoke-test
```

### Ubuntu / Debian Linux (`linux-x64`)

```bash
dotnet publish src/AudioSwitch.Linux/AudioSwitch.Linux.csproj -c Release -r linux-x64 -o dist-linux
python3 packaging/linux/build_packages.py

# Install .deb or standalone tarball:
sudo apt install ./dist-linux/auxhop_1.9.7_amd64.deb
```

### Artifact SHA-256 Checksums (`v1.9.7`)

```text
4254EE9AC951FCAC64081F35882815B8ACD2967FB6CC936338D34A7F493752E3  AuxHop-1.9.7.exe (Windows v1.9.7, 29.5 MB)
15B9E379B5967BEB2A9BC00910182FF15E93F032547A49C50AF22F12F3163D3B  auxhop_1.9.7_amd64.deb (Linux v1.9.7, 36.3 MB)
748B8B1C3CBBCD28CEC6FA2DB405C1CA4A137F29580CF72B42F35EBC142E2331  AuxHop-linux-x64.tar.gz (Linux v1.9.7, 36.3 MB)
```
