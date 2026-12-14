using FanPilot.Service.Config;
using FanPilot.Service.Hardware;
using FanPilot.Service.Storage;

namespace FanPilot.Service.Control;

/// <summary>Evaluates user alert rules (threshold held for a duration) and journals fire/clear transitions.</summary>
internal sealed class AlertEngine(Journal events)
{
    private sealed class St
    {
        public DateTimeOffset? Since;
        public bool Active;
        public DateTimeOffset ActiveSince;
        public double? Value;
    }

    private readonly Dictionary<string, St> _st = new();

    public IReadOnlyList<ActiveAlert> Evaluate(AppConfig cfg, HardwareMonitor hw, float?[] values, DateTimeOffset now)
    {
        var active = new List<ActiveAlert>();
        var seen = new HashSet<string>();
        foreach (var rule in cfg.Alerts)
        {
            seen.Add(rule.Id);
            var st = _st.TryGetValue(rule.Id, out var s) ? s : _st[rule.Id] = new St();
            if (!rule.Enabled || !hw.Index.TryGetValue(rule.SensorId, out var idx) || idx >= values.Length || values[idx] is not float v)
            {
                st.Since = null;
                st.Active = false;
                continue;
            }
            var info = hw.Sensors[idx];
            var name = rule.Name ?? Names.Of(cfg, info);
            bool above = rule.Op != "below";
            double margin = Math.Max(1, Math.Abs(rule.Threshold) * 0.02);
            bool tripped = above ? v >= rule.Threshold : v <= rule.Threshold;
            bool cleared = above ? v < rule.Threshold - margin : v > rule.Threshold + margin;
            st.Value = v;

            if (!st.Active)
            {
                if (tripped)
                {
                    st.Since ??= now;
                    if ((now - st.Since.Value).TotalSeconds >= rule.DurationSec)
                    {
                        st.Active = true;
                        st.ActiveSince = now;
                        events.Add(rule.Level, rule.Notify ? "alert" : "alert-silent",
                            $"{name} is {Fmt.Value(info, v, cfg.TemperatureUnit)} ({(above ? "above" : "below")} {Fmt.Value(info, (float)rule.Threshold, cfg.TemperatureUnit)})",
                            rule.SensorId, v);
                    }
                }
                else st.Since = null;
            }
            else if (cleared)
            {
                st.Active = false;
                st.Since = null;
                events.Add("info", "alert-clear", $"{name} back to {Fmt.Value(info, v, cfg.TemperatureUnit)}", rule.SensorId, v);
            }

            if (st.Active)
            {
                active.Add(new ActiveAlert
                {
                    Id = rule.Id,
                    Name = name,
                    SensorId = rule.SensorId,
                    Level = rule.Level,
                    Value = v,
                    Since = st.ActiveSince,
                    Message = $"{name} {Fmt.Value(info, v, cfg.TemperatureUnit)}",
                });
            }
        }
        foreach (var k in _st.Keys.Where(k => !seen.Contains(k)).ToList()) _st.Remove(k);
        return active;
    }
}

public static partial class Names
{
    public static string Of(AppConfig cfg, SensorInfo s) =>
        cfg.SensorPrefs.TryGetValue(s.Id, out var p) && !string.IsNullOrWhiteSpace(p.Name) ? p.Name! : s.Name;

    /// <summary>A name that makes sense without its device next to it (tray flyout, tooltips). Mirrors sensorLabel() in the UI.</summary>
    public static string Display(AppConfig cfg, SensorInfo s)
    {
        if (cfg.SensorPrefs.TryGetValue(s.Id, out var p) && !string.IsNullOrWhiteSpace(p.Name)) return p.Name!;
        bool board = s.HardwareType is "SuperIO" or "Motherboard" or "EmbeddedController";
        if (board && (s.Name.Equals("CPU", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("CPU Socket", StringComparison.OrdinalIgnoreCase))) return "CPU socket";
        if (board && (s.Name.Equals("System", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("Motherboard", StringComparison.OrdinalIgnoreCase))) return "Motherboard";
        if (s.HardwareType == "Cpu" && !s.Name.StartsWith("CPU", StringComparison.OrdinalIgnoreCase)) return "CPU " + s.Name;
        if (s.HardwareType == "Storage" && StorageTemp().IsMatch(s.Name)) return s.HardwareName;
        return s.Name;
    }

    [System.Text.RegularExpressions.GeneratedRegex(@"^(Composite )?Temperature( #?\d)?$", System.Text.RegularExpressions.RegexOptions.IgnoreCase)]
    private static partial System.Text.RegularExpressions.Regex StorageTemp();
}
