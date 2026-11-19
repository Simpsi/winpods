using Drawing = System.Drawing;
using Drawing2D = System.Drawing.Drawing2D;
using Forms = System.Windows.Forms;
using Media = System.Windows.Media;

namespace WinPods.App.Tray;

/// <summary>
/// Tray menu colors taken from the live design tokens (docs/DESIGN.md), so the WinForms menu matches the flyout in
/// light and dark. GDI+ menus are opaque: translucent tokens are pre-blended onto the menu background.
/// </summary>
internal sealed record TrayMenuPalette(
    Drawing.Color Background,
    Drawing.Color Text,
    Drawing.Color DisabledText,
    Drawing.Color Highlight,
    Drawing.Color Separator,
    Drawing.Color Border)
{
    /// <summary>Reads the current token colors (the theme manager swaps them in the application resources).</summary>
    public static TrayMenuPalette FromResources(System.Windows.ResourceDictionary? resources)
    {
        var background = Read(resources, "FlyoutBackgroundColor", Media.Color.FromRgb(0xE5, 0xE5, 0xEA));
        return new TrayMenuPalette(
            Background: ToDrawing(background),
            Text: Blend(Read(resources, "LabelColor", Media.Colors.Black), background),
            DisabledText: Blend(Read(resources, "SecondaryLabelColor", Media.Color.FromRgb(0x6E, 0x6E, 0x73)), background),
            Highlight: Blend(Read(resources, "HoverOverlayColor", Media.Color.FromArgb(0x0D, 0, 0, 0)), background),
            Separator: Blend(Read(resources, "SeparatorColor", Media.Color.FromArgb(0x4A, 0x3C, 0x3C, 0x43)), background),
            Border: Blend(Read(resources, "FlyoutBorderColor", Media.Color.FromArgb(0x1F, 0, 0, 0)), background));
    }

    private static Media.Color Read(System.Windows.ResourceDictionary? resources, string key, Media.Color fallback) =>
        resources?[key] is Media.Color color ? color : fallback;

    private static Drawing.Color ToDrawing(Media.Color color) => Drawing.Color.FromArgb(255, color.R, color.G, color.B);

    /// <summary>Source-over blend of <paramref name="over"/> onto an opaque <paramref name="under"/>.</summary>
    private static Drawing.Color Blend(Media.Color over, Media.Color under)
    {
        var a = over.A / 255.0;
        int Mix(byte top, byte bottom) => (int)Math.Round(top * a + bottom * (1 - a));
        return Drawing.Color.FromArgb(255, Mix(over.R, under.R), Mix(over.G, under.G), Mix(over.B, under.B));
    }
}

/// <summary>
/// Paints the tray <see cref="Forms.ContextMenuStrip"/> like a Windows 11 menu in WinPods' colors: flyout material
/// background, soft rounded highlight inset from the edges, hairline separators, no image margin. On Windows 11 the
/// dropdown also gets DWM rounded corners and border (see <see cref="TrayIcon"/>), so no border is painted here.
/// </summary>
internal sealed class TrayMenuRenderer : Forms.ToolStripProfessionalRenderer
{
    private const int RowInset = 4;    // logical px from the menu edge to the highlight pill
    private const int RowRadius = 4;
    private const int TextIndent = 2;  // extra logical px so labels sit ~12 px from the menu edge

    private readonly TrayMenuPalette _palette;
    private readonly bool _drawBorder;

    public TrayMenuRenderer(TrayMenuPalette palette, bool drawBorder)
        : base(new TrayMenuColorTable(palette))
    {
        _palette = palette;
        _drawBorder = drawBorder;
        RoundedEdges = false;
    }

    protected override void OnRenderToolStripBackground(Forms.ToolStripRenderEventArgs e)
    {
        using var brush = new Drawing.SolidBrush(_palette.Background);
        e.Graphics.FillRectangle(brush, e.AffectedBounds);
    }

    protected override void OnRenderToolStripBorder(Forms.ToolStripRenderEventArgs e)
    {
        if (!_drawBorder)
            return;

        using var pen = new Drawing.Pen(_palette.Border);
        e.Graphics.DrawRectangle(pen, 0, 0, e.ToolStrip.Width - 1, e.ToolStrip.Height - 1);
    }

    protected override void OnRenderImageMargin(Forms.ToolStripRenderEventArgs e)
    {
        // No image margin: the menu has no icons or checkmarks.
    }

