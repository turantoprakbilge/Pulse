# SysDeck (formerly Pulse)

SysDeck is a lightweight, cross-platform hardware monitor and diagnostics dashboard for **Windows (C# / .NET single-file executable)**, **macOS (native Swift / AppKit universal app)**, and **Linux (native GTK3 / WebKit2GTK 4.1)**. It combines live hardware telemetry, component power attribution, driver & BIOS research, disk/network diagnostics, and a local AI Copilot (`agy`).

![SysDeck dashboard](pulse-preview.png)

## Highlights

- **Command Deck:** Live CPU, RAM, per-core load, network throughput, kernel pools, battery wattage, thermal zones, volume, brightness, keep-awake, and power plans.
- **Energy Lab:** EMI/RAPL and battery-anchored component power breakdown, per-app watt attribution, trip computer, vampire-spike alerts, SRUM history, and daily energy cost chart.
- **Drivers & BIOS Update Hub:** Microsoft Update Catalog HWID matching, Windows Update driver/UEFI queue, connected dock & peripheral discovery, staged/outranked DriverStore detection, and Markdown audit export.
- **Local AI Copilot:** Optional in-app assistant drawer backed by local Antigravity CLI (`agy`) with live telemetry context.
- **Performance, Processes, Disk Radar & Network:** CPU guardian, CPU/RAM/SSD benchmarks, DNS race, process inspector & security hash checks, treemap & duplicate finder, speed test, startup/services managers, and shareable HTML hardware reports.
- **Native macOS Port (`macos/`):** Universal (`arm64` + `x86_64`) Swift/AppKit desktop telemetry deck covering CPU, memory, thermals, battery, processes, ports, Homebrew, and local AI assistant integration.
- **Native Linux Port (`linux/`):** Lightweight GTK3 + WebKit2GTK 4.1 desktop telemetry deck with live `upower` battery stats, `powerprofilesctl` power profiles, CPU turbo boost `Auto (AC/Balanced) / ON / OFF` controls, PipeWire audio controls, thermal sensors, processes, listening TCP ports, APT/Snap update checks, and local `agy` copilot.

## Downloads & Build

### Pre-built Releases
Download packaged builds from [GitHub Releases](https://github.com/turantoprakbilge/Pulse/releases) or the [DeckApps Storefront](https://turantoprakbilge.github.io/DeckApps/).

### Build on Windows
```powershell
.\build.ps1
```
Compiles the C# desktop app with the built-in Windows .NET Framework 4.x compiler (`csc.exe`, `/optimize+ /debug- /platform:anycpu`) and embeds UI assets ([`ui/`](ui/)) and hardware libraries ([`lib/`](lib/)) into a standalone `SysDeck.exe`.

### Build on macOS
See [`macos/`](macos/) for native Swift/AppKit build and universal DMG packaging scripts (also automated via GitHub Actions).

### Install on Linux
```bash
./linux/install-linux.sh
```
Installs the native GTK3/WebKit2GTK launcher to `~/.local/bin/sysdeck` and `~/.local/share/applications/sysdeck.desktop` (with system tray support when `AyatanaAppIndicator3` is installed).

See [THIRD-PARTY-NOTICES.txt](THIRD-PARTY-NOTICES.txt) for bundled library attributions.

## License

MIT — see [LICENSE](LICENSE).
