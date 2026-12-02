# SmartDownloads

A lightweight, zero-dependency Windows system tray utility in C# (.NET 8 WinForms) that automatically organizes `%USERPROFILE%\Downloads` into category subfolders, styled in a strict **Editorial E-Ink** aesthetic.

## Features

- **Automatic Background Watching:** Monitors the top level of `%USERPROFILE%\Downloads` for newly created and renamed files, ignoring incomplete browser downloads (`.crdownload`, `.part`, `.tmp`, `.download`, `.opdownload`).
- **Lock-Safe Moving & Collision Protection:** Retries up to 5 times (1.5s interval) until files are unlocked and never overwrites existing files (automatically appends ` (1)`, ` (2)`, etc.).
- **Configurable Rules (`rules.json`):** Auto-generates default category rules (`Installers`, `Archives`, `Documents`, `Images`, `Media`, `Code`) next to `SmartDownloads.exe` and supports live reloading.
- **Receipt Ledger Popup:** Borderless `380x440` floating ledger above the system tray with live move history, `ORGANIZE NOW`, `PAUSE` / `RESUME`, and one-click `UNDO LAST`.
- **Editorial E-Ink Tray Menu:** Custom-rendered right-click menu with `Start with Windows` (`HKCU\...\Run`), `Open Log`, and `Edit Rules`.
- **Resilient Logging:** Records moves and errors to `organizer.log` and unhandled exceptions to `crash.log` alongside the executable.

## Building Locally (Windows)

Requires the [.NET 8 SDK](https://dotnet.microsoft.com/download/dotnet/8.0).

```powershell
dotnet publish SmartDownloads.csproj -c Release -r win-x64 --no-self-contained -p:PublishSingleFile=true -o ./publish
```

The compiled single-file executable is output to `publish\SmartDownloads.exe`.

## GitHub Actions CI/CD

Pushing to `main` (or triggering `workflow_dispatch`) runs `.github/workflows/build.yml` on `windows-latest` and uploads `SmartDownloads.exe` as a downloadable build artifact.
