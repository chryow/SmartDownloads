using System.Drawing.Drawing2D;
using System.Globalization;

namespace SmartDownloads;

/// <summary>
/// Compact borderless Editorial E-Ink receipt ledger popup positioned above the Windows system tray.
/// </summary>
public sealed class DashboardForm : Form
{
    private const int LogicalWidth = 380;
    private const int LogicalHeight = 440;
    private const int HeaderHeight = 56;
    private const int ErrorBannerHeight = 24;
    private const int ActionBarHeight = 50;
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
    private readonly Font _ledgerFont;
    private readonly Font _ledgerStrikeFont;
    private readonly Font _dividerFont;
    private readonly Font _footerFont;

    private readonly EditorialButton _organizeButton;
    private readonly EditorialButton _pauseButton;
    private readonly ReceiptLedgerControl _ledgerControl;
    private readonly EditorialLinkButton _undoLink;
    private readonly EditorialLinkButton _editRulesLink;
    private readonly EditorialLinkButton _openFolderLink;
    private readonly ContextMenuStrip _rowContextMenu;
    private readonly ToolStripMenuItem _rowRevealItem;
    private readonly ToolStripMenuItem _rowUndoItem;
    private readonly ToolStripMenuItem _rowCopyPathItem;
    private readonly ToolTip _bannerToolTip = new();

    private MoveRecord? _contextMenuEntry;
    private Rectangle _errorBannerRect = Rectangle.Empty;
    private bool _isOrganizing;
    private bool _suppressDeactivateHide;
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
        _ledgerFont = Theme.CreateMonoFont(8.5f);
        _ledgerStrikeFont = Theme.CreateMonoFont(8.5f, FontStyle.Strikeout);
        _dividerFont = Theme.CreateMonoFont(7.25f);
        _footerFont = Theme.CreateMonoFont(7.25f);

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
        ClientSize = new Size(LogicalToDeviceUnits(LogicalWidth), LogicalToDeviceUnits(LogicalHeight));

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
        _rowCopyPathItem = CreateRowMenuItem("Copy Path", OnRowCopyPathClicked);
        _rowContextMenu.Items.AddRange(new ToolStripItem[]
        {
            _rowRevealItem,
            _rowUndoItem,
            _rowCopyPathItem
        });

        _ledgerControl = new ReceiptLedgerControl(_ledgerFont, _ledgerStrikeFont, _dividerFont);
        _ledgerControl.EntryClicked += (_, entry) =>
        {
            Hide();
            _revealEntryAction(entry);
        };
        _ledgerControl.EntryRightClicked += OnLedgerEntryRightClicked;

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

        Controls.Add(_organizeButton);
        Controls.Add(_pauseButton);
        Controls.Add(_ledgerControl);
        Controls.Add(_undoLink);
        Controls.Add(_editRulesLink);
        Controls.Add(_openFolderLink);

