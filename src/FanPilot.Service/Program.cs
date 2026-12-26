using System.Net;
using System.Security.AccessControl;
using System.Security.Cryptography;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using FanPilot.Service;
using FanPilot.Service.Api;
using FanPilot.Service.Config;
using FanPilot.Service.Processes;
using FanPilot.Service.Storage;

// Usage: FanPilot.Service.exe [--data <dir>] [--port <n>]
// Normally started by NSSM as LocalSystem. Can also be run from an elevated console for debugging.

if (!Native.IgnorePathForLibraries()) return 3; // never on a Windows that .NET 10 runs on

string? Arg(string name)
{
    var i = Array.FindIndex(args, a => string.Equals(a, name, StringComparison.OrdinalIgnoreCase));
    return i >= 0 && i + 1 < args.Length ? args[i + 1] : null;
}

var paths = new AppPaths(Arg("--data") ?? Environment.GetEnvironmentVariable("FANPILOT_DATA") ?? AppPaths.DefaultDataDir);
var boot = ConfigStore.Peek(paths.ConfigFile);
int wantedPort = int.TryParse(Arg("--port"), out var p) ? p : boot.Port;
bool lan = boot.LanAccess;

// One instance per data directory (prevents a manual run from fighting the installed service).
var mutexName = "Global\\FanPilot.Service." + Convert.ToHexString(SHA1.HashData(Encoding.UTF8.GetBytes(paths.DataDir.ToLowerInvariant())))[..12];
using var instance = InstanceLock.Take(mutexName, TimeSpan.FromSeconds(10), out bool owned, out bool blocked);
if (blocked) Console.Error.WriteLine("A program without administrator rights holds the name FanPilot uses to notice a second instance. It is ignored.");
if (!owned)
{
    Console.Error.WriteLine($"Another FanPilot service instance is already using {paths.DataDir}. Exiting.");
    return 2;
}

int port = Ports.Choose(wantedPort, lan);

// Empty: the usual ones obey settings that a developer has made for the whole PC, such as ASPNETCORE_… and Kestrel__…, and some of
// those open a port or let the network pass for this PC.
var builder = WebApplication.CreateEmptyBuilder(new WebApplicationOptions
{
    ContentRootPath = AppContext.BaseDirectory,
    WebRootPath = Path.Combine(AppContext.BaseDirectory, "wwwroot"),
    EnvironmentName = Environments.Production,
});
builder.WebHost.UseKestrelCore();
builder.Services.AddRoutingCore();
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
    k.Limits.MaxRequestBodySize = 1 << 20; // the largest thing ever sent is a profile
});

builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = TimeSpan.FromSeconds(15));
builder.Services.ConfigureHttpJsonOptions(o =>
{
    o.SerializerOptions.PropertyNamingPolicy = JsonNamingPolicy.CamelCase;
    o.SerializerOptions.Converters.Add(new Json.RealNumber());
});
builder.Services.AddSingleton(paths);
builder.Services.AddSingleton(new ServiceInfo(port, lan, port == wantedPort ? null : wantedPort));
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

int networkRequests = 0;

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
    if (!loopback && !OwnNames.Contains(host))
    {
        ctx.Response.StatusCode = 403;
        await ctx.Response.WriteAsync("FanPilot doesn't know this name for the PC. Use its IP address instead.");
        return;
    }
    // Browsers say where a request comes from. Other web sites have no business here, not even with a plain image link.
    if (ctx.Request.Path.StartsWithSegments("/api") && ctx.Request.Headers["Sec-Fetch-Site"].ToString() is not ("" or "same-origin" or "none"))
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
    if (ctx.Request.Path.StartsWithSegments("/api")) ctx.Response.Headers["Cross-Origin-Resource-Policy"] = "same-origin";
    ctx.Items["local"] = loopback;
    bool counted = false;
    if (!loopback && !ctx.Request.Path.StartsWithSegments("/api/live")) // that one has a limit of its own
    {
        counted = true;
        // Answers wait in memory until they are read: not for many at once, and not for a device that hardly reads.
        if (Interlocked.Increment(ref networkRequests) > 60)
        {
            Interlocked.Decrement(ref networkRequests);
            ctx.Response.StatusCode = 503;
            return;
        }
        if (ctx.Features.Get<Microsoft.AspNetCore.Server.Kestrel.Core.Features.IHttpMinResponseDataRateFeature>() is { } rate)
            rate.MinDataRate = new Microsoft.AspNetCore.Server.Kestrel.Core.MinDataRate(20_000, TimeSpan.FromSeconds(10));
    }
    try { await next(); }
    catch (TimeoutException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = 503;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.Message });
    }
    catch (Microsoft.Data.Sqlite.SqliteException ex) when (!ctx.Response.HasStarted)
    {
        ctx.Response.StatusCode = 503;
        await ctx.Response.WriteAsJsonAsync(new { error = ex.SqliteErrorCode is 11 or 26
            ? "The history database is damaged. FanPilot replaces it within a minute and keeps what can still be read."
            : "The history database can't be used now: " + ex.Message });
    }
    catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested || app.Lifetime.ApplicationStopping.IsCancellationRequested) { /* nobody is listening */ }
    finally { if (counted) Interlocked.Decrement(ref networkRequests); }
});

app.UseDefaultFiles();
app.UseStaticFiles(new StaticFileOptions
{
    OnPrepareResponse = c => c.Context.Response.Headers.CacheControl = "no-cache",
});
Endpoints.Map(app);

