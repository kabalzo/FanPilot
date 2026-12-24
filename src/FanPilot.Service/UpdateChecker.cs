using System.Net;
using System.Text.Json;
using FanPilot.Service.Config;

namespace FanPilot.Service;

/// <summary>
/// Asks GitHub for the newest FanPilot release: once when the service starts and once each time the tray app
/// launches (with Fast Startup the service hibernates instead of starting again), only when the setting is on.
/// Settings can also check on demand.
/// </summary>
public sealed class UpdateChecker(ConfigStore config, IHostApplicationLifetime life, ILogger<UpdateChecker> log) : IHostedService
{
    public const string ReleasesUrl = "https://github.com/kabalzo/FanPilot/releases/latest";
    private const string ApiUrl = "https://api.github.com/repos/kabalzo/FanPilot/releases/latest";

    /// <summary>The service and the tray start together at boot; that counts as one launch.</summary>
    private static readonly TimeSpan SameLaunch = TimeSpan.FromMinutes(10);
    /// <summary>At boot and sign-in the network is often not up yet.</summary>
    private static readonly TimeSpan[] Attempts = [TimeSpan.Zero, TimeSpan.FromSeconds(30), TimeSpan.FromMinutes(2)];

    private readonly object _gate = new();
    private Task _run = Task.CompletedTask;
    private long? _checkedTick;
    private volatile Version? _latest;

    public static Version Current { get; } = Trim(typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>GitHub has answered since the service started.</summary>
    public bool Checked => _latest != null;
    /// <summary>The newer version, or null when this one is up to date (or not checked yet).</summary>
    public string? Available => _latest is { } v && v > Current ? v.ToString(3) : null;

    public Task StartAsync(CancellationToken ct) { _ = CheckAsync(); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Starts a check unless one is running or has just been done. Never throws.</summary>
    public Task CheckAsync()
    {
        lock (_gate)
        {
            if (!_run.IsCompleted || !config.Current.CheckForUpdates) return _run;
            if (_checkedTick is { } t && Environment.TickCount64 - t < SameLaunch.TotalMilliseconds) return _run;
            return _run = Task.Run(RunAsync);
        }
    }

    /// <summary>Checks right away, even when the automatic check is off. Returns what went wrong, or null.</summary>
    public async Task<string?> CheckNowAsync()
    {
        try
        {
            await UpdateAsync(life.ApplicationStopping);
            return null;
        }
        catch (Exception ex)
        {
            log.LogInformation("Update check failed: {Error}", ex.Message);
            return ex switch
            {
                HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
                    "GitHub is limiting requests from your network. Try again in an hour.",
                HttpRequestException { StatusCode: { } code } => $"GitHub answered with an error ({(int)code}). Try again later.",
                HttpRequestException or OperationCanceledException => "Couldn't reach GitHub. Check your internet connection.",
                _ => "GitHub sent an unexpected answer. Try again later.",
            };
        }
    }

    private async Task UpdateAsync(CancellationToken ct)
    {
        var latest = await FetchAsync(ct);
        lock (_gate)
        {
            _latest = latest;
            _checkedTick = Environment.TickCount64;
        }
        log.LogInformation("Update check: latest release is {Latest}, this is {Current}", latest, Current);
    }

    private async Task RunAsync()
    {
        var ct = life.ApplicationStopping;
        string error = "";
        foreach (var wait in Attempts)
        {
            try
            {
                await Task.Delay(wait, ct);
                if (!config.Current.CheckForUpdates) return;
                await UpdateAsync(ct);
                return;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested) { return; }
            catch (Exception ex) { error = ex.Message; }
        }
        log.LogInformation("Update check failed; trying again at the next launch: {Error}", error);
    }

    private static async Task<Version> FetchAsync(CancellationToken ct)
    {
        // Used once per launch, so nothing is kept open.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 << 20 };
        http.DefaultRequestHeaders.Add("User-Agent", "FanPilot"); // GitHub refuses requests without one
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(ApiUrl, ct));
        return ParseTag(doc.RootElement.GetProperty("tag_name").GetString());
    }

    internal static Version ParseTag(string? tag) =>
        Version.TryParse(tag?.Trim().TrimStart('v', 'V'), out var v) ? Trim(v) : throw new FormatException($"Unexpected release tag \"{tag}\".");

    private static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
