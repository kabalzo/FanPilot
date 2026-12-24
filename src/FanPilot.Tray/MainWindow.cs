using System.Diagnostics;
using System.Text.Json;
using Microsoft.Web.WebView2.Core;
using Microsoft.Web.WebView2.WinForms;
using static FanPilot.Tray.Native;

namespace FanPilot.Tray;

/// <summary>
/// The dashboard window. Hosts the web UI served by the service in WebView2.
/// It is created on demand and disposed when closed, so the browser engine only uses memory while you look at it.
/// </summary>
internal sealed class MainWindow : Form
{
    private readonly TrayContext _app;
    private readonly AppSettings _settings;
    private readonly WebView2 _web;
    private string _layout = "normal";
    private Rectangle _restore;
    private bool _restoreMax;
    private string _pageBeforeCompact = "#/overview";
    private bool _offlineShown;
    private bool _dark = true;
    private readonly System.Windows.Forms.Timer _retry = new() { Interval = 3000 };
    private string? _pendingLayout;
    private string _startHash;

    public MainWindow(TrayContext app, AppSettings settings, string? page, string? layout)
    {
        _app = app;
        _settings = settings;
        _startHash = "#/" + (page ?? settings.Page ?? "overview");
        _pendingLayout = layout;

        Text = "FanPilot";
        Icon = app.AppIcon;
        StartPosition = FormStartPosition.Manual;
        KeyPreview = true;
        AutoScaleMode = AutoScaleMode.Dpi;
        MinimumSize = new Size(340, 320);
        _dark = Palette.For(app.ThemeName, null).Dark;
        BackColor = _dark ? Palette.Hex(0x0e0f12) : Palette.Hex(0xf3f4f6);

        var wa = Screen.PrimaryScreen!.WorkingArea;
        var saved = settings.Bounds;
        if (saved is { } r && Screen.AllScreens.Any(s => s.WorkingArea.IntersectsWith(r)) && r.Width >= 340 && r.Height >= 320)
            Bounds = r;
        else
        {
            var size = new Size(Math.Min(1440, wa.Width - 80), Math.Min(900, wa.Height - 60));
            Bounds = new Rectangle(wa.Left + (wa.Width - size.Width) / 2, wa.Top + (wa.Height - size.Height) / 2, size.Width, size.Height);
        }
        if (settings.Maximized && layout == null) WindowState = FormWindowState.Maximized;

        _web = new WebView2 { Dock = DockStyle.Fill, DefaultBackgroundColor = BackColor };
        Controls.Add(_web);
        _retry.Tick += async (_, _) => { if (_offlineShown && await _app.Client.PingAsync()) Navigate(); };
        Load += async (_, _) => await InitAsync();
    }

    /// <summary>Show without taking focus (used by the self-test).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool NoActivate { get; init; }

    /// <summary>Save window state on close (off for the self-test).</summary>
    [System.ComponentModel.DesignerSerializationVisibility(System.ComponentModel.DesignerSerializationVisibility.Hidden)]
    public bool Persist { get; init; } = true;
    protected override bool ShowWithoutActivation => NoActivate;

    protected override void OnHandleCreated(EventArgs e)
    {
        base.OnHandleCreated(e);
        ApplyCaption();
    }

    private void ApplyCaption()
    {
        if (!IsHandleCreated) return;
        SetDwm(Handle, DWMWA_USE_IMMERSIVE_DARK_MODE, _dark ? 1 : 0);
        SetDwm(Handle, DWMWA_CAPTION_COLOR, ColorRef(BackColor));
        SetDwm(Handle, DWMWA_BORDER_COLOR, ColorRef(_dark ? Palette.Hex(0x23262d) : Palette.Hex(0xdfe2e7)));
    }

