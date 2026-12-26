using System.Drawing.Drawing2D;
using static FanPilot.Tray.Native;

namespace FanPilot.Tray;

/// <summary>
/// The panel a click on the tray icon opens: live temperatures, fans, load and status at a glance, with buttons
/// to the dashboard. It closes when it loses focus (a click anywhere else) or on Esc.
/// </summary>
internal sealed class FlyoutForm : Form
{
    /// <summary>"overview", "fans", "history" or "start-service".</summary>
    public event Action<string>? Action;
    /// <summary>When the panel last closed (a click on the tray icon closes it first: that click must not reopen it).</summary>
    public DateTime HiddenAt { get; private set; }

    private readonly List<(Rectangle Rect, string Action, string Text, bool Primary)> _buttons = new();
    private int _hot = -1, _pressed = -1;
    private Summary? _s;
    private Palette _p = Palette.For("dark", null);
    private string? _offline;
    private float _scale = 1f;
    private Font? _title, _body, _bold, _small;

    public FlyoutForm()
    {
        FormBorderStyle = FormBorderStyle.None;
        ShowInTaskbar = false;
        StartPosition = FormStartPosition.Manual;
        TopMost = true;
        AutoScaleMode = AutoScaleMode.None;
        SetStyle(ControlStyles.AllPaintingInWmPaint | ControlStyles.OptimizedDoubleBuffer | ControlStyles.UserPaint | ControlStyles.ResizeRedraw, true);
        Text = "FanPilot";
        KeyPreview = true;
    }