    protected override void OnRenderMenuItemBackground(Forms.ToolStripItemRenderEventArgs e)
    {
        var item = e.Item;
        if (!item.Enabled || !(item.Selected || item.Pressed))
            return; // the strip background shows through

        var inset = Scale(RowInset, e.ToolStrip);
        var radius = Scale(RowRadius, e.ToolStrip);
        var bounds = new Drawing.Rectangle(inset, 1, item.Width - 2 * inset, item.Height - 2);
        if (bounds.Width <= 0 || bounds.Height <= 0)
            return;

        using var brush = new Drawing.SolidBrush(_palette.Highlight);
        var graphics = e.Graphics;
        var smoothing = graphics.SmoothingMode;
        graphics.SmoothingMode = Drawing2D.SmoothingMode.AntiAlias;
        using (var path = RoundedRectangle(bounds, radius))
            graphics.FillPath(brush, path);
        graphics.SmoothingMode = smoothing;
    }

    protected override void OnRenderItemText(Forms.ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = e.Item.Enabled ? _palette.Text : _palette.DisabledText;

        if (e.Item.IsOnDropDown)
        {
            // WinForms lays the label out in the unpadded row height; centre it in the full (taller) row instead.
            var text = e.TextRectangle;
            e.TextRectangle = new Drawing.Rectangle(text.X + Scale(TextIndent, e.ToolStrip), 0, text.Width, e.Item.Height);
            e.TextFormat |= Forms.TextFormatFlags.SingleLine | Forms.TextFormatFlags.VerticalCenter;
        }

        base.OnRenderItemText(e);
    }

    protected override void OnRenderSeparator(Forms.ToolStripSeparatorRenderEventArgs e)
    {
        var inset = Scale(RowInset, e.ToolStrip);
        var y = e.Item.Height / 2;
        using var pen = new Drawing.Pen(_palette.Separator);
        e.Graphics.DrawLine(pen, inset, y, e.Item.Width - inset - 1, y);
    }

    protected override void OnRenderArrow(Forms.ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = _palette.Text;
        base.OnRenderArrow(e);
    }

    private static int Scale(int logical, Forms.ToolStrip? strip) =>
        (int)Math.Round(logical * (strip?.DeviceDpi ?? 96) / 96.0);

    private static Drawing2D.GraphicsPath RoundedRectangle(Drawing.Rectangle bounds, int radius)
    {
        var path = new Drawing2D.GraphicsPath();
        var diameter = Math.Min(radius * 2, Math.Min(bounds.Width, bounds.Height));
        if (diameter <= 0)
        {
            path.AddRectangle(bounds);
            return path;
        }

        path.AddArc(bounds.Left, bounds.Top, diameter, diameter, 180, 90);
        path.AddArc(bounds.Right - diameter, bounds.Top, diameter, diameter, 270, 90);
        path.AddArc(bounds.Right - diameter, bounds.Bottom - diameter, diameter, diameter, 0, 90);
        path.AddArc(bounds.Left, bounds.Bottom - diameter, diameter, diameter, 90, 90);
        path.CloseFigure();
        return path;
    }

    /// <summary>Fallback colors for anything the overrides above do not paint (scroll buttons, borders).</summary>
    private sealed class TrayMenuColorTable : Forms.ProfessionalColorTable
    {
        private readonly TrayMenuPalette _palette;

        public TrayMenuColorTable(TrayMenuPalette palette)
        {
            _palette = palette;
            UseSystemColors = false;
        }

        public override Drawing.Color ToolStripDropDownBackground => _palette.Background;
        public override Drawing.Color MenuBorder => _palette.Border;
        public override Drawing.Color MenuItemBorder => _palette.Highlight;
        public override Drawing.Color MenuItemSelected => _palette.Highlight;
        public override Drawing.Color MenuItemSelectedGradientBegin => _palette.Highlight;
        public override Drawing.Color MenuItemSelectedGradientEnd => _palette.Highlight;
        public override Drawing.Color MenuItemPressedGradientBegin => _palette.Highlight;
        public override Drawing.Color MenuItemPressedGradientMiddle => _palette.Highlight;
        public override Drawing.Color MenuItemPressedGradientEnd => _palette.Highlight;
        public override Drawing.Color ImageMarginGradientBegin => _palette.Background;
        public override Drawing.Color ImageMarginGradientMiddle => _palette.Background;
        public override Drawing.Color ImageMarginGradientEnd => _palette.Background;
        public override Drawing.Color SeparatorDark => _palette.Separator;
        public override Drawing.Color SeparatorLight => _palette.Background;
    }
}
