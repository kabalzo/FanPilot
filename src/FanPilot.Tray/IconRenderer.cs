using System.Drawing.Drawing2D;
using System.Drawing.Imaging;

namespace FanPilot.Tray;

/// <summary>Draws the live tray icon: a rounded badge with the reading in large digits.</summary>
internal static class IconRenderer
{
    private static readonly Lazy<FontFamily> Wide = new(() => Family("Bahnschrift SemiBold", "Segoe UI"));
    private static readonly Lazy<FontFamily> Narrow = new(() => Family("Bahnschrift SemiBold Condensed", "Bahnschrift SemiBold", "Segoe UI"));

    private static FontFamily Family(params string[] names)
    {
        foreach (var n in names)
        {
            try { return new FontFamily(n); } catch (ArgumentException) { /* not installed */ }
        }
        return FontFamily.GenericSansSerif;
    }

    /// <summary>Returns an HICON the caller must free with <see cref="Native.DestroyIcon"/>.</summary>
    public static IntPtr Render(string text, Color bg, Color fg, int size)
    {
        using var bmp = new Bitmap(size, size, PixelFormat.Format32bppArgb);
        using (var g = Graphics.FromImage(bmp))
        {
            g.SmoothingMode = SmoothingMode.AntiAlias;
            g.PixelOffsetMode = PixelOffsetMode.HighQuality;
            g.Clear(Color.Transparent);
            using (var badge = RoundRect(new RectangleF(0, 0, size, size), size * 0.24f))
            using (var b = new SolidBrush(bg))
                g.FillPath(b, badge);

            if (!string.IsNullOrEmpty(text))
            {
                var family = text.Length >= 3 ? Narrow.Value : Wide.Value;
                var style = family.IsStyleAvailable(FontStyle.Regular) ? FontStyle.Regular : FontStyle.Bold;
                if (family.Name == "Segoe UI") style = FontStyle.Bold;
                using var path = new GraphicsPath();
                path.AddString(text, family, (int)style, 100f, PointF.Empty, StringFormat.GenericTypographic);
                var r = path.GetBounds();
                if (r.Width > 0 && r.Height > 0)
                {
                    // Leave a clear margin inside the badge; let digits stretch a little taller than their natural shape for legibility.
                    float maxW = size * 0.78f, maxH = size * 0.58f;
                    float sy = maxH / r.Height;
                    float sx = Math.Min(maxW / r.Width, sy * 1.12f);
                    using var m = new Matrix();
                    m.Translate(size / 2f, size / 2f);
                    m.Scale(sx, sy);
                    m.Translate(-(r.X + r.Width / 2f), -(r.Y + r.Height / 2f));
                    path.Transform(m);
                    using var fb = new SolidBrush(fg);
                    g.FillPath(fb, path);
                }
            }
        }
        return bmp.GetHicon();
    }

    public static GraphicsPath RoundRect(RectangleF r, float radius)
    {
        var p = new GraphicsPath();
        float d = Math.Min(radius * 2, Math.Min(r.Width, r.Height));
        if (d <= 0) { p.AddRectangle(r); return p; }
        p.AddArc(r.X, r.Y, d, d, 180, 90);
        p.AddArc(r.Right - d, r.Y, d, d, 270, 90);
        p.AddArc(r.Right - d, r.Bottom - d, d, d, 0, 90);
        p.AddArc(r.X, r.Bottom - d, d, d, 90, 90);
        p.CloseFigure();
        return p;
    }
}
