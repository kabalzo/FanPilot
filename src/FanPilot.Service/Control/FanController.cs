using FanPilot.Service.Config;
using FanPilot.Service.Hardware;
using FanPilot.Service.Storage;
using LibreHardwareMonitor.Hardware;

namespace FanPilot.Service.Control;

/// <summary>
/// Turns profile settings into duty cycles and writes them to the hardware. Runs on the engine thread only.
/// Fans that are not explicitly assigned stay under BIOS/firmware control and are never touched.
/// </summary>
public sealed class FanController
{
    private sealed class Rt
    {
        public bool Software;
        public double? Last;
        public DateTimeOffset LastWrite;
        public DateTimeOffset KickUntil;
        public DateTimeOffset? StallSince;
        public bool Stalled;
        public string? FanId;
        public int SpinTicks;
        public DateTimeOffset? SilentSince;
        public bool Silent;
        public bool WriteFailed;
        public bool Overridden;
    }

    private readonly ConfigStore _config;
    private readonly Journal _events;
    private readonly ILogger _log;
    private readonly Dictionary<string, Rt> _rt = new();
    private readonly CurveEngine _curves = new();
    private readonly KeepCool _cool = new();
    private FanJob? _job;
    private bool _safety;
    private string? _safetyReason;
    private DateTimeOffset? _safetySince;
    private int _critVersion = -1;
    private List<int> _cpuCrit = new();
    private List<int> _gpuCrit = new();
    private bool _lostReported;

    public DateTimeOffset? BoostUntil { get; set; }
    public SafetyStatus Safety => new() { Active = _safety, Reason = _safetyReason, Since = _safetySince };
    public Dictionary<string, CurveLive> CurveLive => _curves.Live;
    public JobStatus? Job => _job?.Status();
    public KeepCoolStatus? Cool => _cool.Status;

    public FanController(ConfigStore config, Journal events, ILogger log)
    {
        _config = config;
        _events = events;
        _log = log;
    }

    public static string? GuessPair(HardwareMonitor hw, string controlId)
    {
        if (!hw.Index.TryGetValue(controlId, out var ci)) return null;
        var c = hw.Sensors[ci];
        return hw.Sensors.FirstOrDefault(s => s.Type == "Fan" && s.HardwareId == c.HardwareId && s.Index == c.Index)?.Id;
    }

    public static string? PairedFan(AppConfig cfg, HardwareMonitor hw, string controlId, out bool guessed)
    {
        guessed = false;
        if (cfg.ControlMeta.TryGetValue(controlId, out var m) && m.PairedFanId is { } id && hw.Index.ContainsKey(id)) return id;
        guessed = true;
        return GuessPair(hw, controlId);
    }

    // ------------------------------------------------------------------ jobs

    public string StartJob(string kind, string controlId, HardwareMonitor hw)
    {
        if (_job is { IsRunning: true }) throw new InvalidOperationException("Another identify/calibration job is already running.");
        if (!hw.Controls.ContainsKey(controlId)) throw new InvalidOperationException("Unknown fan control.");
        _batch.Clear();
        _batchTotal = 0;
        var cfg = _config.Current;
        string? paired = PairedFan(cfg, hw, controlId, out _);
        if (kind == "calibrate" && paired == null)
            throw new InvalidOperationException("Pair this control with an RPM sensor first (use Identify).");
        if (kind == "calibrate" && _rt.TryGetValue(controlId, out var rt) && rt.Silent)
            throw new InvalidOperationException("This output reports no fan speed, so there is nothing to calibrate. Run Identify to check it again.");
        return Begin(new FanJob(kind, controlId, DisplayName(cfg, hw, controlId), paired) { NativeFan = GuessPair(hw, controlId) });
    }

