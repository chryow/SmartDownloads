using System.Drawing.Drawing2D;
using System.Globalization;

namespace SmartDownloads;

/// <summary>
/// Compact borderless Editorial E-Ink receipt ledger popup positioned above the Windows system tray.
/// Supports keyboard navigation, instant type-to-filter, dry-run sweep confirmation,
/// receipt export, date dividers, and dynamic multi-monitor DPI rescaling.
/// </summary>
public sealed class DashboardForm : Form
{
    private const int LogicalWidth = 380;
    private const int LogicalHeight = 440;
    private const int HeaderHeight = 56;
    private const int ErrorBannerHeight = 24;
    private const int ActionBarHeight = 50;
    private const int ConfirmStripHeight = 36;
    private const int StatusStripHeight = 24;
    private const int FilterBarHeight = 28;
    private const int FooterHeight = 36;

    private readonly OrganizerService _organizer;
    private readonly Action _openRulesAction;
    private readonly Action _openDownloadsAction;
    private readonly Action<MoveRecord> _revealEntryAction;
    private readonly Action<string>? _notifyAction;

    private readonly Font _mastheadFont;
    private readonly Font _subtitleFont;
    private readonly Font _stampFont;
    private readonly Font _buttonFont;
    private readonly Font _smallButtonFont;
    private readonly Font _ledgerFont;
    private readonly Font _ledgerStrikeFont;
    private readonly Font _dividerFont;
    private readonly Font _footerFont;

    private readonly EditorialButton _organizeButton;
    private readonly EditorialButton _pauseButton;
    private readonly EditorialButton _confirmSweepButton;
    private readonly EditorialButton _cancelSweepButton;
    private readonly TextBox _filterBox;
    private readonly ReceiptLedgerControl _ledgerControl;
    private readonly EditorialLinkButton _undoLink;
    private readonly EditorialLinkButton _editRulesLink;
    private readonly EditorialLinkButton _openFolderLink;
    private readonly EditorialLinkButton _exportLink;
    private readonly ContextMenuStrip _rowContextMenu;
    private readonly ToolStripMenuItem _rowRevealItem;
    private readonly ToolStripMenuItem _rowUndoItem;
    private readonly ToolStripMenuItem _rowUndoSweepItem;
    private readonly ToolStripMenuItem _rowCopyPathItem;
    private readonly ToolTip _bannerToolTip = new();
    private readonly System.Windows.Forms.Timer _statusFlashTimer;
    private readonly System.Windows.Forms.Timer _stampFlashTimer;

    private MoveRecord? _contextMenuEntry;
    private Rectangle _errorBannerRect = Rectangle.Empty;
    private Rectangle _confirmStripRect = Rectangle.Empty;
    private Rectangle _statusStripRect = Rectangle.Empty;
    private Rectangle _filterBarRect = Rectangle.Empty;

    private string? _pendingSweepSummary;
    private string? _transientStatusText;
    private string? _transientStampText;
    private bool _filterVisible;
    private bool _isOrganizing;
    private bool _suppressDeactivateHide;
    private bool _isInitialized;
    private int _lastScaledDpi;

    public DateTime LastDeactivatedUtc { get; private set; } = DateTime.MinValue;

    public DashboardForm(
        OrganizerService organizer,
        Action openRulesAction,
        Action openDownloadsAction,
        Action<MoveRecord> revealEntryAction,
        Action<string>? notifyAction = null)
    {
        _organizer = organizer;
        _openRulesAction = openRulesAction;
        _openDownloadsAction = openDownloadsAction;
        _revealEntryAction = revealEntryAction;
        _notifyAction = notifyAction;

        _mastheadFont = Theme.CreateMastheadFont(11.5f);
        _subtitleFont = Theme.CreateMonoFont(7.5f);
        _stampFont = Theme.CreateMonoFont(8.5f, FontStyle.Bold);
        _buttonFont = Theme.CreateMonoFont(8.5f, FontStyle.Bold);
        _smallButtonFont = Theme.CreateMonoFont(7.5f, FontStyle.Bold);
        _ledgerFont = Theme.CreateMonoFont(8.5f);
        _ledgerStrikeFont = Theme.CreateMonoFont(8.5f, FontStyle.Strikeout);
        _dividerFont = Theme.CreateMonoFont(7.25f);
        _footerFont = Theme.CreateMonoFont(7.0f);

        SuspendLayout();

        FormBorderStyle = FormBorderStyle.None;
        StartPosition = FormStartPosition.Manual;
        ShowInTaskbar = false;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        BackColor = Theme.PaperBackground;
        ForeColor = Theme.PrimaryInk;
        KeyPreview = true;
        DoubleBuffered = true;

        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw,
            true);

        _lastScaledDpi = DeviceDpi;

        _statusFlashTimer = new System.Windows.Forms.Timer { Interval = 2500 };
        _statusFlashTimer.Tick += (_, _) =>
        {
            _statusFlashTimer.Stop();
            _transientStatusText = null;
            LayoutChildControls();
            Invalidate();
        };

        _stampFlashTimer = new System.Windows.Forms.Timer { Interval = 1800 };
        _stampFlashTimer.Tick += (_, _) =>
        {
            _stampFlashTimer.Stop();
            _transientStampText = null;
            Invalidate();
        };

        _organizeButton = new EditorialButton
        {
            Text = "ORGANIZE NOW",
            Font = _buttonFont
        };
        _organizeButton.Click += OnOrganizeClicked;

        _pauseButton = new EditorialButton
        {
            Text = "PAUSE",
            Font = _buttonFont
        };
        _pauseButton.Click += (_, _) => _organizer.TogglePause();

        _confirmSweepButton = new EditorialButton
        {
            Text = "CONFIRM",
            Font = _smallButtonFont,
            Visible = false
        };
        _confirmSweepButton.Click += OnConfirmSweepClicked;

        _cancelSweepButton = new EditorialButton
        {
            Text = "CANCEL",
            Font = _smallButtonFont,
            Visible = false
        };
        _cancelSweepButton.Click += (_, _) => DismissPendingSweep();

        _filterBox = new TextBox
        {
            BorderStyle = BorderStyle.None,
            BackColor = Theme.PaperBackground,
            ForeColor = Theme.PrimaryInk,
            Font = _ledgerFont,
            Visible = false
        };

        _rowContextMenu = new ContextMenuStrip
        {
            Renderer = new EditorialMenuRenderer(),
            Font = _ledgerFont,
            BackColor = Theme.PaperBackground,
            ForeColor = Theme.PrimaryInk,
            DropShadowEnabled = false,
            ShowImageMargin = false,
            ShowCheckMargin = false,
            Padding = new Padding(1, 3, 1, 3)
        };
        _rowContextMenu.Opening += (_, _) => _suppressDeactivateHide = true;
        _rowContextMenu.Closed += (_, _) => _suppressDeactivateHide = false;

