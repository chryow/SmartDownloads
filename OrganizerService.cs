using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;

namespace SmartDownloads;

/// <summary>
/// Represents a completed file organization move for ledger display and undo support.
/// </summary>
public sealed record MoveRecord(
    string SourcePath,
    string DestinationPath,
    DateTime Timestamp,
    string FolderName)
{
    public string FileName => Path.GetFileName(DestinationPath);
}

/// <summary>
/// Watches the user's Downloads folder and automatically organizes files into category subfolders
/// based on extension mappings defined in rules.json.
/// </summary>
public sealed class OrganizerService : IDisposable
{
    private const int MaxRetryAttempts = 5;
    private const int RetryDelayMs = 1500;
    private const int SizeStabilityDelayMs = 150;
    private const int RulesReloadDebounceMs = 400;
    private const int MaxHistoryEntries = 200;
    private const int MaxConcurrentMoves = 4;
    private const long MaxLogBytes = 512 * 1024;
    private const long RetainedLogBytes = 256 * 1024;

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

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        WriteIndented = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    private readonly object _rulesLock = new();
    private readonly object _historyLock = new();
    private readonly object _moveLock = new();
    private readonly object _logLock = new();
    private readonly object _rulesDebounceLock = new();

    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _suppressedUndoPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MoveRecord> _history = new();
    private readonly SemaphoreSlim _concurrencyGate = new(MaxConcurrentMoves, MaxConcurrentMoves);
    private readonly CancellationTokenSource _cts = new();

    private Dictionary<string, string> _extensionToFolder = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
    private FileSystemWatcher? _rulesWatcher;
    private CancellationTokenSource? _rulesReloadDebounceCts;
    private bool _isPaused;
    private bool _disposed;

    public string DownloadsPath { get; }
    public string RulesFilePath { get; }
    public string LogFilePath { get; }

