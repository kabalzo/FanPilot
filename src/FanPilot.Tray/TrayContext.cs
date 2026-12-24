using System.ComponentModel;
using System.Diagnostics;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using static FanPilot.Tray.Native;

namespace FanPilot.Tray;

/// <summary>The tray application: live icon and tooltip, click panel, menu, notifications, and the dashboard window.</summary>
internal sealed class TrayContext : ApplicationContext
{
    public ServiceClient Client { get; }
    public Icon AppIcon { get; }
    public string ThemeName => _summary?.Common?.Theme ?? _lastTheme;

    private readonly AppSettings _settings;
    private readonly TrayIcon _tray;
    private readonly FlyoutForm _flyout;
    private readonly Icon _smallIcon;
    private readonly SynchronizationContext _ui;
    private readonly CancellationTokenSource _cts = new();
    private readonly System.Windows.Forms.Timer _poll = new() { Interval = 1000 };

    private MainWindow? _main;
    private ContextMenuStrip? _menu;
    private Summary? _summary;
    private bool _online, _polling, _everOnline, _updateCheckSent;
    private int _fails;
    private string _iconKey = "", _tip = "";
    private string _lastTheme = "dark";
    private string? _lastAccent;
    private long _lastEventId = -1;
    private DateTime _lastEventPoll;

    public TrayContext(string? url, string? page, string? layout, bool background)
    {
        Client = new ServiceClient(url);
        // Start-with-Windows is chosen in setup (and can be changed in the tray menu).
        _settings = AppSettings.Load();
        AppIcon = Icon.ExtractAssociatedIcon(Environment.ProcessPath!) ?? SystemIcons.Application;
        _smallIcon = new Icon(AppIcon, SystemInformation.SmallIconSize);

        _flyout = new FlyoutForm();
        _ = _flyout.Handle; // create now: installs the WinForms synchronization context
        _flyout.Action += a => { if (a == "start-service") StartService(); else OpenMain(a); };
        _ui = SynchronizationContext.Current ?? new WindowsFormsSynchronizationContext();

        _tray = new TrayIcon();
        _tray.Set(_smallIcon.Handle, "FanPilot — connecting…", ownsIcon: false);
        _tray.Click += ToggleFlyout;
        _tray.DoubleClick += () => { HideFlyout(); OpenMain(); };
        _tray.MenuRequested += ShowMenu;
        _tray.BalloonClicked += () => OpenMain("alerts");

        _poll.Tick += async (_, _) => await PollAsync();
        _poll.Start();
        _ = PollAsync();

        Startup.Repair();
        StartPipeServer();
        if (!background) OpenMain(page, layout);
    }

    private Palette Pal() => Palette.For(_summary?.Common?.Theme ?? _lastTheme, _summary?.Common?.Accent ?? _lastAccent);

    // ---------------------------------------------------------------- polling

    private async Task PollAsync()
    {
        if (_polling) return;
        _polling = true;
        try
        {
            var s = await Client.SummaryAsync(_cts.Token);
            _summary = s;
            _fails = 0;
            _online = true;
            _everOnline = true;
            if (!_updateCheckSent) { _updateCheckSent = true; _ = RequestUpdateCheckAsync(); }
            if (s?.Common is { } c) { _lastTheme = c.Theme ?? _lastTheme; _lastAccent = c.Accent; }
            UpdateIcon();
            if (s?.Common?.InstallUpdate == true) await ClaimUpdateAsync();
            if (_flyout.Visible) _flyout.SetData(_summary, Pal(), null);
            await PollEventsAsync();
        }
        catch (OperationCanceledException) when (_cts.IsCancellationRequested) { return; }
        catch
        {
            _fails++;
            if (_fails >= 2 && (_online || _fails == 2))
            {
                _online = false;
                _summary = null;
                UpdateIcon();
                if (_flyout.Visible) _flyout.SetData(null, Pal(), "Service not running");
            }
            if (_fails % 5 == 0) Client.Rediscover();
        }
        finally
        {
            _polling = false;
            _poll.Interval = _flyout.Visible ? 1000 : _online ? 2000 : 3000;
        }
    }

