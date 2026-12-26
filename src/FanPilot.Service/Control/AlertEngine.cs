using FanPilot.Service.Config;
using FanPilot.Service.Hardware;
using FanPilot.Service.Storage;

namespace FanPilot.Service.Control;

/// <summary>Evaluates user alert rules (threshold held for a duration) and journals fire/clear transitions.</summary>
internal sealed class AlertEngine(Journal events)
{
    private sealed class St
    {
        public long? Since; // time awake: the clock can be set back
        public bool Active;
        public DateTimeOffset ActiveSince;
        /// <summary>The last alert as it was shown, for while there is no reading.</summary>
        public ActiveAlert? Shown;
        public long? LostAt;
        /// <summary>Since when the reading is fine again, when the last alert ended, and how long it has to stay fine to end this one.</summary>
        public long? FineSince, EndedAt;
        public long Calm;
        /// <summary>What the rule watches.</summary>
        public (string, string)? What;
    }

    private readonly Dictionary<string, St> _st = new();
    /// <summary>A driver that restarts gives no readings for a moment. That neither ends an alert nor is a reason to raise it again.</summary>
    private const long GapMs = 30_000;

    public IReadOnlyList<ActiveAlert> Evaluate(AppConfig cfg, HardwareMonitor hw, float?[] values, DateTimeOffset now)
    {
        var active = new List<ActiveAlert>();
        var seen = new HashSet<string>();
        long awake = Processes.Native.AwakeMs;
        foreach (var rule in cfg.Alerts)
        {
            seen.Add(rule.Id);
            var st = _st.TryGetValue(rule.Id, out var s) ? s : _st[rule.Id] = new St();
            if (st.What != (rule.SensorId, rule.Op))
            {
                if (st.Active) events.Add("info", "alert-clear", $"{st.Shown!.Name}: alert ended, because its rule was changed", st.Shown.SensorId);
                st = _st[rule.Id] = new St { What = (rule.SensorId, rule.Op) };
            }
            if (!rule.Enabled || !hw.Index.TryGetValue(rule.SensorId, out var idx) || idx >= values.Length || values[idx] is not float v)
            {
                st.LostAt ??= awake;
                bool gap = rule.Enabled && awake - st.LostAt < GapMs;
                if (!gap) st.Since = null; // otherwise the time the rule waits for goes on
                if (!st.Active) continue;
                if (gap) { active.Add(st.Shown!); continue; }
                st.Active = false;
                events.Add("info", "alert-clear", $"{st.Shown!.Name}: alert ended, because {(rule.Enabled ? "there is no reading any more" : "it was turned off")}", rule.SensorId);
                continue;
            }
            var info = hw.Sensors[idx];
            var name = rule.Name ?? Names.Of(cfg, info);
            bool above = rule.Op != "below";
            // So that a reading right at the limit doesn't raise the alert again and again. A whole volt would be far too much.
            double margin = Math.Max(info.Type is "Temperature" or "Load" or "Control" or "Level" or "Humidity" or "Fan" or "Clock" or "Power" ? 1 : 0, Math.Abs(rule.Threshold) * 0.02);
            bool tripped = above ? v >= rule.Threshold : v <= rule.Threshold;
            // Many readings end at 0 or at 100 %: an alert has to end there, even when the margin reaches further.
            bool percent = info.Type is "Load" or "Control" or "Level" or "Humidity";
            bool cleared = above ? v < rule.Threshold - margin || (v <= 0 && rule.Threshold > 0)
                : v > rule.Threshold + margin || (percent && v >= 100 && rule.Threshold < 100);
            st.LostAt = null;

            if (!st.Active)
            {
                if (tripped)
                {
                    st.Since ??= awake;
                    if (awake - st.Since.Value >= rule.DurationSec * 1000)
                    {
                        st.Active = true;
                        st.ActiveSince = now;
                        // A reading that jumps back and forth is one long alert, not one every few seconds.
                        st.Calm = awake - st.EndedAt < 600_000 ? Math.Clamp(st.Calm * 2, 60_000, 600_000) : 0;
                        events.Add(rule.Level, rule.Notify ? "alert" : "alert-silent",
                            $"{name} is {Fmt.Value(info, v, cfg.TemperatureUnit)} ({(above ? "above" : "below")} {Fmt.Value(info, (float)rule.Threshold, cfg.TemperatureUnit)})",
                            rule.SensorId, v);
                    }
                }
                else st.Since = null;
            }
            else if (!cleared) st.FineSince = null;
            else if (awake - (st.FineSince ??= awake) >= st.Calm)
            {
                st.Active = false;
                st.Since = st.FineSince = null;
                st.EndedAt = awake;
                events.Add("info", "alert-clear", $"{name} back to {Fmt.Value(info, v, cfg.TemperatureUnit)}", rule.SensorId, v);
            }

            if (st.Active)
            {
                active.Add(st.Shown = new ActiveAlert
                {
                    Id = rule.Id,
                    Name = name,
                    SensorId = rule.SensorId,
                    Level = rule.Level,
                    Value = v,
                    Since = st.ActiveSince,
                    Notify = rule.Notify,
                    Message = $"{name} {Fmt.Value(info, v, cfg.TemperatureUnit)}",
                });
            }
        }
        foreach (var k in _st.Keys.Where(k => !seen.Contains(k)).ToList())
            if (_st.Remove(k, out var gone) && gone.Active) events.Add("info", "alert-clear", $"{gone.Shown!.Name}: alert ended, because its rule was deleted", gone.Shown.SensorId);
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
