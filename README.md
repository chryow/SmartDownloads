# SmartDownloads

A lightweight, zero-dependency Windows system tray utility in C# (.NET 8 WinForms) that automatically organizes your Windows `Downloads` folder into category subfolders, styled in a strict **Editorial E-Ink** aesthetic.

## Features

- **Smarter Rules Engine (`rules.json`):**
  - **Ignore Globs (`"ignore"`):** Evaluated first (default `["*_KEEP.*", "*.iso"]`); matched files are never moved.
  - **Filename Patterns (`"patterns"`):** Wildcard patterns evaluated before extension rules (e.g., `"Screenshot*": "Screenshots/{YYYY-MM}"`).
  - **Dynamic Date Tokens:** Supports `{YYYY}`, `{YYYY-MM}`, and `{YYYY-MM-DD}` inside target folder paths, resolved from each file's `LastWriteTime` with per-segment containment and symlink/reparse validation.
  - **Configurable Recycle-Bin Purge (`"purge_days"`):** Sweeps configured folders (default `{"Installers": 30}`) via **Purge Old Files**, sending expired files safely to the Windows Recycle Bin.
  - **Live Auto-Reload & Error Banner:** Auto-reloads on save, keeps the last valid ruleset on JSON syntax errors, and shows a clickable vermilion banner until fixed.
- **Keyboard-First Editorial Ledger (`380x440`):**
  - **Global Hotkey:** `Ctrl + Shift + D` toggles the receipt ledger from anywhere.
  - **Dry-Run Sweep Confirmation:** Clicking `ORGANIZE NOW` previews matching files and opens an inline confirmation strip (`SWEEP N FILES -> M FOLDERS` with `CONFIRM` / `CANCEL`).
  - **Batch Undo:** Sweeps share a `BatchId` persisted in `organizer.log`, enabling **Undo Last Sweep** (`Ctrl + Shift + Z` or tray/row menu) in addition to single-file undo (`Ctrl + Z` or per-row right-click).
  - **Full Keyboard Navigation & Type-to-Filter:** `Up`/`Down` select rows, `Enter` reveals in Explorer, `Ctrl + C` copies path, typing or `Ctrl + F` opens the live filter bar, and `Esc` clears filter/confirmation before closing.
  - **Receipt Export:** Footer `EXPORT` link (and tray menu) copies today's formatted receipt summary to the clipboard.
- **Corporate Work-Laptop Security & Reliability:**
  - Queries Windows `FOLDERID_Downloads` (`SHGetKnownFolderPath`) for OneDrive/IT-redirected Downloads folders.
  - Blocks symlinks/reparse points, hidden/system files, Office temp (`~$*`), and incomplete browser downloads; validates all `organizer.log` replay paths strictly inside `Downloads`; reveals files via Win32 `SHOpenFolderAndSelectItems`; verifies `HKCU\...\Run` matches the current executable path.
  - Self-heals `FileSystemWatcher` on error and sleep/resume (`SystemEvents.PowerModeChanged`), uses exponential backoff (`1s → 2s → 4s → 8s → 15s → 30s`), caps batch concurrency at 4, and falls back to `%LOCALAPPDATA%\SmartDownloads` when launched from a read-only folder.

## Testing & Building Locally (Windows)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0). `SmartDownloads.csproj` itself has **zero NuGet dependencies**.

```powershell
# Run unit tests
dotnet test SmartDownloads.Tests/SmartDownloads.Tests.csproj -c Release

# Compact build (~295 KB, requires .NET 8 Desktop Runtime)
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o ./publish/compact

# Standalone build (~69 MB, zero runtime install required — ideal for locked-down work laptops)
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --self-contained true -p:PublishSingleFile=true -p:IncludeNativeLibrariesForSelfExtract=true -p:EnableCompressionInSingleFile=true -o ./publish/standalone
```

## GitHub Actions CI/CD & Releases

Pushing to `main` runs `SmartDownloads.Tests` and builds both `win-x64` artifacts on `windows-latest`. Pushing any `v*` tag (e.g., `v1.2.0`) automatically publishes a GitHub Release with:
- `SmartDownloads-win-x64-compact.exe`
- `SmartDownloads-win-x64-standalone.exe`
- `SHA256SUMS.txt`
