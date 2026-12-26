namespace FanPilot.Service.Config;

/// <summary>Where a temperature turns moderate (amber) and hot (red), in °C.</summary>
public sealed class TempRange
{
    public double Moderate { get; set; }
    public double Hot { get; set; }
}

/// <summary>Persistent configuration (C:\ProgramData\FanPilot\config.json).</summary>
public sealed class AppConfig
{
    public int SchemaVersion { get; set; } = 1;

    // --- Service / API ---
    public int Port { get; set; } = 47815;
    /// <summary>Expose the dashboard read-only on the LAN (changes still only allowed from this PC).</summary>
    public bool LanAccess { get; set; }
    /// <summary>Ask GitHub for a newer FanPilot release once per launch.</summary>
    public bool CheckForUpdates { get; set; } = true;

    // --- Sampling & logging ---
    public int PollIntervalMs { get; set; } = 1000;
    public int LogIntervalSec { get; set; } = 2;
    public int ProcessIntervalSec { get; set; } = 5;
    public bool TrackGpuPerProcess { get; set; } = true;
    public int RawRetentionDays { get; set; } = 3;
    public int MinuteRetentionDays { get; set; } = 30;
    public int HourRetentionDays { get; set; } = 1825;
    public int ProcessRetentionDays { get; set; } = 90;
    public int EventRetentionDays { get; set; } = 365;

    // --- Display ---
    public string TemperatureUnit { get; set; } = "C";
    /// <summary>
    /// Your own temperature colour ranges (°C), by band key (cpu, gpu, drive… see Hardware/TempBands.cs).
    /// Bands not listed here use FanPilot's defaults.
    /// </summary>
    public Dictionary<string, TempRange> TempRanges { get; set; } = new();
    public UiPrefs Ui { get; set; } = new();
    public Dictionary<string, SensorPref> SensorPrefs { get; set; } = new();
    /// <summary>Sensors pinned on the dashboard. Empty = automatic selection.</summary>
    public List<string> DashboardSensors { get; set; } = new();
    /// <summary>Sensors listed in the tray hover panel. Empty = automatic selection.</summary>
    public List<string> TraySensors { get; set; } = new();
    /// <summary>Sensor drawn as a number in the tray icon. Null = CPU temperature.</summary>
    public string? TrayIconSensor { get; set; }

    // --- Hardware ---
    public HardwareToggles Hardware { get; set; } = new();
    /// <summary>Per physical control output: friendly name, paired RPM sensor, calibration.</summary>
    public Dictionary<string, ControlMeta> ControlMeta { get; set; } = new();

    // --- Fan control ---
    /// <summary>Master switch. When false every fan is handed back to the BIOS / firmware.</summary>
    public bool ControlEnabled { get; set; } = true;
    /// <summary>Keep Cool sets every fan it can control, instead of each fan's own mode.</summary>
    public bool KeepCool { get; set; }
    /// <summary>What Keep Cool learned about each fan, by "part|fan".</summary>
    public Dictionary<string, CoolFit> CoolFits { get; set; } = new();
    public string ActiveProfileId { get; set; } = "default";
    public List<FanProfile> Profiles { get; set; } = new();
    public SafetyConfig Safety { get; set; } = new();
    /// <summary>Show a banner while other fan software runs and FanPilot controls a fan.</summary>
    public bool WarnOtherFanApps { get; set; } = true;

    // --- Alerts ---
    public List<AlertRule> Alerts { get; set; } = new();
    public bool DefaultsInitialized { get; set; }
}

public sealed class UiPrefs
{
    public string Theme { get; set; } = "dark";      // dark | light | system
    public string Accent { get; set; } = "#3b82f6";
    public bool Animations { get; set; } = true;
}

public sealed class HardwareToggles
{
    public bool Cpu { get; set; } = true;
    public bool Gpu { get; set; } = true;
    public bool Motherboard { get; set; } = true;
    public bool Controller { get; set; } = true;
    public bool Memory { get; set; } = true;
    public bool Storage { get; set; } = true;
    public bool Network { get; set; } = true;
    public bool Psu { get; set; } = true;
    public bool Battery { get; set; } = true;
    public bool PowerMonitor { get; set; } = true;
    /// <summary>Hide NDIS filter / virtual network adapters (QoS, WFP, Hyper-V…), which are pure noise.</summary>
    public bool HideVirtualNetwork { get; set; } = true;
}

public sealed class SensorPref
{
    public string? Name { get; set; }
    public bool Hidden { get; set; }
}

public sealed class ControlMeta
{
    public string? Name { get; set; }
    public string? PairedFanId { get; set; }
    public List<CalibrationPoint>? Calibration { get; set; }
    public double? StopPercent { get; set; }
    public double? StartPercent { get; set; }
    public DateTimeOffset? CalibratedAt { get; set; }
    /// <summary>The paired sensor once it has been seen spinning. Until then 0 RPM means "no reading", not "stalled".</summary>
    public string? SeenFanId { get; set; }
    /// <summary>The last Identify changed this output and no RPM sensor reacted.</summary>
    public bool NoReaction { get; set; }
    /// <summary>Fans without an output of their own that follow this one (e.g. CPU_OPT follows CPU_FAN).</summary>
    public List<string>? FollowerFanIds { get; set; }
    /// <summary>Whether a pump is connected here. Null: judged by the names.</summary>
    public bool? Pump { get; set; }
    /// <summary>Keep Cool leaves this fan on its own mode.</summary>
    public bool CoolExclude { get; set; }
    /// <summary>Keep Cool saw this fan stop and restart below this speed, so it doesn't go lower. Calibrating clears it.</summary>
    public double? SteadyMin { get; set; }

