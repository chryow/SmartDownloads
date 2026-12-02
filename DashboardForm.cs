using System.Drawing.Drawing2D;

namespace SmartDownloads;

/// <summary>
/// Compact borderless Editorial E-Ink receipt ledger popup positioned above the Windows system tray.
/// </summary>
public sealed class DashboardForm : Form
{
    private const int LogicalWidth = 380;
    private const int LogicalHeight = 440;
    private const int HeaderHeight = 56;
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
    private readonly Font _footerFont;

    private readonly EditorialButton _organizeButton;
    private readonly EditorialButton _pauseButton;
    private readonly ReceiptLedgerControl _ledgerControl;
    private readonly EditorialLinkButton _undoLink;
    private readonly EditorialLinkButton _editRulesLink;
    private readonly EditorialLinkButton _openFolderLink;

    private bool _isOrganizing;
    private bool _suppressDeactivateHide;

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

        _ledgerControl = new ReceiptLedgerControl(_ledgerFont);
        _ledgerControl.EntryClicked += (_, entry) =>
        {
            Hide();
            _revealEntryAction(entry);
        };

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

    /// <summary>
    /// Shows the dashboard anchored neatly above the bottom-right system tray area.
    /// </summary>
    public void ShowNearTray()
    {
        RefreshView();
        PositionNearTray();

        if (!Visible)
        {
            Show();
        }

        Activate();
        BringToFront();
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

    protected override void OnResize(EventArgs e)
    {
        base.OnResize(e);
        LayoutChildControls();
        Invalidate();
    }

    private void LayoutChildControls()
    {
        int w = ClientSize.Width;
        int h = ClientSize.Height;

        int headerH = LogicalToDeviceUnits(HeaderHeight);
        int actionH = LogicalToDeviceUnits(ActionBarHeight);
        int footerH = LogicalToDeviceUnits(FooterHeight);
        int padX = LogicalToDeviceUnits(14);
        int padY = LogicalToDeviceUnits(10);
        int gap = LogicalToDeviceUnits(10);

        // Action Bar buttons (inside 1px outer frame)
        int actionTop = 1 + headerH + 1;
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

        // 2. Action Bar bottom divider (dashed receipt-style hairline)
        int actionRuleY = headerRuleY + 1 + actionH;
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
            _mastheadFont.Dispose();
            _subtitleFont.Dispose();
            _stampFont.Dispose();
            _buttonFont.Dispose();
            _ledgerFont.Dispose();
            _footerFont.Dispose();
        }

        base.Dispose(disposing);
    }

    /// <summary>
    /// Custom double-buffered scrollable receipt ledger control with a flat editorial ink scrollbar.
    /// Renders tabular rows: "14:32  invoice_final.pdf  ->  DOCUMENTS/" separated by 1px hairline rules.
    /// Clicking any entry reveals the file in Windows Explorer.
    /// </summary>
    private sealed class ReceiptLedgerControl : Control
    {
        private const int LogicalRowHeight = 30;
        private const int LogicalScrollbarWidth = 5;

        private readonly Font _font;
        private readonly ToolTip _toolTip = new();

        private IReadOnlyList<MoveRecord> _entries = Array.Empty<MoveRecord>();
        private int _scrollOffset;
        private int _hoveredIndex = -1;
        private bool _draggingThumb;
        private int _dragStartY;
        private int _dragStartOffset;

        public event EventHandler<MoveRecord>? EntryClicked;

        public ReceiptLedgerControl(Font font)
        {
            _font = font;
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
            _entries = entries;
            ClampScroll();
            if (_hoveredIndex >= _entries.Count)
            {
                _hoveredIndex = -1;
            }
            Invalidate();
        }

        private int RowHeightPx => LogicalToDeviceUnits(LogicalRowHeight);
        private int TotalContentHeight => _entries.Count * RowHeightPx;
        private int MaxScrollOffset => Math.Max(0, TotalContentHeight - ClientSize.Height);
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
            ClampScroll();
        }

        protected override void OnMouseWheel(MouseEventArgs e)
        {
            base.OnMouseWheel(e);
            if (!NeedsScrollbar)
            {
                return;
            }

            int deltaRows = e.Delta > 0 ? -RowHeightPx : RowHeightPx;
            _scrollOffset += deltaRows;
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
            if (_hoveredIndex != -1)
            {
                _hoveredIndex = -1;
                _toolTip.Hide(this);
                Invalidate();
            }
        }