    private async Task InitAsync()
    {
        try
        {
            var dataDir = Path.Combine(AppSettings.Dir, "WebView2");
            var env = await CoreWebView2Environment.CreateAsync(null, dataDir);
            await _web.EnsureCoreWebView2Async(env);
        }
        catch (WebView2RuntimeNotFoundException)
        {
            _app.Notify("FanPilot", "The Microsoft Edge WebView2 Runtime is missing, so the dashboard opens in your browser instead.", 1);
            _app.OpenInBrowser(_startHash);
            Close();
            return;
        }
        catch (Exception ex)
        {
            _app.Notify("FanPilot", "Could not start the dashboard window: " + ex.Message, 1);
            _app.OpenInBrowser(_startHash);
            Close();
            return;
        }

        var core = _web.CoreWebView2;
        var s = core.Settings;
        s.IsStatusBarEnabled = false;
        s.IsZoomControlEnabled = true;
        s.IsGeneralAutofillEnabled = false;
        s.IsPasswordAutosaveEnabled = false;
        s.IsSwipeNavigationEnabled = false;
#if !DEBUG
        s.AreDevToolsEnabled = false;
#endif
        // Only show the browser's right-click menu where it helps (text fields and selected text).
        core.ContextMenuRequested += (_, e) =>
        {
            if (!e.ContextMenuTarget.IsEditable && !e.ContextMenuTarget.HasSelection) e.Handled = true;
        };
        core.NewWindowRequested += (_, e) => { e.Handled = true; OpenExternal(e.Uri); };
        core.NavigationStarting += (_, e) =>
        {
            if (e.Uri.StartsWith("data:", StringComparison.Ordinal) || e.Uri == "about:blank") return;
            if (!IsAppUrl(e.Uri)) { e.Cancel = true; OpenExternal(e.Uri); }
        };
        core.NavigationCompleted += (_, e) =>
        {
            if (!IsAppUrl(core.Source)) return;
            if (!e.IsSuccess) ShowOffline();
            else
            {
                _offlineShown = false;
                _retry.Stop();
                PostLayout();
                if (_pendingLayout != null) { var l = _pendingLayout; _pendingLayout = null; ApplyLayout(l); }
            }
        };
        core.WebMessageReceived += OnMessage;
        core.DocumentTitleChanged += (_, _) => { /* keep "FanPilot" */ };
        Navigate();
    }

    private bool IsAppUrl(string uri) =>
        Uri.TryCreate(uri, UriKind.Absolute, out var u) && u.Scheme == "http" &&
        u.Host == _app.Client.BaseUri.Host && u.Port == _app.Client.BaseUri.Port;

    private async void Navigate()
    {
        if (_web.CoreWebView2 == null) return;
        _app.Client.Rediscover();
        if (!await _app.Client.PingAsync()) { if (!_offlineShown) ShowOffline(); return; }
        _web.CoreWebView2?.Navigate(new Uri(_app.Client.BaseUri, _startHash).ToString());
    }

    public void NavigatePage(string page)
    {
        _startHash = "#/" + page.TrimStart('#', '/');
        if (_web.CoreWebView2 == null || _offlineShown) return;
        var hash = JsonSerializer.Serialize(_startHash);
        _ = _web.CoreWebView2.ExecuteScriptAsync($"location.hash = {hash};");
    }

    private void ShowOffline()
    {
        if (_web.CoreWebView2 == null) return;
        _offlineShown = true;
        _retry.Start();
        string bg = _dark ? "#0e0f12" : "#f3f4f6", fg = _dark ? "#eceef2" : "#191919", fg2 = _dark ? "#a3a9b4" : "#5d636d", card = _dark ? "#16181d" : "#ffffff";
        var html = $$"""
            <!DOCTYPE html><html><head><meta charset="utf-8"><style>
            body{margin:0;height:100vh;display:grid;place-items:center;background:{{bg}};color:{{fg}};font:14px/1.5 "Segoe UI",system-ui,sans-serif}
            .c{background:{{card}};border-radius:16px;padding:28px 32px;max-width:440px;text-align:center;box-shadow:0 10px 40px rgba(0,0,0,.25)}
            h1{font:600 19px "Segoe UI";margin:10px 0 6px} p{color:{{fg2}};margin:0 0 18px}
            button{font:inherit;border:0;border-radius:8px;padding:8px 16px;margin:0 4px;cursor:pointer;background:#3b82f6;color:#fff}
            button.s{background:transparent;color:{{fg}};border:1px solid rgba(128,128,128,.35)}
            .spin{width:34px;height:34px;border-radius:50%;border:3px solid rgba(59,130,246,.25);border-top-color:#3b82f6;margin:auto;animation:r 1s linear infinite}
            @keyframes r{to{transform:rotate(360deg)} }</style></head><body><div class="c">
            <div class="spin"></div><h1>Waiting for the FanPilot service</h1>
            <p>The background service is not answering yet. If it just started, this takes a few seconds while it opens your hardware.</p>
            <button onclick="chrome.webview.postMessage({cmd:'startService'})">Start service</button>
            <button class="s" onclick="chrome.webview.postMessage({cmd:'retry'})">Retry</button>
            </div></body></html>
            """;
        _web.CoreWebView2.NavigateToString(html);
    }

