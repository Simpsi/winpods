using WinPods.App.Controls;
using WinPods.App.Native;
using WinPods.Core.Diagnostics;
using WinPods.Core.Models;
using Gdi = System.Drawing;
using Gdi2D = System.Drawing.Drawing2D;
using Media = System.Windows.Media;

namespace WinPods.App.Tray;

/// <summary>
/// Colors of the tray glyph. They follow the taskbar (<c>SystemUsesLightTheme</c>), which can differ from the app
/// theme, so they are not read from the live application resources. All colors are plain ARGB values: system colors
/// are copied, so switching between two High Contrast themes changes the palette (and re-renders the icon).
/// </summary>
/// <param name="Foreground">Glyph, bolt and the normal battery fill (the taskbar's foreground).</param>
/// <param name="Dimmed">Glyph while no device is connected.</param>
/// <param name="Track">Empty part of the battery bar (decoration: the fill's length carries the level).</param>
/// <param name="Low">Battery fill at or below <see cref="BatteryIndicator.LowThreshold"/> % (token <c>Red</c>).</param>
/// <param name="Charging">Battery fill while charging (token <c>Green</c>).</param>
internal sealed record TrayGlyphPalette(
    Gdi.Color Foreground,
    Gdi.Color Dimmed,
    Gdi.Color Track,
    Gdi.Color Low,
    Gdi.Color Charging)
{
    // The taskbar's own glyph colors: near-black on a light taskbar, white on a dark one (as before #17).
    private static readonly Gdi.Color LightTaskbarForeground = Gdi.Color.FromArgb(255, 0x1C, 0x1C, 0x1E);
    private static readonly Gdi.Color DarkTaskbarForeground = Gdi.Color.FromArgb(255, 0xFF, 0xFF, 0xFF);

    private const int DimmedAlpha = 140; // ~55 %: clearly "off", still findable
    private const int TrackAlpha = 89;   // 35 %: a visible empty part at 16 px that never competes with the fill

    private static (Gdi.Color Red, Gdi.Color Green)? _lightTokens;
    private static (Gdi.Color Red, Gdi.Color Green)? _darkTokens;

    /// <summary>The palette for the taskbar right now. UI thread only (reads token dictionaries on first use).</summary>
    public static TrayGlyphPalette ForTaskbar(bool highContrast, bool lightTaskbar)
    {
        if (highContrast)
        {
            // The High Contrast taskbar is painted in system colors: no tints, no alpha. GrayText is the system's
            // "inactive" color; Highlight marks low and charging like Tokens.HighContrast.xaml does, while the fill's
            // length and the bolt carry the meaning.
            var text = Gdi.Color.FromArgb(Gdi.SystemColors.WindowText.ToArgb());
            var gray = Gdi.Color.FromArgb(Gdi.SystemColors.GrayText.ToArgb());
            var highlight = Gdi.Color.FromArgb(Gdi.SystemColors.Highlight.ToArgb());
            return new TrayGlyphPalette(text, gray, gray, highlight, highlight);
        }

        var foreground = lightTaskbar ? LightTaskbarForeground : DarkTaskbarForeground;
        var (red, green) = StatusTokens(lightTaskbar);
        return new TrayGlyphPalette(
            Foreground: foreground,
            Dimmed: Gdi.Color.FromArgb(DimmedAlpha, foreground),
            Track: Gdi.Color.FromArgb(TrackAlpha, foreground),
            Low: red,
            Charging: green);
    }

    /// <summary>
    /// <c>RedColor</c> / <c>GreenColor</c> from the token dictionary that matches the taskbar (Tokens.Light.xaml on a
    /// light taskbar, Tokens.Dark.xaml on a dark one), read once; the documented values if it cannot be read.
    /// </summary>
    private static (Gdi.Color Red, Gdi.Color Green) StatusTokens(bool light)
    {
        var cached = light ? _lightTokens : _darkTokens;
        if (cached is { } tokens)
            return tokens;

        var red = light ? Media.Color.FromRgb(0xFF, 0x3B, 0x30) : Media.Color.FromRgb(0xFF, 0x45, 0x3A);
        var green = light ? Media.Color.FromRgb(0x34, 0xC7, 0x59) : Media.Color.FromRgb(0x30, 0xD1, 0x58);
        try
        {
            var dictionary = new System.Windows.ResourceDictionary
            {
                Source = new Uri($"pack://application:,,,/Theme/Tokens.{(light ? "Light" : "Dark")}.xaml", UriKind.Absolute),
            };
            if (dictionary["RedColor"] is Media.Color tokenRed)
                red = tokenRed;
            if (dictionary["GreenColor"] is Media.Color tokenGreen)
                green = tokenGreen;
        }
        catch (Exception ex)
        {
            Log.Warn($"Reading the tray icon's token colors failed, using defaults: {ex.Message}");
        }

        var result = (ToGdi(red), ToGdi(green));
        if (light)
            _lightTokens = result;
        else
            _darkTokens = result;
        return result;
    }

    private static Gdi.Color ToGdi(Media.Color color) => Gdi.Color.FromArgb(255, color.R, color.G, color.B);
}