    /// <summary>Once per launch: the service looks for a newer release (if that is on) and the dashboard shows it.</summary>
    private async Task RequestUpdateCheckAsync()
    {
        try { await Client.PostAsync("api/updates/check"); } catch { /* an older service, or it just stopped */ }
    }

    /// <summary>Install was clicked in a normal browser. Only one signed-in user's tray app gets to do it.</summary>
    private async Task ClaimUpdateAsync()
    {
        try { await Client.PostAsync("api/updates/claim"); } catch { return; }
        await InstallUpdateAsync();
    }

    /// <summary>Starts the downloaded setup program; it closes this app and opens the new version when it is done.</summary>
    public async Task InstallUpdateAsync()
    {
        string? error;
        try
        {
            var u = await Client.UpdateAsync();
            error = UpdateLauncher.Start(AppContext.BaseDirectory, u?.Phase == "ready" ? u.Version : null);
        }
        catch (Exception ex) { error = ex.Message; }
        if (error != null) Notify("FanPilot update", error, 1);
    }

    private void UpdateIcon()
    {
        if (!_online || _summary is not { Ready: true } s || s.Icon == null)
        {
            string key = _online ? "starting" : "offline";
            string tip = _online ? "FanPilot — " + (_summary?.Status ?? "starting…") : "FanPilot — service not running\nClick for options";
            if (_iconKey != key) { _tray.Set(_smallIcon.Handle, tip, ownsIcon: false); _iconKey = key; _tip = tip; }
            else if (tip != _tip) { _tray.SetTip(tip); _tip = tip; }
            return;
        }
        var p = Pal();
        int sev = s.Safety?.Active == true ? 2 : s.Icon.Sev;
        // Temperatures: blue cool, amber moderate, red hot. Other sensors on the icon use the accent colour.
        var (bg, fg) = p.IconFill(sev);
        int size = SystemInformation.SmallIconSize.Width;
        string iconKey = $"{s.Icon.Text}|{bg.ToArgb()}|{size}";
        string tipText = BuildTip(s);
        if (iconKey != _iconKey)
        {
            var h = IconRenderer.Render(s.Icon.Text, bg, fg, size);
            _tray.Set(h, tipText, ownsIcon: true);
            _iconKey = iconKey;
            _tip = tipText;
        }
        else if (tipText != _tip)
        {
            _tray.SetTip(tipText);
            _tip = tipText;
        }
    }

    /// <summary>The standard hover tooltip (at most 127 characters): profile, temperatures, busiest fans, alert.</summary>
    internal static string BuildTip(Summary s)
    {
        var lines = new List<string> { "FanPilot" + (s.Common?.Profile?.Name is { } pn ? " · " + pn : "") + (s.Common?.ControlEnabled == false ? " (paused)" : "") };
        if (s.Safety?.Active == true) lines.Add("Safety override: fans at 100%");
        else if (s.Alerts is { Count: > 0 } al) lines.Add("Alert: " + al[0].Name);
        // The service's tooltip is "FanPilot — CPU 61 °C · GPU 31 °C": keep the readings part.
        if (s.Tooltip is { } t && t.IndexOf(" — ", StringComparison.Ordinal) is int i and >= 0) lines.Add(t[(i + 3)..]);
        var fans = s.Groups?.FirstOrDefault(g => g.Items.Any(it => it.Type == "Fan"))?.Items.Where(it => it.Type == "Fan").Take(2).Select(it => $"{it.Label} {it.Text}").ToList();
        if (fans is { Count: > 0 }) lines.Add(string.Join(" · ", fans));
        const string hint = "Click for details";
        while (lines.Count > 1 && string.Join("\n", lines).Length + 1 + hint.Length > 127) lines.RemoveAt(lines.Count - 1);
        lines.Add(hint);
        var tip = string.Join("\n", lines);
        return tip.Length > 127 ? tip[..127] : tip;
    }