    private void OnMessage(object? sender, CoreWebView2WebMessageReceivedEventArgs e)
    {
        try
        {
            using var doc = JsonDocument.Parse(e.WebMessageAsJson);
            var root = doc.RootElement;
            var cmd = root.TryGetProperty("cmd", out var c) ? c.GetString() : null;
            var value = root.TryGetProperty("value", out var v) ? v : default;
            switch (cmd)
            {
                case "layout" when value.ValueKind == JsonValueKind.String:
                    ApplyLayout(value.GetString()!);
                    break;
                case "topmost" when value.ValueKind is JsonValueKind.True or JsonValueKind.False:
                    TopMost = value.GetBoolean();
                    PostLayout();
                    break;
                case "openExternal" when value.ValueKind == JsonValueKind.String:
                    OpenExternal(value.GetString()!);
                    break;
                case "startService":
                    _app.StartService();
                    break;
                case "installUpdate":
                    _ = _app.InstallUpdateAsync();
                    break;
                case "retry":
                    Navigate();
                    break;
                case "theme" when value.ValueKind == JsonValueKind.Object:
                    _dark = value.TryGetProperty("dark", out var d) && d.GetBoolean();
                    BackColor = _dark ? Palette.Hex(0x0e0f12) : Palette.Hex(0xf3f4f6);
                    _web.DefaultBackgroundColor = BackColor;
                    ApplyCaption();
                    _app.OnThemeChanged();
                    break;
            }
        }
        catch { /* ignore malformed messages */ }
    }

