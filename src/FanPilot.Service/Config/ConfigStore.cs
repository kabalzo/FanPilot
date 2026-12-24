using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanPilot.Service.Config;

public static class Json
{
    public static readonly JsonSerializerOptions File = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);
}

/// <summary>
/// Thread-safe configuration holder. Readers get an immutable snapshot (never mutated after publish);
/// writers go through <see cref="Mutate"/>, which clones, applies, validates, saves and publishes.
/// </summary>
public sealed class ConfigStore
{
    private readonly string _path;
    private readonly ILogger _log;
    private readonly object _gate = new();
    private AppConfig _current;
    private int _version;

    public ConfigStore(AppPaths paths, ILogger<ConfigStore> log)
    {
        _path = paths.ConfigFile;
        _log = log;
        _current = Load();
        Normalize(_current);
        Save(_current);
    }

    public AppConfig Current => Volatile.Read(ref _current);
    public int Version => Volatile.Read(ref _version);
    public event Action<AppConfig>? Changed;

    public AppConfig Mutate(Action<AppConfig> change)
    {
        AppConfig next;
        lock (_gate)
        {
            next = Clone(_current);
            change(next);
            Normalize(next);
            Save(next);
            Volatile.Write(ref _current, next);
            Interlocked.Increment(ref _version);
        }
        try { Changed?.Invoke(next); } catch (Exception ex) { _log.LogWarning(ex, "Config change handler failed"); }
        return next;
    }

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Json.Compact), Json.Compact)!;

    private AppConfig Load()
    {
        try
        {
            if (File.Exists(_path))
            {
                var cfg = JsonSerializer.Deserialize<AppConfig>(File.ReadAllText(_path), Json.File);
                if (cfg != null) return cfg;
            }
        }
        catch (Exception ex)
        {
            var bad = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
            _log.LogError(ex, "config.json could not be read; moved to {Bad} and starting with defaults", bad);
            try { File.Move(_path, bad, true); } catch { /* ignore */ }
        }
        return new AppConfig();
    }

    private void Save(AppConfig cfg)
    {
        try
        {
            var tmp = _path + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(cfg, Json.File));
            File.Move(tmp, _path, true);
        }
        catch (Exception ex)
        {
            _log.LogError(ex, "Failed to save config");
        }
    }

    private static double Clamp(double v, double lo, double hi) => double.IsFinite(v) ? Math.Clamp(v, lo, hi) : lo;

    /// <summary>Repairs and clamps anything a hand-edited or older config might get wrong.</summary>
    public static void Normalize(AppConfig c)
    {
        c.Port = Math.Clamp(c.Port, 1024, 65535);
        c.PollIntervalMs = Math.Clamp(c.PollIntervalMs, 250, 10_000);
        c.LogIntervalSec = Math.Clamp(c.LogIntervalSec, 1, 300);
        c.ProcessIntervalSec = Math.Clamp(c.ProcessIntervalSec, 2, 120);
        c.RawRetentionDays = Math.Clamp(c.RawRetentionDays, 1, 60);
        c.MinuteRetentionDays = Math.Clamp(c.MinuteRetentionDays, 1, 730);
        c.HourRetentionDays = Math.Clamp(c.HourRetentionDays, 1, 3650 * 2);
        c.ProcessRetentionDays = Math.Clamp(c.ProcessRetentionDays, 1, 730);
        c.EventRetentionDays = Math.Clamp(c.EventRetentionDays, 1, 3650);
        c.TemperatureUnit = c.TemperatureUnit?.ToUpperInvariant() == "F" ? "F" : "C";
        c.Ui ??= new UiPrefs();
        if (c.Ui.Theme is not ("dark" or "light" or "system")) c.Ui.Theme = "dark";
        c.Hardware ??= new HardwareToggles();
        c.Safety ??= new SafetyConfig();
        c.Safety.CpuCritical = Clamp(c.Safety.CpuCritical, 60, 115);
        c.Safety.GpuCritical = Clamp(c.Safety.GpuCritical, 60, 115);
        c.Safety.ReleaseDelta = Clamp(c.Safety.ReleaseDelta, 1, 30);
        c.TempRanges = Hardware.TempBands.Normalize(c.TempRanges);
        c.SensorPrefs ??= new();
        c.ControlMeta ??= new();
        c.CoolFits = (c.CoolFits ?? new()).Where(x => x.Value != null && double.IsFinite(x.Value.F) && double.IsFinite(x.Value.Sd))
            .ToDictionary(x => x.Key, x => new CoolFit { F = Clamp(x.Value.F, 0.005, 0.5), Sd = Clamp(x.Value.Sd, 0.01, 0.5), N = Math.Max(0, x.Value.N) });
        c.DashboardSensors ??= new();
        c.TraySensors ??= new();
        c.Alerts ??= new();
        c.Profiles ??= new();

        if (c.Profiles.Count == 0)
            c.Profiles.Add(new FanProfile { Id = "default", Name = "Default" });
        var seen = new HashSet<string>();
        foreach (var p in c.Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || !seen.Add(p.Id)) { p.Id = Guid.NewGuid().ToString("n")[..10]; seen.Add(p.Id); }
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? "Profile" : p.Name.Trim();
            p.Curves ??= new();
            p.Controls ??= new();
            var curveIds = new HashSet<string>();
            foreach (var cv in p.Curves)
            {
                if (string.IsNullOrWhiteSpace(cv.Id) || !curveIds.Add(cv.Id)) { cv.Id = Guid.NewGuid().ToString("n")[..10]; curveIds.Add(cv.Id); }
                cv.Type = cv.Type is "graph" or "linear" or "flat" or "trigger" or "target" or "mix" ? cv.Type : "graph";
                cv.Sensors ??= new();
                cv.CurveIds ??= new();
                cv.Points ??= new();
                cv.Points = cv.Points
                    .Where(pt => double.IsFinite(pt.T) && double.IsFinite(pt.P))
                    .Select(pt => new CurvePoint { T = Clamp(pt.T, -20, 150), P = Clamp(pt.P, 0, 100) })
                    .OrderBy(pt => pt.T).ToList();
                cv.Hysteresis = Clamp(cv.Hysteresis, 0, 20);
                cv.ResponseTimeSec = Clamp(cv.ResponseTimeSec, 0, 60);
                cv.MinPercent = Clamp(cv.MinPercent, 0, 100);
                cv.MaxPercent = Clamp(cv.MaxPercent, 0, 100);
                cv.Percent = Clamp(cv.Percent, 0, 100);
                cv.IdlePercent = Clamp(cv.IdlePercent, 0, 100);
                cv.LoadPercent = Clamp(cv.LoadPercent, 0, 100);
                cv.Aggressiveness = Clamp(cv.Aggressiveness, 1, 10);
                if (cv.TargetHigh < cv.TargetLow) (cv.TargetLow, cv.TargetHigh) = (cv.TargetHigh, cv.TargetLow);
                if (cv.LoadTemp < cv.IdleTemp) (cv.IdleTemp, cv.LoadTemp) = (cv.LoadTemp, cv.IdleTemp);
                if (cv.SensorAgg is not ("max" or "avg" or "min")) cv.SensorAgg = "max";
                if (cv.MixFunc is not ("max" or "min" or "avg" or "sum")) cv.MixFunc = "max";
            }
            p.Controls = p.Controls
                .Where(ct => !string.IsNullOrWhiteSpace(ct.ControlId))
                .GroupBy(ct => ct.ControlId).Select(g => g.Last()).ToList();
            foreach (var ct in p.Controls)
            {
                ct.Mode = ct.Mode is "default" or "manual" or "curve" ? ct.Mode : "default";
                ct.ManualPercent = Clamp(ct.ManualPercent, 0, 100);
                ct.MinPercent = Clamp(ct.MinPercent, 0, 100);
                ct.MaxPercent = Clamp(ct.MaxPercent, 0, 100);
                if (ct.MaxPercent < ct.MinPercent) ct.MaxPercent = ct.MinPercent;
                ct.Offset = Clamp(ct.Offset, -100, 100);
                ct.ZeroRpmBelow = Clamp(ct.ZeroRpmBelow, 0, 100);
                ct.StartBoostPercent = Clamp(ct.StartBoostPercent, 0, 100);
                ct.StepUpPerSec = Clamp(ct.StepUpPerSec, 0, 100);
                ct.StepDownPerSec = Clamp(ct.StepDownPerSec, 0, 100);
                if (ct.CurveId != null && !curveIds.Contains(ct.CurveId)) ct.CurveId = null;
                if (ct.Mode == "curve" && ct.CurveId == null) ct.Mode = "default";
            }
        }
        if (!c.Profiles.Any(p => p.Id == c.ActiveProfileId)) c.ActiveProfileId = c.Profiles[0].Id;

        foreach (var a in c.Alerts)
        {
            if (string.IsNullOrWhiteSpace(a.Id)) a.Id = Guid.NewGuid().ToString("n")[..10];
            a.Op = a.Op == "below" ? "below" : "above";
            a.Level = a.Level is "info" or "critical" ? a.Level : "warning";
            a.DurationSec = Clamp(a.DurationSec, 0, 3600);
        }
    }
}
