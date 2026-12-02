using System.Collections.Concurrent;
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
    private const int MaxHistoryEntries = 200;

    private static readonly HashSet<string> IgnoredExtensions = new(StringComparer.OrdinalIgnoreCase)
    {
        ".crdownload",
        ".part",
        ".tmp",
        ".download",
        ".opdownload"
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

    private readonly ConcurrentDictionary<string, byte> _inFlightPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DateTime> _suppressedUndoPaths = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<MoveRecord> _history = new();
    private readonly CancellationTokenSource _cts = new();

    private Dictionary<string, string> _extensionToFolder = new(StringComparer.OrdinalIgnoreCase);
    private FileSystemWatcher? _watcher;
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
    }

    /// <summary>
    /// Starts monitoring the Downloads folder for new and renamed files.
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

        Log("INFO", $"Started watching '{DownloadsPath}' with {RuleCount} extension rules.");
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
            tasks.Add(ProcessFileWithRetryAsync(file, linkedCts.Token));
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
                await ProcessFileWithRetryAsync(fullPath, _cts.Token).ConfigureAwait(false);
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

    private async Task<bool> ProcessFileWithRetryAsync(string filePath, CancellationToken ct)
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

        string extension = Path.GetExtension(filePath);
        if (string.IsNullOrEmpty(extension) || IgnoredExtensions.Contains(extension))
        {
            return false;
        }

        string? targetFolder = ResolveTargetFolder(extension);
        if (targetFolder is null)
        {
            return false;
        }

        if (!_inFlightPaths.TryAdd(filePath, 0))
        {
            return false;
        }

        try
        {
            for (int attempt = 1; attempt <= MaxRetryAttempts; attempt++)
            {
                ct.ThrowIfCancellationRequested();

                if (!File.Exists(filePath))
                {
                    return false;
                }

                if (IsFileUnlocked(filePath))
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
                Log("ERROR", $"Could not move '{Path.GetFileName(filePath)}' after {MaxRetryAttempts} attempts (file remained locked).");
            }

            return false;
        }
        finally
        {
            _inFlightPaths.TryRemove(filePath, out _);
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
            }
            catch
            {
                // Avoid crashing the background utility if the log file is momentarily locked.
            }
        }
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

        if (_watcher is not null)
        {
            _watcher.EnableRaisingEvents = false;
            _watcher.Created -= OnFileEvent;
            _watcher.Renamed -= OnFileRenamed;
            _watcher.Error -= OnWatcherError;
            _watcher.Dispose();
            _watcher = null;
        }

        _cts.Dispose();
    }
}
