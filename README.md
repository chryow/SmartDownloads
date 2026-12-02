# SmartDownloads

A lightweight, zero-dependency Windows system tray utility in C# (.NET 8 WinForms) that automatically organizes `%USERPROFILE%\Downloads` into category subfolders, styled in a strict **Editorial E-Ink** aesthetic.

## Features

- **Automatic Background Watching:** Monitors the top level of `%USERPROFILE%\Downloads` for newly created and renamed files, ignoring incomplete browser downloads (`.crdownload`, `.part`, `.tmp`, `.download`, `.opdownload`), Office lock files (`~$*`), and system files (`desktop.ini`, `thumbs.db`).
- **Lock-Safe & Size-Stable Moving:** Retries up to 5 times (1.5s interval) until files are unlocked and finished writing, bounds batch concurrency to avoid CPU spikes, and never overwrites existing files (automatically appends ` (1)`, ` (2)`, etc.).
- **Live-Reloading Rules (`rules.json`):** Auto-generates default category rules (`Installers`, `Archives`, `Documents`, `Images`, `Media`, `Code`) next to `SmartDownloads.exe` and automatically reloads rules whenever you save `rules.json`.
- **Interactive Receipt Ledger Popup:** Borderless `380x440` floating ledger above the system tray with daily move count, `ORGANIZE NOW`, `PAUSE` / `RESUME`, `UNDO LAST` (or `Ctrl+Z`), and click-any-row to reveal the moved file in Windows Explorer.
- **Persistent Ledger & Auto-Trimming Logs:** Restores recent moves across restarts from `organizer.log`, automatically trims `organizer.log` at 512 KB, and writes unhandled exception stack traces to `crash.log`.
- **Single-Instance Relaunch:** Launching `SmartDownloads.exe` while already running in the tray pops open the receipt ledger.
- **Editorial E-Ink Tray Menu:** Custom-rendered right-click menu with `Start with Windows` (`HKCU\...\Run`), `Open Log`, and `Edit Rules`.

## Building Locally (Windows)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

**Compact (~220 KB, requires .NET 8 Desktop Runtime):**
```powershell
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o ./publish/compact
```

**Standalone (no .NET runtime install required — ideal for locked-down work laptops):**
```powershell
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish/standalone
```

## GitHub Actions CI/CD

Pushing to `main` (or triggering `workflow_dispatch`) runs `.github/workflows/build.yml` on `windows-latest` and uploads both artifacts:
- `SmartDownloads-win-x64-compact` — lightweight ~220 KB `.exe` (requires .NET 8 Desktop Runtime)
- `SmartDownloads-win-x64-standalone` — compressed self-contained `.exe` (zero installs required)
