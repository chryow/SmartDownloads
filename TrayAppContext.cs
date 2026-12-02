using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32;

namespace SmartDownloads;

/// <summary>
/// Manages the system tray icon, Editorial E-Ink context menu, startup registration,
/// single-instance activation signaling, and the compact receipt ledger popup lifecycle.
/// </summary>
public sealed class TrayAppContext : ApplicationContext
{
    private const string StartupRegistryPath = @"SOFTWARE\Microsoft\Windows\CurrentVersion\Run";
    private const string StartupValueName = "SmartDownloads";
    private const int DefaultInstallerPurgeDays = 30;

    private readonly OrganizerService _organizer;
    private readonly DashboardForm _dashboard;
    private readonly NotifyIcon _notifyIcon;
    private readonly ContextMenuStrip _contextMenu;
    private readonly Font _menuFont;
    private readonly Icon _activeIcon;
    private readonly Icon _pausedIcon;
    private readonly SynchronizationContext? _uiContext;
    private readonly RegisteredWaitHandle? _relaunchWaitRegistration;

    private readonly ToolStripMenuItem _pauseMenuItem;
    private readonly ToolStripMenuItem _undoMenuItem;
    private readonly ToolStripMenuItem _startupMenuItem;

    private bool _isDisposed;

    public TrayAppContext(OrganizerService organizer, EventWaitHandle? showLedgerSignal = null)
    {
        _organizer = organizer;
        _menuFont = Theme.CreateMonoFont(8.5f);
        _activeIcon = Theme.CreateTrayIcon(isPaused: false);
        _pausedIcon = Theme.CreateTrayIcon(isPaused: true);

        _dashboard = new DashboardForm(
            _organizer,
            OpenRulesFile,
            OpenDownloadsFolder,
            RevealEntryInExplorer,
            ShowBalloon);

        _uiContext = SynchronizationContext.Current;

        _contextMenu = new ContextMenuStrip
        {
            Renderer = new EditorialMenuRenderer(),
            Font = _menuFont,
            BackColor = Theme.PaperBackground,
            ForeColor = Theme.PrimaryInk,
            DropShadowEnabled = false,
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Padding = new Padding(1, 3, 1, 3)
        };

        var openLedgerItem = CreateMenuItem("Open Ledger", (_, _) => _dashboard.ShowNearTray());
        var organizeNowItem = CreateMenuItem("Organize Existing Files Now", OnOrganizeExistingClicked);

        _pauseMenuItem = CreateMenuItem("Pause Watching", (_, _) => _organizer.TogglePause());
        _undoMenuItem = CreateMenuItem("Undo Last Move", OnUndoLastMoveClicked);
        var purgeInstallersItem = CreateMenuItem("Purge Old Installers (30d+)", OnPurgeInstallersClicked);

        var openDownloadsItem = CreateMenuItem("Open Downloads Folder", (_, _) => OpenDownloadsFolder());
        var editRulesItem = CreateMenuItem("Edit Rules (rules.json)", (_, _) => OpenRulesFile());
        var reloadRulesItem = CreateMenuItem("Reload Rules", OnReloadRulesClicked);
        var openLogItem = CreateMenuItem("Open Log", (_, _) => OpenLogFile());

        _startupMenuItem = CreateMenuItem("Start with Windows", OnToggleStartupClicked);
        var exitItem = CreateMenuItem("Exit", (_, _) => ExitApplication());

        _contextMenu.Items.AddRange(new ToolStripItem[]
        {
            openLedgerItem,
            organizeNowItem,
            _pauseMenuItem,
            _undoMenuItem,
            purgeInstallersItem,
            new ToolStripSeparator(),
            openDownloadsItem,
            editRulesItem,
            reloadRulesItem,
            openLogItem,
            _startupMenuItem,
            new ToolStripSeparator(),
            exitItem
        });

        _contextMenu.Opening += (_, _) => SyncMenuAndTrayState();

        _notifyIcon = new NotifyIcon
        {
            Icon = _activeIcon,
            Text = "SmartDownloads — Active",
            ContextMenuStrip = _contextMenu,
            Visible = true
        };
        _notifyIcon.MouseClick += OnTrayIconMouseClick;

        _organizer.StateChanged += OnOrganizerStateChanged;
        _organizer.HistoryChanged += OnOrganizerStateChanged;
        _organizer.RulesReloaded += OnRulesAutoReloaded;

        if (showLedgerSignal is not null)
        {
            _relaunchWaitRegistration = ThreadPool.RegisterWaitForSingleObject(
                showLedgerSignal,
                OnRelaunchSignaled,
                state: null,
                millisecondsTimeOutInterval: Timeout.Infinite,
                executeOnlyOnce: false);
        }

        SyncMenuAndTrayState();
        _organizer.Start();
    }

