using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using Microsoft.VisualBasic.FileIO;
using Microsoft.Win32;

namespace SmartDownloads;

/// <summary>
/// Represents a completed file organization move for ledger display and undo support.
/// </summary>
public sealed record MoveRecord(
    string SourcePath,
    string DestinationPath,
    DateTime Timestamp,
    string FolderName,
    string? BatchId = null)
{
    public string FileName => Path.GetFileName(DestinationPath);
}

/// <summary>
/// Represents a planned file move returned by a dry-run preview without modifying disk state.
/// </summary>
public sealed record PreviewMove(
    string SourcePath,
    string TargetFolder)
{
    public string FileName => Path.GetFileName(SourcePath);
}

/// <summary>
/// Watches the user's Downloads folder and automatically organizes files into category subfolders
/// based on ignore globs, filename pattern rules, dynamic date tokens, and extension mappings in rules.json.
/// </summary>
public sealed class OrganizerService : IDisposable
{
    // Exponential backoff: 1s -> 2s -> 4s -> 8s -> 15s -> 30s (~60s total across 7 attempts)
    private static readonly int[] RetryDelaysMs = { 1000, 2000, 4000, 8000, 15000, 30000 };
    private const int SizeStabilityDelayMs = 150;
    private const int RulesReloadDebounceMs = 400;
    private const int MaxHistoryEntries = 200;
    private const int MaxConcurrentMoves = 4;
    private const long MaxLogBytes = 512 * 1024;
    private const long RetainedLogBytes = 256 * 1024;
    private const long MaxRulesFileBytes = 1024 * 1024;
    private const long MaxLogReplayBytes = 2 * 1024 * 1024;

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