    protected override CreateParams CreateParams
    {
        get
        {
            var cp = base.CreateParams;
            cp.ExStyle |= 0x80 /* WS_EX_TOOLWINDOW */ | 0x8 /* WS_EX_TOPMOST */;
            cp.ClassStyle |= 0x20000; // CS_DROPSHADOW
            return cp;
        }
    }

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        SetDwm(Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUND);
        ApplyBorder();
    }

    private void ApplyBorder()
    {
        if (IsHandleCreated) SetDwm(Handle, DWMWA_BORDER_COLOR, ColorRef(_p.Border));
    }

    protected override void OnDeactivate(EventArgs e)
    {
        base.OnDeactivate(e);
        Hide();
    }

    /// <summary>Alt+F4: the panel is used again.</summary>
    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        base.OnFormClosing(e);
        if (e.CloseReason != CloseReason.UserClosing) return;
        e.Cancel = true;
        Hide();
    }

    protected override void OnVisibleChanged(EventArgs e)
    {
        base.OnVisibleChanged(e);
        if (!Visible) { HiddenAt = DateTime.UtcNow; _hot = _pressed = -1; }
    }

    protected override bool ProcessCmdKey(ref Message msg, Keys keyData)
    {
        if (keyData == Keys.Escape) { Hide(); return true; }
        return base.ProcessCmdKey(ref msg, keyData);
    }

    // ---------------------------------------------------------------- buttons
    private int HitButton(Point p) => _buttons.FindIndex(b => b.Rect.Contains(p));

    protected override void OnMouseMove(MouseEventArgs e)
    {
        base.OnMouseMove(e);
        int hot = HitButton(e.Location);
        if (hot != _hot) { _hot = hot; Cursor = hot >= 0 ? Cursors.Hand : Cursors.Default; Invalidate(); }
    }

    protected override void OnMouseLeave(EventArgs e)
    {
        base.OnMouseLeave(e);
        if (_hot >= 0 || _pressed >= 0) { _hot = _pressed = -1; Invalidate(); }
    }

    protected override void OnMouseDown(MouseEventArgs e)
    {
        base.OnMouseDown(e);
        if (e.Button == MouseButtons.Left) { _pressed = HitButton(e.Location); Invalidate(); }
    }

    protected override void OnMouseUp(MouseEventArgs e)
    {
        base.OnMouseUp(e);
        int i = HitButton(e.Location);
        bool fire = e.Button == MouseButtons.Left && i >= 0 && i == _pressed;
        _pressed = -1;
        Invalidate();
        if (fire) { var action = _buttons[i].Action; Hide(); Action?.Invoke(action); }
    }

    public void SetData(Summary? s, Palette p, string? offline)
    {
        bool themeChanged = p != _p;
        _s = s;
        _p = p;
        _offline = offline;
        if (themeChanged) ApplyBorder();
        if (Visible)
        {
            var size = Measure(Screen.FromRectangle(Bounds).WorkingArea);
            if (size != Size)
            {
                var r = Bounds;
                var wa = Screen.FromRectangle(r).WorkingArea;
                Bounds = new Rectangle(r.X, Math.Max(wa.Top, Math.Min(r.Bottom, wa.Bottom) - size.Height), size.Width, size.Height);
            }
            Invalidate();
        }
    }

    private void EnsureFonts()
    {
        float s = DeviceDpi / 96f;
        if (_title != null && Math.Abs(s - _scale) < 0.01f) return;
        _scale = s;
        _title?.Dispose(); _body?.Dispose(); _bold?.Dispose(); _small?.Dispose();
        _title = new Font("Segoe UI Semibold", 14.5f * s, GraphicsUnit.Pixel);
        _body = new Font("Segoe UI", 12.5f * s, GraphicsUnit.Pixel);
        _bold = new Font("Segoe UI Semibold", 12.5f * s, GraphicsUnit.Pixel);
        _small = new Font("Segoe UI", 11f * s, GraphicsUnit.Pixel);
    }

    private int S(float v) => (int)Math.Round(v * _scale);

    // ---------------------------------------------------------------- layout
    private const float Width96 = 316, Pad = 14, Row = 23, GroupGap = 10, GroupTitle = 20, BarW = 54, Footer = 48;

    private const int MaxAlerts = 5;
    /// <summary>The rows that fit on the screen, and how many don't.</summary>
    private List<GroupInfo> _groups = [];
    private int _more;

    private Size Measure(Rectangle workArea)
    {
        EnsureFonts();
        float h = Pad + 22 + 18; // title + status line
        if (_offline != null) h += 10 + 22 + 18;
        else if (_s is { Ready: true })
        {
            int alerts = _s.Alerts?.Count ?? 0;
            int lines = (_s.Safety?.Active == true ? 1 : 0) + Math.Min(alerts, MaxAlerts) + (alerts > MaxAlerts ? 1 : 0) + (_s.Job != null ? 1 : 0);
            if (lines > 0) h += 8 + lines * 21;
            float room = workArea.Height / _scale - 2 * 10 - h - 12 - Footer;
            var all = _s.Groups ?? [];
            _groups = Fit(all, room);
            _more = 0;
            if (_groups.Sum(g => g.Items.Count) < all.Sum(g => g.Items.Count))
            {
                _groups = Fit(all, room - Row);
                _more = all.Sum(g => g.Items.Count) - _groups.Sum(g => g.Items.Count);
                h += Row;
            }
            h += _groups.Sum(g => GroupGap + GroupTitle + g.Items.Count * Row);
        }
        else h += 10 + 22;
        h += 12 + Footer; // footer buttons
        return new Size(S(Width96), S(h));
    }

    private static List<GroupInfo> Fit(List<GroupInfo> groups, float room)
    {
        var fit = new List<GroupInfo>();
        foreach (var g in groups)
        {
            int rows = Math.Min(g.Items.Count, (int)((room - GroupGap - GroupTitle) / Row));
            if (rows <= 0) break;
            fit.Add(g with { Items = g.Items.GetRange(0, rows) });
            if (rows < g.Items.Count) break;
            room -= GroupGap + GroupTitle + rows * Row;
        }
        return fit;
    }