/// <summary>
/// Everything the tray glyph shows. The icon is rendered again only when this changes: the battery in 5 % steps, a
/// charging, low or connection change, the size Windows asks for, or the colors.
/// </summary>
/// <param name="Size">Icon size in physical pixels (<see cref="Taskbar.NotificationIconSize"/>).</param>
/// <param name="Level">Battery level in 5 % steps (5–100 above 0 %), or null for no battery bar.</param>
/// <param name="Low">At or below <see cref="BatteryIndicator.LowThreshold"/> % (the real level, not the step) and not charging.</param>
internal readonly record struct TrayGlyph(
    int Size,
    TrayGlyphPalette Palette,
    bool Connected,
    int? Level,
    bool Charging,
    bool Low)
{
    private const int Step = 5;

    /// <param name="showBattery">"Show battery in tray icon" (General); off = the plain headset.</param>
    /// <param name="battery">The level worth showing (<c>DeviceText.PrimaryBattery</c>).</param>
    public static TrayGlyph Create(int size, TrayGlyphPalette palette, bool connected, bool showBattery, BatteryLevel battery)
    {
        if (!connected)
            return new TrayGlyph(size, palette, Connected: false, Level: null, Charging: false, Low: false);

        if (!showBattery || battery.Percent is not int raw)
            return new TrayGlyph(size, palette, Connected: true, Level: null, Charging: false, Low: false);

        var percent = Math.Clamp(raw, 0, 100);
        // Nearest step, but never 0 for a battery that still has charge (an empty bar would read as "dead").
        var level = percent == 0 ? 0 : Math.Max(Step, (int)Math.Round(percent / (double)Step, MidpointRounding.AwayFromZero) * Step);
        var low = percent <= BatteryIndicator.LowThreshold && !battery.IsCharging;
        return new TrayGlyph(size, palette, Connected: true, level, battery.IsCharging, low);
    }
}

/// <summary>
/// Draws the tray glyph at runtime, so the repo carries no binary .ico and the icon is crisp at every DPI: an over-ear
/// headset, drawn on a 16 px grid and scaled to the exact size Windows asks for (not a scaled 16 px bitmap).
/// <list type="bullet">
/// <item>Connected with a known level: a shorter headset above a capsule bar along the bottom edge, filled to the level
/// in the foreground color, <c>Red</c> when low, <c>Green</c> while charging (plus a bolt between the ear cups).</item>
/// <item>Level unknown or the battery turned off in Settings: the full-size headset.</item>
/// <item>Disconnected: the full-size headset, dimmed, without the bar.</item>
/// </list>
/// The bar is snapped to whole pixels, and a one-pixel gap separates the fill from the empty track, so the level reads
/// from the shape alone (High Contrast, color vision deficiencies).
/// </summary>
internal static class TrayIconRenderer
{
    private const float Grid = 16f;

