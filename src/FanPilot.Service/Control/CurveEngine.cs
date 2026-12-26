using FanPilot.Service.Config;

namespace FanPilot.Service.Control;

/// <summary>Evaluates the curves of a profile each tick. Holds per-curve state (smoothing, hysteresis, controllers).</summary>
internal sealed class CurveEngine
{
    private sealed class State
    {
        public double? Ema;
        public double? HystTemp;
        public bool TriggerLoad;
        public double? TargetOut;
        public double? Input;
        public bool SensorLost;
        public double LostFor;
    }

    /// <summary>A reading may be missing this long (s) before it counts as lost, so a single failed read doesn't start every fan.</summary>
    private const double Grace = 3;
    /// <summary>One missing reading is never enough, also when they are 3 s or more apart.</summary>
    public static bool Lost(double lostFor, double dt) => lostFor > Math.Max(Grace, 1.5 * dt);

    private readonly Dictionary<string, State> _state = new();
    private string? _profileId;

    public Dictionary<string, CurveLive> Live { get; private set; } = new();

    /// <summary>Evaluates every curve of the profile; returns output percent per curve id (null = no valid input).</summary>
    public Dictionary<string, double?> Evaluate(FanProfile profile, Func<string, float?> get, double dt)
    {
        if (_profileId != profile.Id)
        {
            _state.Clear();
            _profileId = profile.Id;
        }
        var byId = profile.Curves.ToDictionary(c => c.Id);
        var outputs = new Dictionary<string, double?>();
        var visiting = new HashSet<string>();

        double? Eval(CurveDef c)
        {
            if (outputs.TryGetValue(c.Id, out var done)) return done;
            if (!visiting.Add(c.Id)) return null; // cycle in mix curves
            var st = _state.TryGetValue(c.Id, out var s) ? s : _state[c.Id] = new State();
            double? result;
            if (c.Type == "mix")
            {
                var parts = c.CurveIds.Where(byId.ContainsKey).Select(id => Eval(byId[id])).ToList();
                var valid = parts.Where(p => p.HasValue).Select(p => p!.Value).ToList();
                st.SensorLost = parts.Count == 0 || valid.Count < parts.Count;
                result = valid.Count == 0 ? null : c.MixFunc switch
                {
                    "min" => valid.Min(),
                    "avg" => valid.Average(),
                    "sum" => Math.Min(100, valid.Sum()),
                    _ => valid.Max(),
                };
                if (valid.Count < parts.Count && parts.Count > 0) result = null; // treat partial loss as loss → failsafe
            }
            else if (c.Type == "flat")
            {
                result = c.Percent;
                st.SensorLost = false;
            }
            else
            {
                var t = Source(c, st, get, dt);
                st.Input = t;
                st.SensorLost = t is null;
                result = t is double temp ? c.Type switch
                {
                    "linear" => Linear(c, Hyst(c, st, temp)),
                    "trigger" => Trigger(c, st, temp),
                    "target" => Target(c, st, temp, dt),
                    _ => Graph(c.Points, Hyst(c, st, temp)),
                } : null;
            }
            if (result is double r) result = Math.Clamp(r, 0, 100);
            visiting.Remove(c.Id);
            outputs[c.Id] = result;
            return result;
        }

        foreach (var c in profile.Curves)
        {
            try { Eval(c); }
            catch (Exception)
            {
                // One broken curve must not stop the others (or the fans that don't use it).
                visiting.Clear();
                outputs[c.Id] = null;
                (_state.TryGetValue(c.Id, out var st) ? st : _state[c.Id] = new State()).SensorLost = true;
            }
        }

        Live = profile.Curves.ToDictionary(c => c.Id, c =>
        {
            var st = _state.GetValueOrDefault(c.Id);
            return new CurveLive { Temp = st?.Input is double d ? Math.Round(d, 2) : null, Output = outputs[c.Id] is double o ? Math.Round(o, 1) : null, SensorLost = st?.SensorLost ?? false };
        });
        foreach (var stale in _state.Keys.Where(k => !byId.ContainsKey(k)).ToList()) _state.Remove(stale);
        return outputs;
    }