#if DEBUG
    /// <summary>Renders the flyout off-screen (self-test).</summary>
    public Bitmap Snapshot(Rectangle? workArea = null)
    {
        Size = Measure(workArea ?? Screen.PrimaryScreen!.WorkingArea);
        var bmp = new Bitmap(Width, Height);
        DrawToBitmap(bmp, new Rectangle(Point.Empty, Size));
        return bmp;
    }
#endif

    public void ShowNear(Rectangle? icon)
    {
        Point anchor;
        if (icon is { } r) anchor = new Point(r.Left + r.Width / 2, r.Top + r.Height / 2);
        else { GetCursorPos(out anchor); }
        var screen = Screen.FromPoint(anchor);
        var wa = screen.WorkingArea;
        var b = screen.Bounds;
        var size = Measure(wa);
        int gap = S(10);
        Point loc;
        if (wa.Bottom < b.Bottom) loc = new Point(anchor.X - size.Width / 2, wa.Bottom - size.Height - gap);
        else if (wa.Top > b.Top) loc = new Point(anchor.X - size.Width / 2, wa.Top + gap);
        else if (wa.Left > b.Left) loc = new Point(wa.Left + gap, anchor.Y - size.Height / 2);
        else if (wa.Right < b.Right) loc = new Point(wa.Right - size.Width - gap, anchor.Y - size.Height / 2);
        else loc = new Point(anchor.X - size.Width / 2, (icon?.Top ?? anchor.Y) - size.Height - gap); // auto-hide taskbar
        loc.X = Math.Clamp(loc.X, wa.Left + gap, Math.Max(wa.Left + gap, wa.Right - size.Width - gap));
        loc.Y = Math.Clamp(loc.Y, wa.Top + gap, Math.Max(wa.Top + gap, wa.Bottom - size.Height - gap));
        Bounds = new Rectangle(loc, size);
        if (!Visible) Show();
        SetWindowPos(Handle, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE);
        // Take focus so a click anywhere else closes the panel (the shell lets the icon's owner do this on click).
        SetForegroundWindow(Handle);
        Activate();
        Invalidate();
    }

    // ---------------------------------------------------------------- painting
    protected override void OnPaint(PaintEventArgs e)
    {
        EnsureFonts();
        var g = e.Graphics;
        g.Clear(_p.Surface);
        g.SmoothingMode = SmoothingMode.AntiAlias;
        int w = ClientSize.Width, pad = S(Pad);
        float y = pad;

        // header
        TextRenderer.DrawText(g, "FanPilot", _title, new Point(pad, (int)y), _p.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
        string right = _s?.Common?.Profile?.Name is { } pn ? pn : "";
        if (right.Length > 0)
        {
            int title = TextRenderer.MeasureText(g, "FanPilot", _title, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
            var rw = Math.Min(TextRenderer.MeasureText(g, right, _body, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width, w - pad * 2 - title - S(24));
            int px = w - pad - rw;
            // profile chip
            using (var path = IconRenderer.RoundRect(new RectangleF(px - S(8), y - S(1), rw + S(16), S(21)), S(10)))
            using (var br = new SolidBrush(_p.Surface2))
                g.FillPath(br, path);
            TextRenderer.DrawText(g, right, _body, new Rectangle(px, (int)y + S(2), rw, S(18)), _p.Text2, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        }
        y += S(22);
        TextRenderer.DrawText(g, StatusLine(), _small, new Rectangle(pad, (int)y, w - pad * 2, S(16)), _p.Text3, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
        y += S(18);

        if (_offline != null)
        {
            y += S(10);
            Dot(g, pad + S(4), y + S(10), _p.Crit);
            TextRenderer.DrawText(g, _offline, _bold, new Point(pad + S(14), (int)y + S(2)), _p.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            y += S(22);
            TextRenderer.DrawText(g, "Start it below, or right-click the icon for options.", _small, new Point(pad + S(14), (int)y), _p.Text2, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            y += S(18);
        }
        else if (_s is not { Ready: true })
        {
            y += S(10);
            TextRenderer.DrawText(g, _s?.Status ?? "Starting…", _body, new Point(pad, (int)y), _p.Text2, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
            y += S(22);
        }
        else
        {
            var notes = new List<(Color c, string text)>();
            if (_s.Safety?.Active == true) notes.Add((_p.Crit, "Safety override — " + (_s.Safety.Reason ?? "fans at 100%")));
            foreach (var a in (_s.Alerts ?? []).Take(MaxAlerts)) notes.Add((a.Level == "critical" ? _p.Crit : _p.Warn, $"{a.Name}: {a.Message}"));
            if (_s.Alerts?.Count > MaxAlerts) notes.Add((_p.Warn, $"{_s.Alerts.Count - MaxAlerts} more alerts"));
            if (_s.Job != null) notes.Add((_p.Accent, _s.Job));
            if (notes.Count > 0)
            {
                y += S(8);
                foreach (var (c, text) in notes)
                {
                    Dot(g, pad + S(4), y + S(9), c);
                    TextRenderer.DrawText(g, text, _body, new Rectangle(pad + S(14), (int)y, w - pad * 2 - S(14), S(20)), _p.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis);
                    y += S(21);
                }
            }

            // value column width across all groups
            int valW = S(60);
            foreach (var gr in _groups)
                foreach (var it in gr.Items)
                    valW = Math.Max(valW, TextRenderer.MeasureText(g, it.Text, _bold, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width);
            int barW = S(BarW), valX = w - pad - valW, barX = valX - S(10) - barW;

            foreach (var gr in _groups)
            {
                y += S(GroupGap);
                TextRenderer.DrawText(g, gr.Title.ToUpperInvariant(), _small, new Point(pad, (int)y + S(3)), _p.Text3, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                using (var pen = new Pen(_p.Border))
                {
                    int tw = TextRenderer.MeasureText(g, gr.Title.ToUpperInvariant(), _small, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                    g.DrawLine(pen, pad + tw + S(8), y + S(10), w - pad, y + S(10));
                }
                y += S(GroupTitle);
                foreach (var it in gr.Items)
                {
                    int rowTop = (int)y, rowH = S(Row), mid = rowTop + rowH / 2;
                    // sub-label: duty % for fans; "Hot" for hot temperatures (a word as well as red,
                    // for colour-blind readers). Cool and moderate show only as colour.
                    bool temp = it.Type == "Temperature";
                    string? sub = temp && it.Sev == 2 ? "Hot" : it.Sub;
                    int subW = 0;
                    if (sub != null)
                    {
                        subW = TextRenderer.MeasureText(g, sub, _small, Size.Empty, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix).Width;
                        int sx = barX - S(8) - subW;
                        if (temp && it.Sev == 2) { Dot(g, sx - S(7), mid, _p.TempHot); subW += S(10); }
                        TextRenderer.DrawText(g, sub, _small, new Point(sx, mid - S(7)), _p.Text2, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix);
                    }
                    TextRenderer.DrawText(g, it.Label, _body, new Rectangle(pad, rowTop, barX - pad - S(12) - subW, rowH), _p.Text, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.EndEllipsis | TextFormatFlags.VerticalCenter);
                    // bar
                    float bh = S(4);
                    using (var track = IconRenderer.RoundRect(new RectangleF(barX, mid - bh / 2, barW, bh), bh / 2))
                    using (var tb = new SolidBrush(_p.Track))
                        g.FillPath(tb, track);
                    if (it.Pct is double pct && pct > 0.5)
                    {
                        float fw = Math.Max(bh, (float)(barW * Math.Clamp(pct, 0, 100) / 100));
                        using var fill = IconRenderer.RoundRect(new RectangleF(barX, mid - bh / 2, fw, bh), bh / 2);
                        using var fb = new SolidBrush(temp ? _p.TempColor(it.Sev) : _p.Accent);
                        g.FillPath(fb, fill);
                    }
                    var valColor = temp && it.Sev >= 0 ? _p.TempColor(it.Sev) : _p.Text;
                    TextRenderer.DrawText(g, it.Text, _bold, new Rectangle(valX, rowTop, valW, rowH), valColor, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.Right | TextFormatFlags.VerticalCenter);
                    y += rowH;
                }
            }
            if (_more > 0)
            {
                TextRenderer.DrawText(g, $"{_more} more: open the dashboard", _small, new Rectangle(pad, (int)y, w - pad * 2, S(Row)), _p.Text3, TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.VerticalCenter);
                y += S(Row);
            }
        }

        // footer: buttons
        y += S(12);
        using (var pen = new Pen(_p.Border)) g.DrawLine(pen, 0, y, w, y);
        _buttons.Clear();
        int btnH = S(30), by = (int)y + (S(Footer) - btnH) / 2, gap = S(8);
        if (_offline != null)
        {
            _buttons.Add((new Rectangle(pad, by, w - pad * 2, btnH), "start-service", "Start the FanPilot service", true));
        }
        else
        {
            int primaryW = S(132), otherW = (w - pad * 2 - primaryW - gap * 2) / 2;
            _buttons.Add((new Rectangle(pad, by, primaryW, btnH), "overview", "Open dashboard", true));
            _buttons.Add((new Rectangle(pad + primaryW + gap, by, otherW, btnH), "fans", "Fans", false));
            _buttons.Add((new Rectangle(pad + primaryW + gap * 2 + otherW, by, otherW, btnH), "history", "History", false));
        }
        for (int i = 0; i < _buttons.Count; i++)
        {
            var (r, _, text, primary) = _buttons[i];
            Color bg = primary ? _p.Accent : _p.Surface2;
            if (i == _pressed) bg = Palette.Mix(bg, primary ? Color.Black : _p.Text, 0.18);
            else if (i == _hot) bg = Palette.Mix(bg, primary ? Color.White : _p.Text, 0.10);
            using (var path = IconRenderer.RoundRect(new RectangleF(r.X, r.Y, r.Width, r.Height), S(8)))
            using (var br = new SolidBrush(bg))
                g.FillPath(br, path);
            TextRenderer.DrawText(g, text, primary ? _bold : _body, r, primary ? Color.White : _p.Text,
                TextFormatFlags.NoPadding | TextFormatFlags.NoPrefix | TextFormatFlags.HorizontalCenter | TextFormatFlags.VerticalCenter | TextFormatFlags.EndEllipsis);
        }
    }

    private string StatusLine()
    {
        if (_offline != null) return "Not connected";
        var s = _s;
        if (s?.Common == null) return "Connecting…";
        var parts = new List<string>();
        if (!s.Common.ControlEnabled) parts.Add("Fan control paused");
        else parts.Add(s.Managed == 0 ? "All fans on BIOS control" : $"{s.Managed} fan{(s.Managed == 1 ? "" : "s")} managed");
        if (s.Common.KeepCool && s.Common.ControlEnabled) parts.Add("Keep Cool");
        if (s.BoostUntil is long until)
        {
            var left = DateTimeOffset.FromUnixTimeMilliseconds(until) - DateTimeOffset.UtcNow;
            if (left > TimeSpan.Zero) parts.Add($"Boost {Math.Ceiling(left.TotalMinutes):0} min");
        }
        if (s.Conflicts is { Count: > 0 } c) parts.Add("also running: " + string.Join(", ", c));
        return string.Join("  ·  ", parts);
    }

    private void Dot(Graphics g, float cx, float cy, Color c)
    {
        float r = S(3.5f);
        using var b = new SolidBrush(c);
        g.FillEllipse(b, cx - r, cy - r, r * 2, r * 2);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _title?.Dispose(); _body?.Dispose(); _bold?.Dispose(); _small?.Dispose(); }
        base.Dispose(disposing);
    }
}