    /// <summary>
    /// Runs identify or calibrate on every fan output, one at a time. "Calibrate all" first identifies any output
    /// whose RPM sensor is only guessed, and skips outputs where nothing responds.
    /// </summary>
    public string StartAll(string kind, HardwareMonitor hw)
    {
        if (_job is { IsRunning: true }) throw new InvalidOperationException("Another identify/calibration job is already running.");
        if (hw.Controls.Count == 0) throw new InvalidOperationException("No controllable fans were found.");
        var cfg = _config.Current;
        _batch.Clear();
        int pos = 0;
        foreach (var id in hw.Controls.Keys)
        {
            pos++;
            bool confirmed = cfg.ControlMeta.TryGetValue(id, out var m) && m.PairedFanId is { } f && hw.Index.ContainsKey(f);
            if (kind == "identify" || !confirmed) _batch.Enqueue(new BatchItem("identify", id, pos, false));
            if (kind == "calibrate") _batch.Enqueue(new BatchItem("calibrate", id, pos, !confirmed));
        }
        _batchKind = kind;
        _batchTotal = pos;
        _batchOk = 0;
        _events.Add("info", "fan", $"{(kind == "identify" ? "Identifying" : "Calibrating")} all {pos} fan outputs, one at a time…");
        return StartNext(hw) ?? throw new InvalidOperationException("No fan output could be started.");
    }

    private sealed record BatchItem(string Kind, string ControlId, int Position, bool NeedsConfirmedPair);
    private readonly Queue<BatchItem> _batch = new();
    private string _batchKind = "";
    private int _batchTotal, _batchOk;

    private string Begin(FanJob job)
    {
        _job = job;
        if (_batchTotal == 0)
            _events.Add("info", "fan", $"{(job.Kind == "identify" ? "Identifying" : "Calibrating")} {job.ControlName}…");
        return job.Id;
    }

    /// <summary>Starts the next runnable item of the batch; null when the batch is finished.</summary>
    private string? StartNext(HardwareMonitor hw)
    {
        var cfg = _config.Current;
        while (_batch.TryDequeue(out var item))
        {
            if (!hw.Controls.ContainsKey(item.ControlId)) continue;
            string? paired = item.NeedsConfirmedPair
                ? (cfg.ControlMeta.TryGetValue(item.ControlId, out var m) && m.PairedFanId is { } f && hw.Index.ContainsKey(f) ? f : null)
                : PairedFan(cfg, hw, item.ControlId, out _);
            if (item.Kind == "calibrate" && paired == null) continue; // identify found no fan on this output
            var job = new FanJob(item.Kind, item.ControlId, DisplayName(cfg, hw, item.ControlId), paired)
            {
                NativeFan = GuessPair(hw, item.ControlId),
                BatchKind = _batchKind,
                BatchIndex = item.Position,
                BatchTotal = _batchTotal,
            };
            return Begin(job);
        }
        if (_batchTotal > 0)
        {
            string verb = _batchKind == "identify" ? "Identified" : "Calibrated";
            _events.Add("info", "fan", $"{verb} {_batchOk} of {_batchTotal} fan outputs" +
                (_batchTotal - _batchOk > 0 ? $"; {_batchTotal - _batchOk} had no fan speed to follow (empty header, a fan that doesn't report its speed, or controlled by firmware or another app)." : "."));
            _batchTotal = 0;
        }
        return null;
    }

    public void CancelJob()
    {
        bool batch = _batchTotal > 0;
        _batch.Clear();
        _batchTotal = 0;
        if (_job is { IsRunning: true }) _job.Finish("cancelled", "Cancelled by user.");
        if (batch) _events.Add("info", "fan", "Stopped running the job on all fans.");
    }

    // ------------------------------------------------------------------ tick

    public IReadOnlyList<ControlStatus> Tick(AppConfig cfg, HardwareMonitor hw, float?[] values, double dt, DateTimeOffset now)
    {
        float? Get(string id) => hw.Index.TryGetValue(id, out var i) && i < values.Length ? values[i] : null;

        EvaluateSafety(cfg, hw, values, now);
        var profile = cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId) ?? cfg.Profiles[0];
        var outputs = _curves.Evaluate(profile, Get, dt);
        TickJob(hw, values, Get, now);

        bool boost = BoostUntil is { } bu && bu > now;
        if (BoostUntil is { } b2 && b2 <= now) BoostUntil = null;