    // Today's glyph on the 16 px grid, filling the icon.
    private static readonly Headset FullHeadset = new(
        Band: new Gdi.RectangleF(3f, 1.6f, 10f, 11.4f), BandWidth: 1.6f,
        LeftCup: new Gdi.RectangleF(1.2f, 7.4f, 4.2f, 7.4f), RightCup: new Gdi.RectangleF(10.6f, 7.4f, 4.2f, 7.4f),
        CupRadius: 1.9f);

    // Above the battery bar: shorter, with narrower cups so the bolt between them keeps a clear gap. The band ends on
    // the cups' centres, like the full glyph.
    private static readonly Headset CompactHeadset = new(
        Band: new Gdi.RectangleF(3.25f, 1.2f, 9.5f, 9.2f), BandWidth: 1.5f,
        LeftCup: new Gdi.RectangleF(1.5f, 5.8f, 3.5f, 6f), RightCup: new Gdi.RectangleF(11f, 5.8f, 3.5f, 6f),
        CupRadius: 1.6f);

    // Battery bar on the 16 px grid (snapped to pixels when drawn): 2 px tall at 16 px, 4 px at 32 px.
    private const float BarInset = 1.5f;
    private const float BarTop = 13f;
    private const float BarBottom = 15f;
    private const float BarGap = 0.75f;

    // Charging bolt between the ear cups (16 px grid): a slanted bolt in a 3.2 × 7.2 box.
    private static readonly Gdi.PointF[] Bolt =
    {
        new(8.48f, 3.6f), new(6.56f, 7.78f), new(7.84f, 7.78f), new(7.52f, 10.8f), new(9.44f, 6.62f), new(8.16f, 6.62f),
    };

    /// <summary>Renders <paramref name="glyph"/> into a new HICON owned by the returned handle.</summary>
    public static SafeIconHandle Render(TrayGlyph glyph)
    {
        var size = glyph.Size;
        var palette = glyph.Palette;

        using var bitmap = new Gdi.Bitmap(size, size, Gdi.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Gdi.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Gdi2D.SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = Gdi2D.PixelOffsetMode.HighQuality;
            graphics.Clear(Gdi.Color.Transparent);

            var scale = size / Grid;
            if (glyph.Level is int level)
            {
                DrawHeadset(graphics, CompactHeadset, palette.Foreground, scale);
                var fill = glyph.Charging ? palette.Charging : glyph.Low ? palette.Low : palette.Foreground;
                DrawBar(graphics, size, scale, level, fill, palette.Track);
                if (glyph.Charging)
                    DrawBolt(graphics, palette.Foreground, scale);
            }
            else
            {
                DrawHeadset(graphics, FullHeadset, glyph.Connected ? palette.Foreground : palette.Dimmed, scale);
            }
        }

        // Owned from the first instruction on: DestroyIcon runs when the handle is disposed.
        return new SafeIconHandle(bitmap.GetHicon());
    }

    private static void DrawHeadset(Gdi.Graphics graphics, Headset headset, Gdi.Color color, float scale)
    {
        using (var pen = new Gdi.Pen(color, headset.BandWidth * scale))
        {
            pen.StartCap = Gdi2D.LineCap.Round;
            pen.EndCap = Gdi2D.LineCap.Round;
            graphics.DrawArc(pen, Scale(headset.Band, scale), 180f, 180f);
        }

        using var brush = new Gdi.SolidBrush(color);
        FillRoundedRectangle(graphics, brush, Scale(headset.LeftCup, scale), headset.CupRadius * scale);
        FillRoundedRectangle(graphics, brush, Scale(headset.RightCup, scale), headset.CupRadius * scale);
    }