        _rowRevealItem = CreateRowMenuItem("Reveal in Explorer", OnRowRevealClicked);
        _rowUndoItem = CreateRowMenuItem("Undo This Move", OnRowUndoClicked);
        _rowUndoSweepItem = CreateRowMenuItem("Undo Last Sweep", OnUndoSweepClicked);
        _rowCopyPathItem = CreateRowMenuItem("Copy Path", OnRowCopyPathClicked);
        _rowContextMenu.Items.AddRange(new ToolStripItem[]
        {
            _rowRevealItem,
            _rowUndoItem,
            _rowUndoSweepItem,
            _rowCopyPathItem
        });

        _ledgerControl = new ReceiptLedgerControl(_ledgerFont, _ledgerStrikeFont, _dividerFont);
        _ledgerControl.EntryClicked += (_, entry) =>
        {
            Hide();
            _revealEntryAction(entry);
        };
        _ledgerControl.EntryRightClicked += OnLedgerEntryRightClicked;
        _filterBox.TextChanged += (_, _) => _ledgerControl.SetFilter(_filterBox.Text);

        _undoLink = new EditorialLinkButton
        {
            Text = "UNDO LAST",
            Font = _footerFont,
            UseAccentOnHover = true
        };
        _undoLink.Click += OnUndoClicked;

        _editRulesLink = new EditorialLinkButton
        {
            Text = "EDIT RULES",
            Font = _footerFont
        };
        _editRulesLink.Click += (_, _) =>
        {
            Hide();
            _openRulesAction();
        };

        _openFolderLink = new EditorialLinkButton
        {
            Text = "OPEN FOLDER",
            Font = _footerFont
        };
        _openFolderLink.Click += (_, _) =>
        {
            Hide();
            _openDownloadsAction();
        };

        _exportLink = new EditorialLinkButton
        {
            Text = "EXPORT",
            Font = _footerFont
        };
        _exportLink.Click += (_, _) => ExportTodayReceiptToClipboard();

        Controls.Add(_organizeButton);
        Controls.Add(_pauseButton);
        Controls.Add(_confirmSweepButton);
        Controls.Add(_cancelSweepButton);
        Controls.Add(_filterBox);
        Controls.Add(_ledgerControl);
        Controls.Add(_undoLink);
        Controls.Add(_editRulesLink);
        Controls.Add(_openFolderLink);
        Controls.Add(_exportLink);

        _organizer.HistoryChanged += OnOrganizerChanged;
        _organizer.StateChanged += OnOrganizerChanged;

        _isInitialized = true;
        ClientSize = new Size(LogicalToDeviceUnits(LogicalWidth), LogicalToDeviceUnits(LogicalHeight));
        ResumeLayout(performLayout: false);