        Dictionary<string, double?>? cool = null;
        if (cfg.KeepCool && cfg.ControlEnabled)
        {
            cool = _cool.Tick(cfg, hw, CoolFans(cfg, hw), Get, dt, hold: boost || _safety || _job is { IsRunning: true });
            if (_cool.Learned is { } fit) _config.Mutate(c => c.CoolFits[fit.Key] = fit.Fit);
            if (_cool.SteadyFound is { } steady)
            {
                _config.Mutate(c =>
                {
                    foreach (var cid in steady.Ids)
                        if (c.ControlMeta.TryGetValue(cid, out var m)) m.SteadyMin = steady.Percent;
                });
                _events.Add("info", "fan", $"{steady.Name} kept stopping and restarting at lower speeds, so Keep Cool won't go below {steady.Percent:0}%.");
            }
        }
        else if (_cool.Status != null) _cool.Reset();

        var result = new List<ControlStatus>(hw.Controls.Count);
        bool anyLost = false;
        foreach (var (id, ctl) in hw.Controls)
        {
            var def = profile.Controls.FirstOrDefault(c => c.ControlId == id);
            var rt = _rt.TryGetValue(id, out var r) ? r : _rt[id] = new Rt();
            var mode = def?.Mode ?? "default";
            var duty = Get(id);
            double? target = null;
            string state;
            bool bypassRamp = false;

            if (_job is { IsRunning: true } job && job.ControlId == id)
            {
                target = job.CurrentPercent;
                state = "calibrating";
                bypassRamp = true;
            }
            else if (boost)
            {
                target = 100;
                state = "boost";
                bypassRamp = true;
            }
            else if (!cfg.ControlEnabled)
            {
                state = "paused";
            }
            else if (cool != null && cool.TryGetValue(id, out var cp))
            {
                state = "cool";
                target = cp;
                bypassRamp = true;
                if (_cool.SensorLost(id))
                {
                    state = "sensor-lost";
                    anyLost = true;
                    if (cfg.Safety.FullSpeedOnSensorLoss) target = 100;
                }
            }
            else if (mode == "manual")
            {
                target = def!.ManualPercent;
                state = "manual";
            }
            else if (mode == "curve" && def!.CurveId is { } cid)
            {
                if (outputs.TryGetValue(cid, out var o) && o is double d)
                {
                    target = d;
                    state = "curve";
                }
                else
                {
                    state = "sensor-lost";
                    anyLost = true;
                    target = cfg.Safety.FullSpeedOnSensorLoss ? 100 : rt.Last ?? duty;
                    bypassRamp = true;
                }
            }
            else
            {
                state = "bios";
            }

            if (_safety && (target != null || state == "cool") && (state is "manual" or "curve" or "cool" or "sensor-lost"))
            {
                target = 100;
                state = "safety";
                bypassRamp = true;
            }

            double? p = target;
            if (p is double tv && def != null && state is "manual" or "curve")
            {
                tv += def.Offset;
                tv = def.ZeroRpmBelow > 0 && tv < def.ZeroRpmBelow ? 0 : Math.Clamp(tv, def.MinPercent, def.MaxPercent);
                double from = rt.Last ?? duty ?? tv;
                if (!bypassRamp)
                {
                    if (tv > from && def.StepUpPerSec > 0) tv = Math.Min(tv, from + def.StepUpPerSec * dt);
                    if (tv < from && def.StepDownPerSec > 0) tv = Math.Max(tv, from - def.StepDownPerSec * dt);
                }
                if (from <= 0.5 && tv > 0.5 && def.StartBoostPercent > tv) rt.KickUntil = now.AddSeconds(3);
                if (now < rt.KickUntil && tv > 0) tv = Math.Max(tv, def.StartBoostPercent);
                p = tv;
            }

            if (p is double pv)
            {
                float lo = SafeGet(() => ctl.MinSoftwareValue, 0f);
                float hi = SafeGet(() => ctl.MaxSoftwareValue, 100f);
                if (hi <= lo) { lo = 0; hi = 100; }
                p = Math.Clamp(pv, pv <= 0 && lo <= 0 ? 0 : lo, hi);
            }

            Apply(ctl, id, rt, p, duty, now, cfg, hw);

            var paired = PairedFan(cfg, hw, id, out var guessed);
            var rpm = paired != null ? Get(paired) : null;
            var issue = CheckFan(cfg, hw, id, rt, paired, rpm, duty, now);

            var sensorName = hw.Index.TryGetValue(id, out var si) ? hw.Sensors[si].Name : id;
            result.Add(new ControlStatus
            {
                Id = id,
                Name = DisplayName(cfg, hw, id),
                SensorName = sensorName,
                HardwareName = hw.Index.TryGetValue(id, out var hi2) ? hw.Sensors[hi2].HardwareName : "",
                Mode = mode,
                State = state,
                Percent = duty is float df ? Math.Round(df, 1) : null,
                Target = p is double pp ? Math.Round(pp, 1) : null,
                CurveId = def?.CurveId,
                PairedFanId = paired,
                PairGuessed = guessed,
                Rpm = rpm,
                HwMin = SafeGet(() => ctl.MinSoftwareValue, 0f),
                HwMax = SafeGet(() => ctl.MaxSoftwareValue, 100f),
                Stalled = rt.Stalled,
                Issue = issue,
                FollowerFanIds = cfg.ControlMeta.GetValueOrDefault(id)?.FollowerFanIds?.Where(f => f != paired && hw.Index.ContainsKey(f)).ToList() ?? [],
            });
        }

