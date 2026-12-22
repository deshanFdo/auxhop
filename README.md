# AuxHop: Dynamic Island Audio & Media Control for Windows & Linux

[![CI](https://github.com/deshanFdo/auxhop/actions/workflows/ci.yml/badge.svg)](https://github.com/deshanFdo/auxhop/actions/workflows/ci.yml)

> **Still unplugging your 3.5mm AUX cable just to hear an already-connected Bluetooth headset?**  
> Don't. AuxHop docks an iOS-inspired Dynamic Island at the top edge of your screen so you can switch AUX, Bluetooth headsets, speakers, and microphones in a single click, without touching a cable.

- **Live Website & Download:** https://auxhop.vercel.app
- **Windows Download (`v1.8.5`, Self-Contained):** https://auxhop.vercel.app/download
- **Ubuntu / Debian `.deb` (`v1.8.5`, Self-Contained):** https://auxhop.vercel.app/download-deb
- **Linux Generic `.tar.gz` (`v1.8.5`):** https://auxhop.vercel.app/download-linux
- **Architecture Deep Dive:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- **Feature Requests & Bug Reports:** Need a new feature or caught a bug? Let me know at [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feature%20Request%20or%20Bug) or [open an issue](https://github.com/deshanFdo/auxhop/issues).

---

## Features

- **3-Stage Tactile Top-Edge Dock + Audio-Reactive Resting Bar**
  - **Rest (`~0%` idle CPU when paused):** Top-edge bar adopts your active song's album-art dominant color and expands outward from center toward both sides in sync with live audio peaks (`IAudioMeterInformation`), parking at `~0%` CPU the instant playback pauses.
  - **Hover (`308×36 px` matte telemetry bar):** Clean `#0D0D0E` hardware strip showing active route glyph, single vermilion `#FF4D29` status indicator, monochrome EQ bars, mini battery gauges, or active track progress.
  - **Click / Slide (`348 px` machined rack dock):** Unified `1px` rack-divided layout with a **Quick Swap** header button, **Lock** pin toggle, and pointer-capture drag-to-reposition / edge anchor presets (`Center`, `Left`, `Right`, `Bottom`) on Linux (direct `libX11.so.6` dock hints, post-map `XMoveWindow`, auto `override_redirect` fallback, plus Wayland/X11 compositor IPC via `wmctrl`/`xdotool`/`swaymsg`/`hyprctl`) to switch cleanly between **Audio** (`Outputs`, `Microphones`, `Apps`), **Media (Spotify / YT Music)**, and **Power & System**.
- **Customizable Surface Themes & Signal Accents (`Customize ⚙`):** Switch live between **Matte Obsidian**, **Pure OLED**, **Warm Braun (Light)**, and **Graphite Studio** finishes with **Vermilion**, **Phosphor Green**, **Amber**, **Cobalt**, or **Monochrome** accents across the dock, setup UI, and tray menu.
- **Zero-Unplug Output & Microphone Switching**
  - Sub-millisecond playback and capture switching between **3.5mm AUX Wired Headphones**, **Bluetooth Headsets**, and **Laptop Speakers** (`IPolicyConfig` Core Audio COM on Windows; PipeWire/PulseAudio `pactl` on Linux) with optional idle-device auto-mute and always-visible independent per-device **VOL** sliders across all active outputs simultaneously.
- **Per-App Split Audio & App Volumes (`Apps` tab):** Play songs through wired AUX while games and Discord calls stay on your Bluetooth headset and microphone simultaneously (`AudioPolicyConfig` across child PIDs on Windows; `sink-inputs` / `source-outputs` routing on Linux), and adjust individual app **VOL** sliders + mute toggles (`ISimpleAudioVolume` / `pactl set-sink-input-volume`) per app row.
- **Multi-Output Mirroring with Sync Delay (`0–350 ms`):** Mirror primary playback simultaneously to AUX and Bluetooth via user-mode WASAPI loopback FIFO or PipeWire `module-loopback` (`170 ms` default delay compensation).
- **Single-Player Media Switcher, Synced Lyrics & Hidden Tray**
  - Switch cleanly between **Spotify** and **YouTube Music** with targeted single-player exclusivity (`Spotify <-> YouTube Music` only, so pausing music or watching normal browser YouTube videos is never interrupted), Chromium watch-history auto-resume, auto-launch on Play (with a guided install prompt if Spotify or YT Music isn't installed), Windows **Hidden Icons `^`** / Linux `MPRIS2`, and **two-stage in-app lyrics** (`Lyrics` button runs Stage 1 strict verified synced matching on `LRCLIB` with artist/title/`±8s` duration checks; if missing, shows an explicit **`Show lyrics from the web`** button + editable inline search bar rather than guessing unrelated songs).
- **One-Click Self-Updater, Auto Shortcuts & Zero-Leftover Uninstall**
  - First run automatically creates Desktop & Start Menu shortcuts on Windows; updates verify `SHA-256` against GitHub Releases and auto-launch the new version immediately after patching; and uninstalls cleanly anytime via Windows **Installed Apps**, `sudo apt purge auxhop`, or `--uninstall`.
- **Connected-Only Bluetooth Battery Rings, Screen Brightness & System Stats**
  - Shows circular gauges strictly for actively connected Bluetooth headsets (`DEVPKEY_Device_IsConnected` + ContainerId matching on Windows; `org.bluez.Battery1` + UPower on Linux) alongside laptop battery, RAM, CPU, and clock.
  - **Opt-In Per-Display Screen Brightness (Default OFF in Customize / Settings):** Turn on **Screen Brightness Sliders** to reveal per-screen hardware sliders inside Battery & System for built-in laptop panels (`\\.\LCD` IOCTL + `root\wmi` / `/sys/class/backlight` + `brightnessctl`) and external monitors (`dxva2.dll` DDC/CI + VCP `0x10` / `ddcutil`), with automatic per-display software gamma (`SetDeviceGammaRamp`) / X11 `xrandr` fallback when DDC/CI is unavailable.

---

## Feedback, Bugs & Feature Requests

If you need a new feature, headset/app quirk fix, or caught a bug anywhere in AuxHop, let me know:

- **Email:** [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feedback%20%2F%20Bug%20Report)
- **GitHub Issues:** https://github.com/deshanFdo/auxhop/issues
- *(Optional for device/battery bugs)* Run `.\AuxHop-1.8.5.exe --diag` (Windows) or `AuxHop --diag` (Linux) and paste the output in your email or issue.
- **Note on Linux Support:** I work exclusively on Windows (`10/11`) and don't have a personal Linux machine to test every distro, PipeWire, or X11/Wayland environment directly. I built the dedicated `.deb` / `.tar.gz` Linux build specifically for Linux users, so if you catch any errors on Linux, please let me know!

---

## Project Layout

| Path | Responsibility |
| --- | --- |
| [`src/AudioSwitch/`](src/AudioSwitch) | Windows WPF `.NET 8` desktop app (Core Audio COM, WASAPI loopback, SMTC + LRCLIB lyrics, PnP Bluetooth battery, updater & Setup UI) |
| [`src/AudioSwitch.Linux/`](src/AudioSwitch.Linux) | Linux `.NET 8` + Avalonia UI desktop app (PipeWire/PulseAudio `pactl`, `MPRIS2` via `gdbus`, `BlueZ Battery1`/UPower, tray host) |
| [`packaging/linux/`](packaging/linux) | `install.sh`, `uninstall.sh`, and `build_packages.py` generating `.deb` and `.tar.gz` archives |

---

## Build from Source

### Windows (`x64`)

```powershell
dotnet publish src/AudioSwitch/AudioSwitch.csproj -c Release -r win-x64 -o dist
.\dist\AuxHop-1.8.5.exe --diag
```

### Ubuntu / Debian Linux (`linux-x64`)

```bash
dotnet publish src/AudioSwitch.Linux/AudioSwitch.Linux.csproj -c Release -r linux-x64 -o dist-linux
python3 packaging/linux/build_packages.py

# Install .deb or standalone tarball:
sudo apt install ./dist-linux/auxhop_1.8.5_amd64.deb
```

### Artifact SHA-256 Checksums (`v1.8.5`)

```text
2FC35D7FA1740D4B8B5B7561B411FC98158AA9741A412BA19CEBD7956AEF1F2C  AuxHop-1.8.5.exe (Windows v1.8.5, 54.1 MB)
8921EF425D6DA533330C056F614D93110C7EB519BBB04C9B2268BBC517A799F1  auxhop_1.8.5_amd64.deb (Linux v1.8.5, 36.3 MB)
D72665D97D0405EE8F76962E0EA90C5C6317D80AB6BC66C1FD0AAA61CA470557  AuxHop-linux-x64.tar.gz (Linux v1.8.5, 36.3 MB)
```