    private static void OpenExternal(string url)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out var u) || (u.Scheme != "http" && u.Scheme != "https")) return;
        try { Process.Start(new ProcessStartInfo(u.ToString()) { UseShellExecute = true }); } catch { /* no browser */ }
    }

    private void PostLayout()
    {
        try
        {
            _web.CoreWebView2?.PostWebMessageAsJson(JsonSerializer.Serialize(new { type = "layout", value = _layout, topmost = TopMost }));
        }
        catch { /* not ready */ }
    }

    // ---------------------------------------------------------------- layouts

    private bool IsSpecial => _layout is "full" or "compact";

    private void RememberRestore()
    {
        if (IsSpecial) return;
        _restoreMax = WindowState == FormWindowState.Maximized;
        _restore = WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
    }

    /// <summary>
    /// full | max | center | left | right | top | bottom | tl | tr | bl | br | compact | restore
    /// </summary>
    public void ApplyLayout(string name)
    {
        if (!Visible) Show();
        if (WindowState == FormWindowState.Minimized) WindowState = FormWindowState.Normal;
        if (name == "full" && _layout == "full") name = "restore";
        if (name == "compact" && _layout == "compact") name = "restore";

        var screen = Screen.FromControl(this);
        var wa = screen.WorkingArea;
        string previous = _layout;
        RememberRestore();

        // leave special modes
        if (previous == "compact" && name != "compact")
        {
            TopMost = false;
            NavigatePage(_pageBeforeCompact.TrimStart('#', '/'));
        }
        if (FormBorderStyle != FormBorderStyle.Sizable) FormBorderStyle = FormBorderStyle.Sizable;

        switch (name)
        {
            case "full":
                WindowState = FormWindowState.Normal;
                FormBorderStyle = FormBorderStyle.None;
                Bounds = screen.Bounds;
                break;
            case "max":
                WindowState = FormWindowState.Maximized;
                break;
            case "restore":
                WindowState = FormWindowState.Normal;
                if (!_restore.IsEmpty) Bounds = _restore;
                if (_restoreMax) WindowState = FormWindowState.Maximized;
                name = _restoreMax ? "max" : "normal";
                break;
            case "compact":
                _pageBeforeCompact = CurrentHash();
                WindowState = FormWindowState.Normal;
                var cs = new Size(Scale(380), Scale(600));
                Snap(new Rectangle(wa.Right - cs.Width - Scale(12), wa.Bottom - cs.Height - Scale(12), cs.Width, cs.Height));
                TopMost = true;
                NavigatePage("compact");
                break;
            default:
                var target = name switch
                {
                    "left" => new Rectangle(wa.Left, wa.Top, wa.Width / 2, wa.Height),
                    "right" => new Rectangle(wa.Left + wa.Width / 2, wa.Top, wa.Width - wa.Width / 2, wa.Height),
                    "top" => new Rectangle(wa.Left, wa.Top, wa.Width, wa.Height / 2),
                    "bottom" => new Rectangle(wa.Left, wa.Top + wa.Height / 2, wa.Width, wa.Height - wa.Height / 2),
                    "tl" => new Rectangle(wa.Left, wa.Top, wa.Width / 2, wa.Height / 2),
                    "tr" => new Rectangle(wa.Left + wa.Width / 2, wa.Top, wa.Width - wa.Width / 2, wa.Height / 2),
                    "bl" => new Rectangle(wa.Left, wa.Top + wa.Height / 2, wa.Width / 2, wa.Height - wa.Height / 2),
                    "br" => new Rectangle(wa.Left + wa.Width / 2, wa.Top + wa.Height / 2, wa.Width - wa.Width / 2, wa.Height - wa.Height / 2),
                    _ => CenterRect(wa),
                };
                WindowState = FormWindowState.Normal;
                Snap(target);
                if (name is not ("left" or "right" or "top" or "bottom" or "tl" or "tr" or "bl" or "br")) name = "center";
                break;
        }
        _layout = name;
        Activate();
        PostLayout();
    }

    private Rectangle CenterRect(Rectangle wa)
    {
        var size = new Size((int)(wa.Width * 0.72), (int)(wa.Height * 0.8));
        return new Rectangle(wa.Left + (wa.Width - size.Width) / 2, wa.Top + (wa.Height - size.Height) / 2, size.Width, size.Height);
    }

    /// <summary>Places the visible frame exactly on <paramref name="r"/> (compensating for invisible resize borders).</summary>
    private void Snap(Rectangle r)
    {
        Bounds = r;
        var b = InvisibleBorder(Handle);
        if (b != Padding.Empty)
            Bounds = new Rectangle(r.X - b.Left, r.Y - b.Top, r.Width + b.Left + b.Right, r.Height + b.Top + b.Bottom);
    }

    private int Scale(int v) => (int)Math.Round(v * DeviceDpi / 96.0);

    private string CurrentHash()
    {
        try
        {
            var src = _web.CoreWebView2?.Source;
            if (src != null && Uri.TryCreate(src, UriKind.Absolute, out var u) && u.Fragment.Length > 1 && !u.Fragment.StartsWith("#/compact"))
                return u.Fragment;
        }
        catch { /* ignore */ }
        return "#/overview";
    }

    protected override void OnKeyDown(KeyEventArgs e)
    {
        // The page handles F11/Escape itself; these work even while it is loading or offline.
        if (e.KeyCode == Keys.F11) { ApplyLayout("full"); e.Handled = true; }
        else if (e.KeyCode == Keys.Escape && _layout == "full") { ApplyLayout("restore"); e.Handled = true; }
        base.OnKeyDown(e);
    }

    protected override void OnFormClosing(FormClosingEventArgs e)
    {
        _retry.Stop();
        Rectangle b = IsSpecial ? _restore : WindowState == FormWindowState.Normal ? Bounds : RestoreBounds;
        bool max = IsSpecial ? _restoreMax : WindowState == FormWindowState.Maximized;
        if (!b.IsEmpty) { _settings.X = b.X; _settings.Y = b.Y; _settings.Width = b.Width; _settings.Height = b.Height; }
        _settings.Maximized = max;
        var hash = _layout == "compact" ? _pageBeforeCompact : CurrentHash();
        _settings.Page = hash.TrimStart('#', '/').Split('?')[0];
        if (Persist) _settings.Save();
        base.OnFormClosing(e);
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing) { _retry.Dispose(); _web.Dispose(); }
        base.Dispose(disposing);
    }
}
