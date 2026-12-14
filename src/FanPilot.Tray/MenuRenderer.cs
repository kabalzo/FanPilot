using System.Drawing.Drawing2D;

namespace FanPilot.Tray;

internal sealed class MenuColors(Palette p) : ProfessionalColorTable
{
    private Color Sel => p.Dark ? Palette.Mix(p.Surface, Color.White, 0.08) : Palette.Mix(p.Surface, Color.Black, 0.06);
    public override Color ToolStripDropDownBackground => p.Surface;
    public override Color MenuBorder => p.Border;
    public override Color MenuItemBorder => Sel;
    public override Color MenuItemSelected => Sel;
    public override Color MenuItemSelectedGradientBegin => Sel;
    public override Color MenuItemSelectedGradientEnd => Sel;
    public override Color MenuItemPressedGradientBegin => Sel;
    public override Color MenuItemPressedGradientEnd => Sel;
    public override Color ImageMarginGradientBegin => p.Surface;
    public override Color ImageMarginGradientMiddle => p.Surface;
    public override Color ImageMarginGradientEnd => p.Surface;
    public override Color SeparatorDark => p.Border;
    public override Color SeparatorLight => p.Surface;
    public override Color CheckBackground => p.Surface;
    public override Color CheckSelectedBackground => Sel;
    public override Color CheckPressedBackground => Sel;
}

/// <summary>Flat, rounded-selection menu that follows the FanPilot theme (Windows' own tray menus ignore dark mode).</summary>
internal sealed class MenuRenderer(Palette p) : ToolStripProfessionalRenderer(new MenuColors(p))
{
    protected override void OnRenderItemText(ToolStripItemTextRenderEventArgs e)
    {
        e.TextColor = !e.Item.Enabled ? p.Text3 : e.Item.Tag as string == "danger" ? p.Crit : e.Item.Tag as string == "header" ? p.Text3 : p.Text;
        base.OnRenderItemText(e);
    }

    protected override void OnRenderArrow(ToolStripArrowRenderEventArgs e)
    {
        e.ArrowColor = p.Text2;
        base.OnRenderArrow(e);
    }

    protected override void OnRenderMenuItemBackground(ToolStripItemRenderEventArgs e)
    {
        if (!e.Item.Selected || !e.Item.Enabled || e.Item.Tag as string == "header") return;
        var r = new RectangleF(4, 1, e.Item.Width - 8, e.Item.Height - 2);
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var path = IconRenderer.RoundRect(r, 5);
        using var b = new SolidBrush(new MenuColors(p).MenuItemSelected);
        e.Graphics.FillPath(b, path);
    }

    protected override void OnRenderItemCheck(ToolStripItemImageRenderEventArgs e)
    {
        var r = e.ImageRectangle;
        e.Graphics.SmoothingMode = SmoothingMode.AntiAlias;
        using var pen = new Pen(p.Accent, Math.Max(1.6f, r.Height / 9f)) { StartCap = LineCap.Round, EndCap = LineCap.Round, LineJoin = LineJoin.Round };
        float x = r.X + r.Width * 0.2f, y = r.Y + r.Height * 0.52f;
        e.Graphics.DrawLines(pen, [
            new PointF(x, y),
            new PointF(r.X + r.Width * 0.42f, r.Y + r.Height * 0.74f),
            new PointF(r.X + r.Width * 0.82f, r.Y + r.Height * 0.28f),
        ]);
    }

    protected override void OnRenderSeparator(ToolStripSeparatorRenderEventArgs e)
    {
        int y = e.Item.Height / 2;
        using var pen = new Pen(p.Border);
        e.Graphics.DrawLine(pen, 10, y, e.Item.Width - 10, y);
    }
}