    private async Task PollEventsAsync()
    {
        if ((DateTime.UtcNow - _lastEventPoll).TotalSeconds < 4) return;
        _lastEventPoll = DateTime.UtcNow;
        if (_lastEventId < 0)
        {
            var last = await Client.EventsAsync(0, 1, _cts.Token);
            _lastEventId = last.Count > 0 ? last[0].Id : 0;
            return;
        }
        var ev = await Client.EventsAsync(_lastEventId, 50, _cts.Token);
        if (ev.Count == 0) return;
        _lastEventId = ev.Max(e => e.Id);
        // One notification per poll: the most severe of what happened.
        var notify = ev.Where(e => e.Kind switch
            {
                "alert" => true,
                "safety" or "stall" => e.Level == "critical",
                "sensor" => true,
                _ => false,
            })
            .OrderByDescending(e => e.Level == "critical" ? 2 : e.Level == "warning" ? 1 : 0).ThenByDescending(e => e.Id)
            .FirstOrDefault();
        if (notify == null) return;
        string title = notify.Kind switch
        {
            "safety" => "Safety override",
            "stall" => "Fan stopped",
            "sensor" => "Sensor lost",
            _ => notify.Level == "critical" ? "Critical temperature" : "Temperature alert",
        };
        Notify(title, notify.Message, notify.Level == "critical" ? 2 : notify.Level == "warning" ? 1 : 0);
    }

    public void Notify(string title, string text, int level) => _tray.ShowBalloon(title, text, level);

    public void OnThemeChanged() => _ = PollAsync();

    // ---------------------------------------------------------------- flyout

    private void ToggleFlyout()
    {
        if (_flyout.Visible) { HideFlyout(); return; }
        // Clicking the icon while the panel is open closes it on mouse-down (it loses focus): don't reopen it on mouse-up.
        if ((DateTime.UtcNow - _flyout.HiddenAt).TotalMilliseconds < 400) return;
        ShowFlyout();
    }

    private void ShowFlyout()
    {
        if (_menu is { Visible: true }) return;
        _flyout.SetData(_summary, Pal(), _online || !_everOnline && _fails < 2 ? null : "Service not running");
        _flyout.ShowNear(_tray.Bounds());
        if (_poll.Interval > 1000) { _poll.Interval = 1000; _ = PollAsync(); }
    }

    private void HideFlyout()
    {
        if (_flyout.Visible) _flyout.Hide();
    }

    // ---------------------------------------------------------------- menu

