using System.Net;
using System.Text.Json;
using FanPilot.Service.Config;

namespace FanPilot.Service;

/// <summary>A release on GitHub. Url, Size and Sha256 describe its setup program, if it has one.</summary>
public sealed record Release(Version Version, string? Url, long Size, string? Sha256);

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
    /// <summary>When <see cref="_latest"/> was first seen.</summary>
    private long _latestTick;
    private volatile Release? _latest;

    public static Version Current { get; } = Trim(typeof(UpdateChecker).Assembly.GetName().Version ?? new Version(0, 0, 0));

    /// <summary>The newest release, or null until GitHub has answered since the service started.</summary>
    public Release? Latest => _latest;
    /// <summary>The newer version, or null when this one is up to date (or not checked yet).</summary>
    public string? Available => _latest is { } r && r.Version > Current ? r.Version.ToString(3) : null;
    public static string SetupName(Version v) => $"FanPilot-{v.ToString(3)}-Setup.exe";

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
            return Explain(ex);
        }
    }

    /// <summary>A failed check or download, in words for the user.</summary>
    internal static string Explain(Exception ex) => ex switch
    {
        UpdateException => ex.Message,
        HttpRequestException { StatusCode: HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests } =>
            "GitHub is limiting requests from your network. Try again in an hour.",
        HttpRequestException { StatusCode: { } code } => $"GitHub answered with an error ({(int)code}). Try again later.",
        HttpRequestException or OperationCanceledException => "Couldn't reach GitHub. Check your internet connection.",
        IOException or UnauthorizedAccessException => "The update couldn't be saved: " + ex.Message,
        _ => "GitHub sent an unexpected answer. Try again later.",
    };

    internal async Task<Release> UpdateAsync(CancellationToken ct)
    {
        var latest = await FetchAsync(ct);
        lock (_gate)
        {
            // GitHub's cached answers can be a minute or two behind: don't go back to an older release. After that, the newer one was withdrawn.
            if (_latest is { } known && known.Version > latest.Version && Environment.TickCount64 - _latestTick < 600_000) latest = known;
            if (_latest?.Version != latest.Version) _latestTick = Environment.TickCount64;
            _latest = latest;
            _checkedTick = Environment.TickCount64;
        }
        log.LogInformation("Update check: latest release is {Latest}, this is {Current}", latest.Version, Current);
        return latest;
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

    private static async Task<Release> FetchAsync(CancellationToken ct)
    {
        // Used once per launch, so nothing is kept open.
        using var http = new HttpClient { Timeout = TimeSpan.FromSeconds(15), MaxResponseContentBufferSize = 4 << 20 };
        http.DefaultRequestHeaders.Add("User-Agent", "FanPilot"); // GitHub refuses requests without one
        http.DefaultRequestHeaders.Add("Accept", "application/vnd.github+json");
        using var doc = JsonDocument.Parse(await http.GetByteArrayAsync(ApiUrl, ct));
        var version = ParseTag(doc.RootElement.GetProperty("tag_name").GetString());
        foreach (var a in doc.RootElement.GetProperty("assets").EnumerateArray())
        {
            if (!string.Equals(a.GetProperty("name").GetString(), SetupName(version), StringComparison.OrdinalIgnoreCase)) continue;
            var digest = a.TryGetProperty("digest", out var d) ? d.GetString() : null;
            return new Release(version, a.GetProperty("browser_download_url").GetString(), a.GetProperty("size").GetInt64(),
                digest?.StartsWith("sha256:", StringComparison.Ordinal) == true ? digest[7..] : null);
        }
        return new Release(version, null, 0, null);
    }

    internal static Version ParseTag(string? tag) =>
        Version.TryParse(tag?.Trim().TrimStart('v', 'V'), out var v) ? Trim(v) : throw new FormatException($"Unexpected release tag \"{tag}\".");

    private static Version Trim(Version v) => new(v.Major, v.Minor, Math.Max(v.Build, 0));
}
