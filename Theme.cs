using System.Drawing.Drawing2D;
using System.Runtime.InteropServices;

namespace SmartDownloads;

/// <summary>
/// Strict Editorial E-Ink design system: Japanese stationery, printed receipts, and archival ledgers.
/// Zero gradients, zero neon colors, zero drop shadows, zero rounded controls.
/// </summary>
public static class Theme
{
    // Color Palette
    public static readonly Color PaperBackground = ColorTranslator.FromHtml("#F7F5F0");
    public static readonly Color SecondarySurface = ColorTranslator.FromHtml("#EFECE6");
    public static readonly Color PrimaryInk = ColorTranslator.FromHtml("#1A1A1A");
    public static readonly Color MutedGraphite = ColorTranslator.FromHtml("#6B6A65");
    public static readonly Color HairlineRule = ColorTranslator.FromHtml("#D4D0C8");
    public static readonly Color StampAccent = ColorTranslator.FromHtml("#B84A39");

    // Colophon text
    public const string ColophonCredit = "v1.0 // chryow";

    private static readonly string MonoFamilyName = ResolveFontFamily("Cascadia Mono", "Consolas", FontFamily.GenericMonospace.Name);
    private static readonly string SerifFamilyName = ResolveFontFamily("Georgia", FontFamily.GenericSerif.Name);

    public static Font CreateMastheadFont(float size = 11.5f)
        => new(SerifFamilyName, size, FontStyle.Bold, GraphicsUnit.Point);

    public static Font CreateMonoFont(float size = 8.5f, FontStyle style = FontStyle.Regular)
        => new(MonoFamilyName, size, style, GraphicsUnit.Point);

    public static Pen CreateDashedReceiptPen()
    {
        var pen = new Pen(HairlineRule, 1f)
        {
            DashStyle = DashStyle.Custom,
            DashPattern = new[] { 3f, 3f }
        };
        return pen;
    }

    private static string ResolveFontFamily(params string[] preferredNames)
    {
        var installed = new HashSet<string>(
            FontFamily.Families.Select(f => f.Name),
            StringComparer.OrdinalIgnoreCase);

        foreach (string name in preferredNames)
        {
            if (installed.Contains(name))
            {
                return name;
            }
        }

        return FontFamily.GenericMonospace.Name;
    }

    /// <summary>
    /// Generates a sharp, zero-dependency Editorial E-Ink system tray icon.
    /// Shows a vermilion stamp dot when active and muted graphite when paused.
    /// </summary>
    public static Icon CreateTrayIcon(bool isPaused)
    {
        using var bmp = new Bitmap(32, 32);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.None;
            g.Clear(Color.Transparent);

            // Crisp paper card with 2px solid ink border
            using var paperBrush = new SolidBrush(PaperBackground);
            using var inkPen = new Pen(PrimaryInk, 2f);
            using var inkBrush = new SolidBrush(PrimaryInk);
            using var ruleBrush = new SolidBrush(HairlineRule);

            g.FillRectangle(paperBrush, 2, 2, 28, 28);
            g.DrawRectangle(inkPen, 2, 2, 27, 27);

            // Top archival ledger header bar
            g.FillRectangle(inkBrush, 2, 2, 28, 6);

            // Downward filing arrow / ledger strokes
            g.FillRectangle(inkBrush, 15, 11, 2, 10);
            g.FillRectangle(inkBrush, 11, 17, 10, 2);
            g.FillRectangle(inkBrush, 13, 19, 6, 2);
            g.FillRectangle(inkBrush, 15, 21, 2, 2);

            // Base tray rule
            g.FillRectangle(ruleBrush, 7, 25, 18, 2);

            // Editorial status stamp in bottom-right corner
            Color stampColor = isPaused ? MutedGraphite : StampAccent;
            using var stampBrush = new SolidBrush(stampColor);
            g.FillRectangle(stampBrush, 21, 21, 6, 6);
        }

        IntPtr hIcon = bmp.GetHicon();
        try
        {
            using Icon temp = Icon.FromHandle(hIcon);
            return (Icon)temp.Clone();
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern bool DestroyIcon(IntPtr hIcon);
}

/// <summary>
/// Flat, sharp-cornered (0px radius) rectangular button with a 1px ink border
/// and high-contrast inverted ink hover/active state.
/// </summary>
public sealed class EditorialButton : Control
{
    private bool _isHovered;
    private bool _isPressed;