    public bool IsPaused
    {
        get => _isPaused;
        private set => _isPaused = value;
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
                return _extensionToFolder.Count;
            }
        }
    }

    /// <summary>Raised whenever a move is recorded or undone.</summary>
    public event EventHandler? HistoryChanged;

    /// <summary>Raised whenever watching is paused or resumed.</summary>
    public event EventHandler? StateChanged;

    /// <summary>Raised whenever rules.json is auto-reloaded after an edit.</summary>
    public event EventHandler<string>? RulesReloaded;

    public OrganizerService()
    {
        string baseDir = AppContext.BaseDirectory;
        DownloadsPath = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
            "Downloads");
        RulesFilePath = Path.Combine(baseDir, "rules.json");
        LogFilePath = Path.Combine(baseDir, "organizer.log");

        EnsureRulesFileExists();
        LoadRules(out _);
        RestoreHistoryFromLog();
    }

    /// <summary>
    /// Starts monitoring the Downloads folder and rules.json for live changes.
    /// </summary>
    public void Start()
    {
        ThrowIfDisposed();

        if (_watcher is not null)
        {
            return;
        }

        if (!Directory.Exists(DownloadsPath))
        {
            Directory.CreateDirectory(DownloadsPath);
        }

        _watcher = new FileSystemWatcher(DownloadsPath)
        {
            IncludeSubdirectories = false,
            NotifyFilter = NotifyFilters.FileName | NotifyFilters.CreationTime | NotifyFilters.LastWrite,
            InternalBufferSize = 65536
        };

        _watcher.Created += OnFileEvent;
        _watcher.Renamed += OnFileRenamed;
        _watcher.Error += OnWatcherError;
        _watcher.EnableRaisingEvents = !IsPaused;

        StartRulesWatcher();

        Log("INFO", $"Started watching '{DownloadsPath}' with {RuleCount} extension rules.");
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
                    RulesReloaded?.Invoke(this, statusMessage);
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
        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = !paused;
        }

        Log("INFO", paused ? "Watching paused by user." : "Watching resumed by user.");
        StateChanged?.Invoke(this, EventArgs.Empty);
    }

    public void TogglePause() => SetPaused(!IsPaused);

    /// <summary>
    /// Reloads extension-to-folder rules from rules.json.
    /// </summary>
    public bool ReloadRules(out string statusMessage)
    {
        ThrowIfDisposed();
        EnsureRulesFileExists();
        return LoadRules(out statusMessage);
    }

    /// <summary>
    /// Immediately sweeps all top-level files currently in Downloads and organizes matching ones.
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
            files = Directory.GetFiles(DownloadsPath, "*", SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            Log("ERROR", $"Failed to enumerate Downloads folder: {ex.Message}");
            return 0;
        }

        var tasks = new List<Task<bool>>(files.Length);
        foreach (string file in files)
        {
            tasks.Add(ProcessFileWithRetryAsync(file, verifySizeStability: false, linkedCts.Token));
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

        if (!File.Exists(lastMove.DestinationPath))
        {
            lock (_historyLock)
            {
                if (_history.Count > 0 && ReferenceEquals(_history[^1], lastMove))
                {
                    _history.RemoveAt(_history.Count - 1);
                }
            }

            message = $"Cannot undo: '{lastMove.FileName}' was no longer found in {lastMove.FolderName}/.";
            Log("ERROR", message);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        try
        {
            string restoredPath;
            lock (_moveLock)
            {
                Directory.CreateDirectory(DownloadsPath);
                string desiredFileName = Path.GetFileName(lastMove.SourcePath);
                restoredPath = GetUniqueDestinationPath(DownloadsPath, desiredFileName);

                // Suppress watcher events briefly so the restored file is not immediately re-organized.
                _suppressedUndoPaths[restoredPath] = DateTime.UtcNow.AddSeconds(5);
                File.Move(lastMove.DestinationPath, restoredPath);
            }

            lock (_historyLock)
            {
                if (_history.Count > 0 && ReferenceEquals(_history[^1], lastMove))
                {
                    _history.RemoveAt(_history.Count - 1);
                }
            }

            string restoredName = Path.GetFileName(restoredPath);
            message = $"Restored '{restoredName}' from {lastMove.FolderName}/.";
            Log("UNDO", $"{lastMove.FolderName}\\{lastMove.FileName} -> {restoredName}");
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to undo move for '{lastMove.FileName}': {ex.Message}";
            Log("ERROR", message);
            return false;
        }
    }

    public void EnsureRulesFileExists()
    {
        if (File.Exists(RulesFilePath))
        {
            return;
        }

        var defaults = GetDefaultRules();
        string json = JsonSerializer.Serialize(defaults, JsonOptions);
        File.WriteAllText(RulesFilePath, json);
        Log("INFO", "Generated default rules.json.");
    }

    public void EnsureLogFileExists()
    {
        lock (_logLock)
        {
            if (!File.Exists(LogFilePath))
            {
                File.WriteAllText(LogFilePath, string.Empty);
            }
        }
    }

    private static Dictionary<string, List<string>> GetDefaultRules() => new()
    {
        ["Installers"] = new List<string> { ".exe", ".msi", ".msix" },
        ["Archives"] = new List<string> { ".zip", ".rar", ".7z", ".tar", ".gz" },
        ["Documents"] = new List<string> { ".pdf", ".doc", ".docx", ".xls", ".xlsx", ".ppt", ".pptx", ".txt", ".md", ".csv" },
        ["Images"] = new List<string> { ".png", ".jpg", ".jpeg", ".webp", ".gif", ".svg", ".ico" },
        ["Media"] = new List<string> { ".mp4", ".mkv", ".mov", ".mp3", ".wav" },
        ["Code"] = new List<string> { ".json", ".xml", ".yaml", ".yml", ".sql" }
    };

    private bool LoadRules(out string statusMessage)
    {
        try
        {
            string json = File.ReadAllText(RulesFilePath);
            var parsed = JsonSerializer.Deserialize<Dictionary<string, List<string>>>(json, JsonOptions);
            if (parsed is null)
            {
                statusMessage = "rules.json is empty or invalid JSON.";
                Log("ERROR", statusMessage);
                return false;
            }

            var map = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            foreach (var (folderNameRaw, extensions) in parsed)
            {
                string folderName = SanitizeFolderName(folderNameRaw);
                if (string.IsNullOrEmpty(folderName) || extensions is null)
                {
                    continue;
                }

                foreach (string extRaw in extensions)
                {
                    string ext = extRaw.Trim();
                    if (string.IsNullOrEmpty(ext))
                    {
                        continue;
                    }

                    if (!ext.StartsWith('.'))
                    {
                        ext = "." + ext;
                    }

                    map[ext.ToLowerInvariant()] = folderName;
                }
            }

            lock (_rulesLock)
            {
                _extensionToFolder = map;
            }

            statusMessage = $"Loaded {map.Count} extension rules across {parsed.Count} categories.";
            Log("INFO", statusMessage);
            return true;
        }
        catch (Exception ex)
        {
            statusMessage = $"Failed to load rules.json: {ex.Message}";
            Log("ERROR", statusMessage);
            return false;
        }
    }

    private void RestoreHistoryFromLog()
    {
        if (!File.Exists(LogFilePath))
        {
            return;
        }

        try
        {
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
                    int arrowIdx = payload.IndexOf(" -> ", StringComparison.Ordinal);
                    if (arrowIdx <= 0)
                    {
                        continue;
                    }

                    string srcName = payload[..arrowIdx];
                    string dstRel = payload[(arrowIdx + 4)..];
                    int slashIdx = dstRel.IndexOf('\\');
                    if (slashIdx <= 0 || slashIdx >= dstRel.Length - 1)
                    {
                        continue;
                    }

                    string folder = dstRel[..slashIdx];
                    string dstName = dstRel[(slashIdx + 1)..];
                    restored.Add(new MoveRecord(
                        Path.Combine(DownloadsPath, srcName),
                        Path.Combine(DownloadsPath, folder, dstName),
                        timestamp,
                        folder));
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
                    int slashIdx = dstRel.IndexOf('\\');
                    if (slashIdx <= 0 || slashIdx >= dstRel.Length - 1)
                    {
                        continue;
                    }

                    string folder = dstRel[..slashIdx];
                    string dstName = dstRel[(slashIdx + 1)..];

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

    private static string SanitizeFolderName(string rawName)
    {
        string trimmed = rawName.Trim();
        if (string.IsNullOrEmpty(trimmed) || trimmed is "." or "..")
        {
            return string.Empty;
        }

        if (trimmed.Contains(Path.DirectorySeparatorChar) || trimmed.Contains(Path.AltDirectorySeparatorChar))
        {
            return string.Empty;
        }

        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            if (trimmed.Contains(invalid))
            {
                return string.Empty;
            }
        }

        return trimmed;
    }

    private static bool IsIgnoredSystemOrTempFile(string filePath)
    {
        string fileName = Path.GetFileName(filePath);
        if (string.IsNullOrEmpty(fileName))
        {
            return true;
        }

        // Ignore Office temp lock files (~$report.docx) and Windows/macOS metadata files.
        if (fileName.StartsWith("~$", StringComparison.Ordinal) || IgnoredFileNames.Contains(fileName))
        {
            return true;
        }

        string extension = Path.GetExtension(fileName);
        if (string.IsNullOrEmpty(extension) || IgnoredExtensions.Contains(extension))
        {
            return true;
        }

        try
        {
            FileAttributes attrs = File.GetAttributes(filePath);
            if ((attrs & FileAttributes.System) != 0)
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
                await ProcessFileWithRetryAsync(fullPath, verifySizeStability: true, _cts.Token).ConfigureAwait(false);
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

    private async Task<bool> ProcessFileWithRetryAsync(string filePath, bool verifySizeStability, CancellationToken ct)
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

        string extension = Path.GetExtension(filePath);
        string? targetFolder = ResolveTargetFolder(extension);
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
            for (int attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(filePath))
                {
                    return false;
                }

                if (await IsFileReadyAsync(filePath, verifySizeStability, isFinalAttempt: attempt == MaxRetryAttempts, ct).ConfigureAwait(false))
                {
                    try
                    {
                        MoveRecord record;
                        lock (_moveLock)
                        {
                            if (!File.Exists(filePath))
                            {
                                return false;
                            }

                            string destinationDir = Path.Combine(DownloadsPath, targetFolder);
                            Directory.CreateDirectory(destinationDir);

                            string fileName = Path.GetFileName(filePath);
                            string destinationPath = GetUniqueDestinationPath(destinationDir, fileName);

                            File.Move(filePath, destinationPath);
                            record = new MoveRecord(filePath, destinationPath, DateTime.Now, targetFolder);
                        }

                        RecordMove(record);
                        Log("MOVE", $"{Path.GetFileName(record.SourcePath)} -> {record.FolderName}\\{record.FileName}");
                        return true;
                    }
                    catch (IOException)
                    {
                        // File became locked between probe and move; retry.
                    }
                    catch (UnauthorizedAccessException)
                    {
                        // Transient access restriction; retry.
                    }
                }

                if (attempt < MaxRetryAttempts)
                {
                    await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
                }
            }

            if (File.Exists(filePath))
            {
                Log("ERROR", $"Could not move '{Path.GetFileName(filePath)}' after {MaxRetryAttempts} attempts (file remained locked or still writing).");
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

    private string? ResolveTargetFolder(string extension)
    {
        lock (_rulesLock)
        {
            return _extensionToFolder.TryGetValue(extension, out string? folder) ? folder : null;
        }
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
        string line = $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] {level,-5} {message}{Environment.NewLine}";
        lock (_logLock)
        {
            try
            {
                File.AppendAllText(LogFilePath, line);
                TrimLogIfOversized();
            }
            catch
            {
                // Avoid crashing the background utility if the log file is momentarily locked.
            }
        }
    }

    private void TrimLogIfOversized()
    {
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

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileEvent;
            _watcher.Renamed -= OnFileRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }

        _concurrencyGate.Dispose();
        _cts.Dispose();
    }
}