    private static double? Source(CurveDef c, State st, Func<string, float?> get, double dt)
    {
        double acc = c.SensorAgg == "min" ? double.MaxValue : c.SensorAgg == "max" ? double.MinValue : 0;
        int n = 0;
        foreach (var id in c.Sensors)
        {
            // Every listed sensor counts: without the hottest one, the rest would just look cool.
            if (get(id) is not float v)
            {
                st.LostFor += dt;
                if (!Lost(st.LostFor, dt) && st.Ema is not null) return st.Ema;
                st.Ema = st.HystTemp = null;
                return null;
            }
            n++;
            acc = c.SensorAgg switch
            {
                "min" => Math.Min(acc, v),
                "avg" => acc + v,
                _ => Math.Max(acc, v),
            };
        }
        if (n == 0) return null;
        st.LostFor = 0;
        double raw = c.SensorAgg == "avg" ? acc / n : acc;
        if (st.Ema is null || c.ResponseTimeSec <= 0) st.Ema = raw;
        else st.Ema += Math.Min(1, dt / c.ResponseTimeSec) * (raw - st.Ema.Value);
        return st.Ema;
    }

    /// <summary>Rising temperatures act immediately; falling ones must drop by the hysteresis first.</summary>
    private static double Hyst(CurveDef c, State st, double t)
    {
        if (c.Hysteresis <= 0 || st.HystTemp is null || t > st.HystTemp || st.HystTemp - t >= c.Hysteresis)
            st.HystTemp = t;
        return st.HystTemp.Value;
    }

    public static double? Graph(IReadOnlyList<CurvePoint> pts, double t)
    {
        if (pts.Count == 0) return null;
        if (t <= pts[0].T) return pts[0].P;
        if (t >= pts[^1].T) return pts[^1].P;
        for (int i = 0; i < pts.Count - 1; i++)
        {
            var a = pts[i];
            var b = pts[i + 1];
            if (t > b.T) continue;
            var span = b.T - a.T;
            return span <= 0 ? b.P : a.P + (b.P - a.P) * (t - a.T) / span;
        }
        return pts[^1].P;
    }

    private static double Linear(CurveDef c, double t)
    {
        if (c.MaxTemp <= c.MinTemp) return t >= c.MaxTemp ? c.MaxPercent : c.MinPercent;
        var f = Math.Clamp((t - c.MinTemp) / (c.MaxTemp - c.MinTemp), 0, 1);
        return c.MinPercent + (c.MaxPercent - c.MinPercent) * f;
    }

    private static double Trigger(CurveDef c, State st, double t)
    {
        if (!st.TriggerLoad && t >= c.LoadTemp) st.TriggerLoad = true;
        else if (st.TriggerLoad && t <= c.IdleTemp) st.TriggerLoad = false;
        return st.TriggerLoad ? c.LoadPercent : c.IdlePercent;
    }

    /// <summary>
    /// Target range controller: holds the fan steady while the temperature is inside [low, high],
    /// speeds up (faster the further above) when hotter, and slowly backs off when cooler.
    /// </summary>
    private static double Target(CurveDef c, State st, double t, double dt)
    {
        double lo = Math.Min(c.MinPercent, c.MaxPercent), hi = Math.Max(c.MinPercent, c.MaxPercent);
        double o = st.TargetOut ?? Math.Clamp(60, lo, hi);
        double a = c.Aggressiveness / 5.0;
        if (t > c.TargetHigh + 10) o = hi;
        else if (t > c.TargetHigh) o += (0.6 + (t - c.TargetHigh) * 0.5) * a * dt;
        else if (t < c.TargetLow) o -= (0.25 + (c.TargetLow - t) * 0.12) * a * dt;
        o = Math.Clamp(o, lo, hi);
        st.TargetOut = o;
        return o;
    }
}