        if (anyLost && !_lostReported)
        {
            _events.Add("warning", "sensor", "A fan lost the temperature sensor it follows" + (cfg.Safety.FullSpeedOnSensorLoss ? " — affected fans set to 100%." : "."));
            _lostReported = true;
        }
        else if (!anyLost) _lostReported = false;

        foreach (var gone in _rt.Keys.Where(k => !hw.Controls.ContainsKey(k)).ToList()) _rt.Remove(gone);
        return result;
    }

    /// <summary>Fans Keep Cool may drive: those that have been seen spinning and weren't found to ignore their output.</summary>
    private HashSet<string> CoolFans(AppConfig cfg, HardwareMonitor hw) => hw.Controls.Keys.Where(id =>
        cfg.ControlMeta.TryGetValue(id, out var m) && !m.CoolExclude && !m.NoReaction && m.SeenFanId != null && m.SeenFanId == PairedFan(cfg, hw, id, out _)).ToHashSet();

    private static float SafeGet(Func<float> f, float fallback)
    {
        try { var v = f(); return float.IsFinite(v) ? v : fallback; } catch { return fallback; }
    }

    /// <summary>
    /// Writes the duty when it changes, and again when the hardware no longer has it. The fan chip loses its settings while the PC
    /// sleeps, hibernates or is shut down with Fast Startup, yet this process carries on afterwards as if nothing happened.
    /// </summary>
    private void Apply(IControl ctl, string id, Rt rt, double? p, float? duty, DateTimeOffset now, AppConfig cfg, HardwareMonitor hw)
    {
        if (p is not double value)
        {
            if (rt.Software)
            {
                try { ctl.SetDefault(); }
                catch (Exception ex) { _log.LogWarning(ex, "Restoring default control for {Id} failed", id); }
                rt.Software = false;
                rt.Last = null;
                rt.KickUntil = default;
                rt.Overridden = false;
            }
            return;
        }

        var v = (float)Math.Round(value, 1);
        double age = Math.Abs((now - rt.LastWrite).TotalSeconds); // the clock may be set back
        bool overridden = rt.Software && age >= 5 && duty is float actual && rt.Last is double last && Math.Abs(actual - last) > 3;
        if (overridden && !rt.Overridden)
            _log.LogInformation("{Name} is at {Actual:0}% instead of {Value:0}%; setting it again", DisplayName(cfg, hw, id), duty, v);
        if (overridden || age >= 5) rt.Overridden = overridden;

        bool unsent = Math.Abs(v - ctl.SoftwareValue) >= 0.05; // small steps add up
        if (!rt.Software || rt.Last is null || Math.Abs(v - rt.Last.Value) >= 0.5 || overridden || age >= (unsent ? 5 : 30))
        {
            try
            {
                // LibreHardwareMonitor drops a value equal to its last one, so repeat it with the smallest possible difference.
                ctl.SetSoftware(rt.Software && ctl.SoftwareValue == v ? MathF.BitIncrement(v) : v);
                if (!rt.Software) _log.LogInformation("Taking control of {Name} ({Id})", DisplayName(cfg, hw, id), id);
                rt.Software = true;
                rt.LastWrite = now;
                rt.WriteFailed = false;
            }
            catch (Exception ex)
            {
                if (!rt.WriteFailed)
                {
                    _log.LogWarning(ex, "Setting {Id} to {Value}% failed", id, v);
                    _events.Add("warning", "fan", $"Could not set {DisplayName(cfg, hw, id)}: {ex.Message}");
                }
                rt.WriteFailed = true;
            }
        }
        rt.Last = value;
    }

    /// <summary>
    /// Detects stalls and returns the <see cref="ControlStatus.Issue"/>. Only a fan that has been seen spinning can stall:
    /// a header that never reported a speed is empty, or its fan has no speed signal (hub, splitter, separate power).
    /// </summary>
    private string? CheckFan(AppConfig cfg, HardwareMonitor hw, string id, Rt rt, string? paired, float? rpm, float? duty, DateTimeOffset now)
    {
        if (rt.FanId != paired)
        {
            rt.FanId = paired;
            rt.SpinTicks = 0;
            rt.SilentSince = rt.StallSince = null;
            rt.Silent = rt.Stalled = false;
        }
        var meta = cfg.ControlMeta.GetValueOrDefault(id);
        bool noReaction = meta?.NoReaction == true;
        bool seen = paired != null && meta?.SeenFanId == paired;

        if (rpm >= 50)
        {
            if (rt.Stalled) _events.Add("info", "stall", $"{DisplayName(cfg, hw, id)} is spinning again.");
            rt.SilentSince = rt.StallSince = null;
            rt.Silent = rt.Stalled = false;
            // A few readings in a row, so a single glitch doesn't count. Remembered across restarts.
            if (!seen && ++rt.SpinTicks >= 3)
                _config.Mutate(c => (c.ControlMeta.TryGetValue(id, out var x) ? x : c.ControlMeta[id] = new ControlMeta()).SeenFanId = paired);
            return noReaction ? "no-reaction" : null;
        }

        rt.SpinTicks = 0;
        bool testing = _job is { IsRunning: true } job && job.ControlId == id;
        if (seen && rpm != null && rt.Software && rt.Last >= 40 && now > rt.KickUntil && !testing)
        {
            rt.StallSince ??= now;
            if (!rt.Stalled && (now - rt.StallSince.Value).TotalSeconds >= 15)
            {
                rt.Stalled = true;
                _events.Add("critical", "stall", $"{DisplayName(cfg, hw, id)} reports 0 RPM at {rt.Last:0}% — fan may be stalled or disconnected.");
            }
        }
        else
        {
            rt.StallSince = null;
            rt.Stalled = false;
        }
        if (seen) return null;

        // Below 40% a fan may simply be off (zero-RPM mode), so silence only counts while the output is clearly driven.
        if (rpm != null && duty >= 40)
        {
            rt.SilentSince ??= now;
            if ((now - rt.SilentSince.Value).TotalSeconds >= 15) rt.Silent = true;
        }
        else rt.SilentSince = null;
        return rt.Silent || noReaction ? "no-rpm" : null;
    }

    private static string FanName(AppConfig cfg, HardwareMonitor hw, string fanId) =>
        cfg.SensorPrefs.TryGetValue(fanId, out var sp) && !string.IsNullOrWhiteSpace(sp.Name) ? sp.Name!
        : hw.Index.TryGetValue(fanId, out var i) ? hw.Sensors[i].Name : fanId;

    public static string DisplayName(AppConfig cfg, HardwareMonitor hw, string controlId)
    {
        if (cfg.ControlMeta.TryGetValue(controlId, out var m) && !string.IsNullOrWhiteSpace(m.Name)) return m.Name!;
        var paired = cfg.ControlMeta.GetValueOrDefault(controlId)?.PairedFanId ?? GuessPair(hw, controlId);
        if (paired != null && cfg.SensorPrefs.TryGetValue(paired, out var sp) && !string.IsNullOrWhiteSpace(sp.Name)) return sp.Name!;
        if (hw.Index.TryGetValue(controlId, out var i))
        {
            var s = hw.Sensors[i];
            return s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal) && !s.Name.Contains("GPU", StringComparison.OrdinalIgnoreCase) ? "GPU " + s.Name : s.Name;
        }
        return controlId;
    }

    private void EvaluateSafety(AppConfig cfg, HardwareMonitor hw, float?[] values, DateTimeOffset now)
    {
        if (_critVersion != hw.Version)
        {
            _critVersion = hw.Version;
            _cpuCrit = hw.Sensors.Select((s, i) => (s, i))
                .Where(x => x.s.HardwareType == "Cpu" && x.s.Type == "Temperature" &&
                            (x.s.Id == SensorPicker.CpuTemp(hw.Sensors) || x.s.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase)))
                .Select(x => x.i).ToList();
            _gpuCrit = hw.Sensors.Select((s, i) => (s, i))
                .Where(x => x.s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal) && x.s.Type == "Temperature" &&
                            (x.s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || x.s.Name.Equals("Core", StringComparison.OrdinalIgnoreCase)))
                .Select(x => x.i).ToList();
        }

        if (!cfg.Safety.Enabled)
        {
            if (_safety) ClearSafety("Safety override disabled.");
            return;
        }

        double cpu = Max(_cpuCrit, values), gpu = Max(_gpuCrit, values);
        if (!_safety)
        {
            string? reason = null;
            if (cpu >= cfg.Safety.CpuCritical) reason = $"CPU reached {cpu:0} °C (limit {cfg.Safety.CpuCritical:0} °C)";
            else if (gpu >= cfg.Safety.GpuCritical) reason = $"GPU reached {gpu:0} °C (limit {cfg.Safety.GpuCritical:0} °C)";
            if (reason != null)
            {
                _safety = true;
                _safetyReason = reason;
                _safetySince = now;
                _events.Add("critical", "safety", $"Safety override: {reason}. Managed fans forced to 100%.", null, Math.Max(cpu, gpu));
            }
        }
        else if (cpu < cfg.Safety.CpuCritical - cfg.Safety.ReleaseDelta && gpu < cfg.Safety.GpuCritical - cfg.Safety.ReleaseDelta)
        {
            ClearSafety($"Temperatures back to normal (CPU {cpu:0} °C, GPU {gpu:0} °C).");
        }
    }

    private void ClearSafety(string msg)
    {
        _safety = false;
        _safetyReason = null;
        _safetySince = null;
        _events.Add("info", "safety", "Safety override released: " + msg);
    }

    private static double Max(List<int> idx, float?[] values)
    {
        double m = double.MinValue;
        foreach (var i in idx)
            if (i < values.Length && values[i] is float v && v is > 0 and < 150 && v > m) m = v;
        return m;
    }

    private void TickJob(HardwareMonitor hw, float?[] values, Func<string, float?> get, DateTimeOffset now)
    {
        var job = _job;
        if (job is not { IsRunning: true }) return;
        if (!hw.Controls.ContainsKey(job.ControlId)) { job.Finish("failed", "The fan control disappeared."); return; }
        double hottest = Math.Max(Max(_cpuCrit, values), Max(_gpuCrit, values));
        if (_safety || hottest >= 88)
        {
            _batch.Clear();
            _batchTotal = 0;
            job.Finish("failed", "Stopped: system is too hot to safely run fans at low speed.");
            _events.Add("warning", "fan", $"{job.Kind} of {job.ControlName} aborted (temperature).");
            return;
        }
        var fanIds = hw.Sensors.Where(s => s.Type == "Fan").Select(s => s.Id).ToList();
        job.Advance(now, fanIds, get);
        if (job.IsRunning) return;
        OnJobFinished(job, hw);
        if (_batchTotal == 0) return;
        // Count each output once, on its last step: identify for "identify all", calibrate for "calibrate all".
        if (job.Kind == _batchKind)
        {
            if (job.State == "done" && (job.Kind == "calibrate" || job.ResultPairedFan != null)) _batchOk++;
        }
        StartNext(hw);
    }

    private void OnJobFinished(FanJob job, HardwareMonitor hw)
    {
        if (job.State != "done") return;
        if (job.Kind == "identify")
        {
            var cfg = _config.Current;
            // Fans that reacted too and have no output of their own are wired to this one.
            var owned = hw.Controls.Keys.Where(k => k != job.ControlId).Select(k => PairedFan(cfg, hw, k, out _)).ToHashSet();
            var followers = job.ResultAlsoReacted.Where(f => !owned.Contains(f)).ToList();
            _config.Mutate(c =>
            {
                ControlMeta.SetFollowers(c, job.ControlId, followers);
                var m = c.ControlMeta[job.ControlId];
                m.NoReaction = job.ResultPairedFan == null;
                if (job.ResultPairedFan != null) m.PairedFanId = job.ResultPairedFan;
            });
            if (job.ResultPairedFan is { } fan)
            {
                _events.Add("info", "fan", $"{job.ControlName} is paired with fan sensor {fan}.");
                if (followers.Count > 0)
                    _events.Add("info", "fan", $"{job.ControlName} also drives {string.Join(", ", followers.Select(f => FanName(cfg, hw, f)))}.");
            }
            else
            {
                _events.Add("warning", "fan", $"{job.ControlName}: no fan speed changed. The header may be empty, its fan may not report a speed, or firmware/another app controls it.");
            }
        }
        else
        {
            _config.Mutate(c =>
            {
                var m = c.ControlMeta.TryGetValue(job.ControlId, out var x) ? x : c.ControlMeta[job.ControlId] = new ControlMeta();
                m.Calibration = job.Points.ToList();
                m.StopPercent = job.StopPercent;
                m.StartPercent = job.StartPercent;
                m.SteadyMin = null;
                m.CalibratedAt = DateTimeOffset.UtcNow;
            });
            _events.Add("info", "fan", $"Calibrated {job.ControlName}: stops below {job.StopPercent?.ToString("0") ?? "—"}%, starts at {job.StartPercent?.ToString("0") ?? "—"}%, max {job.Points.Select(p => p.Rpm).DefaultIfEmpty(0).Max():0} RPM.");
        }
    }

    /// <summary>Hands every fan we touched back to the firmware (service stop / pause).</summary>
    public void ReleaseAll(HardwareMonitor? hw)
    {
        if (hw == null) return;
        foreach (var (id, rt) in _rt)
        {
            if (!rt.Software) continue;
            if (hw.Controls.TryGetValue(id, out var ctl))
            {
                try { ctl.SetDefault(); _log.LogInformation("Released {Id} to BIOS control", id); }
                catch (Exception ex) { _log.LogWarning(ex, "Release of {Id} failed", id); }
            }
            rt.Software = false;
        }
    }
}

