# Pulse

Pulse is a Windows desktop monitor and diagnostics dashboard. It brings live hardware readings, disk activity, and network checks into a single interface.

![Pulse dashboard](pulse-preview.png)

## Run on Windows

Download [the portable kit](https://github.com/turantoprakbilge/Pulse/raw/refs/heads/main/Pulse-Laptop-Portable.zip), extract the archive to a folder, and run `Pulse.exe`. Keep the files that ship with it in the same folder.

## Build from source

Open PowerShell in the repository and run:

```powershell
.\build.ps1
```

The build script compiles the C# desktop app with the Windows .NET Framework compiler. The dashboard assets are under [ui](ui/) and hardware libraries are under [lib](lib/).

See the [third-party notices](THIRD-PARTY-NOTICES.txt) for bundled libraries.
