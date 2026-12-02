namespace SmartDownloads;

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
        string crashLogPath = Path.Combine(AppContext.BaseDirectory, "crash.log");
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
