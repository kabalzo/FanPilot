using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace FanPilot.Tray;

internal sealed record ProfileRef(string Id, string Name);
internal sealed record CommonInfo(ProfileRef? Profile, List<ProfileRef>? Profiles, bool ControlEnabled, bool KeepCool, string? Unit, string? Theme, string? Accent, bool InstallUpdate = false);
internal sealed record UpdateState(string? Phase, string? Version, string? Sha256);
internal sealed record SafetyInfo(bool Active, string? Reason);
internal sealed record IconInfo(string Id, string Label, string Text, string Type, float? C, float Value, int Sev);
internal sealed record ItemInfo(string Id, string Label, string Text, string Type, float? C, double? Pct, string? Sub, int Sev);
internal sealed record GroupInfo(string Title, List<ItemInfo> Items);
internal sealed record ProblemInfo(string Level, string Kind, string Message);
internal sealed record AlertInfo(string Name, string Level, string Message);
internal sealed record Summary(
    bool Ready, string? Status, CommonInfo? Common, long? BoostUntil, SafetyInfo? Safety, IconInfo? Icon,
    List<GroupInfo>? Groups, List<AlertInfo>? Alerts, int Managed, List<string>? Conflicts, string? Job, string? Tooltip, List<ProblemInfo>? Problems = null);
internal sealed record EventRow(long Id, long Ts, string Level, string Kind, string Message, string? SensorId, double? Value);

/// <summary>Talks to the FanPilot service's local HTTP API.</summary>
internal sealed class ServiceClient : IDisposable
{
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);
    private readonly HttpClient _http;
    private readonly string? _override;

    public Uri BaseUri { get; private set; }

    public ServiceClient(string? overrideUrl)
    {
        _override = overrideUrl;
        _http = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(1.5),
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            UseProxy = false,
        })
        { Timeout = TimeSpan.FromSeconds(4) };
        _http.DefaultRequestHeaders.Add("X-FanPilot", "1");
        BaseUri = Candidates()[0];
    }

    /// <summary>Goes to the port where the service answers now (it may have changed in Settings). Returns whether that is another one.</summary>
    public async Task<bool> RediscoverAsync()
    {
        foreach (var uri in Candidates())
        {
            if (!await PingAsync(uri)) continue;
            if (uri == BaseUri) return false;
            BaseUri = uri;
            return true;
        }
        return false; // nothing answers: keep the one that worked last
    }

    /// <summary>True for an address on this PC where the service is or will be.</summary>
    public bool Knows(Uri uri) => uri.IsLoopback && uri.Scheme == "http" && (uri.Port == BaseUri.Port || Candidates().Any(c => c.Port == uri.Port));

    /// <summary>Where the service said it listens, then the port from the settings, then the usual one.</summary>
    private List<Uri> Candidates()
    {
        if (!string.IsNullOrWhiteSpace(_override)) return [new Uri(_override.TrimEnd('/') + "/")];
        var ports = new List<int>();
        void Add(int port) { if (port is > 0 and < 65536 && !ports.Contains(port)) ports.Add(port); }
        var data = Environment.GetEnvironmentVariable("FANPILOT_DATA");
        if (string.IsNullOrWhiteSpace(data))
            data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
        try { if (int.TryParse(File.ReadAllText(Path.Combine(data, "port.txt")), out var p)) Add(p); }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { /* an older service */ }
        try
        {
            using var doc = JsonDocument.Parse(File.ReadAllText(Path.Combine(data, "config.json")), new JsonDocumentOptions { AllowTrailingCommas = true, CommentHandling = JsonCommentHandling.Skip });
            if (doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var v)) Add(v);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or JsonException or InvalidOperationException) { /* no settings yet */ }
        Add(47815);
        return ports.ConvertAll(p => new Uri($"http://127.0.0.1:{p}/"));
    }

    /// <summary>True when the service answers.</summary>
    public Task<bool> PingAsync() => PingAsync(BaseUri);

    private async Task<bool> PingAsync(Uri uri)
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var r = await _http.GetAsync(new Uri(uri, "api/status"), cts.Token);
            if (!r.IsSuccessStatusCode) return false;
            // Some other program may have the port.
            using var doc = JsonDocument.Parse(await r.Content.ReadAsStringAsync(cts.Token));
            return doc.RootElement.ValueKind == JsonValueKind.Object && doc.RootElement.TryGetProperty("pawnIO", out _);
        }
        catch { return false; }
    }

    public async Task<Summary?> SummaryAsync(CancellationToken ct = default) =>
        await _http.GetFromJsonAsync<Summary>(new Uri(BaseUri, "api/summary"), Json, ct);

    public async Task<List<EventRow>> EventsAsync(long sinceId, int limit, CancellationToken ct = default) =>
        await _http.GetFromJsonAsync<List<EventRow>>(new Uri(BaseUri, $"api/events?since={sinceId}&limit={limit}"), Json, ct) ?? [];

    public async Task<UpdateState?> UpdateAsync() =>
        await _http.GetFromJsonAsync<UpdateState>(new Uri(BaseUri, "api/updates"), Json);

    public async Task PostAsync(string path, object? body = null)
    {
        using var content = new StringContent(JsonSerializer.Serialize(body ?? new { }, Json), Encoding.UTF8, "application/json");
        using var r = await _http.PostAsync(new Uri(BaseUri, path.TrimStart('/')), content);
        if (!r.IsSuccessStatusCode)
        {
            var text = await r.Content.ReadAsStringAsync();
            string msg = r.ReasonPhrase ?? "Request failed";
            try { using var d = JsonDocument.Parse(text); if (d.RootElement.TryGetProperty("error", out var e)) msg = e.GetString() ?? msg; } catch { /* not JSON */ }
            throw new InvalidOperationException(msg);
        }
    }

    public void Dispose() => _http.Dispose();
}
