# SysDeck (formerly Pulse)

SysDeck is a lightweight, single-file Windows desktop monitor and diagnostics dashboard. It brings live hardware telemetry, component power breakdown, dock & driver research, disk radar, network checks, and a local Antigravity (`agy.exe`) AI Copilot into a single portable executable.

![Pulse dashboard](pulse-preview.png)

## Highlights

- **Command Deck**: Live CPU, RAM, per-core load, network, kernel pools, battery wattage, thermal zones, volume, brightness, keep-awake, and power plans.
- **Energy Lab**: Live EMI/RAPL or battery-anchored component power breakdown, per-app watt attribution, trip computer, vampire-spike alerts, SRUM history, and daily cost chart.
- **Drivers & BIOS Update Hub**: Official Microsoft Update Catalog HWID matching, Windows Update driver/UEFI queue, connected dock & peripheral discovery (including live Lenovo 40AY XML catalog), staged/outranked DriverStore detection, Beta/Preview & Cross-OEM filtering, and Markdown audit report export.
- **Local AI Copilot**: Optional in-app assistant drawer backed by local Antigravity CLI (`agy.exe`) with live telemetry context.
- **Performance, Processes, Disk Radar, Network & Health**: ProBalance CPU guardian, CPU/RAM/SSD benchmarks, DNS race, process inspector/affinity/security hash, treemap & duplicate finder, speed test, startup/services managers, and shareable HTML hardware report.

## Run on Windows

Download [the portable kit](https://github.com/turantoprakbilge/Pulse/raw/refs/heads/main/Pulse-Laptop-Portable.zip) (legacy Pulse release) or build `SysDeck.exe` from source below. Keep any bundled assets alongside the executable only when running an older non-embedded build; `build.ps1` embeds the UI, icons, and hardware libraries directly into a standalone `SysDeck.exe`.

## Build from source

Open PowerShell in the repository and run:

```powershell
.\build.ps1
```

The build script compiles the C# desktop app with the Windows .NET Framework 4.x compiler (`csc.exe`, `/optimize+ /debug- /platform:anycpu`) and outputs `SysDeck.exe`. The dashboard assets are under [ui](ui/) and hardware libraries are under [lib](lib/).

See the [third-party notices](THIRD-PARTY-NOTICES.txt) for bundled libraries.