    private void ShowMenu(Point anchor)
    {
        HideFlyout();
        _menu?.Dispose();
        var p = Pal();
        var m = new ContextMenuStrip
        {
            Renderer = new MenuRenderer(p),
            ShowImageMargin = false,
            ShowCheckMargin = true,
            Font = new Font("Segoe UI", 9.5f),
            Padding = new Padding(2, 4, 2, 4),
            BackColor = p.Surface,
            ForeColor = p.Text,
        };
        var s = _summary;
        bool ready = _online && s is { Ready: true };

        ToolStripMenuItem Item(string text, Action? onClick = null, bool check = false, string? tag = null)
        {
            var it = new ToolStripMenuItem(text) { Checked = check, Tag = tag, Padding = new Padding(0, 3, 0, 3) };
            if (onClick != null) it.Click += (_, _) => onClick();
            return it;
        }
        ToolStripMenuItem Sub(string text, params ToolStripItem[] items)
        {
            var it = Item(text);
            it.DropDown.BackColor = p.Surface;
            it.DropDown.Padding = new Padding(2, 4, 2, 4);
            if (it.DropDown is ToolStripDropDownMenu dm) { dm.ShowImageMargin = false; dm.ShowCheckMargin = true; }
            it.DropDownItems.AddRange(items);
            it.DropDown.HandleCreated += (_, _) => SetDwm(it.DropDown.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUNDSMALL);
            return it;
        }

        var header = Item(ready ? (s!.Tooltip ?? "FanPilot").Replace("FanPilot — ", "") : _online ? "FanPilot — starting…" : "FanPilot — service not running", tag: "header");
        m.Items.Add(header);
        m.Items.Add(new ToolStripSeparator());
        var open = Item("Open dashboard", () => OpenMain());
        open.Font = new Font(m.Font, FontStyle.Bold);
        m.Items.Add(open);
        m.Items.Add(Sub("Window layout",
            Item("Full screen", () => OpenMain(layout: "full")),
            Item("Maximized", () => OpenMain(layout: "max")),
            Item("Centered", () => OpenMain(layout: "center")),
            new ToolStripSeparator(),
            Item("Left half", () => OpenMain(layout: "left")),
            Item("Right half", () => OpenMain(layout: "right")),
            Item("Top half", () => OpenMain(layout: "top")),
            Item("Bottom half", () => OpenMain(layout: "bottom")),
            new ToolStripSeparator(),
            Item("Top-left quarter", () => OpenMain(layout: "tl")),
            Item("Top-right quarter", () => OpenMain(layout: "tr")),
            Item("Bottom-left quarter", () => OpenMain(layout: "bl")),
            Item("Bottom-right quarter", () => OpenMain(layout: "br")),
            new ToolStripSeparator(),
            Item("Compact widget (always on top)", () => OpenMain(layout: "compact"))));
        m.Items.Add(Item("History", () => OpenMain("history")));
        m.Items.Add(Item("Open in browser", () => OpenInBrowser("#/overview")));
        m.Items.Add(new ToolStripSeparator());

        if (ready)
        {
            var c = s!.Common!;
            var profiles = (c.Profiles ?? []).Select(pr => (ToolStripItem)Item(pr.Name, () => Do(() => Client.PostAsync($"api/profiles/{Uri.EscapeDataString(pr.Id)}/activate")), pr.Id == c.Profile?.Id)).ToArray();
            m.Items.Add(Sub("Profile: " + (c.Profile?.Name ?? "—"), profiles));
            bool boosting = s.BoostUntil is long bu && DateTimeOffset.FromUnixTimeMilliseconds(bu) > DateTimeOffset.UtcNow;
            var boostItems = new List<ToolStripItem>
            {
                Item("5 minutes", () => Do(() => Client.PostAsync("api/boost", new { minutes = 5 }))),
                Item("15 minutes", () => Do(() => Client.PostAsync("api/boost", new { minutes = 15 }))),
                Item("1 hour", () => Do(() => Client.PostAsync("api/boost", new { minutes = 60 }))),
            };
            if (boosting) { boostItems.Add(new ToolStripSeparator()); boostItems.Add(Item("Stop boost", () => Do(() => Client.PostAsync("api/boost", new { minutes = 0 })))); }
            m.Items.Add(Sub(boosting ? "Boost (running)" : "Boost — all fans 100%", [.. boostItems]));
            m.Items.Add(Item("Keep Cool", () => Do(() => Client.PostAsync("api/control/keep-cool", new { enabled = !c.KeepCool })), c.KeepCool && c.ControlEnabled));
            m.Items.Add(Item("Pause fan control", () => Do(() => Client.PostAsync("api/control/enabled", new { enabled = !c.ControlEnabled })), !c.ControlEnabled));
            m.Items.Add(new ToolStripSeparator());
            m.Items.Add(Item("Restart service", () => Do(() => Client.PostAsync("api/service/restart"))));
        }
        else
        {
            m.Items.Add(Item("Start service", StartService));
            m.Items.Add(new ToolStripSeparator());
        }
        m.Items.Add(Item("Start with Windows", () => Startup.Enabled = !Startup.Enabled, Startup.Enabled));
        m.Items.Add(Item("Exit tray app", ExitThread));

        m.HandleCreated += (_, _) => SetDwm(m.Handle, DWMWA_WINDOW_CORNER_PREFERENCE, DWMWCP_ROUNDSMALL);
        _menu = m;
        // Required so the menu closes when clicking elsewhere.
        SetForegroundWindow(_tray.Handle);
        GetCursorPos(out var cursor);
        var at = anchor == Point.Empty ? cursor : anchor; // anchor = icon position when opened from the keyboard
        var wa = Screen.FromPoint(at).WorkingArea;
        m.Show(at, at.Y > wa.Top + wa.Height / 2 ? ToolStripDropDownDirection.AboveLeft : ToolStripDropDownDirection.BelowLeft);
    }