        LayoutChildControls();
        RefreshView();
    }

    private ToolStripMenuItem CreateRowMenuItem(string text, EventHandler onClick)
    {
        var item = new ToolStripMenuItem(text)
        {
            Font = _ledgerFont,
            ForeColor = Theme.PrimaryInk,
            BackColor = Theme.PaperBackground,
            Padding = new Padding(6, 3, 10, 3)
        };
        item.Click += onClick;
        return item;
    }

    /// <summary>
    /// Shows the dashboard anchored neatly above the bottom-right system tray area,
    /// rescaling cleanly if moved across monitors with different DPI scaling.
    /// </summary>
    public void ShowNearTray()
    {
        SyncDpiSizeIfNeeded();
        RefreshView();
        PositionNearTray();

        if (!Visible)
        {
            Show();
        }

        // Re-check DPI after moving onto the target monitor (handles cross-DPI multi-monitor dock/undock).
        if (SyncDpiSizeIfNeeded())
        {
            PositionNearTray();
        }

        Activate();
        BringToFront();
        _ledgerControl.Focus();
    }

    public void ExportTodayReceiptToClipboard()
    {
        try
        {
            string receipt = _organizer.FormatTodayReceipt();
            Clipboard.SetText(receipt);
            FlashMastheadStamp("COPIED");
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Failed to copy receipt summary to clipboard: {ex.Message}");
            _notifyAction?.Invoke("Could not copy receipt to clipboard.");
        }
    }

    private void FlashMastheadStamp(string text)
    {
        _transientStampText = text;
        _stampFlashTimer.Stop();
        _stampFlashTimer.Start();
        Invalidate();
    }

    private void ShowTransientStatus(string text)
    {
        _pendingSweepSummary = null;
        _confirmSweepButton.Visible = false;
        _cancelSweepButton.Visible = false;
        _transientStatusText = text;
        _statusFlashTimer.Stop();
        _statusFlashTimer.Start();
        LayoutChildControls();
        Invalidate();
    }

    private void DismissPendingSweep()
    {
        if (_pendingSweepSummary is null)
        {
            return;
        }

        _pendingSweepSummary = null;
        _confirmSweepButton.Visible = false;
        _cancelSweepButton.Visible = false;
        LayoutChildControls();
        Invalidate();
    }

    private void ShowFilterBar(char? initialChar = null)
    {
        if (!_filterVisible)
        {
            _filterVisible = true;
            _filterBox.Visible = true;
            LayoutChildControls();
            Invalidate();
        }

        if (initialChar.HasValue)
        {
            _filterBox.Text += initialChar.Value;
        }

        _filterBox.Focus();
        _filterBox.SelectionStart = _filterBox.TextLength;
        _filterBox.SelectionLength = 0;
    }

    private void HideFilterBar()
    {
        if (!_filterVisible)
        {
            return;
        }

        _filterVisible = false;
        _filterBox.Visible = false;
        _filterBox.Text = string.Empty;
        _ledgerControl.SetFilter(string.Empty);
        LayoutChildControls();
        _ledgerControl.Focus();
        Invalidate();
    }

    private bool SyncDpiSizeIfNeeded()
    {
        int expectedW = LogicalToDeviceUnits(LogicalWidth);
        int expectedH = LogicalToDeviceUnits(LogicalHeight);

        if (_lastScaledDpi != DeviceDpi || ClientSize.Width != expectedW || ClientSize.Height != expectedH)
        {
            _lastScaledDpi = DeviceDpi;
            ClientSize = new Size(expectedW, expectedH);
            LayoutChildControls();
            Invalidate();
            return true;
        }

        return false;
    }

    protected override void OnDpiChanged(DpiChangedEventArgs e)
    {
        base.OnDpiChanged(e);
        if (!_isInitialized)
        {
            return;
        }
        _lastScaledDpi = DeviceDpi;
        ClientSize = new Size(LogicalToDeviceUnits(LogicalWidth), LogicalToDeviceUnits(LogicalHeight));
        LayoutChildControls();
        if (Visible)
        {
            PositionNearTray();
        }
        Invalidate();
    }

    private void PositionNearTray()
    {
        Screen screen = Screen.FromPoint(Cursor.Position);
        Rectangle workArea = screen.WorkingArea;
        int margin = LogicalToDeviceUnits(12);

        int x = workArea.Right - Width - margin;
        int y = workArea.Bottom - Height - margin;

        x = Math.Max(workArea.Left + margin, Math.Min(x, workArea.Right - Width - margin));
        y = Math.Max(workArea.Top + margin, Math.Min(y, workArea.Bottom - Height - margin));

        Location = new Point(x, y);
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape)
        {
            if (_pendingSweepSummary is not null)
            {
                DismissPendingSweep();
                return true;
            }

            if (_filterVisible)
            {
                HideFilterBar();
                return true;
            }

            Hide();
            return true;
        }

        if (keyData == (Keys.Control | Keys.F))
        {
            ShowFilterBar();
            return true;
        }

        if (keyData == Keys.Up)
        {
            _ledgerControl.MoveSelection(-1);
            return true;
        }

        if (keyData == Keys.Down)
        {
            _ledgerControl.MoveSelection(1);
            return true;
        }

        if (keyData == Keys.Enter)
        {
            // Let focused buttons handle Enter naturally; otherwise open selected ledger row.
            if (ActiveControl is not EditorialButton && ActiveControl is not EditorialLinkButton)
            {
                if (_ledgerControl.TryGetSelectedEntry(out MoveRecord? entry, out bool exists) &&
                    entry is not null &&
                    exists)
                {
                    Hide();
                    _revealEntryAction(entry);
                    return true;
                }
            }
        }

        if (keyData == (Keys.Control | Keys.C))
        {
            // Allow standard text copy if the user explicitly highlighted text inside the filter box.
            if (!(_filterBox.Focused && _filterBox.SelectionLength > 0))
            {
                if (_ledgerControl.TryGetSelectedEntry(out MoveRecord? entry, out _) && entry is not null)
                {
                    CopyPathToClipboard(entry.DestinationPath);
                    return true;
                }
            }
        }

        if (keyData == (Keys.Control | Keys.Shift | Keys.Z))
        {
            if (_organizer.CanUndoLastSweep)
            {
                OnUndoSweepClicked(this, EventArgs.Empty);
            }
            return true;
        }

        if (keyData == (Keys.Control | Keys.Z))
        {
            if (!_filterBox.Focused || string.IsNullOrEmpty(_filterBox.Text))
            {
                if (_organizer.CanUndo)
                {
                    OnUndoClicked(this, EventArgs.Empty);
                }
                return true;
            }
        }

        return base.ProcessCmdKey(ref msg, keyData);
    }

    protected override void OnKeyPress(KeyPressEventArgs e)
    {
        base.OnKeyPress(e);

        if (_filterBox.Focused)
        {
            return;
        }

        // Instant type-to-filter on printable characters (excluding Space so focused buttons still activate via Space).
        if (!char.IsControl(e.KeyChar) &&
            !(e.KeyChar == ' ' && (ActiveControl is EditorialButton || ActiveControl is EditorialLinkButton)))
        {
            ShowFilterBar(e.KeyChar);
            e.Handled = true;
        }
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        if (!_suppressDeactivateHide && Visible)
        {
            LastDeactivatedUtc = DateTime.UtcNow;
            Hide();
        }
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible)
        {
            DismissPendingSweep();
            if (_filterVisible)
            {
                HideFilterBar();
            }
        }
    }

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        bool overBanner = !_errorBannerRect.IsEmpty && _errorBannerRect.Contains(e.Location);
        Cursor = overBanner ? Cursors.Hand : Cursors.Default;
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        Cursor = Cursors.Default;
    }

    protected override void OnMouseClick(MouseEventArgs e)
    {
        base.OnMouseClick(e);
        if (e.Button == MouseButtons.Left && !_errorBannerRect.IsEmpty && _errorBannerRect.Contains(e.Location))
        {
            Hide();
            _openRulesAction();
        }
    }

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        if (!_isInitialized)
        {
            return;
        }
        LayoutChildControls();
        Invalidate();
    }

    private bool HasRulesError => !string.IsNullOrEmpty(_organizer.LastRulesError);

    private void LayoutChildControls()
    {
        if (!_isInitialized)
        {
            return;
        }

        int w = ClientSize.Width;
        int h = ClientSize.Height;

        int headerH = LogicalToDeviceUnits(HeaderHeight);
        int bannerH = HasRulesError ? LogicalToDeviceUnits(ErrorBannerHeight) : 0;
        int actionH = LogicalToDeviceUnits(ActionBarHeight);
        int confirmH = _pendingSweepSummary is not null ? LogicalToDeviceUnits(ConfirmStripHeight) : 0;
        int statusH = (_pendingSweepSummary is null && _transientStatusText is not null) ? LogicalToDeviceUnits(StatusStripHeight) : 0;
        int filterH = _filterVisible ? LogicalToDeviceUnits(FilterBarHeight) : 0;
        int footerH = LogicalToDeviceUnits(FooterHeight);
        int padX = LogicalToDeviceUnits(14);
        int padY = LogicalToDeviceUnits(10);
        int gap = LogicalToDeviceUnits(10);

        int currentY = 1 + headerH + 1;

        if (bannerH > 0)
        {
            _errorBannerRect = new Rectangle(1, currentY, Math.Max(0, w - 2), bannerH);
            currentY += bannerH + 1;
        }
        else
        {
            _errorBannerRect = Rectangle.Empty;
        }

        // Action Bar buttons (inside 1px outer frame)
        int btnHeight = actionH - (padY * 2);
        int usableActionW = Math.Max(40, w - 2 - (padX * 2) - gap);
        int leftBtnW = usableActionW / 2;
        int rightBtnW = usableActionW - leftBtnW;

        _organizeButton.SetBounds(1 + padX, currentY + padY, leftBtnW, btnHeight);
        _pauseButton.SetBounds(1 + padX + leftBtnW + gap, currentY + padY, rightBtnW, btnHeight);
        currentY += actionH + 1;

        // Optional dry-run confirmation strip
        if (confirmH > 0)
        {
            _confirmStripRect = new Rectangle(1, currentY, Math.Max(0, w - 2), confirmH);
            int smallBtnH = LogicalToDeviceUnits(22);
            int confirmW = LogicalToDeviceUnits(64);
            int cancelW = LogicalToDeviceUnits(58);
            int smallGap = LogicalToDeviceUnits(6);
            int smallBtnY = currentY + (confirmH - smallBtnH) / 2;
            int cancelX = w - 1 - padX - cancelW;
            int confirmX = cancelX - smallGap - confirmW;

            _confirmSweepButton.SetBounds(confirmX, smallBtnY, confirmW, smallBtnH);
            _cancelSweepButton.SetBounds(cancelX, smallBtnY, cancelW, smallBtnH);
            currentY += confirmH + 1;
        }
        else
        {
            _confirmStripRect = Rectangle.Empty;
        }

        // Optional transient status strip (e.g., NO FILES TO ORGANIZE)
        if (statusH > 0)
        {
            _statusStripRect = new Rectangle(1, currentY, Math.Max(0, w - 2), statusH);
            currentY += statusH + 1;
        }
        else
        {
            _statusStripRect = Rectangle.Empty;
        }

        // Optional instant type-to-filter bar
        if (filterH > 0)
        {
            _filterBarRect = new Rectangle(1, currentY, Math.Max(0, w - 2), filterH);
            int labelW = TextRenderer.MeasureText("FILTER: ", _dividerFont, Size.Empty, TextFormatFlags.NoPadding).Width;
            int boxX = 1 + padX + labelW + LogicalToDeviceUnits(2);
            int boxH = Math.Max(14, _filterBox.PreferredHeight);
            int boxY = currentY + Math.Max(2, (filterH - boxH) / 2);
            int boxW = Math.Max(40, w - 1 - padX - boxX);
            _filterBox.SetBounds(boxX, boxY, boxW, boxH);
            currentY += filterH + 1;
        }
        else
        {
            _filterBarRect = Rectangle.Empty;
        }

        // Main Receipt Ledger body
        int footerTop = h - 1 - footerH;
        int ledgerHeight = Math.Max(40, footerTop - 1 - currentY);
        _ledgerControl.SetBounds(1, currentY, Math.Max(40, w - 2), ledgerHeight);

        // Footer action links
        Size undoSize = _undoLink.MeasurePreferredSize();
        Size rulesSize = _editRulesLink.MeasurePreferredSize();
        Size folderSize = _openFolderLink.MeasurePreferredSize();
        Size exportSize = _exportLink.MeasurePreferredSize();

        int linkY = footerTop + Math.Max(0, (footerH - undoSize.Height) / 2);
        int sepGap = LogicalToDeviceUnits(10);
        int cursorX = 1 + LogicalToDeviceUnits(10);

        _undoLink.SetBounds(cursorX, linkY, undoSize.Width, undoSize.Height);
        cursorX += undoSize.Width + sepGap;

        _editRulesLink.SetBounds(cursorX, linkY, rulesSize.Width, rulesSize.Height);
        cursorX += rulesSize.Width + sepGap;

        _openFolderLink.SetBounds(cursorX, linkY, folderSize.Width, folderSize.Height);
        cursorX += folderSize.Width + sepGap;

        _exportLink.SetBounds(cursorX, linkY, exportSize.Width, exportSize.Height);
    }

    private void OnLedgerEntryRightClicked(object? sender, (MoveRecord Entry, bool Exists, Point ScreenLocation) args)
    {
        _contextMenuEntry = args.Entry;
        _rowRevealItem.Enabled = args.Exists;
        _rowUndoItem.Enabled = args.Exists;
        _rowUndoSweepItem.Enabled = _organizer.CanUndoLastSweep;
        _rowUndoSweepItem.Text = _organizer.CanUndoLastSweep
            ? $"Undo Last Sweep ({_organizer.LastSweepCount})"
            : "Undo Last Sweep";
        _rowCopyPathItem.Enabled = true;

        _rowContextMenu.Show(args.ScreenLocation);
    }

    private void OnRowRevealClicked(object? sender, EventArgs e)
    {
        if (_contextMenuEntry is null)
        {
            return;
        }

        MoveRecord entry = _contextMenuEntry;
        Hide();
        _revealEntryAction(entry);
    }

    private void OnRowUndoClicked(object? sender, EventArgs e)
    {
        if (_contextMenuEntry is null)
        {
            return;
        }

        _organizer.UndoMove(_contextMenuEntry, out string message);
        if (!string.IsNullOrWhiteSpace(message))
        {
            _notifyAction?.Invoke(message);
        }

        RefreshView();
    }

    private void OnUndoSweepClicked(object? sender, EventArgs e)
    {
        _organizer.UndoLastSweep(out string message);
        if (!string.IsNullOrWhiteSpace(message))
        {
            _notifyAction?.Invoke(message);
        }

        RefreshView();
    }

    private void OnRowCopyPathClicked(object? sender, EventArgs e)
    {
        if (_contextMenuEntry is null)
        {
            return;
        }

        CopyPathToClipboard(_contextMenuEntry.DestinationPath);
    }

    private void CopyPathToClipboard(string path)
    {
        try
        {
            Clipboard.SetText(path);
            FlashMastheadStamp("COPIED");
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Clipboard copy failed: {ex.Message}");
        }
    }

    private void OnOrganizeClicked(object? sender, EventArgs e)
    {
        if (_isOrganizing)
        {
            return;
        }

        IReadOnlyList<PreviewMove> planned = _organizer.PreviewOrganizeExisting();
        if (planned.Count == 0)
        {
            ShowTransientStatus("NO FILES TO ORGANIZE");
            return;
        }

        int folderCount = planned
            .Select(p => p.TargetFolder)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .Count();

        string fileWord = planned.Count == 1 ? "FILE" : "FILES";
        string folderWord = folderCount == 1 ? "FOLDER" : "FOLDERS";

        _statusFlashTimer.Stop();
        _transientStatusText = null;
        _pendingSweepSummary = $"SWEEP {planned.Count} {fileWord} -> {folderCount} {folderWord}";
        _confirmSweepButton.Visible = true;
        _cancelSweepButton.Visible = true;
        LayoutChildControls();
        Invalidate();
    }

    private async void OnConfirmSweepClicked(object? sender, EventArgs e)
    {
        if (_isOrganizing)
        {
            return;
        }

        DismissPendingSweep();
        _isOrganizing = true;
        _suppressDeactivateHide = true;
        _organizeButton.Enabled = false;
        _organizeButton.Text = "ORGANIZING...";

        try
        {
            int count = await _organizer.OrganizeNowAsync();
            if (count > 0)
            {
                _notifyAction?.Invoke($"Organized {count} {(count == 1 ? "file" : "files")}.");
            }
            else
            {
                ShowTransientStatus("NO FILES MOVED");
            }
        }
        finally
        {
            _isOrganizing = false;
            _suppressDeactivateHide = false;
            if (!IsDisposed)
            {
                _organizeButton.Text = "ORGANIZE NOW";
                _organizeButton.Enabled = true;
                RefreshView();
            }
        }
    }

    private void OnUndoClicked(object? sender, EventArgs e)
    {
        if (_organizer.UndoLastMove(out string message))
        {
            _notifyAction?.Invoke(message);
        }
        RefreshView();
    }

    private void OnOrganizerChanged(object? sender, EventArgs e)
    {
        if (IsDisposed || !IsHandleCreated)
        {
            return;
        }

        if (InvokeRequired)
        {
            try
            {
                BeginInvoke(RefreshView);
            }
            catch (ObjectDisposedException)
            {
                // Ignored during shutdown.
            }
            catch (InvalidOperationException)
            {
                // Ignored if handle was torn down concurrently.
            }
        }
        else
        {
            RefreshView();
        }
    }

    public void RefreshView()
    {
        if (IsDisposed)
        {
            return;
        }

        _pauseButton.Text = _organizer.IsPaused ? "RESUME" : "PAUSE";
        _undoLink.Enabled = _organizer.CanUndo;
        _ledgerControl.SetEntries(_organizer.GetHistory());

        string? rulesErr = _organizer.LastRulesError;
        _bannerToolTip.SetToolTip(
            this,
            string.IsNullOrEmpty(rulesErr)
                ? string.Empty
                : $"rules.json error: {rulesErr}\nClick banner to edit rules.json");

        LayoutChildControls();
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;

        int w = ClientSize.Width;
        int h = ClientSize.Height;

        int headerH = LogicalToDeviceUnits(HeaderHeight);
        int actionH = LogicalToDeviceUnits(ActionBarHeight);
        int footerH = LogicalToDeviceUnits(FooterHeight);
        int padX = LogicalToDeviceUnits(14);

        // Base paper fill
        g.FillRectangle(Theme.PaperBrush, ClientRectangle);

        // 1. Masthead Header (#EFECE6 band + bottom 1px #1A1A1A rule)
        var headerRect = new Rectangle(1, 1, w - 2, headerH);
        g.FillRectangle(Theme.SurfaceBrush, headerRect);
        int headerRuleY = 1 + headerH;
        g.DrawLine(Theme.InkPen, 1, headerRuleY, w - 2, headerRuleY);

        PaintMastheadContent(g, headerRect, padX);

        int currentY = headerRuleY + 1;

        // Optional vermilion rules.json warning banner
        if (!_errorBannerRect.IsEmpty)
        {
            g.FillRectangle(Theme.PaperBrush, _errorBannerRect);
            int bannerRuleY = _errorBannerRect.Bottom;
            g.DrawLine(Theme.AccentPen, 1, bannerRuleY, w - 2, bannerRuleY);

            var textRect = new Rectangle(
                _errorBannerRect.X + padX,
                _errorBannerRect.Y,
                Math.Max(10, _errorBannerRect.Width - (padX * 2)),
                _errorBannerRect.Height);

            TextRenderer.DrawText(
                g,
                "! RULES.JSON ERROR — USING PREVIOUS RULES",
                _dividerFont,
                textRect,
                Theme.StampAccent,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);

            currentY = bannerRuleY + 1;
        }

        // 2. Action Bar bottom divider (dashed receipt-style hairline)
        int actionRuleY = currentY + actionH;
        g.DrawLine(Theme.DashedReceiptPen, 1 + padX, actionRuleY, w - 2 - padX, actionRuleY);

        // Optional Dry-Run Confirmation Strip (#EFECE6)
        if (!_confirmStripRect.IsEmpty && _pendingSweepSummary is not null)
        {
            g.FillRectangle(Theme.SurfaceBrush, _confirmStripRect);
            g.DrawLine(Theme.RulePen, 1, _confirmStripRect.Bottom, w - 2, _confirmStripRect.Bottom);

            int textRight = _confirmSweepButton.Left - LogicalToDeviceUnits(8);
            var summaryRect = new Rectangle(
                _confirmStripRect.X + padX,
                _confirmStripRect.Y,
                Math.Max(20, textRight - (_confirmStripRect.X + padX)),
                _confirmStripRect.Height);

            TextRenderer.DrawText(
                g,
                _pendingSweepSummary,
                _dividerFont,
                summaryRect,
                Theme.PrimaryInk,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.EndEllipsis | TextFormatFlags.NoPadding);
        }

        // Optional transient status strip (e.g., NO FILES TO ORGANIZE)
        if (!_statusStripRect.IsEmpty && _transientStatusText is not null)
        {
            g.FillRectangle(Theme.SurfaceBrush, _statusStripRect);
            g.DrawLine(Theme.RulePen, 1, _statusStripRect.Bottom, w - 2, _statusStripRect.Bottom);

            TextRenderer.DrawText(
                g,
                _transientStatusText,
                _dividerFont,
                _statusStripRect,
                Theme.MutedGraphite,
                TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        // Optional Filter Bar
        if (!_filterBarRect.IsEmpty)
        {
            g.FillRectangle(Theme.PaperBrush, _filterBarRect);
            g.DrawLine(Theme.RulePen, 1 + padX, _filterBarRect.Bottom, w - 2 - padX, _filterBarRect.Bottom);

            var labelRect = new Rectangle(
                _filterBarRect.X + padX,
                _filterBarRect.Y,
                Math.Max(20, _filterBox.Left - (_filterBarRect.X + padX)),
                _filterBarRect.Height);

            TextRenderer.DrawText(
                g,
                "FILTER:",
                _dividerFont,
                labelRect,
                Theme.MutedGraphite,
                TextFormatFlags.Left | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
        }

        // 3. Footer / Colophon (#EFECE6 band + top 1px #1A1A1A rule)
        int footerTop = h - 1 - footerH;
        int footerRuleY = footerTop - 1;
        g.DrawLine(Theme.InkPen, 1, footerRuleY, w - 2, footerRuleY);
        var footerRect = new Rectangle(1, footerTop, w - 2, footerH);
        g.FillRectangle(Theme.SurfaceBrush, footerRect);

        PaintFooterSeparatorsAndCredit(g, footerRect);

        // Outer 1px solid #1A1A1A window border
        g.DrawRectangle(Theme.InkPen, 0, 0, w - 1, h - 1);
    }

    private void PaintMastheadContent(Graphics g, Rectangle headerRect, int padX)
    {
        int titleTop = headerRect.Top + LogicalToDeviceUnits(10);
        int titleX = headerRect.Left + padX;

        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

        Size titleSize = TextRenderer.MeasureText(g, "SMART DOWNLOADS", _mastheadFont, Size.Empty, flags);
        TextRenderer.DrawText(
            g,
            "SMART DOWNLOADS",
            _mastheadFont,
            new Point(titleX, titleTop),
            Theme.PrimaryInk,
            flags);

        int todayCount = _organizer.TodayMoveCount;
        string subtitle = todayCount > 0 ? $"FILE LEDGER · {todayCount} TODAY" : "FILE LEDGER";

        TextRenderer.DrawText(
            g,
            subtitle,
            _subtitleFont,
            new Point(titleX + 1, titleTop + titleSize.Height + LogicalToDeviceUnits(2)),
            Theme.MutedGraphite,
            flags);

        // Right-aligned printed status stamp: [ ● COPIED ], [ ● ACTIVE ], or [ ○ PAUSED ]
        bool hasTransientStamp = !string.IsNullOrEmpty(_transientStampText);
        bool paused = _organizer.IsPaused;

        string prefix = "[ ";
        string dot = hasTransientStamp ? "●" : (paused ? "○" : "●");
        string suffix = hasTransientStamp
            ? $" {_transientStampText} ]"
            : paused
                ? " PAUSED ]"
                : " ACTIVE ]";

        Size prefixSize = TextRenderer.MeasureText(g, prefix, _stampFont, Size.Empty, flags);
        Size dotSize = TextRenderer.MeasureText(g, dot, _stampFont, Size.Empty, flags);
        Size suffixSize = TextRenderer.MeasureText(g, suffix, _stampFont, Size.Empty, flags);

        int totalW = prefixSize.Width + dotSize.Width + suffixSize.Width;
        int stampX = headerRect.Right - padX - totalW;
        int stampY = headerRect.Top + (headerRect.Height - suffixSize.Height) / 2;

        Color textColor = hasTransientStamp
            ? Theme.PrimaryInk
            : paused
                ? Theme.MutedGraphite
                : Theme.PrimaryInk;
        Color dotColor = hasTransientStamp
            ? Theme.StampAccent
            : paused
                ? Theme.MutedGraphite
                : Theme.StampAccent;

        TextRenderer.DrawText(g, prefix, _stampFont, new Point(stampX, stampY), textColor, flags);
        TextRenderer.DrawText(g, dot, _stampFont, new Point(stampX + prefixSize.Width, stampY), dotColor, flags);
        TextRenderer.DrawText(g, suffix, _stampFont, new Point(stampX + prefixSize.Width + dotSize.Width, stampY), textColor, flags);
    }

    private void PaintFooterSeparatorsAndCredit(Graphics g, Rectangle footerRect)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

        DrawMidpointDot(g, _undoLink, _editRulesLink, footerRect, flags);
        DrawMidpointDot(g, _editRulesLink, _openFolderLink, footerRect, flags);
        DrawMidpointDot(g, _openFolderLink, _exportLink, footerRect, flags);

        // Draw right-aligned colophon credit
        Size creditSize = TextRenderer.MeasureText(g, Theme.ColophonCredit, _footerFont, Size.Empty, flags);
        int rightPad = LogicalToDeviceUnits(10);
        int creditX = footerRect.Right - rightPad - creditSize.Width;
        int creditY = footerRect.Top + (footerRect.Height - creditSize.Height) / 2;

        if (creditX > _exportLink.Right + LogicalToDeviceUnits(4))
        {
            TextRenderer.DrawText(
                g,
                Theme.ColophonCredit,
                _footerFont,
                new Point(creditX, creditY),
                Theme.MutedGraphite,
                flags);
        }
    }

    private void DrawMidpointDot(Graphics g, Control left, Control right, Rectangle footerRect, TextFormatFlags flags)
    {
        Size dotSize = TextRenderer.MeasureText(g, "·", _footerFont, Size.Empty, flags);
        int midX = left.Right + (right.Left - left.Right - dotSize.Width) / 2;
        int midY = footerRect.Top + (footerRect.Height - dotSize.Height) / 2;
        TextRenderer.DrawText(g, "·", _footerFont, new Point(midX, midY), Theme.MutedGraphite, flags);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _organizer.HistoryChanged -= OnOrganizerChanged;
            _organizer.StateChanged -= OnOrganizerChanged;
            _statusFlashTimer.Dispose();
            _stampFlashTimer.Dispose();
            _rowContextMenu.Dispose();
            _bannerToolTip.Dispose();
            _mastheadFont.Dispose();
            _subtitleFont.Dispose();
            _stampFont.Dispose();
            _buttonFont.Dispose();
            _smallButtonFont.Dispose();
            _ledgerFont.Dispose();
            _ledgerStrikeFont.Dispose();
            _dividerFont.Dispose();
            _footerFont.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Custom double-buffered scrollable receipt ledger control with date dividers,
    /// live filtering, keyboard selection (Up/Down/Enter/Ctrl+C), strikethrough for missing files,
    /// flat editorial scrollbar, left-click reveal, and right-click context menu support.
    /// </summary>
    private sealed class ReceiptLedgerControl : Control
    {
        private const int LogicalRowHeight = 30;
        private const int LogicalDividerHeight = 22;
        private const int LogicalScrollbarWidth = 5;

        private readonly record struct DisplayRow(
            bool IsDivider,
            string? DividerText,
            MoveRecord? Entry,
            bool FileExists,
            int Top,
            int Height);

        private readonly Font _font;
        private readonly Font _strikeFont;
        private readonly Font _dividerFont;
        private readonly ToolTip _toolTip = new();

        private IReadOnlyList<MoveRecord> _rawEntries = Array.Empty<MoveRecord>();
        private List<DisplayRow> _rows = new();
        private string _filterText = string.Empty;
        private int _totalContentHeight;
        private int _scrollOffset;
        private int _hoveredRowIndex = -1;
        private int _selectedRowIndex = -1;
        private bool _draggingThumb;
        private int _dragStartY;
        private int _dragStartOffset;

        public event EventHandler<MoveRecord>? EntryClicked;
        public event EventHandler<(MoveRecord Entry, bool Exists, Point ScreenLocation)>? EntryRightClicked;

        public ReceiptLedgerControl(Font font, Font strikeFont, Font dividerFont)
        {
            _font = font;
            _strikeFont = strikeFont;
            _dividerFont = dividerFont;
            BackColor = Theme.PaperBackground;
            ForeColor = Theme.PrimaryInk;
            TabStop = true;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw |
                ControlStyles.Selectable,
                true);
        }

        public void SetEntries(IReadOnlyList<MoveRecord> entries)
        {
            _rawEntries = entries;
            RebuildDisplayRows();
            ClampScroll();
            NormalizeSelection();
            Invalidate();
        }

        public void SetFilter(string filterText)
        {
            string normalized = filterText.Trim();
            if (string.Equals(_filterText, normalized, StringComparison.Ordinal))
            {
                return;
            }

            _filterText = normalized;
            _scrollOffset = 0;
            _selectedRowIndex = -1;
            RebuildDisplayRows();
            ClampScroll();
            NormalizeSelection();
            Invalidate();
        }

        public void MoveSelection(int direction)
        {
            if (_rows.Count == 0)
            {
                return;
            }

            if (_selectedRowIndex < 0 || _selectedRowIndex >= _rows.Count || _rows[_selectedRowIndex].IsDivider)
            {
                int start = direction >= 0 ? FindFirstEntryIndex() : FindLastEntryIndex();
                if (start >= 0)
                {
                    _selectedRowIndex = start;
                    EnsureRowVisible(_selectedRowIndex);
                    Invalidate();
                }
                return;
            }

            int idx = _selectedRowIndex + direction;
            while (idx >= 0 && idx < _rows.Count)
            {
                if (!_rows[idx].IsDivider)
                {
                    _selectedRowIndex = idx;
                    EnsureRowVisible(_selectedRowIndex);
                    Invalidate();
                    return;
                }
                idx += direction;
            }
        }

        public bool TryGetSelectedEntry(out MoveRecord? entry, out bool exists)
        {
            if (_selectedRowIndex >= 0 &&
                _selectedRowIndex < _rows.Count &&
                !_rows[_selectedRowIndex].IsDivider &&
                _rows[_selectedRowIndex].Entry is MoveRecord selected)
            {
                entry = selected;
                exists = _rows[_selectedRowIndex].FileExists;
                return true;
            }

            entry = null;
            exists = false;
            return false;
        }

        private int FindFirstEntryIndex()
        {
            for (int i = 0; i < _rows.Count; i++)
            {
                if (!_rows[i].IsDivider)
                {
                    return i;
                }
            }
            return -1;
        }

        private int FindLastEntryIndex()
        {
            for (int i = _rows.Count - 1; i >= 0; i--)
            {
                if (!_rows[i].IsDivider)
                {
                    return i;
                }
            }
            return -1;
        }

        private void NormalizeSelection()
        {
            if (_hoveredRowIndex >= _rows.Count)
            {
                _hoveredRowIndex = -1;
            }

            if (_selectedRowIndex >= _rows.Count ||
                (_selectedRowIndex >= 0 && _rows[_selectedRowIndex].IsDivider))
            {
                _selectedRowIndex = FindFirstEntryIndex();
            }
        }

        private void EnsureRowVisible(int rowIndex)
        {
            if (rowIndex < 0 || rowIndex >= _rows.Count)
            {
                return;
            }

            DisplayRow row = _rows[rowIndex];
            if (row.Top < _scrollOffset)
            {
                _scrollOffset = row.Top;
            }
            else if (row.Top + row.Height > _scrollOffset + ClientSize.Height)
            {
                _scrollOffset = (row.Top + row.Height) - ClientSize.Height;
            }

            ClampScroll();
        }

        private void RebuildDisplayRows()
        {
            var rows = new List<DisplayRow>(_rawEntries.Count + 8);
            int rowH = LogicalToDeviceUnits(LogicalRowHeight);
            int divH = LogicalToDeviceUnits(LogicalDividerHeight);
            int y = 0;

            DateTime today = DateTime.Today;
            DateTime yesterday = today.AddDays(-1);
            DateTime? currentDate = null;
            bool hasFilter = !string.IsNullOrEmpty(_filterText);

            for (int i = 0; i < _rawEntries.Count; i++)
            {
                MoveRecord entry = _rawEntries[i];
                if (hasFilter &&
                    !entry.FileName.Contains(_filterText, StringComparison.OrdinalIgnoreCase) &&
                    !entry.FolderName.Contains(_filterText, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                DateTime entryDate = entry.Timestamp.Date;
                if (currentDate != entryDate)
                {
                    currentDate = entryDate;
                    string label = entryDate == today
                        ? "— TODAY —"
                        : entryDate == yesterday
                            ? "— YESTERDAY —"
                            : entryDate.Year == today.Year
                                ? $"— {entryDate.ToString("MMM dd", CultureInfo.InvariantCulture).ToUpperInvariant()} —"
                                : $"— {entryDate.ToString("MMM dd, yyyy", CultureInfo.InvariantCulture).ToUpperInvariant()} —";

                    rows.Add(new DisplayRow(true, label, null, false, y, divH));
                    y += divH;
                }

                bool exists = File.Exists(entry.DestinationPath);
                rows.Add(new DisplayRow(false, null, entry, exists, y, rowH));
                y += rowH;
            }

            _rows = rows;
            _totalContentHeight = y;
        }

        private int MaxScrollOffset => Math.Max(0, _totalContentHeight - ClientSize.Height);
        private bool NeedsScrollbar => MaxScrollOffset > 0;

        private void ClampScroll()
        {
            _scrollOffset = Math.Max(0, Math.Min(_scrollOffset, MaxScrollOffset));
        }

        private bool IsOverScrollbar(Point location)
        {
            if (!NeedsScrollbar)
            {
                return false;
            }

            Rectangle hitTrack = Rectangle.Inflate(GetScrollbarTrackRect(), LogicalToDeviceUnits(4), 0);
            return hitTrack.Contains(location);
        }

        protected override void OnResize(EventArgs e)
        {
            base.OnResize(e);
            RebuildDisplayRows();
            ClampScroll();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!NeedsScrollbar)
            {
                return;
            }

            int step = LogicalToDeviceUnits(LogicalRowHeight);
            _scrollOffset += e.Delta > 0 ? -step : step;
            ClampScroll();
            UpdateHoveredIndex(PointToClient(Cursor.Position));
            Invalidate();
        }

        protected override void OnMouseMove(MouseEventArgs e)
        {
            base.OnMouseMove(e);

            if (_draggingThumb && NeedsScrollbar)
            {
                Rectangle track = GetScrollbarTrackRect();
                Rectangle thumb = GetScrollbarThumbRect(track);
                int scrollableTrack = Math.Max(1, track.Height - thumb.Height);
                int deltaY = e.Y - _dragStartY;
                _scrollOffset = _dragStartOffset + (int)Math.Round(deltaY * (double)MaxScrollOffset / scrollableTrack);
                ClampScroll();
                Invalidate();
                return;
            }

            UpdateHoveredIndex(e.Location);
        }

        protected override void OnMouseLeave(EventArgs e)
        {
            base.OnMouseLeave(e);
            Cursor = Cursors.Default;
            if (_hoveredRowIndex != -1)
            {
                _hoveredRowIndex = -1;
                _toolTip.Hide(this);
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);

            if (e.Button == MouseButtons.Right)
            {
                int idx = HitTestRow(e.Location);
                if (idx >= 0 && !_rows[idx].IsDivider && _rows[idx].Entry is MoveRecord entry)
                {
                    _selectedRowIndex = idx;
                    Invalidate();
                    EntryRightClicked?.Invoke(this, (entry, _rows[idx].FileExists, PointToScreen(e.Location)));
                }
                return;
            }

            if (e.Button != MouseButtons.Left)
            {
                return;
            }

            if (IsOverScrollbar(e.Location))
            {
                Rectangle track = GetScrollbarTrackRect();
                Rectangle thumb = GetScrollbarThumbRect(track);
                if (thumb.Contains(e.Location))
                {
                    _draggingThumb = true;
                    _dragStartY = e.Y;
                    _dragStartOffset = _scrollOffset;
                }
                else
                {
                    double ratio = Math.Clamp((e.Y - track.Top) / (double)Math.Max(1, track.Height), 0.0, 1.0);
                    _scrollOffset = (int)Math.Round(ratio * MaxScrollOffset);
                    ClampScroll();
                    Invalidate();
                }
            }
        }

        protected override void OnMouseUp(MouseEventArgs e)
        {
            base.OnMouseUp(e);
            bool wasDragging = _draggingThumb;
            _draggingThumb = false;

            if (!wasDragging && e.Button == MouseButtons.Left && !IsOverScrollbar(e.Location))
            {
                int idx = HitTestRow(e.Location);
                if (idx >= 0 && !_rows[idx].IsDivider)
                {
                    _selectedRowIndex = idx;
                    Invalidate();

                    if (_rows[idx].FileExists && _rows[idx].Entry is MoveRecord entry)
                    {
                        EntryClicked?.Invoke(this, entry);
                    }
                }
            }
        }

        private int HitTestRow(Point location)
        {
            if (_rows.Count == 0 || !ClientRectangle.Contains(location) || IsOverScrollbar(location))
            {
                return -1;
            }

            int contentY = location.Y + _scrollOffset;
            for (int i = 0; i < _rows.Count; i++)
            {
                DisplayRow row = _rows[i];
                if (contentY >= row.Top && contentY < row.Top + row.Height)
                {
                    return row.IsDivider ? -1 : i;
                }
            }

            return -1;
        }

        private void UpdateHoveredIndex(Point location)
        {
            int newIndex = HitTestRow(location);
            bool clickable = newIndex >= 0 && _rows[newIndex].FileExists;
            Cursor = clickable ? Cursors.Hand : Cursors.Default;

            if (newIndex != _hoveredRowIndex)
            {
                _hoveredRowIndex = newIndex;
                if (_hoveredRowIndex >= 0 && _rows[_hoveredRowIndex].Entry is MoveRecord entry)
                {
                    string hint = _rows[_hoveredRowIndex].FileExists
                        ? "Click or Enter to reveal · Ctrl+C to copy path · Right-click for options"
                        : "File moved or deleted · Ctrl+C or right-click to copy path";

                    _toolTip.SetToolTip(
                        this,
                        $"{entry.Timestamp:HH:mm:ss}  {entry.FileName} -> {entry.FolderName}/\n{hint}");
                }
                else
                {
                    _toolTip.SetToolTip(this, string.Empty);
                }
                Invalidate();
            }
        }

        private Rectangle GetScrollbarTrackRect()
        {
            int sbW = LogicalToDeviceUnits(LogicalScrollbarWidth);
            int pad = LogicalToDeviceUnits(4);
            return new Rectangle(
                ClientSize.Width - sbW - pad,
                pad,
                sbW,
                Math.Max(1, ClientSize.Height - (pad * 2)));
        }

        private Rectangle GetScrollbarThumbRect(Rectangle track)
        {
            int contentH = Math.Max(1, _totalContentHeight);
            int thumbH = Math.Max(
                LogicalToDeviceUnits(24),
                (int)Math.Round(track.Height * (ClientSize.Height / (double)contentH)));
            thumbH = Math.Min(track.Height, thumbH);

            int maxThumbY = Math.Max(0, track.Height - thumbH);
            int thumbY = MaxScrollOffset == 0
                ? track.Top
                : track.Top + (int)Math.Round(maxThumbY * (_scrollOffset / (double)MaxScrollOffset));

            return new Rectangle(track.X, thumbY, track.Width, thumbH);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            Graphics g = e.Graphics;
            g.SmoothingMode = SmoothingMode.None;

            g.FillRectangle(Theme.PaperBrush, ClientRectangle);

            if (_rows.Count == 0)
            {
                string emptyText = string.IsNullOrEmpty(_filterText)
                    ? "— NO RECENT ENTRIES —"
                    : "— NO MATCHING ENTRIES —";

                TextRenderer.DrawText(
                    g,
                    emptyText,
                    _font,
                    ClientRectangle,
                    Theme.MutedGraphite,
                    TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                return;
            }

            int padX = LogicalToDeviceUnits(14);
            int rightReserve = NeedsScrollbar
                ? padX + LogicalToDeviceUnits(LogicalScrollbarWidth + 4)
                : padX;

            const TextFormatFlags baseFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

            Size timeSample = TextRenderer.MeasureText(g, "00:00", _font, Size.Empty, baseFlags);
            Size arrowSize = TextRenderer.MeasureText(g, " -> ", _font, Size.Empty, baseFlags);
            int colGap = LogicalToDeviceUnits(10);
            int rowBgWidth = ClientSize.Width - (NeedsScrollbar ? LogicalToDeviceUnits(LogicalScrollbarWidth + 8) : 0);
            int selectBarW = Math.Max(2, LogicalToDeviceUnits(2));

            for (int i = 0; i < _rows.Count; i++)
            {
                DisplayRow row = _rows[i];
                int y = row.Top - _scrollOffset;

                if (y + row.Height < 0)
                {
                    continue;
                }
                if (y > ClientSize.Height)
                {
                    break;
                }

                if (row.IsDivider)
                {
                    var divRect = new Rectangle(padX, y, Math.Max(10, ClientSize.Width - padX - rightReserve), row.Height);
                    TextRenderer.DrawText(
                        g,
                        row.DividerText ?? string.Empty,
                        _dividerFont,
                        divRect,
                        Theme.MutedGraphite,
                        TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
                    continue;
                }

                if (row.Entry is not MoveRecord entry)
                {
                    continue;
                }

                bool isSelected = i == _selectedRowIndex;
                bool isHovered = i == _hoveredRowIndex && row.FileExists;
                var rowRect = new Rectangle(0, y, rowBgWidth, row.Height);

                if (isSelected || isHovered)
                {
                    g.FillRectangle(Theme.SurfaceBrush, rowRect);
                }

                if (isSelected)
                {
                    g.FillRectangle(Theme.InkBrush, new Rectangle(0, y, selectBarW, row.Height));
                }

                Font rowFont = row.FileExists ? _font : _strikeFont;
                Color primaryColor = row.FileExists ? Theme.PrimaryInk : Theme.MutedGraphite;

                string timeText = entry.Timestamp.ToString("HH:mm");
                string folderText = entry.FolderName.ToUpperInvariant() + "/";
                Size folderSize = TextRenderer.MeasureText(g, folderText, rowFont, Size.Empty, baseFlags);

                // Cap folder column width if a nested date path is very long so filename remains readable
                int maxFolderW = Math.Max(LogicalToDeviceUnits(80), (ClientSize.Width - padX - rightReserve) / 2);
                int folderDrawW = Math.Min(folderSize.Width + 2, maxFolderW);

                int timeX = padX;
                int folderX = ClientSize.Width - rightReserve - folderDrawW;
                int arrowX = folderX - arrowSize.Width;
                int fileX = timeX + timeSample.Width + colGap;
                int fileWidth = Math.Max(20, arrowX - fileX);

                // Timestamp (muted graphite)
                TextRenderer.DrawText(
                    g,
                    timeText,
                    rowFont,
                    new Rectangle(timeX, y, timeSample.Width + 2, row.Height),
                    Theme.MutedGraphite,
                    baseFlags);

                // Filename (primary ink or muted strikethrough if missing)
                TextRenderer.DrawText(
                    g,
                    entry.FileName,
                    rowFont,
                    new Rectangle(fileX, y, fileWidth, row.Height),
                    primaryColor,
                    baseFlags | TextFormatFlags.EndEllipsis);

                // Arrow (muted graphite)
                TextRenderer.DrawText(
                    g,
                    " -> ",
                    rowFont,
                    new Rectangle(arrowX, y, arrowSize.Width, row.Height),
                    Theme.MutedGraphite,
                    baseFlags);

                // Destination folder (primary ink or muted strikethrough if missing)
                TextRenderer.DrawText(
                    g,
                    folderText,
                    rowFont,
                    new Rectangle(folderX, y, folderDrawW, row.Height),
                    primaryColor,
                    baseFlags | TextFormatFlags.EndEllipsis);

                // Faint 1px #D4D0C8 hairline divider between adjacent entries within the same date group
                if (i + 1 < _rows.Count && !_rows[i + 1].IsDivider)
                {
                    int ruleY = y + row.Height - 1;
                    g.DrawLine(Theme.RulePen, padX, ruleY, ClientSize.Width - rightReserve, ruleY);
                }
            }

            if (NeedsScrollbar)
            {
                Rectangle track = GetScrollbarTrackRect();
                Rectangle thumb = GetScrollbarThumbRect(track);
                g.FillRectangle(Theme.SurfaceBrush, track);
                g.FillRectangle(Theme.InkBrush, thumb);
            }
        }

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _toolTip.Dispose();
            }
            base.Dispose(disposing);
        }
    }
}
