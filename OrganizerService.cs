using System.Collections.Concurrent;
using System.Globalization;
using System.IO.Enumeration;
using System.Runtime.InteropServices;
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
    string FolderName)
{
    public string FileName => Path.GetFileName(DestinationPath);
}

/// <summary>
/// Watches the user's Downloads folder and automatically organizes files into category subfolders
/// based on filename pattern rules and extension mappings defined in rules.json.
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

    private static readonly Guid FolderIdDownloads = new("374DE290-123F-4565-9164-39C4925E467B");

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

    private Dictionary<string, string> _extensionToFolder = new(StringComparer.OrdinalIgnoreCase);
    private List<(string Pattern, string Folder)> _patternRules = new();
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
    {
        DownloadsPath = ResolveDownloadsPath();
        _normalizedDownloadsPrefix = Path.GetFullPath(DownloadsPath)
            .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
            + Path.DirectorySeparatorChar;

        RulesFilePath = AppPaths.RulesFilePath;
        LogFilePath = AppPaths.LogFilePath;

        if (AppPaths.UsingFallbackDataDirectory)
        {
            Log("INFO", $"Executable directory is read-only; storing config/logs in '{AppPaths.DataDirectory}'.");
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
    private static extern int SHGetKnownFolderPath(
        [MarshalAs(UnmanagedType.LPStruct)] Guid rfid,
        uint dwFlags,
        IntPtr hToken,
        out IntPtr ppszPath);

    /// <summary>
    /// Validates that a path canonically resolves strictly inside DownloadsPath (prevents path traversal).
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
    /// Reloads pattern and extension rules from rules.json while keeping the previous ruleset on failure.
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
            files = Directory.GetFiles(DownloadsPath, "*", System.IO.SearchOption.TopDirectoryOnly);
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
    /// Moves installers older than the specified age in Downloads\Installers to the Windows Recycle Bin.
    /// </summary>
    public int PurgeOldInstallers(int olderThanDays, out string message)
    {
        ThrowIfDisposed();

        string installersDir = Path.Combine(DownloadsPath, "Installers");
        if (!IsPathStrictlyInsideDownloads(installersDir) || !Directory.Exists(installersDir))
        {
            message = "No Installers folder found in Downloads.";
            return 0;
        }

        if (IsReparsePoint(installersDir))
        {
            message = "Skipped purge: Installers folder is a symlink/reparse point.";
            Log("ERROR", message);
            return 0;
        }

        DateTime cutoff = DateTime.Now.AddDays(-olderThanDays);
        int purged = 0;

        string[] files;
        try
        {
            files = Directory.GetFiles(installersDir, "*", System.IO.SearchOption.TopDirectoryOnly);
        }
        catch (Exception ex)
        {
            message = $"Failed to scan Installers folder: {ex.Message}";
            Log("ERROR", message);
            return 0;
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
                Log("PURGE", $"Installers\\{Path.GetFileName(file)} -> Recycle Bin");
            }
            catch (Exception ex)
            {
                Log("ERROR", $"Failed to recycle old installer '{Path.GetFileName(file)}': {ex.Message}");
            }
        }

        if (purged > 0)
        {
            HistoryChanged?.Invoke(this, EventArgs.Empty);
        }

        message = purged switch
        {
            0 => $"No installers older than {olderThanDays} days found.",
            1 => "Sent 1 old installer to the Recycle Bin.",
            _ => $"Sent {purged} old installers to the Recycle Bin."
        };
        return purged;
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
    /// Undoes a specific move record from history, validating paths stay strictly inside Downloads.
    /// </summary>
    public bool UndoMove(MoveRecord targetMove, out string message)
    {
        ThrowIfDisposed();

        if (!IsPathStrictlyInsideDownloads(targetMove.DestinationPath) ||
            !IsPathStrictlyInsideDownloads(targetMove.SourcePath))
        {
            RemoveHistoryEntry(targetMove);
            message = "Blocked undo: recorded path lies outside Downloads.";
            Log("ERROR", message);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        if (!File.Exists(targetMove.DestinationPath))
        {
            RemoveHistoryEntry(targetMove);
            message = $"Cannot undo: '{targetMove.FileName}' was no longer found in {targetMove.FolderName}/.";
            Log("ERROR", message);
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return false;
        }

        if (IsReparsePoint(targetMove.DestinationPath))
        {
            message = $"Blocked undo: '{targetMove.FileName}' is a symlink/reparse point.";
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
            message = $"Restored '{restoredName}' from {targetMove.FolderName}/.";
            Log("UNDO", $"{targetMove.FolderName}\\{targetMove.FileName} -> {restoredName}");
            HistoryChanged?.Invoke(this, EventArgs.Empty);
            return true;
        }
        catch (Exception ex)
        {
            message = $"Failed to undo move for '{targetMove.FileName}': {ex.Message}";
            Log("ERROR", message);
            return false;
        }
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
        if (File.Exists(RulesFilePath))
        {
            return;
        }

        var defaults = new Dictionary<string, object>
        {
            ["patterns"] = new Dictionary<string, string>
            {
                ["Screenshot*"] = "Screenshots"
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
            if (!File.Exists(LogFilePath))
            {
                File.WriteAllText(LogFilePath, string.Empty);
            }
        }
    }

    private bool LoadRules(out string statusMessage)
    {
        try
        {
            string json = File.ReadAllText(RulesFilePath);
            using JsonDocument doc = JsonDocument.Parse(json, JsonDocOptions);
            if (doc.RootElement.ValueKind != JsonValueKind.Object)
            {
                throw new JsonException("Root element must be a JSON object.");
            }

            var extensionMap = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var patterns = new List<(string Pattern, string Folder)>();
            int categoryCount = 0;

            foreach (JsonProperty prop in doc.RootElement.EnumerateObject())
            {
                if (string.Equals(prop.Name, "patterns", StringComparison.OrdinalIgnoreCase) &&
                    prop.Value.ValueKind == JsonValueKind.Object)
                {
                    foreach (JsonProperty patProp in prop.Value.EnumerateObject())
                    {
                        if (patProp.Value.ValueKind == JsonValueKind.String)
                        {
                            string pattern = patProp.Name.Trim();
                            string folder = SanitizeFolderName(patProp.Value.GetString() ?? string.Empty);
                            if (!string.IsNullOrEmpty(pattern) && !string.IsNullOrEmpty(folder))
                            {
                                patterns.Add((pattern, folder));
                            }
                        }
                        else if (patProp.Value.ValueKind == JsonValueKind.Array)
                        {
                            string folder = SanitizeFolderName(patProp.Name);
                            if (string.IsNullOrEmpty(folder))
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
                                        patterns.Add((pattern, folder));
                                    }
                                }
                            }
                        }
                    }

                    continue;
                }

                if (prop.Value.ValueKind != JsonValueKind.Array)
                {
                    continue;
                }

                string folderName = SanitizeFolderName(prop.Name);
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

            bool errorStateChanged;
            lock (_rulesLock)
            {
                _extensionToFolder = extensionMap;
                _patternRules = patterns;
                errorStateChanged = _lastRulesError is not null;
                _lastRulesError = null;
            }

            statusMessage = patterns.Count > 0
                ? $"Loaded {extensionMap.Count} extension + {patterns.Count} pattern rules across {categoryCount} categories."
                : $"Loaded {extensionMap.Count} extension rules across {categoryCount} categories.";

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

                    string folder = SanitizeFolderName(dstRel[..slashIdx]);
                    string dstName = dstRel[(slashIdx + 1)..];

                    if (string.IsNullOrEmpty(folder) ||
                        !IsSafeSingleFileName(srcName) ||
                        !IsSafeSingleFileName(dstName))
                    {
                        continue;
                    }

                    string sourcePath = Path.Combine(DownloadsPath, srcName);
                    string destinationPath = Path.Combine(DownloadsPath, folder, dstName);

                    // Validate untrusted log entries strictly resolve inside Downloads.
                    if (!IsPathStrictlyInsideDownloads(sourcePath) ||
                        !IsPathStrictlyInsideDownloads(destinationPath))
                    {
                        continue;
                    }

                    restored.Add(new MoveRecord(sourcePath, destinationPath, timestamp, folder));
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

                    string folder = SanitizeFolderName(dstRel[..slashIdx]);
                    string dstName = dstRel[(slashIdx + 1)..];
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

        if (name.Contains(Path.DirectorySeparatorChar) || name.Contains(Path.AltDirectorySeparatorChar))
        {
            return false;
        }

        return name.IndexOfAny(Path.GetInvalidFileNameChars()) < 0;
    }

    private static string SanitizeFolderName(string rawName)
    {
        string trimmed = rawName.Trim();
        return IsSafeSingleFileName(trimmed) ? trimmed : string.Empty;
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

        string fileName = Path.GetFileName(filePath);
        string? targetFolder = ResolveTargetFolder(fileName);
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

                            string destinationDir = Path.Combine(DownloadsPath, targetFolder);
                            if (!IsPathStrictlyInsideDownloads(destinationDir))
                            {
                                Log("ERROR", $"Blocked move: target folder '{targetFolder}' resolved outside Downloads.");
                                return false;
                            }

                            if (Directory.Exists(destinationDir) && IsReparsePoint(destinationDir))
                            {
                                Log("ERROR", $"Blocked move into '{targetFolder}': target subfolder is a symlink/reparse point.");
                                return false;
                            }

                            Directory.CreateDirectory(destinationDir);
                            if (IsReparsePoint(destinationDir))
                            {
                                Log("ERROR", $"Blocked move into '{targetFolder}': target subfolder is a symlink/reparse point.");
                                return false;
                            }

                            string currentName = Path.GetFileName(filePath);
                            string destinationPath = GetUniqueDestinationPath(destinationDir, currentName);
                            if (!IsPathStrictlyInsideDownloads(destinationPath))
                            {
                                Log("ERROR", $"Blocked move: destination path for '{currentName}' resolved outside Downloads.");
                                return false;
                            }

                            File.Move(filePath, destinationPath);
                            record = new MoveRecord(filePath, destinationPath, DateTime.Now, targetFolder);
                        }

                        RecordMove(record);
                        Log("MOVE", $"{Path.GetFileName(record.SourcePath)} -> {record.FolderName}\\{record.FileName}");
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
    /// Evaluates filename glob pattern rules first, then falls back to extension rules.
    /// </summary>
    private string? ResolveTargetFolder(string fileName)
    {
        string extension = Path.GetExtension(fileName);

        lock (_rulesLock)
        {
            for (int i = 0; i < _patternRules.Count; i++)
            {
                var (pattern, folder) = _patternRules[i];
                if (FileSystemName.MatchesSimpleExpression(pattern, fileName, ignoreCase: true))
                {
                    return folder;
                }
            }

            if (!string.IsNullOrEmpty(extension) &&
                _extensionToFolder.TryGetValue(extension, out string? extFolder))
            {
                return extFolder;
            }

            return null;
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
