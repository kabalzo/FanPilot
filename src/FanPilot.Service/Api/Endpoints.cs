using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using System.Drawing.Imaging;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using FanPilot.Service.Config;
using FanPilot.Service.Control;
using FanPilot.Service.Hardware;
using FanPilot.Service.Processes;
using FanPilot.Service.Storage;
using Microsoft.AspNetCore.Http.Features;
using Microsoft.Win32;

namespace FanPilot.Service.Api;

public sealed class SettingsDto
{
    public int? Port { get; set; }
    public bool? LanAccess { get; set; }
    public bool? CheckForUpdates { get; set; }
    public bool? WarnOtherFanApps { get; set; }
    public int? PollIntervalMs { get; set; }
    public int? LogIntervalSec { get; set; }
    public int? ProcessIntervalSec { get; set; }
    public bool? TrackGpuPerProcess { get; set; }
    public int? RawRetentionDays { get; set; }
    public int? MinuteRetentionDays { get; set; }
    public int? HourRetentionDays { get; set; }
    public int? ProcessRetentionDays { get; set; }
    public int? EventRetentionDays { get; set; }
    public string? TemperatureUnit { get; set; }
    /// <summary>Replaces all custom temperature ranges; an empty object restores the defaults.</summary>
    public Dictionary<string, TempRange>? TempRanges { get; set; }
    public UiPrefs? Ui { get; set; }
    public HardwareToggles? Hardware { get; set; }
    public SafetyConfig? Safety { get; set; }
    public bool? ControlEnabled { get; set; }
}

public sealed record SensorPrefDto(string Id, string? Name, bool? Hidden);
public sealed record ListsDto(List<string>? DashboardSensors, List<string>? TraySensors, string? TrayIconSensor, bool? ClearTrayIcon);
public sealed record ControlMetaDto(string Id, string? Name, string? PairedFanId, bool? ClearPair, List<string>? FollowerFanIds, bool? CoolExclude, bool? Pump);
public sealed record NewProfileDto(string? Name, string? CopyFrom);
public sealed record EnabledDto(bool Enabled);
public sealed record BoostDto(double Minutes);
public sealed record JobDto(string? ControlId, bool All = false);
public sealed record PurgeDto(bool All, bool Force = false);

public static class Endpoints
{
    /// <summary>By program name, only for programs FanPilot has seen. Null: it has no icon.</summary>
    private static readonly ConcurrentDictionary<string, byte[]?> IconCache = new(StringComparer.OrdinalIgnoreCase);
    private const int MaxIcons = 500;

    // The full hardware report takes seconds, and the fans wait for it: one at a time, and not again right away.
    private static readonly SemaphoreSlim ReportGate = new(1, 1);
    private static (long At, string Text)? _report;

    // Other devices can only look, but looking costs memory too: a few of them at a time.
    private static readonly SemaphoreSlim NetworkReads = new(3, 3);
    private const int MaxNetworkStreams = 20;
    private static int _networkStreams;

    /// <summary>Reads that go through a lot of history: from the network only a few at a time, and until the answer is sent, because it is in memory that long.</summary>
    private static async Task<IResult> Heavy(HttpContext ctx, Func<IResult> read)
    {
        if (Local(ctx)) return read();
        await NetworkTurn(ctx);
        try { await read().ExecuteAsync(ctx); }
        finally { NetworkReads.Release(); }
        return Results.Empty;
    }

    private static async Task NetworkTurn(HttpContext ctx)
    {
        if (!await NetworkReads.WaitAsync(TimeSpan.FromSeconds(20), ctx.RequestAborted))
            throw new TimeoutException("Other devices are reading a lot of history now. Try again in a moment.");
    }

    private static bool Local(HttpContext ctx) => ctx.Items["local"] is true;
    private static IResult OnlyLocal() => Results.Json(new { error = "Only available on the PC itself." }, Json.Compact, statusCode: 403);

