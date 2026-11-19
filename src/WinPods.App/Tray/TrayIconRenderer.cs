using WinPods.App.Native;
using Gdi = System.Drawing;
using Gdi2D = System.Drawing.Drawing2D;

namespace WinPods.App.Tray;

/// <summary>
/// Draws the tray glyph — a simple over-ear headset — at runtime, so the repo carries no binary .ico.
/// White on a dark taskbar, near-black on a light one; dimmed while no device is connected.
/// </summary>
internal static class TrayIconRenderer
{
    public static Gdi.Icon Render(bool lightTaskbar, bool connected)
    {
        var size = Math.Max(16, System.Windows.Forms.SystemInformation.SmallIconSize.Width);
        var alpha = connected ? 255 : 140;
        var color = lightTaskbar
            ? Gdi.Color.FromArgb(alpha, 0x1C, 0x1C, 0x1E)
            : Gdi.Color.FromArgb(alpha, 0xFF, 0xFF, 0xFF);

        using var bitmap = new Gdi.Bitmap(size, size, Gdi.Imaging.PixelFormat.Format32bppArgb);
        using (var graphics = Gdi.Graphics.FromImage(bitmap))
        {
            graphics.SmoothingMode = Gdi2D.SmoothingMode.AntiAlias;
            graphics.PixelOffsetMode = Gdi2D.PixelOffsetMode.HighQuality;
            graphics.Clear(Gdi.Color.Transparent);

            var s = size / 16f; // the glyph is designed on a 16 px grid

            using (var pen = new Gdi.Pen(color, 1.6f * s))
            {
                pen.StartCap = Gdi2D.LineCap.Round;
                pen.EndCap = Gdi2D.LineCap.Round;
                graphics.DrawArc(pen, 3f * s, 1.6f * s, 10f * s, 11.4f * s, 180f, 180f); // headband
            }

            using var brush = new Gdi.SolidBrush(color);
            FillRoundedRectangle(graphics, brush, new Gdi.RectangleF(1.2f * s, 7.4f * s, 4.2f * s, 7.4f * s), 1.9f * s);
            FillRoundedRectangle(graphics, brush, new Gdi.RectangleF(10.6f * s, 7.4f * s, 4.2f * s, 7.4f * s), 1.9f * s);
        }

        var handle = bitmap.GetHicon();
        try
        {
            // FromHandle does not own the HICON; Clone copies it into an Icon that does.
            using var borrowed = Gdi.Icon.FromHandle(handle);
            return (Gdi.Icon)borrowed.Clone();
        }
        finally
        {
            NativeMethods.DestroyIcon(handle);
        }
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
}