        protected override void OnMouseDown(MouseEventArgs e)
        {
            base.OnMouseDown(e);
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
                if (idx >= 0 && idx < _entries.Count)
                {
                    EntryClicked?.Invoke(this, _entries[idx]);
                }
            }
        }

        private int HitTestRow(Point location)
        {
            if (_entries.Count == 0 || !ClientRectangle.Contains(location) || IsOverScrollbar(location))
            {
                return -1;
            }

            int idx = (location.Y + _scrollOffset) / RowHeightPx;
            return (idx >= 0 && idx < _entries.Count) ? idx : -1;
        }

        private void UpdateHoveredIndex(Point location)
        {
            int newIndex = HitTestRow(location);
            Cursor = newIndex >= 0 ? Cursors.Hand : Cursors.Default;

            if (newIndex != _hoveredIndex)
            {
                _hoveredIndex = newIndex;
                if (_hoveredIndex >= 0)
                {
                    MoveRecord entry = _entries[_hoveredIndex];
                    _toolTip.SetToolTip(
                        this,
                        $"{entry.Timestamp:HH:mm:ss}  {entry.FileName} -> {entry.FolderName}/\nClick to reveal in Explorer");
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
            int contentH = Math.Max(1, TotalContentHeight);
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

            if (_entries.Count == 0)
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

            int rowH = RowHeightPx;
            int firstVisible = Math.Max(0, _scrollOffset / rowH);
            int lastVisible = Math.Min(_entries.Count - 1, (_scrollOffset + ClientSize.Height) / rowH + 1);

            const TextFormatFlags baseFlags = TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding;

            Size timeSample = TextRenderer.MeasureText(g, "00:00", _font, Size.Empty, baseFlags);
            Size arrowSize = TextRenderer.MeasureText(g, " -> ", _font, Size.Empty, baseFlags);
            int colGap = LogicalToDeviceUnits(10);

            for (int i = firstVisible; i <= lastVisible; i++)
            {
                MoveRecord entry = _entries[i];
                int y = (i * rowH) - _scrollOffset;
                var rowRect = new Rectangle(0, y, ClientSize.Width - (NeedsScrollbar ? LogicalToDeviceUnits(LogicalScrollbarWidth + 8) : 0), rowH);

                if (i == _hoveredIndex)
                {
                    g.FillRectangle(Theme.SurfaceBrush, rowRect);
                }

                string timeText = entry.Timestamp.ToString("HH:mm");
                string folderText = entry.FolderName.ToUpperInvariant() + "/";
                Size folderSize = TextRenderer.MeasureText(g, folderText, _font, Size.Empty, baseFlags);

                int timeX = padX;
                int folderX = ClientSize.Width - rightReserve - folderSize.Width;
                int arrowX = folderX - arrowSize.Width;
                int fileX = timeX + timeSample.Width + colGap;
                int fileWidth = Math.Max(20, arrowX - fileX);

                // Timestamp (muted graphite)
                TextRenderer.DrawText(
                    g,
                    timeText,
                    _font,
                    new Rectangle(timeX, y, timeSample.Width + 2, rowH),
                    Theme.MutedGraphite,
                    baseFlags);

                // Filename (primary ink, crisp ellipsis if long)
                TextRenderer.DrawText(
                    g,
                    entry.FileName,
                    _font,
                    new Rectangle(fileX, y, fileWidth, rowH),
                    Theme.PrimaryInk,
                    baseFlags | TextFormatFlags.EndEllipsis);

                // Arrow (muted graphite)
                TextRenderer.DrawText(
                    g,
                    " -> ",
                    _font,
                    new Rectangle(arrowX, y, arrowSize.Width, rowH),
                    Theme.MutedGraphite,
                    baseFlags);

                // Destination folder (primary ink, uppercase + trailing slash)
                TextRenderer.DrawText(
                    g,
                    folderText,
                    _font,
                    new Rectangle(folderX, y, folderSize.Width + 2, rowH),
                    Theme.PrimaryInk,
                    baseFlags);

                // Faint 1px #D4D0C8 hairline divider between entries
                if (i < _entries.Count - 1)
                {
                    int ruleY = y + rowH - 1;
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
