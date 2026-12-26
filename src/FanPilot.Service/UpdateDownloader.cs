using System.Security.Cryptography;

namespace FanPilot.Service;

/// <summary>
/// Downloads the setup program of the newest release to the "updates" folder next to the program, which only
/// administrators can write to (setup makes sure of that), and checks it against the SHA-256 GitHub lists for it. The service never runs it:
/// the tray app does, as the signed-in user, so Windows asks for permission and setup is visible.
/// </summary>
public sealed class UpdateDownloader(UpdateChecker checker, IHostApplicationLifetime life, ILogger<UpdateDownloader> log) : IHostedService
{
    private sealed record Progress(string Phase, Version? Version = null, int Percent = 0, string? Error = null, string? Sha256 = null);

    /// <summary>Must match UpdateLauncher in the tray app.</summary>
    private static readonly string Dir = Path.Combine(AppContext.BaseDirectory, "updates");
    private const string DownloadPrefix = "https://github.com/kabalzo/FanPilot/releases/download/";
    private const long MaxSize = 300L << 20;
    private static readonly TimeSpan Stall = TimeSpan.FromSeconds(30);

    private readonly object _gate = new();
    private volatile Progress _progress = new("idle");
    private TaskCompletionSource? _install;

    /// <summary>For the dashboard; null until GitHub has answered. phase: idle | downloading | ready | error.</summary>
    public object? State()
    {
        if (checker.Latest is not { } latest) return null;
        var p = _progress;
        // A newer release came out after this one was downloaded, its file was replaced on GitHub, or a virus scanner removed the download.
        if (p.Phase == "ready" && (p.Version != latest.Version || p.Sha256 != latest.Sha256 || !File.Exists(Path.Combine(Dir, UpdateChecker.SetupName(latest.Version))))) p = new("idle");
        return new
        {
            available = checker.Available,
            url = UpdateChecker.ReleasesUrl,
            phase = p.Phase,
            version = p.Version?.ToString(3),
            percent = p.Percent,
            error = p.Error,
            sha256 = p.Phase == "ready" ? p.Sha256 : null, // the tray app checks it again right before starting it
        };
    }

    public Task StartAsync(CancellationToken ct) { _ = Task.Run(CleanUpAsync, CancellationToken.None); return Task.CompletedTask; }
    public Task StopAsync(CancellationToken ct) => Task.CompletedTask;

    /// <summary>Starts downloading unless that is already happening.</summary>
    public void Start()
    {
        lock (_gate)
        {
            if (_progress.Phase == "downloading") return;
            _progress = new("downloading", checker.Latest?.Version);
        }
        _ = Task.Run(RunAsync);
    }

    private async Task RunAsync()
    {
        var ct = life.ApplicationStopping;
        try
        {
            // Ask again: the last check may be days old.
            var release = await checker.UpdateAsync(ct);
            if (release.Version <= UpdateChecker.Current) throw new UpdateException("FanPilot is already up to date.");
            if (release.Url == null || release.Sha256 == null || release.Size is <= 0 or > MaxSize ||
                !release.Url.StartsWith(DownloadPrefix, StringComparison.Ordinal))
                throw new UpdateException($"FanPilot {release.Version.ToString(3)} has no setup program that can be downloaded and checked.");

            _progress = new("downloading", release.Version);
            var file = Path.Combine(Dir, UpdateChecker.SetupName(release.Version));
            Directory.CreateDirectory(Dir);
            using var http = new HttpClient { Timeout = Stall };
            http.DefaultRequestHeaders.Add("User-Agent", "FanPilot");
            await FetchAsync(http, release.Url, release.Size, release.Sha256, file, Stall, pct => _progress = new("downloading", release.Version, pct), ct);
            log.LogInformation("Update {Version} downloaded and verified: {File}", release.Version, file);
            _progress = new("ready", release.Version, 100, Sha256: release.Sha256);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested) { }
        catch (Exception ex)
        {
            log.LogWarning("Update download failed: {Error}", ex.Message);
            _progress = new("error", Error: UpdateChecker.Explain(ex));
        }
    }

    /// <summary>Downloads to a temporary name and renames only a file with exactly the expected size and hash.</summary>
    internal static async Task FetchAsync(HttpClient http, string url, long size, string sha256, string file, TimeSpan stall, Action<int> percent, CancellationToken ct)
    {
        var part = file + ".part";
        try
        {
            using var response = await http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, ct);
            response.EnsureSuccessStatusCode();
            using var hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA256);
            long done = 0;
            await using (var input = await response.Content.ReadAsStreamAsync(ct))
            await using (var output = new FileStream(part, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                var buffer = new byte[81920];
                using var idle = CancellationTokenSource.CreateLinkedTokenSource(ct);
                while (true)
                {
                    idle.CancelAfter(stall);
                    int n;
                    try { n = await input.ReadAsync(buffer, idle.Token); }
                    catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or OperationCanceledException)
                    {
                        throw new UpdateException("The download was interrupted. Try again.");
                    }
                    if (n == 0) break;
                    done += n;
                    if (done > size) break;
                    hash.AppendData(buffer, 0, n);
                    await output.WriteAsync(buffer.AsMemory(0, n), ct);
                    percent((int)(done * 100 / size));
                }
            }
            if (done != size || !Convert.ToHexString(hash.GetHashAndReset()).Equals(sha256, StringComparison.OrdinalIgnoreCase))
                throw new UpdateException("The downloaded file doesn't match the one on GitHub, so it was deleted. Try again.");
            for (int i = 0; ; i++)
            {
                try { File.Move(part, file, true); break; }
                catch (Exception ex) when (i < 40 && ex is IOException or UnauthorizedAccessException) { await Task.Delay(250, ct); } // a virus scanner looks at it
            }
        }
        finally
        {
            try { File.Delete(part); } catch { /* removed at the next start */ }
        }
    }

    /// <summary>Removes earlier downloads. Right after an update, setup may still be open for a while.</summary>
    private async Task CleanUpAsync()
    {
        for (int i = 0; i < 30 && !life.ApplicationStopping.IsCancellationRequested; i++)
        {
            lock (_gate)
            {
                if (_progress.Phase != "idle" || !Directory.Exists(Dir)) return;
                try { Directory.Delete(Dir, true); return; }
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* in use */ }
            }
            try { await Task.Delay(TimeSpan.FromMinutes(1), life.ApplicationStopping); } catch (OperationCanceledException) { return; }
        }
    }

    // ---- "Install" clicked in a normal browser: the page can't start programs, so the tray app is asked to.

    public bool InstallRequested => Volatile.Read(ref _install) != null;

    /// <summary>Returns what went wrong, or null once the tray app has taken over.</summary>
    public async Task<string?> RequestInstallAsync()
    {
        if (_progress.Phase != "ready") return "The update isn't downloaded yet.";
        var tcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Volatile.Write(ref _install, tcs);
        await Task.WhenAny(tcs.Task, Task.Delay(8000));
        Interlocked.CompareExchange(ref _install, null, tcs);
        return tcs.Task.IsCompleted ? null : "The FanPilot tray app isn't running. Open FanPilot from the Start menu, then try again.";
    }

    /// <summary>True for the first tray app that asks (several users can be signed in).</summary>
    public bool ClaimInstall()
    {
        var tcs = Interlocked.Exchange(ref _install, null);
        return tcs != null && tcs.TrySetResult();
    }
}

/// <summary>A failure whose message is meant for the user.</summary>
public sealed class UpdateException(string message) : Exception(message);
