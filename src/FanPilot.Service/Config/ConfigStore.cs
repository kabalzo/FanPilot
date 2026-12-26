using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace FanPilot.Service.Config;

public static class Json
{
    public static readonly JsonSerializerOptions File = new(JsonSerializerDefaults.Web)
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
        Converters = { new RealNumber() },
    };

    public static readonly JsonSerializerOptions Compact = new(JsonSerializerDefaults.Web);

    /// <summary>For settings: a number may be in quotes, but "NaN" isn't one. It would pass for the lowest possible speed or limit.</summary>
    public sealed class RealNumber : JsonConverter<double>
    {
        public override double Read(ref Utf8JsonReader reader, Type type, JsonSerializerOptions options)
        {
            if (reader.TokenType == JsonTokenType.Number) return reader.GetDouble();
            if (reader.TokenType == JsonTokenType.String && double.TryParse(reader.GetString(), NumberStyles.Float, CultureInfo.InvariantCulture, out var v) && double.IsFinite(v)) return v;
            throw new JsonException("A number is expected here.");
        }

        public override void Write(Utf8JsonWriter writer, double value, JsonSerializerOptions options) => writer.WriteNumberValue(value);
    }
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
    private volatile string? _saveError;

    public ConfigStore(AppPaths paths, ILogger<ConfigStore> log)
    {
        _path = paths.ConfigFile;
        _log = log;
        _current = Load();
        Normalize(_current);
        Save(Serialize(_current));
    }

    public AppConfig Current => Volatile.Read(ref _current);
    public int Version => Volatile.Read(ref _version);
    /// <summary>Why the settings in use are not on disk, or null when they are.</summary>
    public string? SaveError => _saveError;
    /// <summary>What went wrong while loading the settings, for the event log.</summary>
    public string? LoadProblem { get; private set; }
    public event Action<AppConfig>? Changed;

    public AppConfig Mutate(Action<AppConfig> change)
    {
        AppConfig next;
        lock (_gate)
        {
            next = Clone(_current);
            change(next);
            Normalize(next);
            var text = Serialize(next); // before publishing: a config that can't be written must never be used
            Save(text);
            Volatile.Write(ref _current, next);
            Interlocked.Increment(ref _version);
        }
        try { Changed?.Invoke(next); } catch (Exception ex) { _log.LogWarning(ex, "Config change handler failed"); }
        return next;
    }

    /// <summary>Tries again after a failed save.</summary>
    public void RetrySave()
    {
        if (_saveError == null) return;
        lock (_gate) Save(Serialize(_current));
    }

    public static T Clone<T>(T value) =>
        JsonSerializer.Deserialize<T>(JsonSerializer.SerializeToUtf8Bytes(value, Json.Compact), Json.Compact)!;

    private static string Serialize(AppConfig cfg) => JsonSerializer.Serialize(cfg, Json.File);

    // ------------------------------------------------------------------ files

    private static string BackupOf(string path) => path + ".bak";

    /// <summary>Reads a file that another program (a backup, a virus scanner) may be holding for a moment.</summary>
    private static string ReadPatiently(string path)
    {
        for (int i = 0; ; i++)
        {
            try { return File.ReadAllText(path); }
            catch (Exception ex) when (i < 20 && ex is IOException or UnauthorizedAccessException && ex is not (FileNotFoundException or DirectoryNotFoundException)) { Thread.Sleep(250); }
        }
    }

    // Forgiving about what people leave behind when they edit the file.
    private static readonly JsonSerializerOptions Reading = new(Json.File) { AllowTrailingCommas = true, ReadCommentHandling = JsonCommentHandling.Skip };
    private static AppConfig? Parse(string text) => JsonSerializer.Deserialize<AppConfig>(text, Reading);

    /// <summary>The settings as <see cref="ConfigStore"/> will load them, without repairing any file (used before logging is up).</summary>
    public static AppConfig Peek(string path)
    {
        foreach (var file in new[] { path, BackupOf(path) })
        {
            try
            {
                if (File.Exists(file) && Parse(ReadPatiently(file)) is { } cfg) { Normalize(cfg); return cfg; }
            }
            catch { /* try the backup; ConfigStore reports the problem */ }
        }
        var fresh = new AppConfig();
        Normalize(fresh);
        return fresh;
    }

    private AppConfig Load()
    {
        string? text = null;
        try { if (File.Exists(_path)) text = ReadPatiently(_path); }
        catch (Exception ex)
        {
            // The file is there but can't be read. It is probably fine, so never replace it: stop, and let the service manager retry.
            _log.LogCritical(ex, "config.json is in use by another program or can't be read; not starting without your settings");
            throw;
        }
        if (text != null)
        {
            try
            {
                if (Parse(text) is { } cfg) return cfg;
                throw new JsonException("The file is empty.");
            }
            catch (Exception ex) when (ex is JsonException or NotSupportedException)
            {
                var bad = _path + ".corrupt-" + DateTime.Now.ToString("yyyyMMdd-HHmmss");
                _log.LogError(ex, "config.json is damaged; moved to {Bad}", bad);
                try { File.Move(_path, bad, true); } catch { /* it is overwritten below */ }
                LoadProblem = $"The settings file was damaged, so FanPilot started with default settings. The damaged file was kept as {Path.GetFileName(bad)}.";
            }
        }
        var backup = BackupOf(_path);
        try
        {
            if (File.Exists(backup) && Parse(ReadPatiently(backup)) is { } old)
            {
                _log.LogWarning("Using the previous settings from {Backup}", backup);
                LoadProblem ??= "The settings file was missing, so FanPilot uses the settings from before the last change (config.json.bak). To reset FanPilot, delete both files while the service is stopped.";
                LoadProblem = LoadProblem.Replace("with default settings", "with the settings from before the last change");
                return old;
            }
        }
        catch (Exception ex) { _log.LogError(ex, "The settings backup can't be read either; starting with defaults"); }
        return new AppConfig();
    }

    /// <summary>Written to disk completely before it replaces the old file, which is kept as config.json.bak.</summary>
    private void Save(string text)
    {
        try
        {
            if (_saveError == null && Unchanged(text)) return;
            var tmp = _path + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                f.Write(System.Text.Encoding.UTF8.GetBytes(text));
                f.Flush(flushToDisk: true);
            }
            for (int i = 0; ; i++)
            {
                try
                {
                    if (File.Exists(_path)) File.Replace(tmp, _path, BackupOf(_path), ignoreMetadataErrors: true);
                    else File.Move(tmp, _path);
                    break;
                }
                // A virus scanner or a backup has it open for a moment. After a failure the next tries don't wait again.
                catch (Exception ex) when (ex is IOException or UnauthorizedAccessException && File.Exists(tmp) && _saveError == null && i < 10) { Thread.Sleep(100); }
                catch (IOException) when (File.Exists(tmp)) { File.Move(tmp, _path, true); break; }
            }
            _saveError = null;
        }
        catch (Exception ex)
        {
            if (_saveError == null) _log.LogError(ex, "Failed to save config");
            _saveError = ex.Message;
        }
    }

    private bool Unchanged(string text)
    {
        try { return File.Exists(_path) && File.ReadAllText(_path) == text; }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException) { return false; } // in use for a moment: writing waits for that
    }

    // ------------------------------------------------------------------ validation

    private const int MaxName = 100, MaxId = 300;

    private static double Clamp(double v, double lo, double hi) => double.IsNaN(v) ? lo : Math.Clamp(v, lo, hi);

    private static double? ClampOpt(double? v, double lo, double hi) => v is double d ? Clamp(d, lo, hi) : null;
    private static string NewId() => Guid.NewGuid().ToString("n")[..10];
    private static string? Cut(string? s, int max) => s == null || s.Length <= max ? s : s[..max];

    /// <summary>A list without empty entries, and no longer than anyone could need.</summary>
    private static List<string> Ids(List<string>? ids, int max) =>
        (ids ?? []).Where(x => !string.IsNullOrWhiteSpace(x) && x.Length <= MaxId).Distinct().Take(max).ToList();

    private static Dictionary<string, T> Entries<T>(Dictionary<string, T>? d, int max) where T : class =>
        (d ?? []).Where(x => x.Value != null && x.Key.Length <= MaxId).Take(max).ToDictionary(x => x.Key, x => x.Value);

    /// <summary>Repairs and clamps anything a hand-edited or older config might get wrong.</summary>
    public static void Normalize(AppConfig c)
    {
        c.Port = Math.Clamp(c.Port, 1024, 65535);
        c.PollIntervalMs = Math.Clamp(c.PollIntervalMs, 250, 10_000);
        c.LogIntervalSec = Math.Clamp(c.LogIntervalSec, 1, 300);
        c.ProcessIntervalSec = Math.Clamp(c.ProcessIntervalSec, 2, 120);
        c.RawRetentionDays = Math.Clamp(c.RawRetentionDays, 1, 60);
        c.MinuteRetentionDays = Math.Clamp(c.MinuteRetentionDays, 1, 730);
        c.HourRetentionDays = Math.Clamp(c.HourRetentionDays, c.MinuteRetentionDays, 3650 * 2); // long ranges are read from these
        c.ProcessRetentionDays = Math.Clamp(c.ProcessRetentionDays, 1, 730);
        c.EventRetentionDays = Math.Clamp(c.EventRetentionDays, 1, 3650);
        c.TemperatureUnit = c.TemperatureUnit?.ToUpperInvariant() == "F" ? "F" : "C";
        c.Ui ??= new UiPrefs();
        if (c.Ui.Theme is not ("dark" or "light" or "system")) c.Ui.Theme = "dark";
        if (c.Ui.Accent is not { Length: 7 } accent || accent[0] != '#' || !accent.Skip(1).All(char.IsAsciiHexDigit)) c.Ui.Accent = "#3b82f6";
        c.Hardware ??= new HardwareToggles();
        c.Safety ??= new SafetyConfig();
        c.Safety.CpuCritical = Clamp(c.Safety.CpuCritical, 60, SafetyConfig.CpuCeiling);
        c.Safety.GpuCritical = Clamp(c.Safety.GpuCritical, 60, SafetyConfig.GpuCeiling);
        c.Safety.ReleaseDelta = Clamp(c.Safety.ReleaseDelta, 1, 30);
        c.TempRanges = Hardware.TempBands.Normalize(c.TempRanges);
        c.SensorPrefs = Entries(c.SensorPrefs, 5000);
        foreach (var sp in c.SensorPrefs.Values) sp.Name = Cut(sp.Name, MaxName);
        c.ControlMeta = Entries(c.ControlMeta, 500);
        foreach (var m in c.ControlMeta.Values)
        {
            m.Name = Cut(m.Name, MaxName);
            if (m.PairedFanId?.Length > MaxId) m.PairedFanId = null;
            if (m.SeenFanId?.Length > MaxId) m.SeenFanId = null;
            m.Calibration = m.Calibration?.Where(x => x != null).Take(200)
                .Select(x => new CalibrationPoint { Percent = Clamp(x.Percent, 0, 100), Rpm = Clamp(x.Rpm, 0, 100_000) }).ToList();
            m.StopPercent = ClampOpt(m.StopPercent, 0, 100);
            m.StartPercent = ClampOpt(m.StartPercent, 0, 100);
            m.SteadyMin = ClampOpt(m.SteadyMin, 0, 100);
            if (m.FollowerFanIds != null) m.FollowerFanIds = Ids(m.FollowerFanIds, 64) is { Count: > 0 } followers ? followers : null;
        }
        c.CoolFits = Entries(c.CoolFits, 2000).Where(x => double.IsFinite(x.Value.F) && double.IsFinite(x.Value.Sd))
            .ToDictionary(x => x.Key, x => new CoolFit { F = Clamp(x.Value.F, 0.005, 0.5), Sd = Clamp(x.Value.Sd, 0.01, 0.5), N = Math.Max(0, x.Value.N) });
        c.DashboardSensors = Ids(c.DashboardSensors, 200);
        c.TraySensors = Ids(c.TraySensors, 200);
        c.Alerts = (c.Alerts ?? []).Where(x => x != null).Take(200).ToList();
        c.Profiles = (c.Profiles ?? []).Where(x => x != null).Take(50).ToList();

        if (c.Profiles.Count == 0)
            c.Profiles.Add(new FanProfile { Id = "default", Name = "Default" });
        var seen = new HashSet<string>();
        foreach (var p in c.Profiles)
        {
            if (string.IsNullOrWhiteSpace(p.Id) || p.Id.Length > MaxId || !seen.Add(p.Id)) { p.Id = NewId(); seen.Add(p.Id); }
            p.Name = string.IsNullOrWhiteSpace(p.Name) ? "Profile" : Cut(p.Name.Trim(), MaxName)!;
            p.Curves = (p.Curves ?? []).Where(x => x != null).Take(100).ToList();
            p.Controls ??= [];
            var curveIds = new HashSet<string>();
            foreach (var cv in p.Curves)
            {
                if (string.IsNullOrWhiteSpace(cv.Id) || cv.Id.Length > MaxId || !curveIds.Add(cv.Id)) { cv.Id = NewId(); curveIds.Add(cv.Id); }
                cv.Type = cv.Type is "graph" or "linear" or "flat" or "trigger" or "target" or "mix" ? cv.Type : "graph";
                cv.Name = string.IsNullOrWhiteSpace(cv.Name) ? "Curve" : Cut(cv.Name.Trim(), MaxName)!;
                cv.Sensors = Ids(cv.Sensors, 32);
                cv.CurveIds = Ids(cv.CurveIds, 100);
                cv.Points = (cv.Points ?? []).Take(100)
                    .Where(pt => pt != null && double.IsFinite(pt.T) && double.IsFinite(pt.P))
                    .Select(pt => new CurvePoint { T = Clamp(pt.T, -20, 150), P = Clamp(pt.P, 0, 100) })
                    .OrderBy(pt => pt.T).ToList();
                cv.Hysteresis = Clamp(cv.Hysteresis, 0, 20);
                cv.ResponseTimeSec = Clamp(cv.ResponseTimeSec, 0, 60);
                cv.MinPercent = Clamp(cv.MinPercent, 0, 100);
                cv.MaxPercent = Clamp(cv.MaxPercent, 0, 100);
                cv.Percent = Clamp(cv.Percent, 0, 100);
                cv.IdlePercent = Clamp(cv.IdlePercent, 0, 100);
                cv.LoadPercent = Clamp(cv.LoadPercent, 0, 100);
                cv.MinTemp = Clamp(cv.MinTemp, -20, 150);
                cv.MaxTemp = Clamp(cv.MaxTemp, -20, 150);
                cv.IdleTemp = Clamp(cv.IdleTemp, -20, 150);
                cv.LoadTemp = Clamp(cv.LoadTemp, -20, 150);
                cv.TargetLow = Clamp(cv.TargetLow, -20, 150);
                cv.TargetHigh = Clamp(cv.TargetHigh, -20, 150);
                cv.Aggressiveness = Clamp(cv.Aggressiveness, 1, 10);
                if (cv.TargetHigh < cv.TargetLow) (cv.TargetLow, cv.TargetHigh) = (cv.TargetHigh, cv.TargetLow);
                if (cv.LoadTemp < cv.IdleTemp) (cv.IdleTemp, cv.LoadTemp) = (cv.LoadTemp, cv.IdleTemp);
                if (cv.SensorAgg is not ("max" or "avg" or "min")) cv.SensorAgg = "max";
                if (cv.MixFunc is not ("max" or "min" or "avg" or "sum")) cv.MixFunc = "max";
            }
            p.Controls = p.Controls
                .Where(ct => ct != null && !string.IsNullOrWhiteSpace(ct.ControlId) && ct.ControlId.Length <= MaxId)
                .GroupBy(ct => ct.ControlId).Select(g => g.Last()).Take(500).ToList();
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

        var alertIds = new HashSet<string>();
        foreach (var a in c.Alerts)
        {
            if (string.IsNullOrWhiteSpace(a.Id) || a.Id.Length > MaxId || !alertIds.Add(a.Id)) { a.Id = NewId(); alertIds.Add(a.Id); }
            a.Name = string.IsNullOrWhiteSpace(a.Name) ? null : Cut(a.Name, MaxName);
            a.SensorId = a.SensorId is { Length: <= MaxId } sid ? sid : "";
            a.Threshold = Clamp(a.Threshold, -1e9, 1e12);
            a.Op = a.Op == "below" ? "below" : "above";
            a.Level = a.Level is "info" or "critical" ? a.Level : "warning";
            a.DurationSec = Clamp(a.DurationSec, 0, 3600);
        }
    }
}
