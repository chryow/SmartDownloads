# SmartDownloads

A lightweight, zero-dependency Windows system tray utility in C# (.NET 8 WinForms) that automatically organizes your Windows `Downloads` folder into category subfolders, styled in a strict **Editorial E-Ink** aesthetic.

## Features

- **Corporate-Ready Folder Resolution & Recovery:** Queries Windows `FOLDERID_Downloads` (`SHGetKnownFolderPath`) to support OneDrive/IT-redirected Downloads folders, automatically self-heals `FileSystemWatcher` on error or laptop sleep/resume (`SystemEvents.PowerModeChanged`), and falls back to `%LOCALAPPDATA%\SmartDownloads` if launched from a read-only folder.
- **Security Hardened:** Skips symlinks/reparse points, hidden, system, Office temp (`~$*`), and incomplete browser files (`.crdownload`, `.part`, `.tmp`, `.download`, `.opdownload`), blocks moves into symlinked target subfolders, validates replayed `organizer.log` paths strictly inside `Downloads`, reveals files via Win32 `SHOpenFolderAndSelectItems`, and validates that the `HKCU\...\Run` entry matches the current executable path.
- **Exponential Backoff & Bounded Concurrency:** Uses `1s → 2s → 4s → 8s → 15s → 30s` (~60s total) lock & size-stability retries with a 4-task concurrency cap and collision-safe naming (` (1)`, ` (2)`).
- **Pattern & Extension Rules (`rules.json`):** Supports optional filename glob `"patterns"` (e.g., `"Screenshot*": "Screenshots"`) evaluated before extension rules, live auto-reloads on save, keeps the last valid ruleset on JSON syntax errors, and displays a vermilion warning banner in the ledger until fixed.
- **Interactive Receipt Ledger Popup:** Borderless `380x440` floating ledger with dynamic multi-monitor DPI rescaling, daily move counter, receipt date dividers (`— TODAY —`, `— YESTERDAY —`), strikethrough for moved/deleted files, left-click to reveal in Explorer, right-click row menu (`Reveal in Explorer`, `Undo This Move`, `Copy Path`), and `Ctrl+Z` undo.
- **Safe Maintenance & Logging:** Includes a `Purge Old Installers (30d+)` menu item that sends old `/Installers` files to the Windows Recycle Bin, restores recent moves from `organizer.log` across restarts, auto-trims `organizer.log` at 512 KB, and logs unhandled exceptions to `crash.log`.

## Building Locally (Windows)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

**Compact (~230 KB, requires .NET 8 Desktop Runtime):**
```powershell
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o ./publish/compact
```

**Standalone (no .NET runtime install required — ideal for locked-down work laptops):**
```powershell
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish/standalone
```

## GitHub Actions CI/CD & Releases

Pushing to `main` builds both `win-x64` artifacts on `windows-latest`. Pushing any `v*` tag (e.g., `v1.1.0`) automatically publishes a GitHub Release with:
- `SmartDownloads-win-x64-compact.exe`
- `SmartDownloads-win-x64-standalone.exe`
- `SHA256SUMS.txt`