    /// <summary>
    /// Capsule bar along the bottom edge, in whole pixels so it stays crisp: the fill from the left (at least one pixel
    /// above 0 %), a gap of about a pixel, then the empty track.
    /// </summary>
    private static void DrawBar(Gdi.Graphics graphics, int size, float scale, int level, Gdi.Color fillColor, Gdi.Color trackColor)
    {
        var left = Snap(BarInset * scale);
        var right = size - left; // symmetric at every size
        var top = Snap(BarTop * scale);
        var bottom = Math.Max(top + 1, Snap(BarBottom * scale));
        var width = right - left;
        if (width <= 0)
            return;

        var fill = level <= 0 ? 0
            : level >= 100 ? width
            : Math.Clamp(Snap(width * level / 100f), 1, Math.Max(1, width - 1));
        var gap = fill > 0 ? Math.Max(1, Snap(BarGap * scale)) : 0;
        var trackLeft = left + fill + gap;

        if (fill > 0)
        {
            using var brush = new Gdi.SolidBrush(fillColor);
            FillBarSegment(graphics, brush, new Gdi.RectangleF(left, top, fill, bottom - top),
                roundLeft: true, roundRight: fill == width);
        }

        if (trackLeft < right)
        {
            using var brush = new Gdi.SolidBrush(trackColor);
            FillBarSegment(graphics, brush, new Gdi.RectangleF(trackLeft, top, right - trackLeft, bottom - top),
                roundLeft: fill == 0, roundRight: true);
        }
    }

    private static void DrawBolt(Gdi.Graphics graphics, Gdi.Color color, float scale)
    {
        var points = new Gdi.PointF[Bolt.Length];
        for (var i = 0; i < Bolt.Length; i++)
            points[i] = new Gdi.PointF(Bolt[i].X * scale, Bolt[i].Y * scale);

        using var brush = new Gdi.SolidBrush(color);
        graphics.FillPolygon(brush, points);
    }

    /// <summary>A bar piece with capsule ends where the bar ends and square ends at the gap.</summary>
    private static void FillBarSegment(Gdi.Graphics graphics, Gdi.Brush brush, Gdi.RectangleF rect, bool roundLeft, bool roundRight)
    {
        if (rect.Width <= 0 || rect.Height <= 0)
            return;

        var radius = Math.Min(rect.Height / 2f, roundLeft && roundRight ? rect.Width / 2f : rect.Width);
        if (!(roundLeft || roundRight) || radius <= 0)
        {
            graphics.FillRectangle(brush, rect);
            return;
        }

        var diameter = radius * 2f;
        using var path = new Gdi2D.GraphicsPath();
        if (roundLeft)
            path.AddArc(rect.Left, rect.Top, diameter, rect.Height, 90f, 180f); // bottom → left → top
        else
            path.AddLine(rect.Left, rect.Bottom, rect.Left, rect.Top);

        if (roundRight)
            path.AddArc(rect.Right - diameter, rect.Top, diameter, rect.Height, 270f, 180f); // top → right → bottom
        else
            path.AddLine(rect.Right, rect.Top, rect.Right, rect.Bottom);

        path.CloseFigure();
        graphics.FillPath(brush, path);
    }

    private static void FillRoundedRectangle(Gdi.Graphics graphics, Gdi.Brush brush, Gdi.RectangleF rect, float radius)
    {
        var diameter = radius * 2;
        using var path = new Gdi2D.GraphicsPath();
        path.AddArc(rect.Left, rect.Top, diameter, diameter, 180f, 90f);
        path.AddArc(rect.Right - diameter, rect.Top, diameter, diameter, 270f, 90f);
        path.AddArc(rect.Right - diameter, rect.Bottom - diameter, diameter, diameter, 0f, 90f);
        path.AddArc(rect.Left, rect.Bottom - diameter, diameter, diameter, 90f, 90f);
        path.CloseFigure();
        graphics.FillPath(brush, path);
    }

    private static Gdi.RectangleF Scale(Gdi.RectangleF rect, float scale) =>
        new(rect.X * scale, rect.Y * scale, rect.Width * scale, rect.Height * scale);

    private static int Snap(float value) => (int)MathF.Round(value, MidpointRounding.AwayFromZero);

    /// <summary>Headset geometry on the 16 px grid.</summary>
    private readonly record struct Headset(
        Gdi.RectangleF Band,
        float BandWidth,
        Gdi.RectangleF LeftCup,
        Gdi.RectangleF RightCup,
        float CupRadius);
}