/// <summary>Step sequencer for "identify" (pairing) and "calibrate" (duty → RPM sweep).</summary>
internal sealed class FanJob
{
    private readonly List<(double Pct, double Secs, bool Up)> _plan = new();
    private readonly Dictionary<string, List<double>> _samples = new();
    private readonly List<Dictionary<string, double>> _readings = new();
    private int _step = -1;
    private DateTimeOffset _stepStart;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private double? _lastRpm;

    public string Id { get; } = Guid.NewGuid().ToString("n")[..8];
    public string Kind { get; }
    public string ControlId { get; }
    public string ControlName { get; }
    public string? PairedFan { get; }
    public string State { get; private set; } = "running";
    public string? Message { get; private set; }
    public bool IsRunning => State == "running";
    public double CurrentPercent => _step >= 0 && _step < _plan.Count ? _plan[_step].Pct : 100;
    /// <summary>The sensor on the same header as the output; preferred over a follower that reacts just as well.</summary>
    public string? NativeFan { get; init; }
    public string? ResultPairedFan { get; private set; }
    /// <summary>Other sensors that slowed down together with the paired one.</summary>
    public List<string> ResultAlsoReacted { get; private set; } = new();
    public List<CalibrationPoint> Points { get; } = new();
    public double? StopPercent { get; private set; }
    public double? StartPercent { get; private set; }
    public string? BatchKind { get; init; }
    public int BatchIndex { get; init; }
    public int BatchTotal { get; init; }