    public EditorialButton()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable |
            ControlStyles.StandardClick,
            true);

        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = Theme.PaperBackground;
        ForeColor = Theme.PrimaryInk;
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        _isPressed = false;
        Invalidate();
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left && Enabled)
        {
            _isPressed = true;
            Focus();
            Invalidate();
        }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        if (_isPressed)
        {
            _isPressed = false;
            Invalidate();
        }
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            _isPressed = true;
            Invalidate();
            OnClick(EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnKeyUp(KeyEventArgs e)
    {
        base.OnKeyUp(e);
        if (_isPressed)
        {
            _isPressed = false;
            Invalidate();
        }
    }

    protected override void OnGotFocus(EventArgs e)
    {
        base.OnGotFocus(e);
        Invalidate();
    }

    protected override void OnLostFocus(EventArgs e)
    {
        base.OnLostFocus(e);
        _isPressed = false;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnTextChanged(EventArgs e)
    {
        base.OnTextChanged(e);
        Invalidate();
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;

        bool inverted = Enabled && (_isHovered || _isPressed);

        Color bg = !Enabled
            ? Theme.SecondarySurface
            : inverted
                ? Theme.PrimaryInk
                : Theme.PaperBackground;

        Color fg = !Enabled
            ? Theme.MutedGraphite
            : inverted
                ? Theme.PaperBackground
                : Theme.PrimaryInk;

        Color border = !Enabled ? Theme.HairlineRule : Theme.PrimaryInk;

        using var bgBrush = new SolidBrush(bg);
        using var borderPen = new Pen(border, 1f);

        g.FillRectangle(bgBrush, ClientRectangle);
        g.DrawRectangle(borderPen, 0, 0, Width - 1, Height - 1);

        if (Focused && ShowFocusCues && Enabled)
        {
            using var focusPen = new Pen(inverted ? Theme.PaperBackground : Theme.MutedGraphite, 1f)
            {
                DashStyle = DashStyle.Dot
            };
            g.DrawRectangle(focusPen, 3, 3, Width - 7, Height - 7);
        }

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);
    }
}

/// <summary>
/// Minimal monospace text action link for the footer colophon.
/// </summary>
public sealed class EditorialLinkButton : Control
{
    private bool _isHovered;

    public bool UseAccentOnHover { get; set; }

    public EditorialLinkButton()
    {
        SetStyle(
            ControlStyles.AllPaintingInWmPaint |
            ControlStyles.UserPaint |
            ControlStyles.OptimizedDoubleBuffer |
            ControlStyles.ResizeRedraw |
            ControlStyles.Selectable |
            ControlStyles.StandardClick,
            true);

        Cursor = Cursors.Hand;
        TabStop = true;
        BackColor = Theme.SecondarySurface;
        ForeColor = Theme.PrimaryInk;
    }

    public Size MeasurePreferredSize()
    {
        Size textSize = TextRenderer.MeasureText(
            Text,
            Font,
            new Size(int.MaxValue, int.MaxValue),
            TextFormatFlags.NoPadding | TextFormatFlags.SingleLine);

        return new Size(textSize.Width + 2, textSize.Height + 4);
    }

    protected override void OnMouseEnter(EventArgs e)
    {
        base.OnMouseEnter(e);
        _isHovered = true;
        Invalidate();
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        _isHovered = false;
        Invalidate();
    }

    protected override void OnEnabledChanged(EventArgs e)
    {
        base.OnEnabledChanged(e);
        Cursor = Enabled ? Cursors.Hand : Cursors.Default;
        Invalidate();
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        base.OnKeyDown(e);
        if (Enabled && (e.KeyCode == Keys.Space || e.KeyCode == Keys.Enter))
        {
            OnClick(EventArgs.Empty);
            e.Handled = true;
        }
    }

    protected override void OnPaint(PaintEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;

        using var bgBrush = new SolidBrush(BackColor);
        g.FillRectangle(bgBrush, ClientRectangle);

        Color fg = !Enabled
            ? Theme.MutedGraphite
            : _isHovered && UseAccentOnHover
                ? Theme.StampAccent
                : Theme.PrimaryInk;

        TextRenderer.DrawText(
            g,
            Text,
            Font,
            ClientRectangle,
            fg,
            TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.SingleLine | TextFormatFlags.NoPadding);

        if (Enabled && (_isHovered || Focused))
        {
            using var linePen = new Pen(fg, 1f);
            int y = Height - 2;
            g.DrawLine(linePen, 1, y, Width - 2, y);
        }
    }
}

