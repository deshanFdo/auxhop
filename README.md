# AuxHop — Dynamic Island Audio & Media Control for Windows & Linux

[![CI](https://github.com/deshanFdo/bluetooth-AUX/actions/workflows/ci.yml/badge.svg)](https://github.com/deshanFdo/bluetooth-AUX/actions/workflows/ci.yml)

> **Still unplugging your 3.5mm AUX cable just to hear an already-connected Bluetooth headset?**  
> Don't. AuxHop docks an iOS-inspired Dynamic Island at the top edge of your screen so you can switch AUX, Bluetooth headsets, speakers, and microphones in a single click — without touching a cable.

- **Live Website & Download:** https://audio-switch.vercel.app
- **Windows Download (`v1.6.7`, Self-Contained):** https://audio-switch.vercel.app/download
- **Ubuntu / Debian `.deb` (`v1.6.7`, Self-Contained):** https://audio-switch.vercel.app/download-deb
- **Linux Generic `.tar.gz` (`v1.6.7`):** https://audio-switch.vercel.app/download-linux
- **Architecture Deep Dive:** [docs/ARCHITECTURE.md](docs/ARCHITECTURE.md)
- **Feature Requests & Bug Reports:** Need a new feature or caught a bug? Let me know at [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feature%20Request%20or%20Bug) or [open an issue](https://github.com/deshanFdo/bluetooth-AUX/issues).

---

## Features

- **3-Stage Tactile Top-Edge Dock + Audio-Reactive Resting Bar**
  - **Rest (`~0%` idle CPU when paused):** Top-edge bar adopts your active song's album-art dominant color and expands outward from center toward both sides in sync with live audio peaks (`IAudioMeterInformation`), parking at `~0%` CPU the instant playback pauses.
  - **Hover (`308×36 px` matte telemetry bar):** Clean `#0D0D0E` hardware strip showing active route glyph, single vermilion `#FF4D29` status indicator, monochrome EQ bars, mini battery gauges, or active track progress.
  - **Click / Slide (`348 px` machined rack dock):** Unified `1px` rack-divided layout (no glassy gradients or nested floating boxes) to switch cleanly between **Audio** (`Outputs`, `Microphones`, `Apps`), **Media (Spotify / YT Music)**, and **Power & System**.
- **Customizable Surface Themes & Signal Accents (`Customize ⚙`)** — Switch live between **Matte Obsidian**, **Pure OLED**, **Warm Braun (Light)**, and **Graphite Studio** finishes with **Vermilion**, **Phosphor Green**, **Amber**, **Cobalt**, or **Monochrome** accents across the dock, setup UI, and tray menu.
- **Zero-Unplug Output & Microphone Switching**
  - Sub-millisecond playback and capture switching between **3.5mm AUX Wired Headphones**, **Bluetooth Headsets**, and **Laptop Speakers** (`IPolicyConfig` Core Audio COM on Windows; PipeWire/PulseAudio `pactl` on Linux) with optional idle-device auto-mute and per-device gain sliders.
- **Per-App Split Audio (`Apps` tab)** — Play songs through wired AUX while Discord calls stay on your Bluetooth headset and microphone simultaneously (`AudioPolicyConfig` across child PIDs on Windows; `sink-inputs` / `source-outputs` routing on Linux).
- **Multi-Output Mirroring with Sync Delay (`0–350 ms`)** — Mirror primary playback simultaneously to AUX and Bluetooth via user-mode WASAPI loopback FIFO or PipeWire `module-loopback` (`170 ms` default delay compensation).
- **Single-Player Media Switcher, Synced Lyrics & Hidden Tray**
  - Switch cleanly between **Spotify** and **YouTube Music** with strict single-player exclusivity (never plays both together), Chromium watch-history auto-resume, auto-launch on Play, Windows **Hidden Icons `^`** / Linux `MPRIS2`, and **in-app synced & web lyrics** (`Lyrics` button via parallel LRCLIB, NetEase LRC, `lyrics.ovh` + Deezer suggest, and Genius web extraction with an inline search bar — never opening a browser).
- **One-Click Self-Updater & Zero-Leftover Uninstall**
  - Checks GitHub Releases automatically (every 6h) or manually from **Customize (`⚙`) → Check**, verifies `SHA-256` before updating in-place, and uninstalls cleanly anytime via Windows **Installed Apps**, `sudo apt purge auxhop`, or `--uninstall`.
- **Connected-Only Bluetooth Battery Rings & System Stats**
  - Shows circular gauges strictly for actively connected Bluetooth headsets (`DEVPKEY_Device_IsConnected` + ContainerId matching on Windows; `org.bluez.Battery1` + UPower on Linux) alongside laptop battery, RAM, CPU, and clock.

---

## Feedback, Bugs & Feature Requests

If you need a new feature, headset/app quirk fix, or caught a bug anywhere in AuxHop, let me know:

- **Email:** [deshanfernando67@gmail.com](mailto:deshanfernando67@gmail.com?subject=AuxHop%20Feedback%20%2F%20Bug%20Report)
- **GitHub Issues:** https://github.com/deshanFdo/bluetooth-AUX/issues
- *(Optional for device/battery bugs)* Run `.\AuxHop-1.6.7.exe --diag` (Windows) or `AuxHop --diag` (Linux) and paste the output in your email or issue.
- **Note on Linux Support:** I work exclusively on Windows (`10/11`) and don't have a personal Linux machine to test every distro, PipeWire, or X11/Wayland environment directly — I built the dedicated `.deb` / `.tar.gz` Linux build specifically for Linux users, so if you catch any errors on Linux, please let me know!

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
.\dist\AuxHop-1.6.7.exe --diag
```

### Ubuntu / Debian Linux (`linux-x64`)

```bash
dotnet publish src/AudioSwitch.Linux/AudioSwitch.Linux.csproj -c Release -r linux-x64 -o dist-linux
python3 packaging/linux/build_packages.py

# Install .deb or standalone tarball:
sudo apt install ./dist-linux/auxhop_1.6.7_amd64.deb
```

### Artifact SHA-256 Checksums (`v1.6.7`)

```text
A3F8D402F3BB425A4F7574154DBC31448E39864EC2E4E1C2C5512DCA97BA8F47  AuxHop-1.6.7.exe (Windows v1.6.7, 54.1 MB)
AA8E6E5FBF81F8093A55DA9B5A4654F66A28CCFDB47CA0C05658A7732A893CC8  auxhop_1.6.7_amd64.deb (Linux v1.6.7, 36.3 MB)
09575A86ABCA2BC416B2405F4918C4E17513BFF21549AFEC807078354A16C063  AuxHop-linux-x64.tar.gz (Linux v1.6.7, 36.3 MB)
```