    private ToolStripMenuItem CreateMenuItem(string text, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text)
        {
            Font = _menuFont,
            ForeColor = Theme.PrimaryInk,
            BackColor = Theme.PaperBackground,
            Padding = new Padding(4, 3, 10, 3)
        };
        item.Click += onClick;
        return item;
    }

    private void OnRelaunchSignaled(object? state, bool timedOut)
    {
        if (timedOut || _isDisposed)
        {
            return;
        }

        void ShowLedger()
        {
            if (!_isDisposed && !_dashboard.IsDisposed)
            {
                _dashboard.ShowNearTray();
            }
        }

        if (_uiContext is not null)
        {
            _uiContext.Post(_ => ShowLedger(), null);
        }
        else
        {
            ShowLedger();
        }
    }

    private void OnTrayIconMouseClick(object? sender, MouseEventArgs e)
    {
        if (e.Button != MouseButtons.Left)
        {
            return;
        }

        if (_dashboard.Visible)
        {
            _dashboard.Hide();
            return;
        }

        // Prevent immediate re-open when left-clicking the tray icon caused Deactivate to hide the popup.
        if ((DateTime.UtcNow - _dashboard.LastDeactivatedUtc).TotalMilliseconds < 250)
        {
            return;
        }

        _dashboard.ShowNearTray();
    }

    private async void OnOrganizeExistingClicked(object? sender, EventArgs e)
    {
        int movedCount = await _organizer.OrganizeNowAsync();
        string message = movedCount switch
        {
            0 => "Downloads folder is already organized.",
            1 => "Organized 1 file in Downloads.",
            _ => $"Organized {movedCount} files in Downloads."
        };
        ShowBalloon(message);
    }

    private void OnUndoLastMoveClicked(object? sender, EventArgs e)
    {
        _organizer.UndoLastMove(out string message);
        ShowBalloon(message);
    }

    private void OnPurgeInstallersClicked(object? sender, EventArgs e)
    {
        _organizer.PurgeOldInstallers(DefaultInstallerPurgeDays, out string message);
        ShowBalloon(message);
    }

    private void OnReloadRulesClicked(object? sender, EventArgs e)
    {
        _organizer.ReloadRules(out string statusMessage);
        ShowBalloon(statusMessage);
    }

    private void OnRulesAutoReloaded(object? sender, string statusMessage)
    {
        ShowBalloon(statusMessage);
    }

    private void OnToggleStartupClicked(object? sender, EventArgs e)
    {
        bool enable = !IsStartupEnabled();
        SetStartupEnabled(enable);
        SyncMenuAndTrayState();
    }

    private void OnOrganizerStateChanged(object? sender, EventArgs e)
    {
        if (_isDisposed)
        {
            return;
        }

        if (_uiContext is not null)
        {
            _uiContext.Post(_ => SyncMenuAndTrayState(), null);
        }
        else
        {
            SyncMenuAndTrayState();
        }
    }

    private void SyncMenuAndTrayState()
    {
        if (_isDisposed)
        {
            return;
        }

        bool paused = _organizer.IsPaused;
        _pauseMenuItem.Checked = paused;
        _undoMenuItem.Enabled = _organizer.CanUndo;
        _startupMenuItem.Checked = IsStartupEnabled();

        _notifyIcon.Icon = paused ? _pausedIcon : _activeIcon;
        _notifyIcon.Text = paused
            ? "SmartDownloads — Paused"
            : string.IsNullOrEmpty(_organizer.LastRulesError)
                ? "SmartDownloads — Active"
                : "SmartDownloads — Active (rules.json error)";
    }

    /// <summary>
    /// Reveals a moved file in Windows Explorer using Win32 SHOpenFolderAndSelectItems
    /// (avoids shell command-line parsing & relative explorer.exe hijacking).
    /// </summary>
    private void RevealEntryInExplorer(MoveRecord entry)
    {
        if (!_organizer.IsPathStrictlyInsideDownloads(entry.DestinationPath))
        {
            _organizer.Log("ERROR", $"Blocked Explorer reveal outside Downloads: '{entry.DestinationPath}'.");
            ShowBalloon("Blocked reveal: path lies outside Downloads.");
            return;
        }

        try
        {
            if (File.Exists(entry.DestinationPath))
            {
                if (TryOpenFolderAndSelectItem(entry.DestinationPath))
                {
                    return;
                }

                // Safe explicit %SystemRoot%\explorer.exe fallback
                string explorerExe = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.Windows),
                    "explorer.exe");

                var psi = new ProcessStartInfo
                {
                    FileName = explorerExe,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add($"/select,{entry.DestinationPath}");
                Process.Start(psi);
                return;
            }

            string? folderPath = Path.GetDirectoryName(entry.DestinationPath);
            if (!string.IsNullOrEmpty(folderPath) &&
                _organizer.IsPathStrictlyInsideDownloads(folderPath) &&
                Directory.Exists(folderPath))
            {
                Process.Start(new ProcessStartInfo
                {
                    FileName = folderPath,
                    UseShellExecute = true
                });
                ShowBalloon($"'{entry.FileName}' was moved or removed — opened {entry.FolderName}/ instead.");
                return;
            }

            ShowBalloon($"'{entry.FileName}' no longer exists at {entry.FolderName}/.");
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to reveal '{entry.FileName}' in Explorer: {ex.Message}");
            ShowBalloon("Could not open Explorer for that file.");
        }
    }

    private static bool TryOpenFolderAndSelectItem(string fullFilePath)
    {
        string? folderPath = Path.GetDirectoryName(fullFilePath);
        if (string.IsNullOrEmpty(folderPath))
        {
            return false;
        }

        IntPtr folderPidl = IntPtr.Zero;
        IntPtr filePidl = IntPtr.Zero;
        try
        {
            if (SHParseDisplayName(folderPath, IntPtr.Zero, out folderPidl, 0, out _) != 0 || folderPidl == IntPtr.Zero)
            {
                return false;
            }

            if (SHParseDisplayName(fullFilePath, IntPtr.Zero, out filePidl, 0, out _) != 0 || filePidl == IntPtr.Zero)
            {
                return false;
            }

            IntPtr[] items = { filePidl };
            return SHOpenFolderAndSelectItems(folderPidl, (uint)items.Length, items, 0) == 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (filePidl != IntPtr.Zero)
            {
                ILFree(filePidl);
            }
            if (folderPidl != IntPtr.Zero)
            {
                ILFree(folderPidl);
            }
        }
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHParseDisplayName(
        string pszName,
        IntPtr pbc,
        out IntPtr ppidl,
        uint sfgaoIn,
        out uint psfgaoOut);

    [DllImport("shell32.dll")]
    private static extern int SHOpenFolderAndSelectItems(
        IntPtr pidlFolder,
        uint cidl,
        [MarshalAs(UnmanagedType.LPArray)] IntPtr[] apidl,
        uint dwFlags);

    [DllImport("shell32.dll")]
    private static extern void ILFree(IntPtr pidl);

    private void OpenDownloadsFolder()
    {
        try
        {
            Directory.CreateDirectory(_organizer.DownloadsPath);
            Process.Start(new ProcessStartInfo
            {
                FileName = _organizer.DownloadsPath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to open Downloads folder: {ex.Message}");
            ShowBalloon("Could not open Downloads folder.");
        }
    }

    private void OpenRulesFile()
    {
        try
        {
            _organizer.EnsureRulesFileExists();
            Process.Start(new ProcessStartInfo
            {
                FileName = _organizer.RulesFilePath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to open rules.json: {ex.Message}");
            ShowBalloon("Could not open rules.json.");
        }
    }

    private void OpenLogFile()
    {
        try
        {
            _organizer.EnsureLogFileExists();
            Process.Start(new ProcessStartInfo
            {
                FileName = _organizer.LogFilePath,
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to open organizer.log: {ex.Message}");
            ShowBalloon("Could not open organizer.log.");
        }
    }

    private void ShowBalloon(string message)
    {
        if (_isDisposed || string.IsNullOrWhiteSpace(message))
        {
            return;
        }

        void Display()
        {
            if (_isDisposed)
            {
                return;
            }

            _notifyIcon.BalloonTipTitle = "SmartDownloads";
            _notifyIcon.BalloonTipText = message;
            _notifyIcon.BalloonTipIcon = ToolTipIcon.None;
            _notifyIcon.ShowBalloonTip(2500);
        }

        if (_uiContext is not null)
        {
            _uiContext.Post(_ => Display(), null);
        }
        else
        {
            Display();
        }
    }

    /// <summary>
    /// Verifies that the HKCU\Run entry exists AND points to the current executable path
    /// (avoids stale checkmarks if the portable .exe was moved).
    /// </summary>
    private static bool IsStartupEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: false);
            if (key?.GetValue(StartupValueName) is not string rawValue || string.IsNullOrWhiteSpace(rawValue))
            {
                return false;
            }

            string registeredPath = rawValue.Trim().Trim('"');
            string currentPath = Environment.ProcessPath ?? Application.ExecutablePath;
            if (string.IsNullOrWhiteSpace(registeredPath) || string.IsNullOrWhiteSpace(currentPath))
            {
                return false;
            }

            return string.Equals(
                Path.GetFullPath(registeredPath),
                Path.GetFullPath(currentPath),
                StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    private void SetStartupEnabled(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(StartupRegistryPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(StartupRegistryPath);

            if (key is null)
            {
                return;
            }

            if (enable)
            {
                string exePath = Environment.ProcessPath ?? Application.ExecutablePath;
                key.SetValue(StartupValueName, $"\"{exePath}\"", RegistryValueKind.String);
                _organizer.Log("INFO", $"Enabled 'Start with Windows' for '{exePath}'.");
            }
            else
            {
                key.DeleteValue(StartupValueName, throwOnMissingValue: false);
                _organizer.Log("INFO", "Disabled 'Start with Windows' in HKCU Run registry.");
            }
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to update startup registry setting: {ex.Message}");
            ShowBalloon("Could not update Start with Windows setting.");
        }
    }

    private void ExitApplication()
    {
        if (_isDisposed)
        {
            return;
        }

        _notifyIcon.Visible = false;
        ExitThread();
    }

    protected override void Dispose(bool disposing)
    {
        if (!_isDisposed && disposing)
        {
            _isDisposed = true;

            _relaunchWaitRegistration?.Unregister(waitObject: null);

            _organizer.StateChanged -= OnOrganizerStateChanged;
            _organizer.HistoryChanged -= OnOrganizerStateChanged;
            _organizer.RulesReloaded -= OnRulesAutoReloaded;

            _notifyIcon.Visible = false;
            _notifyIcon.MouseClick -= OnTrayIconMouseClick;
            _notifyIcon.Dispose();

            _contextMenu.Dispose();
            _dashboard.Dispose();
            _organizer.Dispose();
            _activeIcon.Dispose();
            _pausedIcon.Dispose();
            _menuFont.Dispose();
        }

        base.Dispose(disposing);
    }
}
