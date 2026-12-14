namespace FanPilot.Service.Storage;

/// <summary>User-visible event journal (alerts, safety, fan changes, service lifecycle). Persisted to SQLite.</summary>
public sealed class Journal(HistoryStore db, ILogger<Journal> log)
{
    public void Add(string level, string kind, string message, string? sensorId = null, double? value = null)
    {
        db.InsertEvent(DateTimeOffset.UtcNow, level, kind, message, sensorId, value);
        var lvl = level switch { "critical" => LogLevel.Error, "warning" => LogLevel.Warning, _ => LogLevel.Information };
        log.Log(lvl, "[{Kind}] {Message}", kind, message);
    }
}
