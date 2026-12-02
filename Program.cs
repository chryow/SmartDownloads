using System.Runtime.InteropServices;

[assembly: DefaultDllImportSearchPaths(DllImportSearchPath.System32)]

namespace SmartDownloads;

/// <summary>
/// Resolves a writable application data directory. Prefers the portable directory next to the executable,
/// and transparently falls back to %LOCALAPPDATA%\SmartDownloads if launched from a write-restricted folder.
/// </summary>
public static class AppPaths
{
    public static string DataDirectory { get; } = ResolveWritableDataDirectory();
    public static bool UsingFallbackDataDirectory { get; private set; }

    public static string RulesFilePath => Path.Combine(DataDirectory, "rules.json");
    public static string LogFilePath => Path.Combine(DataDirectory, "organizer.log");
    public static string CrashLogPath => Path.Combine(DataDirectory, "crash.log");

    private static string ResolveWritableDataDirectory()
    {
        string portableDir = AppContext.BaseDirectory;
        if (IsDirectoryWritable(portableDir))
        {
            UsingFallbackDataDirectory = false;
            return portableDir;
        }

        string fallbackDir = Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "SmartDownloads");

        try
        {
            Directory.CreateDirectory(fallbackDir);
        }
        catch
        {
            // Keep portableDir as last resort if LocalApplicationData is also unavailable.
            return portableDir;
        }

        UsingFallbackDataDirectory = true;
        return fallbackDir;
    }

    private static bool IsDirectoryWritable(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath) || !Directory.Exists(directoryPath))
        {
            return false;
        }

        string probePath = Path.Combine(directoryPath, $".smartdownloads_write_probe_{Environment.ProcessId}.tmp");
        try
        {
            using (var fs = new FileStream(probePath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 1, FileOptions.DeleteOnClose))
            {
                fs.WriteByte(0);
            }
            return true;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsReparsePoint(string path)
    {
        try
        {
            return File.Exists(path) && (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return false;
        }
    }

    public static bool IsStrictlyInsideDataDirectory(string candidatePath)
    {
        if (string.IsNullOrWhiteSpace(candidatePath))
        {
            return false;
        }

        try
        {
            string normalizedDataPrefix = Path.GetFullPath(DataDirectory)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                + Path.DirectorySeparatorChar;
            string full = Path.GetFullPath(candidatePath);
            return full.StartsWith(normalizedDataPrefix, StringComparison.OrdinalIgnoreCase)
                && full.Length > normalizedDataPrefix.Length;
        }
        catch
        {
            return false;
        }
    }
}

internal static class Program
{
    private const string SingleInstanceMutexName = @"Local\SmartDownloads_SingleInstance";
    private const string ShowLedgerEventName = @"Local\SmartDownloads_ShowLedger";
    private static readonly object CrashLogLock = new();

    [STAThread]
    private static void Main()
    {
        Application.SetUnhandledExceptionMode(UnhandledExceptionMode.CatchException);
        Application.ThreadException += OnThreadException;
        AppDomain.CurrentDomain.UnhandledException += OnUnhandledException;
        TaskScheduler.UnobservedTaskException += OnUnobservedTaskException;

        using var singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool isFirstInstance);
        if (!isFirstInstance)
        {
            SignalRunningInstanceToShowLedger();
            return;
        }

        try
        {
            Application.SetHighDpiMode(HighDpiMode.PerMonitorV2);
            Application.EnableVisualStyles();
            Application.SetCompatibleTextRenderingDefault(false);

            using var showLedgerSignal = new EventWaitHandle(false, EventResetMode.AutoReset, ShowLedgerEventName);
            var organizer = new OrganizerService();
            using var context = new TrayAppContext(organizer, showLedgerSignal);
            Application.Run(context);
        }
        catch (Exception ex)
        {
            LogCrash("Fatal Startup/Runtime Exception", ex);
        }
    }

    private static void SignalRunningInstanceToShowLedger()
    {
        try
        {
            using var showLedgerSignal = EventWaitHandle.OpenExisting(ShowLedgerEventName);
            showLedgerSignal.Set();
        }
        catch
        {
            // Running instance may still be starting up or exiting; exit quietly.
        }
    }

    private static void OnThreadException(object? sender, ThreadExceptionEventArgs e)
    {
        LogCrash("UI ThreadException", e.Exception);
    }

    private static void OnUnhandledException(object? sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            LogCrash($"AppDomain UnhandledException (IsTerminating={e.IsTerminating})", ex);
        }
        else
        {
            LogCrash($"AppDomain UnhandledException (IsTerminating={e.IsTerminating})", e.ExceptionObject?.ToString() ?? "Unknown non-CLS exception");
        }
    }

    private static void OnUnobservedTaskException(object? sender, UnobservedTaskExceptionEventArgs e)
    {
        LogCrash("TaskScheduler UnobservedTaskException", e.Exception);
        e.SetObserved();
    }

    private static void LogCrash(string source, Exception exception)
    {
        LogCrash(source, exception.ToString());
    }

    private static void LogCrash(string source, string details)
    {
        string crashLogPath = AppPaths.CrashLogPath;
        if (AppPaths.IsReparsePoint(crashLogPath))
        {
            return;
        }

        string entry =
            $"======================================================================{Environment.NewLine}" +
            $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss.fff}] {source}{Environment.NewLine}" +
            $"{details}{Environment.NewLine}{Environment.NewLine}";

        lock (CrashLogLock)
        {
            try
            {
                File.AppendAllText(crashLogPath, entry);
            }
            catch
            {
                // Last-resort safeguard: never throw from crash logger.
            }
        }
    }
}