    public static void Map(WebApplication app)
    {
        var api = app.MapGroup("/api");

        api.MapGet("/status", Status);
        api.MapGet("/status/devices", async (HttpContext ctx, Engine e) => !Local(ctx) ? OnlyLocal() : Results.Json(await e.Invoke((hw, _) => hw.Timings().ToList()), Json.Compact));
        api.MapGet("/meta", (Engine e) => Results.Json(Meta(e.Live), Json.Compact));
        api.MapGet("/snapshot", (Engine e, ConfigStore c) => Results.Json(Tick(e.Live, c.Version), Json.Compact));
        api.MapGet("/live", Live);
        api.MapGet("/summary", Summary);

        // ---- configuration
        api.MapGet("/config", (ConfigStore c) => Results.Json(new { version = c.Version, config = c.Current }, Json.Compact));
        api.MapPut("/config/settings", (SettingsDto d, ConfigStore store, ServiceInfo info) => Guard(store, () =>
        {
            var before = store.Current;
            if (d.Port is < 1024 or > 65535) throw new InvalidOperationException("The port must be between 1024 and 65535.");
            if (d.Port is int p && p != before.Port && Ports.IsBlocked(p)) throw new InvalidOperationException($"Browsers don't open port {p} for safety reasons. Choose a different one.");
            if (d.Port is int wanted && wanted != before.Port && wanted != info.Port && !Ports.IsFree(wanted, d.LanAccess ?? before.LanAccess))
                throw new InvalidOperationException($"Port {wanted} is used by another program. Choose a different one.");
            if (d.TempRanges != null) TempBands.Validate(d.TempRanges);
            var next = store.Mutate(c =>
            {
                if (d.Port is int port) c.Port = port;
                if (d.LanAccess is bool lan) c.LanAccess = lan;
                if (d.CheckForUpdates is bool cu) c.CheckForUpdates = cu;
                if (d.WarnOtherFanApps is bool wo) c.WarnOtherFanApps = wo;
                if (d.PollIntervalMs is int pi) c.PollIntervalMs = pi;
                if (d.LogIntervalSec is int li) c.LogIntervalSec = li;
                if (d.ProcessIntervalSec is int pri) c.ProcessIntervalSec = pri;
                if (d.TrackGpuPerProcess is bool g) c.TrackGpuPerProcess = g;
                if (d.RawRetentionDays is int r1) c.RawRetentionDays = r1;
                if (d.MinuteRetentionDays is int r2) c.MinuteRetentionDays = r2;
                if (d.HourRetentionDays is int r3) c.HourRetentionDays = r3;
                if (d.ProcessRetentionDays is int r4) c.ProcessRetentionDays = r4;
                if (d.EventRetentionDays is int r5) c.EventRetentionDays = r5;
                if (d.TemperatureUnit is string u) c.TemperatureUnit = u;
                if (d.TempRanges != null) c.TempRanges = d.TempRanges;
                if (d.Ui is { } ui) c.Ui = ui;
                if (d.Hardware is { } hw) c.Hardware = hw;
                if (d.Safety is { } s) c.Safety = s;
                if (d.ControlEnabled is bool ce) c.ControlEnabled = ce;
            });
            bool restart = next.Port != info.Port || next.LanAccess != info.Lan;
            return Results.Json(new { ok = true, restartRequired = restart }, Json.Compact);
        }));
        api.MapPut("/config/sensor", (SensorPrefDto d, ConfigStore store) => Guard(store, () =>
        {
            CheckId(d.Id);
            store.Mutate(c =>
            {
                var p = c.SensorPrefs.TryGetValue(d.Id, out var x) ? x : new SensorPref();
                if (d.Name != null) p.Name = string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim();
                if (d.Hidden is bool h) p.Hidden = h;
                if (p.Name == null && !p.Hidden) c.SensorPrefs.Remove(d.Id);
                else c.SensorPrefs[d.Id] = p;
            });
            return Results.Ok();
        }));
        api.MapPut("/config/lists", (ListsDto d, ConfigStore store) => Guard(store, () =>
        {
            store.Mutate(c =>
            {
                if (d.DashboardSensors != null) c.DashboardSensors = d.DashboardSensors.Distinct().ToList();
                if (d.TraySensors != null) c.TraySensors = d.TraySensors.Distinct().ToList();
                if (d.TrayIconSensor is { Length: <= 300 }) c.TrayIconSensor = d.TrayIconSensor;
                if (d.ClearTrayIcon == true) c.TrayIconSensor = null;
            });
            return Results.Ok();
        }));
        api.MapPut("/config/alerts", (List<AlertRule> rules, ConfigStore store) => Guard(store, () =>
        {
            store.Mutate(c => c.Alerts = rules);
            return Results.Json(store.Current.Alerts, Json.Compact);
        }));
        api.MapPut("/config/control-meta", (ControlMetaDto d, ConfigStore store) => Guard(store, () =>
        {
            CheckId(d.Id);
            store.Mutate(c =>
            {
                var m = c.ControlMeta.TryGetValue(d.Id, out var x) ? x : c.ControlMeta[d.Id] = new ControlMeta();
                if (d.Name != null) m.Name = string.IsNullOrWhiteSpace(d.Name) ? null : d.Name.Trim();
                if (d.PairedFanId != null) { m.PairedFanId = d.PairedFanId; m.NoReaction = false; }
                if (d.ClearPair == true) { m.PairedFanId = null; m.NoReaction = false; }
                if (d.CoolExclude is bool ex) m.CoolExclude = ex;
                if (d.Pump is bool pump) m.Pump = pump;
                if (d.FollowerFanIds != null) ControlMeta.SetFollowers(c, d.Id, d.FollowerFanIds.Where(f => f != null && f != m.PairedFanId));
            });
            return Results.Ok();
        }));

        // ---- profiles
        api.MapPost("/profiles", (NewProfileDto d, ConfigStore store, Journal ev) => Guard(store, () =>
        {
            var id = Guid.NewGuid().ToString("n")[..10];
            store.Mutate(c =>
            {
                var src = c.Profiles.FirstOrDefault(p => p.Id == (d.CopyFrom ?? c.ActiveProfileId));
                var p = src != null ? ConfigStore.Clone(src) : new FanProfile();
                p.Id = id;
                p.Name = string.IsNullOrWhiteSpace(d.Name) ? (src != null ? src.Name + " copy" : "New profile") : d.Name.Trim();
                if (c.Profiles.Count >= 50) throw new InvalidOperationException("There can't be more than 50 profiles.");
                if (d.CopyFrom == null && src != null) p.Controls.Clear(); // new profile: keep curves, start with fans on BIOS
                c.Profiles.Add(p);
            });
            return Results.Json(new { id }, Json.Compact);
        }));
        api.MapPut("/profiles/{id}", (string id, FanProfile p, ConfigStore store) => Guard(store, () =>
        {
            var next = store.Mutate(c =>
            {
                var i = c.Profiles.FindIndex(x => x.Id == id);
                if (i < 0) throw new KeyNotFoundException("Profile not found.");
                p.Id = id;
                c.Profiles[i] = p;
            });
            return Results.Json(next.Profiles.First(x => x.Id == id), Json.Compact);
        }));
        api.MapDelete("/profiles/{id}", (string id, ConfigStore store) => Guard(store, () =>
        {
            store.Mutate(c =>
            {
                if (c.Profiles.Count <= 1) throw new InvalidOperationException("You need at least one profile.");
                if (c.Profiles.RemoveAll(x => x.Id == id) == 0) throw new KeyNotFoundException("Profile not found.");
            });
            return Results.Ok();
        }));
        api.MapPost("/profiles/{id}/activate", (string id, ConfigStore store, Journal ev) => Guard(store, () =>
        {
            var p = store.Current.Profiles.FirstOrDefault(x => x.Id == id) ?? throw new KeyNotFoundException("Profile not found.");
            if (store.Current.ActiveProfileId != id)
            {
                store.Mutate(c => c.ActiveProfileId = id);
                ev.Add("info", "profile", $"Switched to profile \"{p.Name}\".");
            }
            return Results.Ok();
        }));

        // ---- live control
        api.MapPost("/control/enabled", (EnabledDto d, ConfigStore store) => Guard(store, () =>
        {
            store.Mutate(c => c.ControlEnabled = d.Enabled);
            return Results.Ok();
        }));
        api.MapPost("/control/keep-cool", (EnabledDto d, ConfigStore store, Journal ev) => Guard(store, () =>
        {
            if (store.Current.KeepCool == d.Enabled && (!d.Enabled || store.Current.ControlEnabled)) return Results.Ok();
            store.Mutate(c =>
            {
                c.KeepCool = d.Enabled;
                if (d.Enabled) c.ControlEnabled = true;
            });
            ev.Add("info", "control", d.Enabled ? "Keep Cool on: FanPilot sets the fans it can control." : "Keep Cool off: each fan is back on its own setting.");
            return Results.Ok();
        }));
        api.MapPost("/boost", async (BoostDto d, Engine e, Journal ev) =>
        {
            var until = await e.Invoke((hw, fans) =>
            {
                fans.BoostUntil = d.Minutes > 0 ? DateTimeOffset.UtcNow.AddMinutes(Math.Min(d.Minutes, 240)) : null;
                return fans.BoostUntil;
            });
            ev.Add("info", "boost", until is { } u ? $"Boost: all fans at 100% until {u.ToLocalTime():HH:mm}." : "Boost ended.");
            return Results.Json(new { boostUntil = until?.ToUnixTimeMilliseconds() }, Json.Compact);
        });
        api.MapPost("/jobs/cancel", async (Engine e) =>
        {
            await e.Invoke((hw, fans) => { fans.CancelJob(); return true; });
            return Results.Ok();
        });
        api.MapPost("/jobs/{kind}", async (string kind, JobDto d, Engine e) =>
        {
            if (kind is not ("identify" or "calibrate")) return Results.BadRequest(new { error = "Unknown job." });
            try
            {
                if (!d.All && string.IsNullOrEmpty(d.ControlId)) return Results.BadRequest(new { error = "Choose a fan." });
                var id = await e.Invoke((hw, fans) => d.All ? fans.StartAll(kind, hw) : fans.StartJob(kind, d.ControlId!, hw));
                return Results.Json(new { id }, Json.Compact);
            }
            catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
        });
        api.MapPost("/sensors/reset-minmax", async (Engine e) =>
        {
            await e.Invoke((hw, _) => { hw.ResetMinMax(); return true; });
            return Results.Ok();
        });
        api.MapGet("/report", async (HttpContext ctx, Engine e) =>
        {
            if (!Local(ctx)) return OnlyLocal();
            await ReportGate.WaitAsync(ctx.RequestAborted);
            try
            {
                if (_report is not { } r || Environment.TickCount64 - r.At > 60_000)
                    _report = r = (Environment.TickCount64, await e.Invoke((hw, _) => hw.GetReport()));
                return Results.Text(r.Text, "text/plain");
            }
            finally { ReportGate.Release(); }
        });

        api.MapPost("/updates/check", async (UpdateChecker u) =>
        {
            // Retries can take minutes; the result shows up in /status either way.
            await Task.WhenAny(u.CheckAsync(), Task.Delay(3000));
            return Results.Ok();
        });
        api.MapPost("/updates/check-now", async (UpdateChecker u) =>
            await u.CheckNowAsync() is { } error
                ? Results.Json(new { error }, Json.Compact, statusCode: 502)
                : Results.Json(new { available = u.Available }, Json.Compact));
        api.MapGet("/updates", (UpdateDownloader d) => Results.Text(JsonSerializer.Serialize<object?>(d.State(), Json.Compact), "application/json"));
        api.MapPost("/updates/download", (UpdateDownloader d) => { d.Start(); return Results.Json(d.State(), Json.Compact); });
        api.MapPost("/updates/install", async (UpdateDownloader d) =>
            await d.RequestInstallAsync() is { } error ? Results.Json(new { error }, Json.Compact, statusCode: 409) : Results.Ok());
        api.MapPost("/updates/claim", (UpdateDownloader d) => d.ClaimInstall() ? Results.Ok() : Results.Conflict());

        // ---- history
        api.MapGet("/history", (HttpContext ctx, string ids, long? from, long? to, int? points, HistoryStore db, ConfigStore c) => Heavy(ctx, () =>
        {
            var idList = SplitIds(ids);
            long t = to ?? DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            long f = from ?? t - 3600;
            return Results.Json(db.Query(idList, f, t, points ?? 800, c.Current), Json.Compact);
        }));
        api.MapGet("/history/processes", (HttpContext ctx, long from, long to, int? limit, string? sort, HistoryStore db) => Heavy(ctx, () =>
            Results.Json(db.QueryProcesses(from, to, limit ?? 15, sort ?? "cpu"), Json.Compact)));
        api.MapGet("/processes", (int? limit, ProcessSampler ps) =>
            Results.Json(new { at = ps.LatestAt.ToUnixTimeMilliseconds(), cores = Environment.ProcessorCount, items = ps.Latest.Take(Math.Clamp(limit ?? 15, 1, 40)) }, Json.Compact));
        api.MapGet("/proc-icon/{name}", (string name, ProcessSampler ps, HttpContext ctx) =>
        {
            if (!IconCache.TryGetValue(name, out var png))
            {
                if (ps.PathOf(name) is not { } path) return Results.NotFound();
                if (IconCache.Count >= MaxIcons) IconCache.Clear();
                IconCache[name] = png = ExtractIcon(path);
            }
            if (png == null) return Results.NotFound();
            ctx.Response.Headers.CacheControl = "private, max-age=86400";
            return Results.Bytes(png, "image/png");
        });
        api.MapGet("/events", (long? since, long? before, long? from, long? to, string? level, int? limit, HistoryStore db) =>
            Results.Json(db.QueryEvents(since, before, from, to, level, limit ?? 200), Json.Compact));
        api.MapGet("/export.csv", async (HttpContext ctx, string ids, long from, long to, HistoryStore db, Engine e, ConfigStore c) =>
        {
            var idList = db.Known(SplitIds(ids));
            if (idList.Count == 0) { ctx.Response.StatusCode = 400; await ctx.Response.WriteAsJsonAsync(new { error = "None of these sensors has any history." }); return; }
            var live = e.Live;
            var cfg = c.Current;
            var headers = idList.Select(id => live.Info(id) is { } s ? $"{Names.Of(cfg, s)} ({s.HardwareName}) [{s.Unit}]" : id).ToList();
            bool network = !Local(ctx);
            if (network) await NetworkTurn(ctx); // before the headers: "busy" is a message, not a file
            ctx.Response.ContentType = "text/csv; charset=utf-8";
            ctx.Response.Headers.ContentDisposition = $"attachment; filename=\"fanpilot-{DateTime.Now:yyyyMMdd-HHmm}.csv\"";
            try
            {
                var w = new StreamWriter(ctx.Response.Body, new UTF8Encoding(true)); // not disposed: after an error that would send a file
                await db.ExportCsvAsync(w, idList, headers, from, to, cfg, ctx.RequestAborted);
                await w.FlushAsync();
            }
            catch when (!ctx.Response.HasStarted) { ctx.Response.Headers.ContentDisposition = default; throw; } // the message is no file
            finally { if (network) NetworkReads.Release(); }
        });
        api.MapGet("/db", (HttpContext ctx, HistoryStore db) => Heavy(ctx, () => Results.Json(db.Stats(Local(ctx)), Json.Compact)));
        api.MapPost("/db/purge", (PurgeDto d, HistoryStore db, ConfigStore c, Journal ev) =>
        {
            try
            {
                if (d.All) { db.DeleteAll(); ev.Add("warning", "history", "All history was deleted."); }
                else if (!db.Purge(c.Current, d.Force, quiet: false)) return Results.Json(new { held = true, now = DateTimeOffset.Now }, Json.Compact);
                return Results.Json(db.Stats(), Json.Compact);
            }
            catch (InvalidOperationException ex) { return Results.Json(new { error = ex.Message }, Json.Compact, statusCode: 409); }
            catch (Microsoft.Data.Sqlite.SqliteException ex) { return Results.Json(new { error = "The history could not be changed: " + ex.Message }, Json.Compact, statusCode: 500); }
        });
        api.MapPost("/service/restart", (IHostApplicationLifetime life, Journal ev) =>
        {
            ev.Add("info", "service", "Restart requested from the dashboard.");
            _ = Task.Run(async () => { await Task.Delay(400); Environment.ExitCode = 3; life.StopApplication(); });
            return Results.Ok();
        });
    }