    private static readonly HashSet<string> ReservedWindowsDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload",
        ".part",
        ".tmp",
        ".download",
        ".opdownload"
    };

    private static readonly HashSet<string> IgnoredFileNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "desktop.ini",
        "thumbs.db",
        ".ds_store"
    };

    private static readonly JsonDocumentOptions JsonDocOptions = new()
    {
        CommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private static readonly JsonSerializerOptions JsonWriteOptions = new()
    {
        WriteIndented = true
    };

    private readonly object _rulesLock = new();
    private readonly object _historyLock = new();
    private readonly object _moveLock = new();
    private readonly object _logLock = new();
    private readonly object _watcherLock = new();
    private readonly object _rulesDebounceLock = new();

    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _suppressedUndoPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MoveRecord> _history = new();
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentMoves, MaxConcurrentMoves);
    private readonly CancellationTokenSource _cts = new();
    private readonly string _normalizedDownloadsPrefix;

    private List<string> _ignorePatterns = new();
    private List<(string Pattern, string FolderTemplate)> _patternRules = new();
    private Dictionary<string, string> _extensionToFolder = new(StringComparer.OrdinalIgnoreCase);
    private Dictionary<string, int> _purgeDaysByFolder = new(StringComparer.OrdinalIgnoreCase)
    {
        ["Installers"] = 30
    };

    private FileSystemWatcher? _watcher;
    private FileSystemWatcher? _rulesWatcher;
    private CancellationTokenSource? _rulesReloadDebounceCts;
    private string? _lastRulesError;
    private bool _isPaused;
    private bool _powerHooked;
    private bool _disposed;

    public string DownloadsPath { get; }
    public string RulesFilePath { get; }
    public string LogFilePath { get; }

    public bool IsPaused
    {
        get => _isPaused;
        private set => _isPaused = value;
    }

    public string? LastRulesError
    {
        get
        {
            lock (_rulesLock)
            {
                return _lastRulesError;
            }
        }
    }

    public bool CanUndo
    {
        get
        {
            lock (_historyLock)
            {
                return _history.Count > 0;
            }
        }
    }

    public bool CanUndoLastSweep => GetLastSweepBatchId() is not null;

    public int LastSweepCount
    {
        get
        {
            lock (_historyLock)
            {
                string? batchId = GetLastSweepBatchIdLocked();
                if (batchId is null)
                {
                    return 0;
                }

                int count = 0;
                for (int i = 0; i < _history.Count; i++)
                {
                    if (string.Equals(_history[i].BatchId, batchId, StringComparison.Ordinal))
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    public int TodayMoveCount
    {
        get
        {
            DateTime today = DateTime.Today;
            lock (_historyLock)
            {
                int count = 0;
                for (int i = 0; i < _history.Count; i++)
                {
                    if (_history[i].Timestamp.Date == today)
                    {
                        count++;
                    }
                }
                return count;
            }
        }
    }

    public int RuleCount
    {
        get
        {
            lock (_rulesLock)
            {
                return _extensionToFolder.Count + _patternRules.Count;
            }
        }
    }

    /// <summary>Raised whenever a move is recorded or undone.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>Raised whenever watching is paused/resumed or rules error state changes.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised whenever rules.json is auto-reloaded after an edit.</summary>
    public event EventHandler<string>? RulesReloaded;

    public OrganizerService()
        : this(ResolveDownloadsPath(), AppPaths.RulesFilePath, AppPaths.LogFilePath)
    {
        if (AppPaths.UsingFallbackDataDirectory)
        {
            Log("INFO", $"Executable directory is read-only; storing config/logs in '{AppPaths.DataDirectory}'.");
        }
    }

    /// <summary>
    /// Creates an OrganizerService bound to explicit paths (used by automated unit tests and custom setups).
    /// </summary>
    public OrganizerService(string downloadsPath, string rulesFilePath, string logFilePath)
    {
        DownloadsPath = Path.GetFullPath(downloadsPath);
        _normalizedDownloadsPrefix = DownloadsPath
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        RulesFilePath = Path.GetFullPath(rulesFilePath);
        LogFilePath = Path.GetFullPath(logFilePath);

        string? rulesParent = Path.GetDirectoryName(RulesFilePath);
        if (!string.IsNullOrEmpty(rulesParent))
        {
            Directory.CreateDirectory(rulesParent);
        }

        EnsureRulesFileExists();
        LoadRules(out _);
        RestoreHistoryFromLog();
    }

    /// <summary>
    /// Resolves the actual Windows Downloads folder via SHGetKnownFolderPath (supports OneDrive/IT redirection),
    /// falling back to %USERPROFILE%\Downloads if unavailable.
    /// </summary>
    private static string ResolveDownloadsPath()
    {
        try
        {
            if (SHGetKnownFolderPath(FolderIdDownloads, 0, IntPtr.Zero, out IntPtr pPath) == 0 && pPath != IntPtr.Zero)
            {
                try
                {
                    string? knownPath = Marshal.PtrToStringUni(pPath);
                    if (!string.IsNullOrWhiteSpace(knownPath))
                    {
                        return Path.GetFullPath(knownPath);
                    }
                }
                finally
                {
                    Marshal.FreeCoTaskMem(pPath);
                }
            }
        }
        catch
        {
            // Fall back to standard profile path below.
        }

        return Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    [DefaultDllImportSearchPaths(DllImportSearchPath.System32)]
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    /// <summary>
    /// Validates that a path canonically resolves strictly inside DownloadsPath (prevents traversal & prefix collisions).
    /// </summary>
    public bool IsPathStrictlyInsideDownloads(string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            string full = Path.GetFullPath(candidatePath);
            return full.StartsWith(_normalizedDownloadsPrefix, StringComparison.OrdinalIgnoreCase)
                && full.Length > _normalizedDownloadsPrefix.Length;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Starts monitoring the Downloads folder, rules.json, and system sleep/resume events.
    /// </summary>
    public void Start()
    {
        ThrowIfDisposed();

        lock (_watcherLock)
        {
            if (_watcher is not null)
            {
                return;
            }

            CreateDownloadsWatcherCore();
        }

        StartRulesWatcher();

        if (!_powerHooked)
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            _powerHooked = true;
        }

        Log("INFO", $"Started watching '{DownloadsPath}' with {RuleCount} rules.");
    }

    private void CreateDownloadsWatcherCore()
    {
        if (!Directory.Exists(DownloadsPath))
        {
            Directory.CreateDirectory(DownloadsPath);
        }

        var watcher = new FileSystemWatcher(DownloadsPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
            InternalBufferSize = 65536
        };

        watcher.Created += OnFileEvent;
        watcher.Renamed += OnFileRenamed;
        watcher.Error += OnWatcherError;
        watcher.EnableRaisingEvents = !IsPaused;
        _watcher = watcher;
    }

    private void RecreateDownloadsWatcher(string reason)
    {
        if (_disposed)
        {
            return;
        }

        lock (_watcherLock)
        {
            if (_disposed)
            {
                return;
            }

            if (_watcher is not null)
            {
                try
                {
                    _watcher.EnableRaisingEvents = false;
                    _watcher.Created -= OnFileEvent;
                    _watcher.Renamed -= OnFileRenamed;
                    _watcher.Error -= OnWatcherError;
                    _watcher.Dispose();
                }
                catch
                {
                    // Ignore disposal errors from faulted watcher.
                }
                _watcher = null;
            }

            try
            {
                CreateDownloadsWatcherCore();
                Log("INFO", $"Rebuilt Downloads watcher ({reason}).");
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Failed to rebuild Downloads watcher ({reason}): {ex.Message}");
            }
        }
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode != PowerModes.Resume || _disposed)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                // Allow OneDrive / network mounts a brief window to settle after laptop wake.
                await Task.Delay(2000, _cts.Token).ConfigureAwait(false);
                if (_disposed)
                {
                    return;
                }

                RecreateDownloadsWatcher("system resume");
                if (!IsPaused)
                {
                    int moved = await OrganizeNowAsync(_cts.Token).ConfigureAwait(false);
                    if (moved > 0)
                    {
                        Log("INFO", $"Post-resume catch-up sweep organized {moved} file(s).");
                    }
                }
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Post-resume recovery error: {ex.Message}");
            }
        });
    }

    private void StartRulesWatcher()
    {
        string? rulesDir = Path.GetDirectoryName(RulesFilePath);
        if (string.IsNullOrEmpty(rulesDir) || !Directory.Exists(rulesDir))
        {
            return;
        }

        _rulesWatcher = new FileSystemWatcher(rulesDir, Path.GetFileName(RulesFilePath))
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.LastWrite | NotifyFilters.FileName | NotifyFilters.Size
        };

        _rulesWatcher.Changed += OnRulesFileChanged;
        _rulesWatcher.Created += OnRulesFileChanged;
        _rulesWatcher.Renamed += OnRulesFileChanged;
        _rulesWatcher.EnableRaisingEvents = true;
    }

    private void OnRulesFileChanged(object sender, FileSystemEventArgs e)
    {
        if (_disposed)
        {
            return;
        }

        CancellationTokenSource debounceCts;
        lock (_rulesDebounceLock)
        {
            _rulesReloadDebounceCts?.Cancel();
            _rulesReloadDebounceCts?.Dispose();
            debounceCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token);
            _rulesReloadDebounceCts = debounceCts;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(RulesReloadDebounceMs, debounceCts.Token).ConfigureAwait(false);
                if (_disposed || !File.Exists(RulesFilePath))
                {
                    return;
                }

                if (LoadRules(out string statusMessage))
                {
                    RulesReloaded?.Invoke(this, $"Rules auto-reloaded: {statusMessage}");
                }
                else
                {
                    RulesReloaded?.Invoke(this, $"rules.json error (kept previous rules): {statusMessage}");
                }
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer file save event or shutdown.
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Auto-reload of rules.json failed: {ex.Message}");
            }
        });
    }

    /// <summary>
    /// Pauses or resumes automatic folder watching.
    /// </summary>
    public void SetPaused(bool paused)
    {
        ThrowIfDisposed();

        if (IsPaused == paused)
        {
            return;
        }

        IsPaused = paused;
        lock (_watcherLock)
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = !paused;
            }
        }

        Log("INFO", paused ? "Watching paused by user." : "Watching resumed by user.");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePause() => SetPaused(!IsPaused);

    /// <summary>
    /// Reloads ignore, pattern, purge, and extension rules from rules.json while keeping the previous ruleset on failure.
    /// </summary>
    public bool ReloadRules(out string statusMessage)
    {
        ThrowIfDisposed();
        EnsureRulesFileExists();
        return LoadRules(out statusMessage);
    }

    /// <summary>
    /// Computes the planned moves for top-level files currently in Downloads without moving any files.
    /// </summary>
    public IReadOnlyList<PreviewMove> PreviewOrganizeExisting()
    {
        ThrowIfDisposed();

        if (!Directory.Exists(DownloadsPath))
        {
            return Array.Empty<PreviewMove>();
        }

        string[] files;
        try
        {
            files = Directory.GetFiles(DownloadsPath, "*", System.IO.SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Failed to preview Downloads folder: {ex.Message}");
            return Array.Empty<PreviewMove>();
        }

        var planned = new List<PreviewMove>(files.Length);
        foreach (string file in files)
        {
            if (Directory.Exists(file) || IsIgnoredSystemOrTempFile(file))
            {
                continue;
            }

            string fileName = Path.GetFileName(file);
            DateTime fileTime = GetFileTimestampOrNow(file);
            string? targetFolder = ResolveTargetFolder(fileName, fileTime);
            if (targetFolder is not null)
            {
                planned.Add(new PreviewMove(file, targetFolder));
            }
        }

        return planned;
    }

    /// <summary>
    /// Immediately sweeps all top-level files currently in Downloads under a single shared BatchId.
    /// </summary>
    public async Task<int> OrganizeNowAsync(CancellationToken cancellationToken = default)
    {
        ThrowIfDisposed();

        if (!Directory.Exists(DownloadsPath))
        {
            return 0;
        }

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_cts.Token, cancellationToken);
        string[] files;
        try
        {
            files = Directory.GetFiles(DownloadsPath, "*", System.IO.SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Failed to enumerate Downloads folder: {ex.Message}");
            return 0;
        }

        string batchId = $"B{DateTime.UtcNow:yyyyMMddHHmmssfff}-{Guid.NewGuid().ToString("N")[..4]}";
        var tasks = new List<Task<bool>>(files.Length);
        foreach (string file in files)
        {
            tasks.Add(ProcessFileWithRetryAsync(file, verifySizeStability: false, batchId, linkedCts.Token));
        }

        bool[] results = await Task.WhenAll(tasks).ConfigureAwait(false);
        int movedCount = 0;
        foreach (bool moved in results)
        {
            if (moved)
            {
                movedCount++;
            }
        }

        return movedCount;
    }

    /// <summary>
    /// Sweeps all folders configured under "purge_days" in rules.json and sends expired files to the Recycle Bin.
    /// </summary>
    public int PurgeOldFiles(out string message)
    {
        ThrowIfDisposed();

        List<KeyValuePair<string, int>> purgeTargets;
        lock (_rulesLock)
        {
            purgeTargets = _purgeDaysByFolder.ToList();
        }

        if (purgeTargets.Count == 0)
        {
            message = "No folders configured under \"purge_days\" in rules.json.";
            return 0;
        }

        int totalPurged = 0;
        int foldersTouched = 0;

        foreach (var (relativeFolder, maxAgeDays) in purgeTargets)
        {
            if (maxAgeDays <= 0 || !TryParseRelativeFolderSegments(relativeFolder, out string[] segments))
            {
                continue;
            }

            if (!TryGetExistingSafeDirectory(segments, out string? rootDir) || rootDir is null)
            {
                continue;
            }

            DateTime cutoff = DateTime.Now.AddDays(-maxAgeDays);
            int folderPurged = PurgeDirectoryTreeSafe(rootDir, cutoff);
            if (folderPurged > 0)
            {
                totalPurged += folderPurged;
                foldersTouched++;
            }
        }

        if (totalPurged > 0)
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        message = totalPurged switch
        {
            0 => "No expired files found for configured purge_days folders.",
            1 => "Sent 1 old file to the Recycle Bin.",
            _ => foldersTouched > 1
                ? $"Sent {totalPurged} old files across {foldersTouched} folders to the Recycle Bin."
                : $"Sent {totalPurged} old files to the Recycle Bin."
        };
        return totalPurged;
    }

    private int PurgeDirectoryTreeSafe(string rootDir, DateTime cutoff)
    {
        int purged = 0;
        var pendingDirs = new Stack<string>();
        pendingDirs.Push(rootDir);

        while (pendingDirs.Count > 0)
        {
            string currentDir = pendingDirs.Pop();
            if (!IsPathStrictlyInsideDownloads(currentDir) || IsReparsePoint(currentDir))
            {
                continue;
            }

            string[] files;
            try
            {
                files = Directory.GetFiles(currentDir, "*", System.IO.SearchOption.TopDirectoryOnly);
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Failed to scan '{currentDir}' during purge: {ex.Message}");
                continue;
            }

            foreach (string file in files)
            {
                try
                {
                    if (!IsPathStrictlyInsideDownloads(file))
                    {
                        continue;
                    }

                    FileAttributes attrs = File.GetAttributes(file);
                    if ((attrs & (FileAttributes.ReparsePoint | FileAttributes.Hidden | FileAttributes.System)) != 0)
                    {
                        continue;
                    }

                    if (File.GetLastWriteTime(file) >= cutoff)
                    {
                        continue;
                    }

                    FileSystem.DeleteFile(file, UIOption.OnlyErrorDialogs, RecycleOption.SendToRecycleBin);
                    purged++;
                    string rel = Path.GetRelativePath(DownloadsPath, file);
                    Log("PURGE", $"{rel} -> Recycle Bin");
                }
                catch (Exception ex)
                {
                    Log("ERROR", $"Failed to recycle '{Path.GetFileName(file)}': {ex.Message}");
                }
            }

            try
            {
                foreach (string subDir in Directory.GetDirectories(currentDir, "*", System.IO.SearchOption.TopDirectoryOnly))
                {
                    if (IsPathStrictlyInsideDownloads(subDir) && !IsReparsePoint(subDir))
                    {
                        pendingDirs.Push(subDir);
                    }
                }
            }
            catch
            {
                // Skip inaccessible subdirectories.
            }
        }

        return purged;
    }

    /// <summary>
    /// Formats today's receipt entries as a clean plain-text/Markdown summary for clipboard export.
    /// </summary>
    public string FormatTodayReceipt()
    {
        DateTime today = DateTime.Today;
        List<MoveRecord> todayEntries;
        lock (_historyLock)
        {
            todayEntries = _history
                .Where(m => m.Timestamp.Date == today)
                .ToList();
        }

        const string rule = "--------------------------------------------------";
        var sb = new StringBuilder();
        sb.AppendLine($"SMART DOWNLOADS // {today:yyyy-MM-dd}");
        sb.AppendLine(rule);

        if (todayEntries.Count == 0)
        {
            sb.AppendLine("— NO ENTRIES TODAY —");
        }
        else
        {
            int maxNameLen = Math.Min(36, todayEntries.Max(e => e.FileName.Length));
            foreach (MoveRecord entry in todayEntries)
            {
                string displayName = entry.FileName.Length > 36
                    ? entry.FileName[..33] + "..."
                    : entry.FileName.PadRight(maxNameLen);

                sb.AppendLine($"{entry.Timestamp:HH:mm}  {displayName}  ->  {entry.FolderName.ToUpperInvariant()}/");
            }
        }

        sb.AppendLine(rule);
        sb.Append($"TOTAL: {todayEntries.Count} {(todayEntries.Count == 1 ? "FILE" : "FILES")}");
        return sb.ToString();
    }

    /// <summary>
    /// Returns a snapshot of recent moves ordered newest-first.
    /// </summary>
    public IReadOnlyList<MoveRecord> GetHistory()
    {
        lock (_historyLock)
        {
            var snapshot = new List<MoveRecord>(_history.Count);
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                snapshot.Add(_history[i]);
            }
            return snapshot;
        }
    }

    /// <summary>
    /// Undoes the most recent move, restoring the file back to the Downloads root without overwriting.
    /// </summary>
    public bool UndoLastMove(out string message)
    {
        ThrowIfDisposed();

        MoveRecord? lastMove;
        lock (_historyLock)
        {
            if (_history.Count == 0)
            {
                message = "No recent moves to undo.";
                return false;
            }

            lastMove = _history[^1];
        }

        return UndoMove(lastMove, out message);
    }

    /// <summary>
    /// Undoes all moves belonging to the most recent "Organize Existing Files Now" sweep batch.
    /// </summary>
    public bool UndoLastSweep(out string message)
    {
        ThrowIfDisposed();

        List<MoveRecord> batchMoves;
        lock (_historyLock)
        {
            string? batchId = GetLastSweepBatchIdLocked();
            if (batchId is null)
            {
                message = "No recent sweep batch to undo.";
                return false;
            }

            batchMoves = new List<MoveRecord>();
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                if (string.Equals(_history[i].BatchId, batchId, StringComparison.Ordinal))
                {
                    batchMoves.Add(_history[i]);
                }
            }
        }

        int restored = 0;
        int failed = 0;

        foreach (MoveRecord record in batchMoves)
        {
            if (UndoMoveCore(record, suppressNotification: true, out _))
            {
                restored++;
            }
            else
            {
                failed++;
            }
        }

        HistoryChanged?.Invoke(this, EventArgs.Empty);

        if (restored == 0)
        {
            message = "Could not restore any files from the last sweep (files may have been moved or deleted).";
            return false;
        }

        message = failed > 0
            ? $"Undid last sweep: restored {restored} {(restored == 1 ? "file" : "files")} ({failed} skipped)."
            : $"Undid last sweep: restored {restored} {(restored == 1 ? "file" : "files")}.";
        return true;
    }

    /// <summary>
    /// Undoes a specific move record from history, validating paths stay strictly inside Downloads.
    /// </summary>
    public bool UndoMove(MoveRecord targetMove, out string message)
    {
        ThrowIfDisposed();
        return UndoMoveCore(targetMove, suppressNotification: false, out message);
    }

    private bool UndoMoveCore(MoveRecord targetMove, bool suppressNotification, out string message)
    {
        if (!IsPathStrictlyInsideDownloads(targetMove.DestinationPath) ||
            !IsPathStrictlyInsideDownloads(targetMove.SourcePath))
        {
            RemoveHistoryEntry(targetMove);
            message = "Blocked undo: recorded path lies outside Downloads.";
            Log("ERROR", message);
            if (!suppressNotification)
            {
                HistoryChanged?.Invoke(this, EventArgs.Empty);
            }
            return false;
        }

        if (!File.Exists(targetMove.DestinationPath))
        {
            RemoveHistoryEntry(targetMove);
            message = $"Cannot undo: '{targetMove.FileName}' was no longer found in {targetMove.FolderName}/.";
            Log("ERROR", message);
            if (!suppressNotification)
            {
                HistoryChanged?.Invoke(this, EventArgs.Empty);
            }
            return false;
        }

        if (IsReparsePoint(targetMove.DestinationPath) || HasReparsePointAncestorInsideDownloads(targetMove.DestinationPath))
        {
            message = $"Blocked undo: '{targetMove.FileName}' or its folder is a symlink/reparse point.";
            Log("ERROR", message);
            return false;
        }

        try
        {
            string restoredPath;
            lock (_moveLock)
            {
                Directory.CreateDirectory(DownloadsPath);
                string desiredFileName = Path.GetFileName(targetMove.SourcePath);
                if (!IsSafeSingleFileName(desiredFileName))
                {
                    message = "Blocked undo: recorded source filename is invalid.";
                    Log("ERROR", message);
                    return false;
                }

                restoredPath = GetUniqueDestinationPath(DownloadsPath, desiredFileName);

                if (!IsPathStrictlyInsideDownloads(restoredPath))
                {
                    message = "Blocked undo: restore target resolved outside Downloads.";
                    Log("ERROR", message);
                    return false;
                }

                // Suppress watcher events briefly so the restored file is not immediately re-organized.
                _suppressedUndoPaths[restoredPath] = DateTime.UtcNow.AddSeconds(5);
                File.Move(targetMove.DestinationPath, restoredPath);
            }

            RemoveHistoryEntry(targetMove);

            string restoredName = Path.GetFileName(restoredPath);
            string logRelFolder = targetMove.FolderName.Replace('/', '\\');
            message = $"Restored '{restoredName}' from {targetMove.FolderName}/.";
            Log("UNDO", $"{logRelFolder}\\{targetMove.FileName} -> {restoredName}");
            if (!suppressNotification)
            {
                HistoryChanged?.Invoke(this, EventArgs.Empty);
            }
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to undo move for '{targetMove.FileName}': {ex.Message}";
            Log("ERROR", message);
            return false;
        }
    }

    private string? GetLastSweepBatchId()
    {
        lock (_historyLock)
        {
            return GetLastSweepBatchIdLocked();
        }
    }

    private string? GetLastSweepBatchIdLocked()
    {
        for (int i = _history.Count - 1; i >= 0; i--)
        {
            if (!string.IsNullOrEmpty(_history[i].BatchId))
            {
                return _history[i].BatchId;
            }
        }

        return null;
    }

    private void RemoveHistoryEntry(MoveRecord record)
    {
        lock (_historyLock)
        {
            for (int i = _history.Count - 1; i >= 0; i--)
            {
                if (ReferenceEquals(_history[i], record) || _history[i] == record)
                {
                    _history.RemoveAt(i);
                    break;
                }
            }
        }
    }

    public void EnsureRulesFileExists()
    {
        if (File.Exists(RulesFilePath) || IsReparsePoint(RulesFilePath))
        {
            return;
        }

        var defaults = new Dictionary<string, object>
        {
            ["ignore"] = new[] { "*_KEEP.*", "*.iso" },
            ["patterns"] = new Dictionary<string, string>
            {
                ["Screenshot*"] = "Screenshots/{YYYY-MM}"
            },
            ["purge_days"] = new Dictionary<string, int>
            {
                ["Installers"] = 30
            },
            ["Installers"] = new[] { ".exe", ".msi", ".msix" },
            ["Archives"] = new[] { ".zip", ".rar", ".7z", ".tar", ".gz" },
            ["Documents"] = new[] { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv" },
            ["Images"] = new[] { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".ico" },
            ["Media"] = new[] { ".mp4", ".mkv", ".mov", ".mp3", ".wav" },
            ["Code"] = new[] { ".json", ".xml", ".yaml", ".yml", ".sql" }
        };

        string json = JsonSerializer.Serialize(defaults, JsonWriteOptions);
        File.WriteAllText(RulesFilePath, json);
        Log("INFO", "Generated default rules.json.");
    }

    public void EnsureLogFileExists()
    {
        lock (_logLock)
        {
            if (!File.Exists(LogFilePath) && !IsReparsePoint(LogFilePath))
            {
                File.WriteAllText(LogFilePath, string.Empty);
            }
        }
    }

    private bool LoadRules(out string statusMessage)
    {
        try
        {
            if (IsReparsePoint(RulesFilePath))
            {
                throw new IOException("Refusing to load rules.json because it is a symlink/reparse point.");
            }

            var rulesInfo = new FileInfo(RulesFilePath);
            if (rulesInfo.Exists && rulesInfo.Length > MaxRulesFileBytes)
            {
                throw new InvalidDataException($"rules.json exceeds the maximum allowed size ({MaxRulesFileBytes / 1024} KB).");
            }

            string json = File.ReadAllText(RulesFilePath);
            using JsonDocument doc = JsonDocument.Parse(json, JsonDocOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Root element must be a JSON object.");
            }

            var ignorePatterns = new List<string>();
            var patterns = new List<(string Pattern, string FolderTemplate)>();
            var extensionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var purgeDays = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
            bool hasExplicitPurgeSection = false;
            int categoryCount = 0;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "ignore", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Array)
                {
                    foreach (JsonElement item in prop.Value.EnumerateArray())
                    {
                        if (item.ValueKind == JsonValueKind.String)
                        {
                            string pattern = (item.GetString() ?? string.Empty).Trim();
                            if (!string.IsNullOrEmpty(pattern))
                            {
                                ignorePatterns.Add(pattern);
                            }
                        }
                    }
                    continue;
                }

                if (string.Equals(prop.Name, "patterns", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty patProp in prop.Value.EnumerateObject())
                    {
                        if (patProp.Value.ValueKind == JsonValueKind.String)
                        {
                            string pattern = patProp.Name.Trim();
                            string folderTemplate = SanitizeFolderTemplate(patProp.Value.GetString() ?? string.Empty);
                            if (!string.IsNullOrEmpty(pattern) && !string.IsNullOrEmpty(folderTemplate))
                            {
                                patterns.Add((pattern, folderTemplate));
                            }
                        }
                        else if (patProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            string folderTemplate = SanitizeFolderTemplate(patProp.Name);
                            if (string.IsNullOrEmpty(folderTemplate))
                            {
                                continue;
                            }

                            foreach (JsonElement item in patProp.Value.EnumerateArray())
                            {
                                if (item.ValueKind == JsonValueKind.String)
                                {
                                    string pattern = (item.GetString() ?? string.Empty).Trim();
                                    if (!string.IsNullOrEmpty(pattern))
                                    {
                                        patterns.Add((pattern, folderTemplate));
                                    }
                                }
                            }
                        }
                    }
                    continue;
                }

                if (string.Equals(prop.Name, "purge_days", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    hasExplicitPurgeSection = true;
                    foreach (JsonProperty purgeProp in prop.Value.EnumerateObject())
                    {
                        if (purgeProp.Value.ValueKind == JsonValueKind.Number &&
                            purgeProp.Value.TryGetInt32(out int days) &&
                            days > 0)
                        {
                            string folder = SanitizeRelativeFolderPath(purgeProp.Name);
                            if (!string.IsNullOrEmpty(folder))
                            {
                                purgeDays[folder] = days;
                            }
                        }
                    }
                    continue;
                }

                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string folderName = SanitizeFolderTemplate(prop.Name);
                if (string.IsNullOrEmpty(folderName))
                {
                    continue;
                }

                categoryCount++;
                foreach (JsonElement extElem in prop.Value.EnumerateArray())
                {
                    if (extElem.ValueKind != JsonValueKind.String)
                    {
                        continue;
                    }

                    string ext = (extElem.GetString() ?? string.Empty).Trim();
                    if (string.IsNullOrEmpty(ext))
                    {
                        continue;
                    }

                    if (!ext.StartsWith('.'))
                    {
                        ext = "." + ext;
                    }

                    extensionMap[ext.ToLowerInvariant()] = folderName;
                }
            }

            if (!hasExplicitPurgeSection)
            {
                purgeDays["Installers"] = 30;
            }

            bool errorStateChanged;
            lock (_rulesLock)
            {
                _ignorePatterns = ignorePatterns;
                _patternRules = patterns;
                _extensionToFolder = extensionMap;
                _purgeDaysByFolder = purgeDays;
                errorStateChanged = _lastRulesError is not null;
                _lastRulesError = null;
            }

            statusMessage = $"Loaded {extensionMap.Count} extension, {patterns.Count} pattern, {ignorePatterns.Count} ignore rules ({categoryCount} categories).";
            Log("INFO", statusMessage);
            if (errorStateChanged)
            {
                StateChanged?.Invoke(this, EventArgs.Empty);
            }
            return true;
        }
        catch (Exception ex)
        {
            // Keep the last valid ruleset intact in memory and surface the error banner in the UI.
            statusMessage = ex.Message;
            lock (_rulesLock)
            {
                _lastRulesError = ex.Message;
            }

            Log("ERROR", $"Failed to parse rules.json (keeping previous rules): {ex.Message}");
            StateChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }
    }

    private void RestoreHistoryFromLog()
    {
        if (!File.Exists(LogFilePath) || IsReparsePoint(LogFilePath))
        {
            return;
        }

        try
        {
            var logInfo = new FileInfo(LogFilePath);
            if (!logInfo.Exists || logInfo.Length > MaxLogReplayBytes)
            {
                return;
            }

            var restored = new List<MoveRecord>();
            foreach (string line in File.ReadLines(LogFilePath))
            {
                if (line.Length < 28 || line[0] != '[' || line[20] != ']')
                {
                    continue;
                }

                if (!DateTime.TryParseExact(
                        line.AsSpan(1, 19),
                        "yyyy-MM-dd HH:mm:ss",
                        CultureInfo.InvariantCulture,
                        DateTimeStyles.None,
                        out DateTime timestamp))
                {
                    continue;
                }

                ReadOnlySpan<char> body = line.AsSpan(22);
                if (body.StartsWith("MOVE  ", StringComparison.Ordinal))
                {
                    string payload = body.Slice(6).ToString();
                    string? batchId = null;

                    if (payload.StartsWith("[batch:", StringComparison.Ordinal))
                    {
                        int endBracket = payload.IndexOf("] ", StringComparison.Ordinal);
                        if (endBracket > 7)
                        {
                            batchId = payload.Substring(7, endBracket - 7).Trim();
                            if (string.IsNullOrEmpty(batchId))
                            {
                                batchId = null;
                            }
                            payload = payload[(endBracket + 2)..];
                        }
                    }

                    int arrowIdx = payload.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrowIdx <= 0)
                    {
                        continue;
                    }

                    string srcName = payload[..arrowIdx];
                    string dstRel = payload[(arrowIdx + 4)..];
                    int lastSlashIdx = dstRel.LastIndexOfAny(new[] { '\\', '/' });
                    if (lastSlashIdx <= 0 || lastSlashIdx >= dstRel.Length - 1)
                    {
                        continue;
                    }

                    string folder = SanitizeRelativeFolderPath(dstRel[..lastSlashIdx]);
                    string dstName = dstRel[(lastSlashIdx + 1)..];

                    if (string.IsNullOrEmpty(folder) ||
                        !IsSafeSingleFileName(srcName) ||
                        !IsSafeSingleFileName(dstName) ||
                        !TryParseRelativeFolderSegments(folder, out string[] folderSegments))
                    {
                        continue;
                    }

                    string sourcePath = Path.Combine(DownloadsPath, srcName);
                    string destinationPath = Path.Combine(CombineSegments(DownloadsPath, folderSegments), dstName);

                    // Validate untrusted log entries strictly resolve inside Downloads.
                    if (!IsPathStrictlyInsideDownloads(sourcePath) ||
                        !IsPathStrictlyInsideDownloads(destinationPath))
                    {
                        continue;
                    }

                    restored.Add(new MoveRecord(sourcePath, destinationPath, timestamp, folder, batchId));
                }
                else if (body.StartsWith("UNDO  ", StringComparison.Ordinal))
                {
                    string payload = body.Slice(6).ToString();
                    int arrowIdx = payload.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrowIdx <= 0)
                    {
                        continue;
                    }

                    string dstRel = payload[..arrowIdx];
                    int lastSlashIdx = dstRel.LastIndexOfAny(new[] { '\\', '/' });
                    if (lastSlashIdx <= 0 || lastSlashIdx >= dstRel.Length - 1)
                    {
                        continue;
                    }

                    string folder = SanitizeRelativeFolderPath(dstRel[..lastSlashIdx]);
                    string dstName = dstRel[(lastSlashIdx + 1)..];
                    if (string.IsNullOrEmpty(folder) || !IsSafeSingleFileName(dstName))
                    {
                        continue;
                    }

                    for (int i = restored.Count - 1; i >= 0; i--)
                    {
                        if (string.Equals(restored[i].FolderName, folder, StringComparison.OrdinalIgnoreCase) &&
                            string.Equals(restored[i].FileName, dstName, StringComparison.OrdinalIgnoreCase))
                        {
                            restored.RemoveAt(i);
                            break;
                        }
                    }
                }
            }

            if (restored.Count > MaxHistoryEntries)
            {
                restored.RemoveRange(0, restored.Count - MaxHistoryEntries);
            }

            lock (_historyLock)
            {
                _history.Clear();
                _history.AddRange(restored);
            }
        }
        catch
        {
            // Never prevent startup if organizer.log contains unreadable data.
        }
    }

    private static bool IsSafeSingleFileName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return false;
        }

        // Reject trailing dots or spaces (silently stripped by Win32 APIs).
        if (name.EndsWith('.') || name.EndsWith(' '))
        {
            return false;
        }

        if (name.Contains(Path.DirectorySeparatorChar) ||
            name.Contains(Path.AltDirectorySeparatorChar) ||
            name.Contains(':'))
        {
            return false;
        }

        if (name.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return false;
        }

        // Reject Windows DOS reserved device names (CON, NUL, PRN, AUX, COM1-9, LPT1-9) with or without extension.
        int dotIndex = name.IndexOf('.');
        string baseName = (dotIndex >= 0 ? name[..dotIndex] : name).TrimEnd(' ');
        if (ReservedWindowsDeviceNames.Contains(baseName))
        {
            return false;
        }

        return true;
    }

    /// <summary>
    /// Validates a folder template that may contain multi-segment relative paths and dynamic date tokens
    /// ({YYYY}, {YYYY-MM}, {YYYY-MM-DD}). Rejects rooted paths, traversal, colons, or invalid segments.
    /// </summary>
    private static string SanitizeFolderTemplate(string rawTemplate)
    {
        string trimmed = rawTemplate.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            trimmed.Contains(':') ||
            Path.IsPathRooted(trimmed))
        {
            return string.Empty;
        }

        string[] rawSegments = trimmed.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        var cleanSegments = new string[rawSegments.Length];

        for (int i = 0; i < rawSegments.Length; i++)
        {
            string seg = rawSegments[i].Trim();
            string probe = ReplaceDateTokens(seg, new DateTime(2026, 1, 2));
            if (string.IsNullOrEmpty(seg) ||
                probe.Contains('{') ||
                probe.Contains('}') ||
                !IsSafeSingleFileName(probe))
            {
                return string.Empty;
            }

            cleanSegments[i] = seg;
        }

        return string.Join('/', cleanSegments);
    }

    private static string SanitizeRelativeFolderPath(string rawFolder)
    {
        return TryParseRelativeFolderSegments(rawFolder, out string[] segments)
            ? string.Join('/', segments)
            : string.Empty;
    }

    private static bool TryParseRelativeFolderSegments(string rawFolder, out string[] segments)
    {
        segments = Array.Empty<string>();
        string trimmed = rawFolder.Trim();
        if (string.IsNullOrEmpty(trimmed) ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            trimmed.Contains(':') ||
            Path.IsPathRooted(trimmed))
        {
            return false;
        }

        string[] parts = trimmed.Split(new[] { '/', '\\' }, StringSplitOptions.None);
        var clean = new string[parts.Length];
        for (int i = 0; i < parts.Length; i++)
        {
            string seg = parts[i].Trim();
            if (!IsSafeSingleFileName(seg))
            {
                return false;
            }
            clean[i] = seg;
        }

        segments = clean;
        return segments.Length > 0;
    }

    private static string ReplaceDateTokens(string input, DateTime timestamp)
    {
        return input
            .Replace("{YYYY-MM-DD}", timestamp.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{YYYY-MM}", timestamp.ToString("yyyy-MM", CultureInfo.InvariantCulture), StringComparison.Ordinal)
            .Replace("{YYYY}", timestamp.ToString("yyyy", CultureInfo.InvariantCulture), StringComparison.Ordinal);
    }

    private static string CombineSegments(string root, string[] segments)
    {
        string current = root;
        for (int i = 0; i < segments.Length; i++)
        {
            current = Path.Combine(current, segments[i]);
        }
        return current;
    }

    private bool TryEnsureSafeTargetDirectory(string[] segments, out string? destinationDir, out string? failureReason)
    {
        destinationDir = null;
        failureReason = null;

        string currentDir = DownloadsPath;
        foreach (string segment in segments)
        {
            currentDir = Path.Combine(currentDir, segment);
            if (!IsPathStrictlyInsideDownloads(currentDir))
            {
                failureReason = $"target directory '{currentDir}' resolved outside Downloads";
                return false;
            }

            if (Directory.Exists(currentDir))
            {
                if (IsReparsePoint(currentDir))
                {
                    failureReason = $"intermediate or target folder '{segment}' is a symlink/reparse point";
                    return false;
                }
            }
            else
            {
                Directory.CreateDirectory(currentDir);
                if (IsReparsePoint(currentDir))
                {
                    failureReason = $"created folder '{segment}' is a symlink/reparse point";
                    return false;
                }
            }
        }

        destinationDir = currentDir;
        return true;
    }

    private bool TryGetExistingSafeDirectory(string[] segments, out string? targetDir)
    {
        targetDir = null;
        string currentDir = DownloadsPath;
        foreach (string segment in segments)
        {
            currentDir = Path.Combine(currentDir, segment);
            if (!IsPathStrictlyInsideDownloads(currentDir) ||
                !Directory.Exists(currentDir) ||
                IsReparsePoint(currentDir))
            {
                return false;
            }
        }

        targetDir = currentDir;
        return true;
    }

    private bool HasReparsePointAncestorInsideDownloads(string filePath)
    {
        string? current = Path.GetDirectoryName(filePath);
        while (!string.IsNullOrEmpty(current) && IsPathStrictlyInsideDownloads(current))
        {
            if (IsReparsePoint(current))
            {
                return true;
            }
            current = Path.GetDirectoryName(current);
        }

        return false;
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    private static DateTime GetFileTimestampOrNow(string filePath)
    {
        try
        {
            if (File.Exists(filePath))
            {
                return File.GetLastWriteTime(filePath);
            }
        }
        catch
        {
            // Fall back to current local time.
        }

        return DateTime.Now;
    }

    private static bool IsIgnoredSystemOrTempFile(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        // Ignore Office temp lock files (~$report.docx) and OS metadata files.
        if (fileName.StartsWith("~$", StringComparison.Ordinal) || IgnoredFileNames.Contains(fileName))
        {
            return true;
        }

        string extension = Path.GetExtension(fileName);
        if (!string.IsNullOrEmpty(extension) && IgnoredExtensions.Contains(extension))
        {
            return true;
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & (FileAttributes.System | FileAttributes.Hidden | FileAttributes.ReparsePoint)) != 0)
            {
                return true;
            }
        }
        catch
        {
            // File may have been deleted or momentarily inaccessible; retry loop handles existence.
        }

        return false;
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        HandleWatcherPath(e.FullPath);
    }

    private void OnFileRenamed(object sender, RenamedEventArgs e)
    {
        HandleWatcherPath(e.FullPath);
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        Exception? ex = e.GetException();
        Log("ERROR", $"FileSystemWatcher error: {ex?.Message ?? "Unknown error"}");

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(1000, _cts.Token).ConfigureAwait(false);
                RecreateDownloadsWatcher("watcher error recovery");
                if (!IsPaused)
                {
                    await OrganizeNowAsync(_cts.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception recoveryEx)
            {
                Log("ERROR", $"Watcher recovery failed: {recoveryEx.Message}");
            }
        });
    }

    private void HandleWatcherPath(string fullPath)
    {
        if (IsPaused || _disposed)
        {
            return;
        }

        CleanupExpiredSuppressions();
        if (_suppressedUndoPaths.TryGetValue(fullPath, out DateTime expiresAt) && DateTime.UtcNow <= expiresAt)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await ProcessFileWithRetryAsync(fullPath, verifySizeStability: true, batchId: null, _cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during shutdown.
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Unhandled error while organizing '{Path.GetFileName(fullPath)}': {ex.Message}");
            }
        });
    }

    private async Task<bool> ProcessFileWithRetryAsync(string filePath, bool verifySizeStability, string? batchId, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(filePath) || Directory.Exists(filePath))
        {
            return false;
        }

        // Enforce top-level Downloads directory only.
        string? parentDir = Path.GetDirectoryName(filePath);
        if (parentDir is null ||
            !string.Equals(
                Path.GetFullPath(parentDir).TrimEnd(Path.DirectorySeparatorChar),
                Path.GetFullPath(DownloadsPath).TrimEnd(Path.DirectorySeparatorChar),
                StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        if (IsIgnoredSystemOrTempFile(filePath))
        {
            return false;
        }

        string fileName = Path.GetFileName(filePath);
        DateTime fileTime = GetFileTimestampOrNow(filePath);
        string? targetFolder = ResolveTargetFolder(fileName, fileTime);
        if (targetFolder is null)
        {
            return false;
        }

        if (!_inFlightPaths.TryAdd(filePath, 0))
        {
            return false;
        }

        await _concurrencyGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            int totalAttempts = RetryDelaysMs.Length + 1;
            for (int attempt = 0; attempt < totalAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(filePath) || IsIgnoredSystemOrTempFile(filePath))
                {
                    return false;
                }

                bool isFinalAttempt = attempt == totalAttempts - 1;
                if (await IsFileReadyAsync(filePath, verifySizeStability, isFinalAttempt, ct).ConfigureAwait(false))
                {
                    try
                    {
                        MoveRecord record;
                        lock (_moveLock)
                        {
                            if (!File.Exists(filePath) || IsIgnoredSystemOrTempFile(filePath))
                            {
                                return false;
                            }

                            string currentName = Path.GetFileName(filePath);
                            DateTime currentTime = GetFileTimestampOrNow(filePath);
                            string? resolvedFolder = ResolveTargetFolder(currentName, currentTime);
                            if (resolvedFolder is null || !TryParseRelativeFolderSegments(resolvedFolder, out string[] folderSegments))
                            {
                                return false;
                            }

                            if (!TryEnsureSafeTargetDirectory(folderSegments, out string? destinationDir, out string? failureReason) ||
                                destinationDir is null)
                            {
                                Log("ERROR", $"Blocked move into '{resolvedFolder}': {failureReason}.");
                                return false;
                            }

                            string destinationPath = GetUniqueDestinationPath(destinationDir, currentName);
                            if (!IsPathStrictlyInsideDownloads(destinationPath))
                            {
                                Log("ERROR", $"Blocked move: destination path for '{currentName}' resolved outside Downloads.");
                                return false;
                            }

                            File.Move(filePath, destinationPath);
                            record = new MoveRecord(filePath, destinationPath, DateTime.Now, resolvedFolder, batchId);
                        }

                        RecordMove(record);
                        string logRelFolder = record.FolderName.Replace('/', '\\');
                        string batchPrefix = string.IsNullOrEmpty(record.BatchId) ? string.Empty : $"[batch:{record.BatchId}] ";
                        Log("MOVE", $"{batchPrefix}{Path.GetFileName(record.SourcePath)} -> {logRelFolder}\\{record.FileName}");
                        return true;
                    }
                    catch (IOException)
                    {
                        // File became locked between probe and move; retry with exponential backoff.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Transient access restriction; retry.
                    }
                }

                if (!isFinalAttempt)
                {
                    await Task.Delay(RetryDelaysMs[attempt], ct).ConfigureAwait(false);
                }
            }

            if (File.Exists(filePath))
            {
                Log("ERROR", $"Could not move '{fileName}' after {totalAttempts} backoff attempts (~60s): file remained locked or still writing.");
            }

            return false;
        }
        finally
        {
            _concurrencyGate.Release();
            _inFlightPaths.TryRemove(filePath, out _);
        }
    }

    private static async Task<bool> IsFileReadyAsync(string filePath, bool verifySizeStability, bool isFinalAttempt, CancellationToken ct)
    {
        if (!IsFileUnlocked(filePath))
        {
            return false;
        }

        long initialSize;
        try
        {
            initialSize = new FileInfo(filePath).Length;
        }
        catch
        {
            return false;
        }

        // Wait on 0-byte placeholders during early attempts (common with browser/Office/Teams exports),
        // while still allowing genuinely empty files to organize on the final attempt.
        if (initialSize == 0 && !isFinalAttempt)
        {
            return false;
        }

        if (!verifySizeStability)
        {
            return true;
        }

        await Task.Delay(SizeStabilityDelayMs, ct).ConfigureAwait(false);

        if (!File.Exists(filePath) || !IsFileUnlocked(filePath))
        {
            return false;
        }

        try
        {
            long currentSize = new FileInfo(filePath).Length;
            return currentSize == initialSize;
        }
        catch
        {
            return false;
        }
    }

    /// <summary>
    /// Evaluates rules in strict priority order: "ignore" > "patterns" > extension rules,
    /// then expands dynamic date tokens ({YYYY}, {YYYY-MM}, {YYYY-MM-DD}) and sanitizes all segments.
    /// </summary>
    public string? ResolveTargetFolder(string fileName, DateTime? referenceTime = null)
    {
        if (string.IsNullOrWhiteSpace(fileName))
        {
            return null;
        }

        string extension = Path.GetExtension(fileName);
        string? matchedTemplate = null;

        lock (_rulesLock)
        {
            // 1. Evaluate ignore patterns first — matched files are never moved.
            for (int i = 0; i < _ignorePatterns.Count; i++)
            {
                if (FileSystemName.MatchesSimpleExpression(_ignorePatterns[i], fileName, ignoreCase: true))
                {
                    return null;
                }
            }

            // 2. Evaluate filename glob patterns second.
            for (int i = 0; i < _patternRules.Count; i++)
            {
                var (pattern, folderTemplate) = _patternRules[i];
                if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                {
                    matchedTemplate = folderTemplate;
                    break;
                }
            }

            // 3. Fall back to extension rules.
            if (matchedTemplate is null &&
                !string.IsNullOrEmpty(extension) &&
                _extensionToFolder.TryGetValue(extension, out string? extTemplate))
            {
                matchedTemplate = extTemplate;
            }
        }

        if (matchedTemplate is null)
        {
            return null;
        }

        DateTime timestamp = referenceTime ?? DateTime.Now;
        string expanded = ReplaceDateTokens(matchedTemplate, timestamp);
        string sanitized = SanitizeRelativeFolderPath(expanded);
        return string.IsNullOrEmpty(sanitized) ? null : sanitized;
    }

    private static bool IsFileUnlocked(string filePath)
    {
        try
        {
            using var stream = new FileStream(filePath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            // Read-only files reject ReadWrite; retry probe with Read-only exclusive share.
            try
            {
                using var stream = new FileStream(filePath, FileMode.Open, FileAccess.Read, FileShare.None);
                return true;
            }
            catch (IOException)
            {
                return false;
            }
            catch (UnauthorizedAccessException)
            {
                return false;
            }
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static string GetUniqueDestinationPath(string destinationDir, string fileName)
    {
        string candidate = Path.Combine(destinationDir, fileName);
        if (!File.Exists(candidate))
        {
            return candidate;
        }

        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        int counter = 1;

        while (true)
        {
            candidate = Path.Combine(destinationDir, $"{stem} ({counter}){ext}");
            if (!File.Exists(candidate))
            {
                return candidate;
            }
            counter++;
        }
    }

    private void RecordMove(MoveRecord record)
    {
        lock (_historyLock)
        {
            _history.Add(record);
            if (_history.Count > MaxHistoryEntries)
            {
                _history.RemoveAt(0);
            }
        }

        HistoryChanged?.Invoke(this, EventArgs.Empty);
    }

    private void CleanupExpiredSuppressions()
    {
        DateTime now = DateTime.UtcNow;
        foreach (var kvp in _suppressedUndoPaths)
        {
            if (kvp.Value < now)
            {
                _suppressedUndoPaths.TryRemove(kvp.Key, out _);
            }
        }
    }

    public void Log(string level, string message)
    {
        string safeLevel = SanitizeLogText(level);
        string safeMessage = SanitizeLogText(message);
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {safeLevel,-5} {safeMessage}{Environment.NewLine}";
        lock (_logLock)
        {
            try
            {
                if (IsReparsePoint(LogFilePath))
                {
                    return;
                }

                File.AppendAllText(LogFilePath, line);
                TrimLogIfOversized();
            }
            catch
            {
                // Avoid crashing the background utility if the log file is momentarily locked.
            }
        }
    }

    private static string SanitizeLogText(string value)
    {
        if (string.IsNullOrEmpty(value))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(value.Length);
        for (int i = 0; i < value.Length; i++)
        {
            char ch = value[i];
            sb.Append(ch < 0x20 || ch == 0x7F ? ' ' : ch);
        }
        return sb.ToString();
    }

    private void TrimLogIfOversized()
    {
        if (IsReparsePoint(LogFilePath))
        {
            return;
        }

        var info = new FileInfo(LogFilePath);
        if (!info.Exists || info.Length <= MaxLogBytes)
        {
            return;
        }

        byte[] tail;
        using (var fs = new FileStream(LogFilePath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite))
        {
            long startOffset = Math.Max(0, fs.Length - RetainedLogBytes);
            fs.Seek(startOffset, SeekOrigin.Begin);
            tail = new byte[fs.Length - startOffset];
            int totalRead = 0;
            while (totalRead < tail.Length)
            {
                int read = fs.Read(tail, totalRead, tail.Length - totalRead);
                if (read == 0)
                {
                    break;
                }
                totalRead += read;
            }

            int firstNewline = Array.IndexOf(tail, (byte)'\n');
            int sliceStart = (firstNewline >= 0 && firstNewline + 1 < totalRead) ? firstNewline + 1 : 0;
            int sliceLen = totalRead - sliceStart;

            if (sliceLen > 0)
            {
                byte[] trimmed = new byte[sliceLen];
                Buffer.BlockCopy(tail, sliceStart, trimmed, 0, sliceLen);
                tail = trimmed;
            }
        }

        File.WriteAllBytes(LogFilePath, tail);
    }

    private void ThrowIfDisposed()
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();

        if (_powerHooked)
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            _powerHooked = false;
        }

        lock (_rulesDebounceLock)
        {
            _rulesReloadDebounceCts?.Cancel();
            _rulesReloadDebounceCts?.Dispose();
            _rulesReloadDebounceCts = null;
        }

        if (_rulesWatcher is not null)
        {
            _rulesWatcher.EnableRaisingEvents = false;
            _rulesWatcher.Changed -= OnRulesFileChanged;
            _rulesWatcher.Created -= OnRulesFileChanged;
            _rulesWatcher.Renamed -= OnRulesFileChanged;
            _rulesWatcher.Dispose();
            _rulesWatcher = null;
        }

        lock (_watcherLock)
        {
            if (_watcher is not null)
            {
                _watcher.EnableRaisingEvents = false;
                _watcher.Created -= OnFileEvent;
                _watcher.Renamed -= OnFileRenamed;
                _watcher.Error -= OnWatcherError;
                _watcher.Dispose();
                _watcher = null;
            }
        }

        _concurrencyGate.Dispose();
        _cts.Dispose();
    }
}