    public FanJob(string kind, string controlId, string name, string? pairedFan)
    {
        Kind = kind;
        ControlId = controlId;
        ControlName = name;
        PairedFan = pairedFan;
        if (kind == "identify")
        {
            _plan.Add((100, 8, false));
            _plan.Add((20, 8, false));
        }
        else
        {
            for (int p = 100; p >= 0; p -= 10) _plan.Add((p, p == 100 ? 8 : p == 0 ? 9 : 5, false));
            for (int p = 5; p <= 60; p += 5) _plan.Add((p, 6, true));
        }
        Message = kind == "identify" ? "Spinning the fan up and down to find its RPM sensor…" : "Sweeping duty from 100% to 0%…";
    }

    public void Finish(string state, string? message)
    {
        State = state;
        Message = message;
    }

    public void Advance(DateTimeOffset now, List<string> fanIds, Func<string, float?> get)
    {
        if (_step < 0) { _step = 0; _stepStart = now; }
        var (pct, secs, up) = _plan[_step];
        var elapsed = (now - _stepStart).TotalSeconds;
        if (PairedFan != null) _lastRpm = get(PairedFan);

        if (elapsed >= secs - 2.5)
            foreach (var f in fanIds)
                if (get(f) is float v)
                    (_samples.TryGetValue(f, out var l) ? l : _samples[f] = new List<double>()).Add(v);

        if (elapsed < secs) return;

        var reading = _samples.ToDictionary(k => k.Key, k => k.Value.Count > 0 ? k.Value.Average() : 0);
        _samples.Clear();
        _readings.Add(reading);

        if (Kind == "calibrate" && PairedFan != null)
        {
            var rpm = reading.GetValueOrDefault(PairedFan);
            if (!up && _step == 0 && rpm < 50)
            {
                // Nothing spins at 100%: an empty header (or one the firmware/another app holds). Don't sweep it.
                Finish("failed", "This output reports no fan speed at 100%, so it can't be calibrated.");
                return;
            }
            if (!up)
            {
                Points.Add(new CalibrationPoint { Percent = pct, Rpm = Math.Round(rpm) });
                if (rpm < 50 && StopPercent == null && pct > 0) StopPercent = pct;
                Message = $"Measuring at {pct:0}% → {rpm:0} RPM";
            }
            else
            {
                Message = $"Finding start speed: {pct:0}% → {rpm:0} RPM";
                if (rpm >= 50) { StartPercent = pct; Complete(); return; }
            }
            // If the fan never stopped going down, it can't stop: skip the upward sweep.
            if (!up && _step + 1 < _plan.Count && _plan[_step + 1].Up && rpm >= 50)
            {
                StartPercent = 0;
                Complete();
                return;
            }
        }

        _step++;
        _stepStart = now;
        if (_step >= _plan.Count) Complete();
        else if (Kind == "identify") Message = "Measuring at low speed…";
    }