        _organizer.HistoryChanged += OnOrganizerChanged;
        _organizer.StateChanged += OnOrganizerChanged;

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
            Hide();
            return true;
        }

        if (keyData == (Keys.Control | Keys.Z))
        {
            if (_organizer.CanUndo)
            {
                OnUndoClicked(this, EventArgs.Empty);
            }
            return true;
        }

        return base.ProcessCmdKey(ref msg, keyData);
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
        LayoutChildControls();
        Invalidate();
    }

    private bool HasRulesError => !string.IsNullOrEmpty(_organizer.LastRulesError);

    private void LayoutChildControls()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;

        int headerH = LogicalToDeviceUnits(HeaderHeight);
        int bannerH = HasRulesError ? LogicalToDeviceUnits(ErrorBannerHeight) : 0;
        int actionH = LogicalToDeviceUnits(ActionBarHeight);
        int footerH = LogicalToDeviceUnits(FooterHeight);
        int padX = LogicalToDeviceUnits(14);
        int padY = LogicalToDeviceUnits(10);
        int gap = LogicalToDeviceUnits(10);

        int bannerTop = 1 + headerH + 1;
        _errorBannerRect = bannerH > 0
            ? new Rectangle(1, bannerTop, Math.Max(0, w - 2), bannerH)
            : Rectangle.Empty;

        // Action Bar buttons (inside 1px outer frame)
        int actionTop = bannerTop + (bannerH > 0 ? bannerH + 1 : 0);
        int btnHeight = actionH - (padY * 2);
        int usableActionW = Math.Max(40, w - 2 - (padX * 2) - gap);
        int leftBtnW = usableActionW / 2;
        int rightBtnW = usableActionW - leftBtnW;

        _organizeButton.SetBounds(1 + padX, actionTop + padY, leftBtnW, btnHeight);
        _pauseButton.SetBounds(1 + padX + leftBtnW + gap, actionTop + padY, rightBtnW, btnHeight);

        // Main Receipt Ledger body
        int ledgerTop = actionTop + actionH + 1;
        int footerTop = h - 1 - footerH;
        int ledgerHeight = Math.Max(40, footerTop - 1 - ledgerTop);
        _ledgerControl.SetBounds(1, ledgerTop, Math.Max(40, w - 2), ledgerHeight);

        // Footer action links
        Size undoSize = _undoLink.MeasurePreferredSize();
        Size rulesSize = _editRulesLink.MeasurePreferredSize();
        Size folderSize = _openFolderLink.MeasurePreferredSize();

        int linkY = footerTop + Math.Max(0, (footerH - undoSize.Height) / 2);
        int sepGap = LogicalToDeviceUnits(13);
        int cursorX = 1 + LogicalToDeviceUnits(12);

        _undoLink.SetBounds(cursorX, linkY, undoSize.Width, undoSize.Height);
        cursorX += undoSize.Width + sepGap;

        _editRulesLink.SetBounds(cursorX, linkY, rulesSize.Width, rulesSize.Height);
        cursorX += rulesSize.Width + sepGap;

        _openFolderLink.SetBounds(cursorX, linkY, folderSize.Width, folderSize.Height);
    }

    private void OnLedgerEntryRightClicked(object? sender, (MoveRecord Entry, bool Exists, Point ScreenLocation) args)
    {
        _contextMenuEntry = args.Entry;
        _rowRevealItem.Enabled = args.Exists;
        _rowUndoItem.Enabled = args.Exists;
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

        if (_organizer.UndoMove(_contextMenuEntry, out string message))
        {
            _notifyAction?.Invoke(message);
        }
        else if (!string.IsNullOrWhiteSpace(message))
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

        try
        {
            Clipboard.SetText(_contextMenuEntry.DestinationPath);
            _notifyAction?.Invoke("Copied file path to clipboard.");
        }
        catch (Exception ex)
        {
            _organizer.Log("ERROR", $"Clipboard copy failed: {ex.Message}");
        }
    }

    private async void OnOrganizeClicked(object? sender, EventArgs e)
    {
        if (_isOrganizing)
        {
            return;
        }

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

        // Optional vermilion rules.json warning banner
        int currentY = headerRuleY + 1;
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

        // Right-aligned printed status stamp: [ ● ACTIVE ] or [ ○ PAUSED ]
        bool paused = _organizer.IsPaused;
        string prefix = "[ ";
        string dot = paused ? "○" : "●";
        string suffix = paused ? " PAUSED ]" : " ACTIVE ]";

        Size prefixSize = TextRenderer.MeasureText(g, prefix, _stampFont, Size.Empty, flags);
        Size dotSize = TextRenderer.MeasureText(g, dot, _stampFont, Size.Empty, flags);
        Size suffixSize = TextRenderer.MeasureText(g, suffix, _stampFont, Size.Empty, flags);

        int totalW = prefixSize.Width + dotSize.Width + suffixSize.Width;
        int stampX = headerRect.Right - padX - totalW;
        int stampY = headerRect.Top + (headerRect.Height - suffixSize.Height) / 2;

        Color textColor = paused ? Theme.MutedGraphite : Theme.PrimaryInk;
        Color dotColor = paused ? Theme.MutedGraphite : Theme.StampAccent;

        TextRenderer.DrawText(g, prefix, _stampFont, new Point(stampX, stampY), textColor, flags);
        TextRenderer.DrawText(g, dot, _stampFont, new Point(stampX + prefixSize.Width, stampY), dotColor, flags);
        TextRenderer.DrawText(g, suffix, _stampFont, new Point(stampX + prefixSize.Width + dotSize.Width, stampY), textColor, flags);
    }

    private void PaintFooterSeparatorsAndCredit(Graphics g, Rectangle footerRect)
    {
        const TextFormatFlags flags = TextFormatFlags.NoPadding | TextFormatFlags.SingleLine;

        // Draw '·' separators centered between the three footer links
        DrawMidpointDot(g, _undoLink, _editRulesLink, footerRect, flags);
        DrawMidpointDot(g, _editRulesLink, _openFolderLink, footerRect, flags);

        // Draw right-aligned colophon credit
        Size creditSize = TextRenderer.MeasureText(g, Theme.ColophonCredit, _footerFont, Size.Empty, flags);
        int rightPad = LogicalToDeviceUnits(12);
        int creditX = footerRect.Right - rightPad - creditSize.Width;
        int creditY = footerRect.Top + (footerRect.Height - creditSize.Height) / 2;

        // Only draw credit if it doesn't collide with the leftmost action links
        if (creditX > _openFolderLink.Right + LogicalToDeviceUnits(6))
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
            _rowContextMenu.Dispose();
            _bannerToolTip.Dispose();
            _mastheadFont.Dispose();
            _subtitleFont.Dispose();
            _stampFont.Dispose();
            _buttonFont.Dispose();
            _ledgerFont.Dispose();
            _ledgerStrikeFont.Dispose();
            _dividerFont.Dispose();
            _footerFont.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Custom double-buffered scrollable receipt ledger control with date dividers,
    /// strikethrough rendering for moved/deleted files, flat editorial scrollbar,
    /// left-click to reveal, and right-click context menu support.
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
        private int _totalContentHeight;
        private int _scrollOffset;
        private int _hoveredRowIndex = -1;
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
            TabStop = false;

            SetStyle(
                ControlStyles.AllPaintingInWmPaint |
                ControlStyles.UserPaint |
                ControlStyles.OptimizedDoubleBuffer |
                ControlStyles.ResizeRedraw,
                true);
        }

        public void SetEntries(IReadOnlyList<MoveRecord> entries)
        {
            _rawEntries = entries;
            RebuildDisplayRows();
            ClampScroll();
            if (_hoveredRowIndex >= _rows.Count)
            {
                _hoveredRowIndex = -1;
            }
            Invalidate();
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

            for (int i = 0; i < _rawEntries.Count; i++)
            {
                MoveRecord entry = _rawEntries[i];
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
                if (idx >= 0 && !_rows[idx].IsDivider && _rows[idx].FileExists && _rows[idx].Entry is MoveRecord entry)
                {
                    EntryClicked?.Invoke(this, entry);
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
                        ? "Click to reveal in Explorer · Right-click for options"
                        : "File moved or deleted · Right-click to copy path";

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
                TextRenderer.DrawText(
                    g,
                    "— NO RECENT ENTRIES —",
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

                var rowRect = new Rectangle(0, y, rowBgWidth, row.Height);
                if (i == _hoveredRowIndex && row.FileExists)
                {
                    g.FillRectangle(Theme.SurfaceBrush, rowRect);
                }

                Font rowFont = row.FileExists ? _font : _strikeFont;
                Color primaryColor = row.FileExists ? Theme.PrimaryInk : Theme.MutedGraphite;

                string timeText = entry.Timestamp.ToString("HH:mm");
                string folderText = entry.FolderName.ToUpperInvariant() + "/";
                Size folderSize = TextRenderer.MeasureText(g, folderText, rowFont, Size.Empty, baseFlags);

                int timeX = padX;
                int folderX = ClientSize.Width - rightReserve - folderSize.Width;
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
                    new Rectangle(folderX, y, folderSize.Width + 2, row.Height),
                    primaryColor,
                    baseFlags);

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