/// <summary>
/// Custom ToolStripProfessionalRenderer implementing the strict Editorial E-Ink palette:
/// #F7F5F0 paper background, 1px #1A1A1A border, inverted #1A1A1A hover highlight, zero gradients/shadows.
/// </summary>
public sealed class EditorialMenuRenderer : ToolStripProfessionalRenderer
{
    public EditorialMenuRenderer() : base(new EditorialColorTable())
    {
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(ToolStripRenderEventArgs e)
    {
        using var bgBrush = new SolidBrush(Theme.PaperBackground);
        e.Graphics.FillRectangle(bgBrush, e.AffectedBounds);
    }

    protected override void OnRenderImageMargin(ToolStripRenderEventArgs e)
    {
        using var bgBrush = new SolidBrush(Theme.PaperBackground);
        e.Graphics.FillRectangle(bgBrush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(ToolStripRenderEventArgs e)
    {
        using var borderPen = new Pen(Theme.PrimaryInk, 1f);
        var rect = new Rectangle(0, 0, e.AffectedBounds.Width - 1, e.AffectedBounds.Height - 1);
        e.Graphics.DrawRectangle(borderPen, rect);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        var rect = new Rectangle(1, 0, e.Item.Width - 2, e.Item.Height);
        Color fill = (e.Item.Selected && e.Item.Enabled)
            ? Theme.PrimaryInk
            : Theme.PaperBackground;

        using var brush = new SolidBrush(fill);
        e.Graphics.FillRectangle(brush, rect);
    }

    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled
            ? Theme.MutedGraphite
            : e.Item.Selected
                ? Theme.PaperBackground
                : Theme.PrimaryInk;

        base.OnRenderItemText(e);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        Graphics g = e.Graphics;
        g.SmoothingMode = SmoothingMode.None;

        bool inverted = e.Item.Selected && e.Item.Enabled;
        Color inkColor = !e.Item.Enabled
            ? Theme.MutedGraphite
            : inverted
                ? Theme.PaperBackground
                : Theme.PrimaryInk;

        Color fillColor = !e.Item.Enabled
            ? Theme.MutedGraphite
            : inverted
                ? Theme.PaperBackground
                : Theme.StampAccent;

        int boxSize = 10;
        int x = e.ImageRectangle.X + Math.Max(0, (e.ImageRectangle.Width - boxSize) / 2);
        int y = e.ImageRectangle.Y + Math.Max(0, (e.ImageRectangle.Height - boxSize) / 2);

        using var pen = new Pen(inkColor, 1f);
        using var brush = new SolidBrush(fillColor);
        g.DrawRectangle(pen, x, y, boxSize - 1, boxSize - 1);
        g.FillRectangle(brush, x + 2, y + 2, boxSize - 4, boxSize - 4);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(Theme.HairlineRule, 1f);
        e.Graphics.DrawLine(pen, 8, y, e.Item.Width - 9, y);
    }

    private sealed class EditorialColorTable : ProfessionalColorTable
    {
        public override Color ToolStripDropDownBackground => Theme.PaperBackground;
        public override Color ImageMarginGradientBegin => Theme.PaperBackground;
        public override Color ImageMarginGradientMiddle => Theme.PaperBackground;
        public override Color ImageMarginGradientEnd => Theme.PaperBackground;
        public override Color MenuBorder => Theme.PrimaryInk;
        public override Color MenuItemBorder => Theme.PrimaryInk;
        public override Color MenuItemSelected => Theme.PrimaryInk;
        public override Color MenuItemSelectedGradientBegin => Theme.PrimaryInk;
        public override Color MenuItemSelectedGradientEnd => Theme.PrimaryInk;
        public override Color MenuItemPressedGradientBegin => Theme.PrimaryInk;
        public override Color MenuItemPressedGradientEnd => Theme.PrimaryInk;
        public override Color SeparatorDark => Theme.HairlineRule;
        public override Color SeparatorLight => Theme.PaperBackground;
    }
}