    private void Complete()
    {
        if (Kind == "identify" && _readings.Count >= 2)
        {
            var hi = _readings[0];
            var lo = _readings[1];
            var reacted = hi.Keys
                .Select(k => (k, d: hi[k] - lo.GetValueOrDefault(k), rel: hi[k] > 0 ? (hi[k] - lo.GetValueOrDefault(k)) / hi[k] : 0))
                .Where(x => x.d > 150 && x.rel > 0.2)
                .OrderByDescending(x => x.k == NativeFan)
                .ThenByDescending(x => x.d)
                .ToList();
            var best = reacted.FirstOrDefault();
            ResultPairedFan = best.k;
            // Wired together means slowing down about as much; a smaller drop is another fan reacting to temperature.
            ResultAlsoReacted = reacted.Skip(1).Where(x => x.rel >= best.rel * 0.6).Select(x => x.k).ToList();
            Message = best.k != null ? $"Found it: RPM dropped by {best.d:0} when slowed down." : "No RPM sensor reacted to this control.";
        }
        else if (Kind == "calibrate")
        {
            if (StopPercent != null && StartPercent == null) StartPercent = Math.Min(100, StopPercent.Value + 10);
            Message = "Calibration complete.";
        }
        State = "done";
    }

    public JobStatus Status() => new()
    {
        Id = Id,
        Kind = Kind,
        ControlId = ControlId,
        ControlName = ControlName,
        State = State,
        Message = Message,
        Step = Math.Max(0, _step) + (IsRunning ? 0 : 1),
        TotalSteps = Kind == "identify" ? 2 : _plan.Count(p => !p.Up) + 1,
        Percent = CurrentPercent,
        Rpm = _lastRpm,
        Started = _started,
        PairedFanId = ResultPairedFan,
        Points = Points.ToList(),
        StopPercent = StopPercent,
        StartPercent = StartPercent,
        BatchKind = BatchKind,
        BatchIndex = BatchIndex,
        BatchTotal = BatchTotal,
    };
}
