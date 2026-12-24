using System.Net;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using FanPilot.Service;
using FanPilot.Service.Api;
using FanPilot.Service.Config;
using FanPilot.Service.Processes;
using FanPilot.Service.Storage;

// Usage: FanPilot.Service.exe [--data <dir>] [--port <n>]
// Normally started by NSSM as LocalSystem. Can also be run from an elevated console for debugging.

string? Arg(string name)
{
    var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

var paths = new AppPaths(Arg("--data") ?? Environment.GetEnvironmentVariable("FANPILOT_DATA") ?? AppPaths.DefaultDataDir);
var boot = PeekConfig(paths);
int port = int.TryParse(Arg("--port"), out var p) ? p : boot.Port;
bool lan = boot.LanAccess;

// One instance per data directory (prevents a manual run from fighting the installed service).
var mutexName = "Global\\FanPilot.Service." + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(paths.DataDir.ToLowerInvariant())))[..12];
using var instance = new Mutex(false, mutexName);
bool owned;
try { owned = instance.WaitOne(TimeSpan.FromSeconds(10)); }
catch (AbandonedMutexException) { owned = true; }
if (!owned)
{
    Console.Error.WriteLine($"Another FanPilot service instance is already using {paths.DataDir}. Exiting.");
    return 2;
}

var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions
{
    Args = args,
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
});

builder.Logging.ClearProviders();
builder.Logging.AddSimpleConsole(o =>
{
    o.SingleLine = true;
    o.TimestampFormat = "yyyy-MM-dd HH:mm:ss ";
});
builder.Logging.SetMinimumLevel(LogLevel.Information);
builder.Logging.AddFilter("Microsoft.AspNetCore", LogLevel.Warning);
builder.Logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);

builder.WebHost.ConfigureKestrel(k =>
{
    if (lan) k.ListenAnyIP(port);
    else k.ListenLocalhost(port);
    k.AddServerHeader = false;
});

builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
builder.Services.ConfigureHttpJsonOptions(o => o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase);
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(new ServiceInfo(port, lan));
builder.Services.AddSingleton<ConfigStore>();
builder.Services.AddSingleton<HistoryStore>();
builder.Services.AddSingleton<Journal>();
builder.Services.AddSingleton<LiveHub>();
builder.Services.AddSingleton<Engine>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<Engine>());
builder.Services.AddSingleton<ProcessSampler>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<ProcessSampler>());
builder.Services.AddSingleton<UpdateChecker>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateChecker>());
builder.Services.AddSingleton<UpdateDownloader>();
builder.Services.AddHostedService(sp => sp.GetRequiredService<UpdateDownloader>());
builder.Services.AddHostedService<Maintenance>();

var app = builder.Build();
var log = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger("FanPilot");
var store = app.Services.GetRequiredService<ConfigStore>();

// ---- Security: loopback only (unless LAN read-only is enabled), no DNS rebinding, CSRF-safe mutations.
app.Use(async (ctx, next) =>
{
    var remote = ctx.Connection.RemoteIpAddress;
    bool loopback = remote == null || IPAddress.IsLoopback(remote);
    var host = ctx.Request.Host.Host.Trim('[', ']');
    if (loopback && host is not ("localhost" or "127.0.0.1" or "::1"))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsync("Forbidden host");
        return;
    }
    if (!loopback && !store.Current.LanAccess)
    {
        ctx.Response.StatusCode = 403;
        return;
    }
    var m = ctx.Request.Method;
    bool mutating = !(HttpMethods.IsGet(m) || HttpMethods.IsHead(m) || HttpMethods.IsOptions(m));
    if (mutating && (!loopback || ctx.Request.Headers["X-FanPilot"] != "1"))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsync(loopback ? "Missing client header" : "Read-only over the network");
        return;
    }
    ctx.Response.Headers["X-Content-Type-Options"] = "nosniff";
    ctx.Response.Headers["X-Frame-Options"] = "DENY";
    ctx.Response.Headers["Referrer-Policy"] = "no-referrer";
    await next();
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
});
Endpoints.Map(app);

ShutdownWindow.Start(() => app.Lifetime.StopApplication(), log);
app.Lifetime.ApplicationStarted.Register(() =>
    log.LogInformation("FanPilot service listening on http://127.0.0.1:{Port}/ (data: {Data}, elevated: {Elevated})",
        port, paths.DataDir, Environment.IsPrivilegedProcess));

await app.RunAsync();
return Environment.ExitCode;

static AppConfig PeekConfig(AppPaths paths)
{
    try
    {
        if (File.Exists(paths.ConfigFile))
            return JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(paths.ConfigFile), Json.File) ?? new AppConfig();
    }
    catch { /* ConfigStore reports problems later */ }
    return new AppConfig();
}

/// <summary>Hourly retention pruning.</summary>
internal sealed class Maintenance(HistoryStore db, ConfigStore config, ILogger<Maintenance> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(TimeSpan.FromMinutes(2), ct);
            while (!ct.IsCancellationRequested)
            {
                db.Purge(config.Current);
                log.LogDebug("History pruned");
                await Task.Delay(TimeSpan.FromHours(1), ct);
            }
        }
        catch (OperationCanceledException) { }
    }
}