    private async void Do(Func<Task> action)
    {
        try
        {
            await action();
            await Task.Delay(150);
            await PollAsync();
        }
        catch (Exception ex) { Notify("FanPilot", ex.Message, 1); }
    }

    // ---------------------------------------------------------------- windows & service

    public void OpenMain(string? page = null, string? layout = null)
    {
        HideFlyout();
        if (_main == null || _main.IsDisposed)
        {
            _main = new MainWindow(this, _settings, page, layout);
            _main.FormClosed += (_, _) =>
            {
                _main = null;
                // Give back the browser engine's memory right away.
                GC.Collect();
                GC.WaitForPendingFinalizers();
            };
            _main.Show();
        }
        else
        {
            if (_main.WindowState == FormWindowState.Minimized) _main.WindowState = FormWindowState.Normal;
            _main.Show();
            if (page != null) _main.NavigatePage(page);
            if (layout != null) _main.ApplyLayout(layout);
        }
        _main.Activate();
        SetForegroundWindow(_main.Handle);
    }

    public void OpenInBrowser(string hash)
    {
        try { Process.Start(new ProcessStartInfo(new Uri(Client.BaseUri, hash).ToString()) { UseShellExecute = true }); }
        catch { /* no browser */ }
    }

    public void StartService()
    {
        try
        {
            Process.Start(new ProcessStartInfo("sc.exe", "start FanPilot") { UseShellExecute = true, Verb = "runas", WindowStyle = ProcessWindowStyle.Hidden });
            Notify("FanPilot", "Starting the service… the dashboard reconnects automatically.", 0);
        }
        catch (Win32Exception) { /* UAC prompt cancelled */ }
    }

    // ---------------------------------------------------------------- single instance commands

    public static string PipeName => "FanPilot.Tray." + (WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName);

    private void StartPipeServer()
    {
        var name = PipeName;
        _ = Task.Run(async () =>
        {
            while (!_cts.IsCancellationRequested)
            {
                try
                {
                    var sec = new PipeSecurity();
                    sec.AddAccessRule(new PipeAccessRule(WindowsIdentity.GetCurrent().User!, PipeAccessRights.ReadWrite, AccessControlType.Allow));
                    await using var server = NamedPipeServerStreamAcl.Create(name, PipeDirection.In, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous, 0, 0, sec);
                    await server.WaitForConnectionAsync(_cts.Token);
                    using var reader = new StreamReader(server);
                    var line = await reader.ReadLineAsync(_cts.Token);
                    if (!string.IsNullOrWhiteSpace(line)) _ui.Post(_ => HandleCommand(line), null);
                }
                catch (OperationCanceledException) { break; }
                catch { await Task.Delay(500); }
            }
        });
    }

    /// <summary>"open|page|layout" or "exit".</summary>
    private void HandleCommand(string line)
    {
        var parts = line.Split('|');
        if (parts[0] == "exit") { ExitThread(); return; }
        if (parts[0] == "open")
        {
            string? page = parts.Length > 1 && parts[1].Length > 0 ? parts[1] : null;
            string? layout = parts.Length > 2 && parts[2].Length > 0 ? parts[2] : null;
            OpenMain(page, layout);
        }
    }

    protected override void ExitThreadCore()
    {
        _cts.Cancel();
        _poll.Stop();
        _main?.Close();
        _menu?.Dispose();
        _flyout.Close();
        _tray.Dispose();
        base.ExitThreadCore();
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _poll.Dispose();
            _flyout.Dispose();
            _smallIcon.Dispose();
            Client.Dispose();
            _cts.Dispose();
        }
        base.Dispose(disposing);
    }
}