    /// <summary>Links fans to an output. A fan follows one output only, so it is taken off any other.</summary>
    public static void SetFollowers(AppConfig c, string controlId, IEnumerable<string> fanIds)
    {
        var ids = fanIds.Distinct().ToList();
        foreach (var other in c.ControlMeta.Values) other.FollowerFanIds?.RemoveAll(ids.Contains);
        var m = c.ControlMeta.TryGetValue(controlId, out var x) ? x : c.ControlMeta[controlId] = new ControlMeta();
        m.FollowerFanIds = ids.Count > 0 ? ids : null;
    }
}

public sealed class CoolFit
{
    /// <summary>Share of a part's temperature rise (over the room) that depends on this fan.</summary>
    public double F { get; set; }
    /// <summary>Uncertainty of <see cref="F"/>.</summary>
    public double Sd { get; set; }
    /// <summary>Tests done.</summary>
    public int N { get; set; }
}

public sealed class CalibrationPoint
{
    public double Percent { get; set; }
    public double Rpm { get; set; }
}

public sealed class SafetyConfig
{
    /// <summary>Neither limit can be set higher than this, and both apply at this temperature even with the override turned off.</summary>
    public const double CpuCeiling = 105, GpuCeiling = 100;

    public bool Enabled { get; set; } = true;
    /// <summary>Any CPU temperature at/above this forces managed fans to 100%.</summary>
    public double CpuCritical { get; set; } = 95;
    /// <summary>Any GPU temperature at/above this forces managed fans to 100%.</summary>
    public double GpuCritical { get; set; } = 90;
    /// <summary>Degrees below the limit before releasing the override.</summary>
    public double ReleaseDelta { get; set; } = 8;
    /// <summary>If a curve's temperature source disappears, run that fan at 100%.</summary>
    public bool FullSpeedOnSensorLoss { get; set; } = true;
}

public sealed class AlertRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..10];
    public string? Name { get; set; }
    public string SensorId { get; set; } = "";
    public string Op { get; set; } = "above";        // above | below
    public double Threshold { get; set; }
    public double DurationSec { get; set; } = 10;
    public string Level { get; set; } = "warning";   // info | warning | critical
    public bool Notify { get; set; } = true;
    public bool Enabled { get; set; } = true;
}

public sealed class FanProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..10];
    public string Name { get; set; } = "Profile";
    public List<CurveDef> Curves { get; set; } = new();
    public List<ControlDef> Controls { get; set; } = new();
}

/// <summary>
/// A fan curve. One "fat" type keeps editing and persistence simple; only the fields relevant to Type are used.
/// Types: graph | linear | flat | trigger | target | mix
/// </summary>
public sealed class CurveDef
{
    public string Id { get; set; } = Guid.NewGuid().ToString("n")[..10];
    public string Name { get; set; } = "Curve";
    public string Type { get; set; } = "graph";

    // Temperature source(s)
    public List<string> Sensors { get; set; } = new();
    public string SensorAgg { get; set; } = "max";   // max | avg | min

    // Shared behaviour
    /// <summary>Degrees the temperature must fall before the speed is allowed to drop.</summary>
    public double Hysteresis { get; set; } = 2;
    /// <summary>Seconds of temperature smoothing (exponential average).</summary>
    public double ResponseTimeSec { get; set; } = 2;

    // graph
    public List<CurvePoint> Points { get; set; } = new();

    // linear
    public double MinTemp { get; set; } = 40;
    public double MaxTemp { get; set; } = 80;
    public double MinPercent { get; set; } = 25;
    public double MaxPercent { get; set; } = 100;

    // flat
    public double Percent { get; set; } = 50;

    // trigger
    public double IdleTemp { get; set; } = 50;
    public double LoadTemp { get; set; } = 70;
    public double IdlePercent { get; set; } = 30;
    public double LoadPercent { get; set; } = 80;

    // target (keep temperature inside [TargetLow, TargetHigh] with the least fan speed)
    public double TargetLow { get; set; } = 60;
    public double TargetHigh { get; set; } = 70;
    public double Aggressiveness { get; set; } = 5;  // 1..10

    // mix
    public List<string> CurveIds { get; set; } = new();
    public string MixFunc { get; set; } = "max";     // max | min | avg | sum
}

public sealed class CurvePoint
{
    public double T { get; set; }
    public double P { get; set; }
}

/// <summary>How one physical fan output behaves in a profile.</summary>
public sealed class ControlDef
{
    public string ControlId { get; set; } = "";
    public string Mode { get; set; } = "default";    // default (BIOS) | manual | curve
    public double ManualPercent { get; set; } = 50;
    public string? CurveId { get; set; }
    public double MinPercent { get; set; }
    public double MaxPercent { get; set; } = 100;
    public double Offset { get; set; }
    /// <summary>Below this output the fan is switched off completely (0 = never stop).</summary>
    public double ZeroRpmBelow { get; set; }
    /// <summary>Kick-start duty applied for a few seconds when a stopped fan should start.</summary>
    public double StartBoostPercent { get; set; }
    /// <summary>Max ramp rates in percent per second (0 = unlimited).</summary>
    public double StepUpPerSec { get; set; } = 10;
    public double StepDownPerSec { get; set; } = 4;
}
