using System.Net.Http.Json;
using System.Text;
using System.Text.Json;

namespace FanPilot.Tray;

internal sealed record ProfileRef(string Id, string Name);
internal sealed record CommonInfo(ProfileRef? Profile, List<ProfileRef>? Profiles, bool ControlEnabled, bool KeepCool, string? Unit, string? Theme, string? Accent, bool InstallUpdate = false);
internal sealed record UpdateState(string? Phase, string? Version);
internal sealed record SafetyInfo(bool Active, string? Reason);
internal sealed record IconInfo(string Id, string Label, string Text, string Type, float? C, float Value, int Sev);
internal sealed record ItemInfo(string Id, string Label, string Text, string Type, float? C, double? Pct, string? Sub, int Sev);
internal sealed record GroupInfo(string Title, List<ItemInfo> Items);
internal sealed record AlertInfo(string Name, string Level, string Message);
internal sealed record Summary(
    bool Ready, string? Status, CommonInfo? Common, long? BoostUntil, SafetyInfo? Safety, IconInfo? Icon,
    List<GroupInfo>? Groups, List<AlertInfo>? Alerts, int Managed, List<string>? Conflicts, string? Job, string? Tooltip);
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
        BaseUri = Discover();
    }

    /// <summary>Re-reads the service port from its config (it may have changed in Settings).</summary>
    public void Rediscover() => BaseUri = Discover();

    private Uri Discover()
    {
        if (!string.IsNullOrWhiteSpace(_override)) return new Uri(_override.TrimEnd('/') + "/");
        int port = 47815;
        try
        {
            var data = Environment.GetEnvironmentVariable("FANPILOT_DATA");
            if (string.IsNullOrWhiteSpace(data))
                data = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
            var file = Path.Combine(data, "config.json");
            if (File.Exists(file))
            {
                using var doc = JsonDocument.Parse(File.ReadAllText(file));
                if (doc.RootElement.TryGetProperty("port", out var p) && p.TryGetInt32(out var v) && v is > 0 and < 65536) port = v;
            }
        }
        catch { /* fall back to the default port */ }
        return new Uri($"http://127.0.0.1:{port}/");
    }

    /// <summary>True when the service answers.</summary>
    public async Task<bool> PingAsync()
    {
        try
        {
            using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(2));
            using var r = await _http.GetAsync(new Uri(BaseUri, "api/status"), cts.Token);
            return r.IsSuccessStatusCode;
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