    private static void CheckId(string? id)
    {
        if (string.IsNullOrWhiteSpace(id) || id.Length > 300) throw new InvalidOperationException("Choose a sensor or fan.");
    }

    private static List<string> SplitIds(string ids) =>
        ids.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries).Distinct().Take(48).ToList();

    private static IResult Guard(Func<IResult> f)
    {
        try { return f(); }
        catch (KeyNotFoundException ex) { return Results.NotFound(new { error = ex.Message }); }
        catch (InvalidOperationException ex) { return Results.BadRequest(new { error = ex.Message }); }
    }

    /// <summary>For changes to the settings: says so when they apply now but could not be written to disk.</summary>
    private static IResult Guard(ConfigStore store, Func<IResult> f)
    {
        var result = Guard(f);
        return store.SaveError is { } error && result is not IStatusCodeHttpResult { StatusCode: >= 400 }
            ? Results.Json(new { error = $"The change is active, but it could not be saved and is lost when FanPilot restarts: {error}", value = (result as IValueHttpResult)?.Value }, Json.Compact, statusCode: 507) : result;
    }

    private static byte[]? ExtractIcon(string? path)
    {
        if (string.IsNullOrEmpty(path) || !File.Exists(path)) return null;
        try
        {
            using var icon = Icon.ExtractIcon(path, 0, 48) ?? Icon.ExtractAssociatedIcon(path);
            if (icon == null) return null;
            using var bmp = icon.ToBitmap();
            using var ms = new MemoryStream();
            bmp.Save(ms, ImageFormat.Png);
            return ms.ToArray();
        }
        catch { return null; }
    }

    // ------------------------------------------------------------------ live data

    private static float?[] Round(float?[] a)
    {
        var r = new float?[a.Length];
        for (int i = 0; i < a.Length; i++) r[i] = a[i] is float f ? MathF.Round(f, 2) : null;
        return r;
    }

    public static object Meta(LiveState s) => new
    {
        t = s.Time.ToUnixTimeMilliseconds(), // pages load their history at once, before the first tick
        version = s.SensorsVersion,
        sensors = s.Sensors,
        hardware = s.Hardware,
        tempBands = new
        {
            bands = TempBands.All,
            hysteresis = TempBands.Hysteresis,
            sensors = s.Sensors.Select(x => (x.Id, Band: TempBands.For(x))).Where(x => x.Band != null).ToDictionary(x => x.Id, x => x.Band!.Key),
        },
        picks = new
        {
            cpuTemp = SensorPicker.CpuTemp(s.Sensors),
            gpuTemp = SensorPicker.GpuTemp(s.Sensors),
            gpuHotSpot = SensorPicker.GpuHotSpot(s.Sensors),
            cpuLoad = SensorPicker.CpuLoad(s.Sensors),
            gpuLoad = SensorPicker.GpuLoad(s.Sensors),
            cpuPower = SensorPicker.CpuPower(s.Sensors),
            gpuPower = SensorPicker.GpuPower(s.Sensors),
            memLoad = SensorPicker.MemLoad(s.Sensors),
            memUsed = SensorPicker.MemUsed(s.Sensors),
            memAvail = SensorPicker.MemAvailable(s.Sensors),
            otherTemps = SensorPicker.OtherTemps(s.Sensors, s.Values, 4),
            dashboard = SensorPicker.DefaultDashboard(s.Sensors, s.Values),
            tray = SensorPicker.DefaultTray(s.Sensors, s.Values),
        },
    };

    public static object Tick(LiveState s, int cfgVersion) => new
    {
        seq = s.Seq,
        t = s.Time.ToUnixTimeMilliseconds(),
        ready = s.Ready,
        status = s.Status,
        sv = s.SensorsVersion,
        cfgv = cfgVersion,
        v = Round(s.Values),
        mn = Round(s.Min),
        mx = Round(s.Max),
        controls = s.Controls,
        curves = s.Curves,
        safety = s.Safety,
        keepCool = s.KeepCool,
        alerts = s.Alerts,
        boostUntil = s.BoostUntil?.ToUnixTimeMilliseconds(),
        job = s.Job,
        tickMs = s.TickMs,
    };

    private static async Task Live(HttpContext ctx, Engine engine, ConfigStore cfg, LiveHub hub, IHostApplicationLifetime life)
    {
        bool network = !Local(ctx);
        if (network && Interlocked.Increment(ref _networkStreams) > MaxNetworkStreams)
        {
            Interlocked.Decrement(ref _networkStreams);
            ctx.Response.StatusCode = 503;
            return;
        }
        // End the stream when the client leaves or the service stops (so shutdown is not held up by open dashboards).
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ctx.RequestAborted, life.ApplicationStopping);
        var ct = linked.Token;
        ctx.Response.Headers.ContentType = "text/event-stream";
        ctx.Response.Headers.CacheControl = "no-cache";
        ctx.Response.Headers["X-Accel-Buffering"] = "no";
        ctx.Features.Get<IHttpResponseBodyFeature>()?.DisableBuffering();

        async Task Send(string evt, object payload)
        {
            var json = JsonSerializer.Serialize(payload, Json.Compact);
            await ctx.Response.WriteAsync($"event: {evt}\ndata: {json}\n\n", ct);
            await ctx.Response.Body.FlushAsync(ct);
        }

        int sentMeta = -1;
        long sentSeq = -1;
        int sentCfg = -1;
        try
        {
            await ctx.Response.WriteAsync("retry: 2000\n\n", ct);
            // Also ends when network access is turned off meanwhile.
            while (!ct.IsCancellationRequested && (!network || cfg.Current.LanAccess))
            {
                var next = hub.Next(ct);
                var s = engine.Live;
                if (s.Seq != sentSeq || cfg.Version != sentCfg)
                {
                    if (s.SensorsVersion != sentMeta)
                    {
                        await Send("meta", Meta(s));
                        sentMeta = s.SensorsVersion;
                    }
                    await Send("tick", Tick(s, cfg.Version));
                    sentSeq = s.Seq;
                    sentCfg = cfg.Version;
                }
                try { await next.WaitAsync(TimeSpan.FromSeconds(15), ct); }
                catch (TimeoutException)
                {
                    await ctx.Response.WriteAsync(": ping\n\n", ct);
                    await ctx.Response.Body.FlushAsync(ct);
                }
            }
        }
        catch (OperationCanceledException) { /* client went away */ }
        catch (IOException) { /* client went away */ }
        finally { if (network) Interlocked.Decrement(ref _networkStreams); }
    }

    // ------------------------------------------------------------------ tray summary

    private static IResult Summary(Engine engine, ConfigStore store, ProcessSampler ps, UpdateDownloader updates)
    {
        var s = engine.Live;
        var cfg = store.Current;
        var profile = cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId) ?? cfg.Profiles[0];
        var common = new
        {
            profile = new { id = profile.Id, name = profile.Name },
            profiles = cfg.Profiles.Select(p => new { id = p.Id, name = p.Name }),
            controlEnabled = cfg.ControlEnabled,
            keepCool = cfg.KeepCool,
            unit = cfg.TemperatureUnit,
            theme = cfg.Ui.Theme,
            accent = cfg.Ui.Accent,
            installUpdate = updates.InstallRequested,
        };
        if (!s.Ready)
            return Results.Json(new { ready = false, status = s.Status, common,
                problems = s.Status.StartsWith("Error", StringComparison.Ordinal) ? new[] { new Problem("critical", "service", "Fan control doesn't work. " + s.Status) } : [] }, Json.Compact);

        var ids = (cfg.TraySensors.Count > 0 ? cfg.TraySensors : SensorPicker.DefaultTray(s.Sensors, s.Values))
            .Where(s.Index.ContainsKey).ToList();
        var infos = ids.Select(id => s.Sensors[s.Index[id]]).ToList();
        // Same label on two sensors of the same kind (e.g. two "Temperature" drives): add the device name.
        var dupNames = infos.GroupBy(i => (Names.Display(cfg, i), i.Type)).Where(g => g.Count() > 1).Select(g => g.Key).ToHashSet();

        object Item(SensorInfo info)
        {
            var v = s.Get(info.Id);
            var label = Names.Display(cfg, info);
            if (dupNames.Contains((label, info.Type))) label += " · " + ShortHw(info.HardwareName);
            string? sub = null;
            double? pct = null;
            switch (info.Type)
            {
                case "Fan":
                    var ctl = s.Controls.FirstOrDefault(c => c.PairedFanId == info.Id);
                    if (ctl?.Percent is double cp) sub = $"{cp:0}%";
                    var mx = s.Index.TryGetValue(info.Id, out var ix) ? s.Max[ix] : null;
                    if (v is float fv && mx is float fm && fm > 0) pct = Math.Clamp(fv / fm * 100, 0, 100);
                    break;
                case "Temperature":
                    if (v is float tv) pct = Math.Clamp(tv, 0, 100);
                    break;
                case "Load" or "Control" or "Level":
                    if (v is float lv) pct = Math.Clamp(lv, 0, 100);
                    break;
                case "Power":
                    var pmx = s.Index.TryGetValue(info.Id, out var px) ? s.Max[px] : null;
                    if (v is float pv && pmx is float pm && pm > 0) pct = Math.Clamp(pv / pm * 100, 0, 100);
                    break;
            }
            return new { id = info.Id, label, text = Fmt.Value(info, v, cfg.TemperatureUnit), type = info.Type, c = info.Type == "Temperature" ? v : null, pct, sub, sev = Severity(cfg, info, v) };
        }

        string GroupOf(string type) => type switch
        {
            "Temperature" => "Temperatures",
            "Fan" or "Control" => "Fans",
            "Load" => "Load",
            "Power" => "Power",
            _ => "Other",
        };
        string[] order = ["Temperatures", "Fans", "Load", "Power", "Other"];
        var groups = infos.GroupBy(i => GroupOf(i.Type))
            .OrderBy(g => Array.IndexOf(order, g.Key))
            .Select(g => new { title = g.Key, items = g.Select(Item).ToList() })
            .ToList();

        var iconId = cfg.TrayIconSensor is { } ti && s.Index.ContainsKey(ti) ? ti : SensorPicker.CpuTemp(s.Sensors);
        object? icon = null;
        if (iconId != null && s.Info(iconId) is { } ii && s.Get(iconId) is float iv)
        {
            string text = ii.Type switch
            {
                "Temperature" => Fmt.ToUnit(iv, cfg.TemperatureUnit).ToString("0"),
                "Fan" => (iv / 1000).ToString(iv >= 10000 ? "0" : "0.0"),
                _ => iv.ToString("0"),
            };
            icon = new { id = iconId, label = Names.Display(cfg, ii), text, type = ii.Type, c = ii.Type == "Temperature" ? iv : (float?)null, value = iv, sev = Severity(cfg, ii, iv) };
        }

        var cpu = SensorPicker.CpuTemp(s.Sensors);
        var gpu = SensorPicker.GpuTemp(s.Sensors);
        var tip = new List<string>();
        if (cpu != null && s.Info(cpu) is { } ci) tip.Add("CPU " + Fmt.Value(ci, s.Get(cpu), cfg.TemperatureUnit));
        if (gpu != null && s.Info(gpu) is { } gi) tip.Add("GPU " + Fmt.Value(gi, s.Get(gpu), cfg.TemperatureUnit));

        return Results.Json(new
        {
            ready = true,
            status = s.Status,
            common,
            boostUntil = s.BoostUntil?.ToUnixTimeMilliseconds(),
            safety = s.Safety,
            icon,
            groups,
            alerts = s.Alerts.Select(a => new { a.Name, a.Level, a.Message }),
            problems = s.Problems,
            managed = s.Controls.Count(c => c.State is not ("bios" or "paused")),
            conflicts = ps.Conflicts,
            job = s.Job is { State: "running" } j
                ? $"{(j.Kind == "identify" ? "Identifying" : "Calibrating")} {j.ControlName}" + (j.BatchTotal > 0 ? $" ({j.BatchIndex} of {j.BatchTotal})…" : "…")
                : null,
            tooltip = "FanPilot" + (tip.Count > 0 ? " — " + string.Join(" · ", tip) : ""),
        }, Json.Compact);
    }

    /// <summary>
    /// Temperature colour level: -1 no colour (not a temperature, or a reading like "Distance to TjMax"),
    /// 0 cool, 1 moderate, 2 hot. Bands are in <see cref="TempBands"/>.
    /// </summary>
    private static int Severity(AppConfig cfg, SensorInfo s, float? v)
    {
        if (v is not float c || TempBands.For(s) is not { } band) return -1;
        var rule = cfg.Alerts.FirstOrDefault(a => a.Enabled && a.SensorId == s.Id && a.Op == "above");
        return TempBands.Level(TempBands.Effective(band, cfg), s.Id, c, rule?.Threshold);
    }

    private static string ShortHw(string hw)
    {
        var parts = hw.Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return parts.Length <= 2 ? hw : string.Join(' ', parts.Take(2));
    }

    // ------------------------------------------------------------------ status

    private static IResult Status(HttpContext ctx, Engine e, ConfigStore c, ProcessSampler ps, AppPaths paths, ServiceInfo info, UpdateDownloader updates)
    {
        var s = e.Live;
        using var proc = Process.GetCurrentProcess();
        var cfg = c.Current;
        return Results.Json(new
        {
            version = UpdateChecker.Current.ToString(3),
            update = updates.State(),
            startedAt = e.StartedAt.ToUnixTimeMilliseconds(),
            ready = s.Ready,
            status = s.Status,
            readOnly = !Local(ctx),
            elevated = Environment.IsPrivilegedProcess,
            asService = string.Equals(Environment.UserName, "SYSTEM", StringComparison.OrdinalIgnoreCase) || Environment.UserName.EndsWith('$'),
            pawnIO = PawnIOInstalled(),
            sensors = s.Sensors.Count,
            controls = s.Controls.Count,
            managed = s.Controls.Count(x => x.State is not ("bios" or "paused")),
            conflicts = ps.Conflicts,
            dataDir = Local(ctx) ? paths.DataDir : null,
            port = info.Port,
            lanAccess = info.Lan,
            configuredPort = cfg.Port,
            portTaken = info.WantedPort,
            machine = Environment.MachineName,
            os = RuntimeInformation.OSDescription,
            runtime = RuntimeInformation.FrameworkDescription,
            memoryMb = Math.Round(proc.WorkingSet64 / 1048576.0, 1),
            privateMb = Math.Round(proc.PrivateMemorySize64 / 1048576.0, 1),
            gcHeapMb = Math.Round(GC.GetGCMemoryInfo().HeapSizeBytes / 1048576.0, 1),
            tickMs = s.TickMs,
            cores = Environment.ProcessorCount,
        }, Json.Compact);
    }

    private static bool PawnIOInstalled()
    {
        try
        {
            using var k = Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Services\PawnIO");
            return k != null;
        }
        catch { return false; }
    }
}