ShutdownWindow.Start(() => app.Lifetime.StopApplication(), log);
app.Lifetime.ApplicationStarted.Register(() =>
{
    try { File.WriteAllText(paths.PortFile, port.ToString()); }
    catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogWarning(ex, "The port could not be written to {File}", paths.PortFile); }
    log.LogInformation("FanPilot service listening on http://127.0.0.1:{Port}/ (data: {Data}, elevated: {Elevated})",
        port, paths.DataDir, Environment.IsPrivilegedProcess);
    if (port != wantedPort)
        app.Services.GetRequiredService<Journal>().Add("warning", "service", $"Port {wantedPort} is used by another program, so the dashboard is at http://localhost:{port} for now. You can choose another port in Settings.");
});

await app.RunAsync();
return Environment.ExitCode;

/// <summary>The name that keeps a second service away. Any program may use it, so for a service with full rights only one held by such a program counts.</summary>
internal static class InstanceLock
{
    private static readonly SecurityIdentifier Administrators = new(WellKnownSidType.BuiltinAdministratorsSid, null), LocalSystem = new(WellKnownSidType.LocalSystemSid, null);

    public static Mutex? Take(string name, TimeSpan wait, out bool owned, out bool blocked)
    {
        owned = blocked = false;
        Mutex? m = null;
        MutexSecurity? own = null;
        if (Environment.IsPrivilegedProcess)
        {
            // Without this the owner can be the person who started it, just as for a program without administrator rights.
            own = new MutexSecurity();
            own.SetOwner(Administrators);
            foreach (var who in new[] { Administrators, LocalSystem }) own.AddAccessRule(new MutexAccessRule(who, MutexRights.FullControl, AccessControlType.Allow));
        }
        try
        {
            m = MutexAcl.Create(false, name, out _, own);
            owned = m.WaitOne(wait);
        }
        catch (AbandonedMutexException) { owned = true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException) { /* held by somebody else, see below */ }
        if (!owned && Environment.IsPrivilegedProcess && !HeldByAdministrator(name)) owned = blocked = true;
        return m;
    }

    private static bool HeldByAdministrator(string name)
    {
        try
        {
            using var m = MutexAcl.OpenExisting(name, MutexRights.ReadPermissions);
            var owner = m.GetAccessControl().GetOwner(typeof(SecurityIdentifier));
            return Administrators.Equals(owner) || LocalSystem.Equals(owner);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or WaitHandleCannotBeOpenedException or IOException) { return false; } // administrators may read this of their own
    }
}

/// <summary>Which names a browser on the network may use for this PC. Any other could be a web page pointing its own name at it.</summary>
internal static class OwnNames
{
    private static (long At, HashSet<string> Names)? _known;

    public static bool Contains(string host)
    {
        if (IPAddress.TryParse(host, out _)) return true;
        if (_known is not { } k || Environment.TickCount64 - k.At > 60_000) _known = k = (Environment.TickCount64, Read());
        return k.Names.Contains(host.TrimEnd('.'));
    }

    private static HashSet<string> Read()
    {
        // MachineName is cut off after 15 characters; browsers get the full name.
        var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { Environment.MachineName };
        var suffixes = new HashSet<string>(StringComparer.OrdinalIgnoreCase) { "local", "lan", "home", "home.arpa", "localdomain", "internal", "fritz.box" };
        try
        {
            names.Add(Dns.GetHostName().Split('.')[0]);
            suffixes.Add(System.Net.NetworkInformation.IPGlobalProperties.GetIPGlobalProperties().DomainName);
            foreach (var nic in System.Net.NetworkInformation.NetworkInterface.GetAllNetworkInterfaces()) suffixes.Add(nic.GetIPProperties().DnsSuffix);
        }
        catch (Exception ex) when (ex is System.Net.NetworkInformation.NetworkInformationException or System.Net.Sockets.SocketException) { /* the usual ones have to do */ }
        suffixes.Remove("");
        return names.Concat(names.SelectMany(n => suffixes.Select(s => n + "." + s))).ToHashSet(StringComparer.OrdinalIgnoreCase);
    }
}

/// <summary>Hourly retention pruning, and saving settings again that could not be saved.</summary>
internal sealed class Maintenance(HistoryStore db, ConfigStore config, AppPaths paths, ILogger<Maintenance> log) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            for (int minute = 0; ; minute++)
            {
                await Task.Delay(TimeSpan.FromMinutes(1), ct);
                try
                {
                    config.RetrySave();
                    db.TryUseFile();
                    db.ReplaceDamaged();
                    db.FinishDeleting();
                    TimeZoneInfo.ClearCachedData(); // the PC may have moved to another time zone
                    if (minute % 60 != 1) continue;
                    db.Purge(config.Current);
                    DeleteOldLogs();
                    log.LogDebug("History pruned");
                }
                // An exception that leaves this method would stop the whole service, and fan control with it.
                catch (Exception ex) { log.LogWarning(ex, "Maintenance failed; trying again later"); }
            }
        }
        catch (OperationCanceledException) { config.RetrySave(); }
    }

    /// <summary>NSSM starts a new log at 5 MB and renames the old one, but never deletes any.</summary>
    private void DeleteOldLogs()
    {
        try
        {
            var dir = new DirectoryInfo(paths.LogDir);
            if (dir.LinkTarget != null) return;
            foreach (var old in dir.GetFiles("service-*.log").OrderByDescending(f => f.LastWriteTimeUtc).Skip(5)) old.Delete();
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { log.LogDebug(ex, "Old logs could not be deleted"); }
    }
}
