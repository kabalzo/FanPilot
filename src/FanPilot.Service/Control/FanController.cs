using FanPilot.Service.Config;
using FanPilot.Service.Hardware;
using FanPilot.Service.Storage;
using LibreHardwareMonitor.Hardware;

namespace FanPilot.Service.Control;

/// <summary>
/// Turns profile settings into duty cycles and writes them to the hardware. Runs on the engine thread only.
/// Fans on BIOS mode stay under BIOS/firmware control, except while Keep Cool, Boost or a test runs them.
/// Times are measured with <see cref="_mono"/>, not the clock, which can be set back.
/// </summary>
public sealed class FanController
{
    private sealed class Rt
    {
        public bool Software;
        /// <summary>The hardware did not take SetDefault() yet.</summary>
        public bool Releasing;
        public int ReleaseTries;
        /// <summary>The chip's own settings are unknown (see <see cref="Recover"/>), so it can't have this output back until the PC restarts.</summary>
        public bool Orphan;
        public double? Last;
        /// <summary>The value last sent, or tried to: <see cref="Last"/> as rounded for the device.</summary>
        public float Sent = float.NaN;
        /// <summary>The PC slept, and the chip may have lost its settings: send the value again.</summary>
        public bool Resend;
        /// <summary>The last speed the user's settings asked for, so not that of a test, Boost or the overheating protection. Null: the BIOS had the fan.</summary>
        public double? Wanted;
        public double LastWrite = double.MinValue;
        public double KickUntil;
        public double? StallSince;
        public bool Stalled;
        public string? FanId;
        public int SpinTicks;
        public double? SilentSince;
        public bool Silent;
        public bool WriteFailed;
        public bool Overridden;
        /// <summary>Since when the chip or device has had a lower speed than FanPilot sets, or can't be read; and when that was reported.</summary>
        public double? RefusedSince, RefusedReported;
        /// <summary>
        /// The device has reported the duty while FanPilot had the output. If it stops doing that, it is back on its own control. For a
        /// mainboard's chip this stays true: it always reports the duty then.
        /// </summary>
        public bool DutySeen;
    }

    private const double OrphanPercent = 70;
    /// <summary>Don't start low-speed tests, and stop running ones, from this temperature on.</summary>
    private const double TooHotForTests = 88;

    private readonly ConfigStore _config;
    private readonly Journal _events;
    private readonly ILogger _log;
    private readonly Dictionary<string, Rt> _rt = new();
    private readonly TakenFans _taken;
    private readonly CurveEngine _curves = new();
    private readonly KeepCool _cool = new();
    private FanJob? _job;
    private bool _safety;
    /// <summary>The override was reported. Not when FanPilot controls no fan: then it does nothing.</summary>
    private bool _safetyTold;
    private string? _safetyReason;
    private DateTimeOffset? _safetySince;
    private double _mono;
    private bool _recovered;
    private int _recoverVersion = -1;
    private double _bootCheck;
    private double _hottest = double.MinValue, _cpuBlindFor;
    private int _critVersion = -1;
    private long? _asleep;
    private bool _repeatStep;
    /// <summary>Milliseconds the PC has slept or hibernated since it started.</summary>
    internal Func<long> Asleep = () => Environment.TickCount64 - Processes.Native.AwakeMs;
    /// <summary>One write to a mainboard's chip at a time: when the hardware thread hangs, <see cref="ReleaseAfterHang"/> comes from another one.</summary>
    private readonly object _chipWrites = new();
    private volatile bool _closed;
    /// <summary>Each processor and graphics card by itself, so that one that answers doesn't hide another one that doesn't.</summary>
    private sealed class Chip
    {
        public List<int> Temps = new();
        public double Now = double.MinValue, BlindFor;
        public bool Tripped, Reported;
        /// <summary>What was reported about it.</summary>
        public string? Warning;
    }
    private Dictionary<string, Chip> _cards = new(), _cpus = new();
    private bool _lostReported, _sharedReported;
    private bool _blindReported;
    private string? _blindWarning;
    private bool _wasEnabled;

    private DateTimeOffset? _boostUntil;
    private double _boostEnd;
    public DateTimeOffset? BoostUntil
    {
        get => _boostUntil;
        set { if (value != null) CancelJob("Stopped, because Boost was turned on."); _boostUntil = value; _boostEnd = value is { } v ? _mono + (v - DateTimeOffset.UtcNow).TotalSeconds : 0; }
    }
    public SafetyStatus Safety => new() { Active = _safety && _safetyTold, Reason = _safetyReason, Since = _safetySince };
    public Dictionary<string, CurveLive> CurveLive => _curves.Live;
    public JobStatus? Job => _job?.Status();
    public KeepCoolStatus? Cool => _cool.Status;

    /// <param name="stateFile">Where to remember which fans are in use, for <see cref="Recover"/>.</param>
    public FanController(ConfigStore config, Journal events, ILogger log, string? stateFile = null)
    {
        _taken = new TakenFans(stateFile, log);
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

    /// <summary>The name the user gave this output or its fan, if any.</summary>
    public static string? OwnName(AppConfig cfg, HardwareMonitor hw, string controlId)
    {
        var m = cfg.ControlMeta.GetValueOrDefault(controlId);
        if (!string.IsNullOrWhiteSpace(m?.Name)) return m.Name;
        var paired = m?.PairedFanId ?? GuessPair(hw, controlId);
        return paired != null && cfg.SensorPrefs.TryGetValue(paired, out var sp) && !string.IsNullOrWhiteSpace(sp.Name) ? sp.Name : null;
    }

    /// <summary>Pumps must keep running. Without a choice of your own, one is assumed when your name or the header's says so, or that of any fan it drives.</summary>
    public static bool IsPump(AppConfig cfg, HardwareMonitor hw, string controlId)
    {
        var meta = cfg.ControlMeta.GetValueOrDefault(controlId);
        if (meta?.Pump is bool own) return own;
        static bool Says(string? name) => name?.Contains("pump", StringComparison.OrdinalIgnoreCase) == true;
        bool Named(string? id) => id != null && (Says(cfg.SensorPrefs.GetValueOrDefault(id)?.Name) || (hw.Index.TryGetValue(id, out var i) && Says(hw.Sensors[i].Name)));
        return Says(meta?.Name) || Named(controlId) || Named(PairedFan(cfg, hw, controlId, out _)) || meta?.FollowerFanIds?.Any(Named) == true;
    }

    // ------------------------------------------------------------------ jobs

    /// <summary>A graphics card's fans cool the card, all others at least partly the processor. Its temperature has to be known to stop in time.</summary>
    private double BlindFor(HardwareMonitor hw, string controlId) =>
        hw.Index.TryGetValue(controlId, out var i) && hw.Sensors[i].HardwareType.StartsWith("Gpu", StringComparison.Ordinal)
            ? _cards.TryGetValue(hw.Sensors[i].HardwareId, out var card) ? card.BlindFor : double.MaxValue : _cpuBlindFor;

    private void RequireSafeToTest(string kind, HardwareMonitor hw, IEnumerable<string> controlIds)
    {
        if (_safety || _hottest >= TooHotForTests) throw new InvalidOperationException("The CPU or GPU is too hot to run fans at low speed now. Try again when it has cooled down.");
        if (_boostUntil != null) throw new InvalidOperationException("Boost runs all fans at 100% now. Stop Boost before you test fans.");
        if (kind == "calibrate" && controlIds.Any(id => BlindFor(hw, id) > 0))
            throw new InvalidOperationException("FanPilot can't read the temperature of the processor or graphics card that this cools, so it couldn't stop if it got hot. Check that both are turned on under Settings → Hardware.");
    }

    public string StartJob(string kind, string controlId, HardwareMonitor hw)
    {
        if (_job is { IsRunning: true }) throw new InvalidOperationException("Another identify/calibration job is already running.");
        if (!hw.Controls.ContainsKey(controlId)) throw new InvalidOperationException("Unknown fan control.");
        RequireSafeToTest(kind, hw, [controlId]);
        _batch.Clear();
        _batchTotal = 0;
        var cfg = _config.Current;
        string? paired = PairedFan(cfg, hw, controlId, out _);
        if (kind == "calibrate" && paired == null)
            throw new InvalidOperationException("Pair this control with an RPM sensor first (use Identify).");
        if (kind == "calibrate" && _rt.TryGetValue(controlId, out var rt) && rt.Silent)
            throw new InvalidOperationException("This output reports no fan speed, so there is nothing to calibrate. Run Identify to check it again.");
        return Begin(new FanJob(kind, controlId, DisplayName(cfg, hw, controlId), paired, IsPump(cfg, hw, controlId)) { NativeFan = GuessPair(hw, controlId) });
    }

    /// <summary>
    /// Runs identify or calibrate on every fan output, one at a time. "Calibrate all" first identifies any output
    /// whose RPM sensor is only guessed, and skips outputs where nothing responds.
    /// </summary>
    public string StartAll(string kind, HardwareMonitor hw)
    {
        if (_job is { IsRunning: true }) throw new InvalidOperationException("Another identify/calibration job is already running.");
        if (hw.Controls.Count == 0) throw new InvalidOperationException("No controllable fans were found.");
        RequireSafeToTest(kind, hw, hw.Controls.Keys);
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
            var job = new FanJob(item.Kind, item.ControlId, DisplayName(cfg, hw, item.ControlId), paired, IsPump(cfg, hw, item.ControlId))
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

    public void CancelJob(string why = "Cancelled by user.")
    {
        bool batch = _batchTotal > 0;
        _batch.Clear();
        _batchTotal = 0;
        if (_job is { IsRunning: true }) _job.Finish("cancelled", why);
        if (batch) _events.Add("info", "fan", "Stopped running the job on all fans.");
    }

    // ------------------------------------------------------------------ tick

    public IReadOnlyList<ControlStatus> Tick(AppConfig cfg, HardwareMonitor hw, float?[] values, double dt, DateTimeOffset now)
    {
        float? Get(string id) => hw.Index.TryGetValue(id, out var i) && i < values.Length ? values[i] : null;
        // A failed read can show up as 0 °C (or an absurd value). For the parts that matter most that means "missing", not "cold".
        float? Reading(string id) => Get(id) is float v && hw.Index.TryGetValue(id, out var i) && hw.Sensors[i] is { Type: "Temperature" } s
            && (s.HardwareType == "Cpu" || s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal)) && v is <= 0 or >= 150 ? null : Get(id);

        long asleep = Asleep();
        if (asleep - _asleep > 1000)
        {
            dt = Math.Min(dt, cfg.PollIntervalMs / 1000.0); // nothing was watched while the PC slept
            _taken.Refresh(); // before anything is written: a crash right after a Fast Startup
            _repeatStep = true;
            foreach (var rt in _rt.Values) rt.Resend = true;
        }
        _asleep = asleep;
        _mono += dt;
        if (!_recovered) { _recovered = true; Recover(cfg, hw); }
        else if (_recoverVersion != hw.Version) Recover(cfg, hw, returned: true);
        _recoverVersion = hw.Version;
        if (_mono >= _bootCheck) { _bootCheck = _mono + 30; _taken.Refresh(); }
        EvaluateSafety(cfg, hw, values, now, dt);
        if (_wasEnabled && !cfg.ControlEnabled) CancelJob("Stopped, because fan control was paused.");
        _wasEnabled = cfg.ControlEnabled;
        var profile = cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId) ?? cfg.Profiles[0];
        var outputs = _curves.Evaluate(profile, Reading, dt);
        TickJob(hw, Get);
        _repeatStep = false;

        if (_boostUntil is { } bu && (bu <= now || _mono >= _boostEnd)) BoostUntil = null;
        bool boost = _boostUntil != null;

        Dictionary<string, double?>? cool = null;
        if (cfg.KeepCool && cfg.ControlEnabled)
        {
            cool = _cool.Tick(cfg, hw, CoolFans(cfg, hw), Reading, dt, full: boost || _safety, testing: _job is { IsRunning: true } running ? running.ControlId : null);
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
                    target = 100; // the setting is about curves, where the user chose the sensor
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
                    target = cfg.Safety.FullSpeedOnSensorLoss ? 100 : rt.Wanted; // without an earlier speed the BIOS keeps the fan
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

            var paired = PairedFan(cfg, hw, id, out var guessed);
            var rpm = paired != null ? Get(paired) : null;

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
                // Some chips don't say what the BIOS had set, and after sleep it may have stopped the fan.
                bool stopped = from <= 0.5 || (rpm < 50 && (rt.Resend || (rt.Last ?? duty) == null));
                if (stopped && tv > 0.5 && def.StartBoostPercent > tv) rt.KickUntil = _mono + 3;
                if (_mono < rt.KickUntil && tv > 0) tv = Math.Max(tv, def.StartBoostPercent);
                p = tv;
            }

            if (p is double pv)
            {
                float lo = SafeGet(() => ctl.MinSoftwareValue, 0f);
                float hi = SafeGet(() => ctl.MaxSoftwareValue, 100f);
                if (hi <= lo) { lo = 0; hi = 100; }
                p = Math.Clamp(pv, pv <= 0 && lo <= 0 ? 0 : lo, hi);
            }

            if (rt.Orphan && p == null)
            {
                p = _safety ? 100 : OrphanPercent;
                if (_safety) state = "safety";
            }
            if (state is "manual" or "curve" or "cool" or "bios" or "paused") rt.Wanted = p;
            hw.Writing(ctl.Sensor?.Hardware); // a driver call that never returns: the watchdog and the release after it have to know which device
            try { Apply(ctl, id, rt, p, duty, cfg, hw); }
            finally { hw.Writing(null); }

            var issue = CheckFan(cfg, hw, id, rt, paired, rpm, duty);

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
                RestPercent = ChipFans.RestPercent(ctl),
                Issue = issue,
                Pump = IsPump(cfg, hw, id),
                FollowerFanIds = cfg.ControlMeta.GetValueOrDefault(id)?.FollowerFanIds?.Where(f => f != paired && hw.Index.ContainsKey(f)).ToList() ?? [],
            });
        }

        if (anyLost && !_lostReported)
        {
            _events.Add("warning", "sensor", "A fan lost the temperature sensor it follows" + (cfg.Safety.FullSpeedOnSensorLoss || cool != null ? " — affected fans set to 100%." : "."));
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
    private void Apply(IControl ctl, string id, Rt rt, double? p, float? duty, AppConfig cfg, HardwareMonitor hw)
    {
        if (ChipFans.IsChip(ctl))
        {
            lock (_chipWrites)
                if (!_closed) ApplyNow(ctl, id, rt, p, duty, cfg, hw);
        }
        else if (!_closed) ApplyNow(ctl, id, rt, p, duty, cfg, hw);
    }

    private void ApplyNow(IControl ctl, string id, Rt rt, double? p, float? duty, AppConfig cfg, HardwareMonitor hw)
    {
        if (p is not double value)
        {
            if (rt.Software || rt.Releasing) Release(ctl, id, rt);
            return;
        }

        var v = (float)Math.Round(value, ChipFans.WholePercent(ctl) ? 0 : 1);
        double age = _mono - rt.LastWrite;
        // Usually another program that uses the chip, or a graphics driver that doesn't allow it. The library gives up without an error then.
        // Graphics cards and coolers need longer to follow, and not all reach every speed exactly.
        bool chip = ChipFans.IsChip(ctl);
        if (!rt.Software && !chip) rt.DutySeen = false;
        else if (rt.Software && duty != null && age >= 1) rt.DutySeen = true;
        bool overridden = rt.Software && age >= 5 && (duty is float actual ? rt.Last is double last && Math.Abs(actual - last) > 3 : rt.DutySeen);
        if (overridden && !rt.Overridden)
            _log.LogInformation("{Name} is at {Actual} instead of {Value:0}%; setting it again", DisplayName(cfg, hw, id), duty is float d ? $"{d:0}%" : "the chip's own speed", v);
        if (overridden || age >= 5) rt.Overridden = overridden;
        if (!rt.Overridden || duty > v - (chip ? 3 : 10) || (duty == null && !chip)) rt.RefusedSince = null;
        else if (_mono - (rt.RefusedSince ??= _mono) >= (chip ? 15 : 45) && !(_mono - rt.RefusedReported < (chip || _safety ? 600 : 86_400)))
        {
            rt.RefusedReported = _mono;
            _events.Add(_safety ? "critical" : "warning", "fan", $"{DisplayName(cfg, hw, id)} doesn't take the speed FanPilot sets: it should run at {v:0}%, but {(duty is float now ? $"is at {now:0}%" : "its speed can't be read")}. " +
                (chip ? "Close other fan or monitoring tools; if that doesn't help, restart the PC." : "Close other programs that control this fan. If there are none, its driver doesn't let FanPilot control it: set it to BIOS."));
        }

        bool unsent = Math.Abs(v - ctl.SoftwareValue) >= 0.05; // small steps add up
        if (!rt.Software || rt.Last is null || rt.Resend || !(Math.Abs(v - rt.Sent) < 0.5) || overridden || age >= (unsent ? 5 : 30) || !_taken.Has(id) && ChipFans.For(ctl) is { Taken: false })
        {
            try
            {
                var fan = ChipFans.For(ctl);
                // On the list before the write: a crash during it must not leave the fan at this speed for good.
                if (!rt.Software || fan is { Taken: false }) _taken.Set(id, null);
                if (overridden || rt.Resend) fan?.CheckSecondAgain();
                Take(ctl, v);
                // The library notes the chip's own settings just before it writes. Without them nothing was written: another program
                // was using the chip. A crash now would otherwise leave the fan at the speed for fans of unknown setting.
                if (fan is { Taken: false } && !rt.Orphan) _taken.Remove(id);
                else if (!_taken.Has(id)) _taken.Set(id, rt.Orphan ? null : fan?.Read());
                if (!rt.Software)
                {
                    _log.LogInformation("Taking control of {Name} ({Id})", DisplayName(cfg, hw, id), id);
                    if (!_sharedReported && ChipFans.For(ctl) is { SharesController: true })
                    {
                        _sharedReported = true;
                        _events.Add("info", "fan", $"{DisplayName(cfg, hw, id)} is on the second fan chip of this Gigabyte board. While FanPilot controls it, the board may stop regulating the other fans on that chip, so set those in FanPilot too.");
                    }
                }
                rt.Software = true;
                rt.Releasing = false;
                rt.LastWrite = _mono;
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
                if (!rt.Software) rt.Releasing = true; // the device may have taken it all the same, and then has to be handed back
            }
            rt.Sent = v;
            rt.Resend = false;
        }
        rt.Last = value;
    }

    /// <summary>Sends a speed. Before the first one, it finds out what the chip did with this output.</summary>
    private static void Take(IControl ctl, float v)
    {
        if (ChipFans.For(ctl) is not { Taken: false } fan) { Send(ctl, v); return; }
        if (!fan.ReadMode(out var mode)) return; // the chip is busy, so a value would be dropped as well
        Send(ctl, v);
        if (mode is not bool own) return;
        fan.CorrectMode(own);
        // With the right state the library also switches the output to regulated.
        for (int i = 0; !own && fan.Taken && i < 5; i++)
        {
            if (i > 0) Thread.Sleep(5);
            Send(ctl, v);
            if (fan.ReadMode(out var now) && now == true) break;
        }
    }

    /// <summary>LibreHardwareMonitor drops a value equal to its last one, so repeat it with the smallest possible difference.</summary>
    private static void Send(IControl ctl, float v)
    {
        // It also remembers a value that failed to reach the device, so this doesn't depend on whether FanPilot has the output already.
        bool same = ctl.ControlMode == ControlMode.Software && ctl.SoftwareValue == v;
        if (ChipFans.WholePercent(ctl))
        {
            v = MathF.Round(v);
            if (same) ctl.SetSoftware(v >= 100 ? v - 1 : v + 1);
            ctl.SetSoftware(v);
        }
        else ctl.SetSoftware(!same ? v : v >= 100 ? MathF.BitDecrement(v) : MathF.BitIncrement(v));
    }

    /// <summary>Hands an output back to the firmware. Returns false when the hardware didn't take it: call again.</summary>
    private bool Release(IControl ctl, string id, Rt rt)
    {
        if (!rt.Releasing) rt.ReleaseTries = 0;
        rt.Software = false;
        rt.Releasing = true;
        rt.Last = null;
        rt.KickUntil = 0;
        rt.Overridden = false;
        rt.RefusedSince = null;
        // The chip is normally busy for milliseconds. If it never answers, keep trying, but not on every tick.
        if (rt.ReleaseTries++ > 30 && rt.ReleaseTries % 30 != 0) return false;
        bool done;
        try
        {
            var rest = ChipFans.RestPercent(ctl);
            // Set like any other speed first: a Kraken goes on getting the last one that was set. A second SetDefault() alone does nothing.
            if (rest is float r) ctl.SetSoftware(r);
            else if (ctl.ControlMode == ControlMode.Default || (ctl.ControlMode == ControlMode.Undefined && ChipFans.IsServerBoard(ctl))) ctl.SetSoftware(ctl.SoftwareValue > 0 ? ctl.SoftwareValue : (float)OrphanPercent);
            ctl.SetDefault();
            // These can miss it without an error, for example while the maker's own software uses them.
            done = rest != null ? rt.ReleaseTries >= 3 : ChipFans.For(ctl) is not { HandedBack: false };
        }
        catch (Exception ex)
        {
            done = false;
            if (rt.ReleaseTries == 1) _log.LogWarning(ex, "Restoring default control for {Id} failed; trying again", id);
        }
        if (done)
        {
            rt.Releasing = false;
            _taken.Remove(id);
        }
        else if (rt.ReleaseTries == 30) _log.LogWarning("{Id} still doesn't go back to BIOS control; trying again now and then", id);
        return done;
    }

    /// <summary>
    /// The hardware was opened again. Whatever could not be handed back before that is still on the list, and the new objects would
    /// take FanPilot's own speed for the BIOS setting.
    /// </summary>
    public void HardwareReopened()
    {
        _recovered = false;
        _repeatStep = true;
    }

    /// <summary>
    /// After a crash, or an unsuccessful release: gives back the fans that FanPilot was driving. Outputs that aren't there yet stay on the
    /// list for the next call.
    /// </summary>
    /// <param name="returned">Only outputs that were gone and are back, like those of a USB device that kept its last speed meanwhile.</param>
    public void Recover(AppConfig cfg, HardwareMonitor hw, bool returned = false)
    {
        foreach (var (id, saved) in returned ? _taken.Now() : _taken.Load())
        {
            if (!hw.Controls.TryGetValue(id, out var ctl)) continue;
            if (returned && _rt.TryGetValue(id, out var known) && (known.Software || known.Releasing || known.Orphan)) continue;
            var rt = _rt.TryGetValue(id, out var r) ? r : _rt[id] = new Rt();
            // Graphics cards restore themselves when asked; a motherboard chip has to be told what it did before.
            if (!ChipFans.IsChip(ctl) || (saved != null && ChipFans.For(ctl)?.Prepare(saved) == true))
            {
                bool done = false;
                hw.Writing(ctl.Sensor?.Hardware);
                try { for (int i = 0; i < 10 && !(done = Release(ctl, id, rt)); i++) Thread.Sleep(20); }
                finally { hw.Writing(null); }
                _log.LogInformation("{Id} was still under FanPilot's control; it {Result}", id, done ? "is back on BIOS control" : "doesn't go back to BIOS control yet");
            }
            else if (!rt.Orphan)
            {
                rt.Orphan = true;
                rt.Releasing = false;
                _events.Add("warning", "fan", $"FanPilot didn't stop properly last time and can't tell what the BIOS had set for {DisplayName(cfg, hw, id)}. On BIOS mode it runs at {OrphanPercent:0}% until you restart the PC.");
            }
        }
    }

    /// <summary>Every fan FanPilot is driving to 100 %, without looking at anything else. For when ticks keep failing.</summary>
    public void FullSpeed(HardwareMonitor hw)
    {
        foreach (var (id, rt) in _rt)
        {
            if (_closed || !rt.Software || !hw.Controls.TryGetValue(id, out var ctl)) continue;
            hw.Writing(ctl.Sensor?.Hardware);
            try { Send(ctl, 100); rt.Last = 100; rt.Sent = 100; rt.LastWrite = _mono; }
            catch (Exception ex) { _log.LogWarning(ex, "Setting {Id} to 100% failed", id); }
            finally { hw.Writing(null); }
        }
    }

    /// <summary>
    /// Detects stalls and returns the <see cref="ControlStatus.Issue"/>. Only a fan that has been seen spinning can stall:
    /// a header that never reported a speed is empty, or its fan has no speed signal (hub, splitter, separate power).
    /// </summary>
    private string? CheckFan(AppConfig cfg, HardwareMonitor hw, string id, Rt rt, string? paired, float? rpm, float? duty)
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
        if (seen && rpm != null && rt.Software && rt.Last >= 40 && _mono > rt.KickUntil && !testing)
        {
            rt.StallSince ??= _mono;
            if (!rt.Stalled && _mono - rt.StallSince.Value >= 15)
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
            rt.SilentSince ??= _mono;
            if (_mono - rt.SilentSince.Value >= 15) rt.Silent = true;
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

    private void EvaluateSafety(AppConfig cfg, HardwareMonitor hw, float?[] values, DateTimeOffset now, double dt)
    {
        if (_critVersion != hw.Version)
        {
            _critVersion = hw.Version;
            var main = SensorPicker.CpuTemps(hw.Sensors);
            _cpus = Chips(hw, "Cpu", _cpus, s => main.Contains(s.Id) || s.Name.Contains("Core Max", StringComparison.OrdinalIgnoreCase));
            _cards = Chips(hw, "Gpu", _cards, s => s.Name.Equals("GPU Core", StringComparison.OrdinalIgnoreCase) || s.Name.Equals("Core", StringComparison.OrdinalIgnoreCase));
        }

        // Turned off, it still acts at the highest limits that can be set: no setting may let the PC overheat.
        double cpuLimit = cfg.Safety.Enabled ? cfg.Safety.CpuCritical : SafetyConfig.CpuCeiling;
        double gpuLimit = cfg.Safety.Enabled ? cfg.Safety.GpuCritical : SafetyConfig.GpuCeiling;
        double cpu = Measure(_cpus, values, dt), gpu = Measure(_cards, values, dt);
        _hottest = Math.Max(cpu, gpu);
        _cpuBlindFor = _cpus.Count == 0 || _cpus.Values.Any(c => c.BlindFor > 0) ? _cpuBlindFor + dt : 0;
        if (_cpuBlindFor == 0) _blindReported = false;
        else if (_cpuBlindFor > 60 && !_blindReported && _rt.Values.Any(r => r.Software))
        {
            _blindReported = true;
            _events.Add("warning", "safety", _blindWarning = _cpus.Count > 1 && cpu > double.MinValue
                ? "FanPilot can't read the temperature of one of the processors, so its overheating protection doesn't cover that one."
                : "FanPilot can't read the CPU temperature, so its overheating protection doesn't cover the processor.");
        }
        foreach (var card in _cards.Values)
        {
            if (card.BlindFor == 0) card.Reported = false;
            else if (card.BlindFor > 60 && !card.Reported && card.Temps.Any(hw.IsStale) && _rt.Values.Any(r => r.Software))
            {
                // Not when there is simply no reading: laptops switch the card off when nothing needs it.
                card.Reported = true;
                _events.Add("warning", "safety", card.Warning = $"The temperature of {hw.Sensors[card.Temps[0]].HardwareName} is stuck, so FanPilot's overheating protection doesn't cover it. Restarting the PC usually helps; otherwise look for a newer graphics driver.");
            }
        }
        bool wasTripped = _safety, managed = Managed(cfg, hw);
        foreach (var chip in _cpus.Values.Where(c => c.Now >= cpuLimit)) chip.Tripped = _safety = true;
        foreach (var card in _cards.Values.Where(c => c.Now >= gpuLimit)) card.Tripped = _safety = true;
        if (!_safety) return;
        if (!wasTripped)
        {
            bool byCpu = _cpus.Values.Any(c => c.Tripped);
            _safetyReason = byCpu ? $"CPU reached {cpu:0} °C (limit {cpuLimit:0} °C)" : $"GPU reached {gpu:0} °C (limit {gpuLimit:0} °C)";
            _safetySince = now;
        }
        if (_safetyTold != managed)
        {
            // Without fans it does nothing. A processor may be made to run this hot, and the alert rules tell about it.
            _safetyTold = managed;
            if (managed) _events.Add("critical", "safety", $"Safety override: {_safetyReason}. Managed fans forced to 100%.", null, _cpus.Values.Any(c => c.Tripped) ? cpu : gpu);
            else _events.Add("info", "safety", "Safety override ended, because FanPilot controls no fan any more.");
        }
        if (!wasTripped) return;
        // Only a reading that is really lower releases it. A sensor that stopped answering while hot doesn't.
        double delta = cfg.Safety.ReleaseDelta;
        foreach (var (chips, limit) in new[] { (_cpus, cpuLimit), (_cards, gpuLimit) })
            foreach (var chip in chips.Values)
                if (chip.Now > double.MinValue ? chip.Now < limit - delta : chip.Temps.Count == 0) chip.Tripped = false;
        if (_cpus.Values.Concat(_cards.Values).Any(c => c.Tripped)) return;
        static string Text(double t) => t > double.MinValue ? $"{t:0} °C" : "no reading";
        ClearSafety($"Temperatures back to normal (CPU {Text(cpu)}, GPU {Text(gpu)}).");
    }

    /// <summary>Whether there is a fan that the override could set to 100 %.</summary>
    private bool Managed(AppConfig cfg, HardwareMonitor hw)
    {
        if (_rt.Values.Any(r => r.Software)) return true;
        if (!cfg.ControlEnabled || hw.Controls.Count == 0) return false;
        var profile = cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId) ?? cfg.Profiles[0];
        return (cfg.KeepCool && CoolFans(cfg, hw).Count > 0) || profile.Controls.Any(c => c.Mode != "default" && hw.Controls.ContainsKey(c.ControlId));
    }

    /// <summary>What an event was written for and still goes on.</summary>
    public List<Problem> Problems(IReadOnlyList<ControlStatus> controls)
    {
        var list = new List<Problem>();
        if (_safety && _safetyTold) list.Add(new("critical", "safety", $"Safety override: {_safetyReason}. Managed fans run at 100%."));
        list.AddRange(controls.Where(c => c.Stalled).Select(c => new Problem("critical", "stall", $"{c.Name} reports 0 RPM — fan may be stalled or disconnected.")));
        if (_blindReported && _blindWarning != null) list.Add(new("warning", "safety", _blindWarning));
        list.AddRange(_cards.Values.Where(c => c.Reported && c.Warning != null).Select(c => new Problem("warning", "safety", c.Warning!)));
        if (_lostReported) list.Add(new("warning", "sensor", "A fan lost the temperature sensor it follows."));
        return list;
    }

    private void ClearSafety(string msg)
    {
        _safety = false;
        foreach (var chip in _cpus.Values.Concat(_cards.Values)) chip.Tripped = false;
        _safetyReason = null;
        _safetySince = null;
        if (_safetyTold) _events.Add("info", "safety", "Safety override released: " + msg);
        _safetyTold = false;
    }

    private static Dictionary<string, Chip> Chips(HardwareMonitor hw, string type, Dictionary<string, Chip> before, Func<SensorInfo, bool> counts)
    {
        var chips = new Dictionary<string, Chip>();
        for (int i = 0; i < hw.Sensors.Count; i++)
        {
            var s = hw.Sensors[i];
            if (!s.HardwareType.StartsWith(type, StringComparison.Ordinal)) continue;
            // Graphics built into the processor reads the processor's own die: the CPU limit covers it, not the GPU limit.
            if (type == "Gpu" && s.HardwareId.StartsWith("/gpu-intel-integrated", StringComparison.Ordinal)) continue;
            if (!chips.TryGetValue(s.HardwareId, out var chip))
            {
                chips[s.HardwareId] = chip = before.GetValueOrDefault(s.HardwareId) ?? new Chip();
                chip.Temps = new();
            }
            if (s.Type == "Temperature" && counts(s)) chip.Temps.Add(i);
        }
        return chips;
    }

    /// <summary>The temperature of the hottest one, and for each how long it hasn't had any.</summary>
    private static double Measure(Dictionary<string, Chip> chips, float?[] values, double dt)
    {
        double hottest = double.MinValue;
        foreach (var chip in chips.Values)
        {
            chip.Now = Max(chip.Temps, values);
            chip.BlindFor = chip.Now == double.MinValue ? chip.BlindFor + dt : 0;
            hottest = Math.Max(hottest, chip.Now);
        }
        return hottest;
    }

    private static double Max(List<int> idx, float?[] values)
    {
        double m = double.MinValue;
        foreach (var i in idx)
            if (i < values.Length && values[i] is float v && v is > 0 and < 150 && v > m) m = v;
        return m;
    }

    private void TickJob(HardwareMonitor hw, Func<string, float?> get)
    {
        var job = _job;
        if (job is not { IsRunning: true }) return;
        if (!hw.Controls.ContainsKey(job.ControlId)) { job.Finish("failed", "The fan control disappeared."); if (_batchTotal > 0) StartNext(hw); return; }
        bool blind = job.Kind == "calibrate" && BlindFor(hw, job.ControlId) > 5;
        if (_safety || _hottest >= TooHotForTests || blind)
        {
            _batch.Clear();
            _batchTotal = 0;
            job.Finish("failed", blind ? "Stopped: the temperature of what this fan cools can't be read any more." : "Stopped: system is too hot to safely run fans at low speed.");
            _events.Add("warning", "fan", $"{job.Kind} of {job.ControlName} aborted ({(blind ? "no temperature reading" : "temperature")}).");
            return;
        }
        var fanIds = hw.Sensors.Where(s => s.Type == "Fan").Select(s => s.Id).ToList();
        if (_repeatStep) job.Repeat(_mono);
        job.Advance(_mono, fanIds, get);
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

    /// <summary>Hands every fan we touched back to the firmware (service stop, or before the hardware is opened again).</summary>
    /// <param name="except">The device that hangs, if that is why: the hardware thread is stuck in it.</param>
    /// <returns>The outputs that didn't go back.</returns>
    public List<string> ReleaseAll(HardwareMonitor? hw, IHardware? except = null, bool hung = false)
    {
        if (hw == null) return [];
        static bool In(IHardware? h, IHardware device) { for (; h != null; h = h.Parent) if (ReferenceEquals(h, device)) return true; return false; }
        // The mainboard first: it doesn't recover by itself, and a USB device that doesn't answer must not keep it waiting.
        var open = _rt.Where(x => (x.Value.Software || x.Value.Releasing) && hw.Controls.TryGetValue(x.Key, out var c) && (except == null || !In(c.Sensor?.Hardware, except)))
            .OrderByDescending(x => ChipFans.IsChip(hw.Controls[x.Key])).ToList();
        foreach (var (id, rt) in open.Where(x => x.Value.Orphan))
        {
            // Its "BIOS setting" is only the speed the crashed run left behind.
            try
            {
                // More than once: when another program is using the chip just then, a value is dropped without a word.
                for (int i = 0; i < 3; i++)
                {
                    if (i > 0) Thread.Sleep(30);
                    Send(hw.Controls[id], (float)OrphanPercent);
                }
                ChipFans.For(hw.Controls[id])?.Forget();
            }
            catch (Exception ex) { _log.LogWarning(ex, "Setting {Id} to {Percent}% failed", id, OrphanPercent); }
            rt.Software = false;
        }
        open.RemoveAll(x => x.Value.Orphan);
        foreach (var (_, rt) in open) rt.ReleaseTries = 0;
        bool chipStuck = false;
        for (int i = 0; i < 20 && open.Count > 0; i++)
        {
            if (i > 0) Thread.Sleep(30);
            open.RemoveAll(x =>
            {
                var ctl = hw.Controls[x.Key];
                bool done;
                if (ChipFans.IsChip(ctl))
                {
                    // The hardware thread may hang in a write to the chip and hold this. The other devices come first then.
                    if (chipStuck || !Monitor.TryEnter(_chipWrites, hung ? 200 : Timeout.Infinite)) { chipStuck = true; return false; }
                    try { done = !x.Value.Software && !x.Value.Releasing || Release(ctl, x.Key, x.Value); }
                    finally { Monitor.Exit(_chipWrites); }
                }
                else
                {
                    if (!hung) hw.Writing(ctl.Sensor?.Hardware);
                    try { done = Release(ctl, x.Key, x.Value); }
                    finally { if (!hung) hw.Writing(null); }
                }
                if (!done) return false;
                _log.LogInformation("Released {Id} to BIOS control", x.Key);
                return true;
            });
        }
        foreach (var (id, _) in open) _log.LogWarning("Release of {Id} failed", id);
        return open.Select(x => x.Key).ToList();
    }

    /// <summary>
    /// The service stops while a device hangs, and the hardware thread with it. From now on that thread sets no speed any more, and the
    /// fans of all other devices go back from here.
    /// </summary>
    public void ReleaseAfterHang(HardwareMonitor? hw, IHardware? device)
    {
        _closed = true;
        ReleaseAll(hw, device, hung: true);
    }
}

/// <summary>Step sequencer for "identify" (pairing) and "calibrate" (duty → RPM sweep).</summary>
internal sealed class FanJob
{
    private readonly List<(double Pct, double Secs, bool Up)> _plan = new();
    private readonly Dictionary<string, List<double>> _samples = new();
    private readonly List<Dictionary<string, double>> _readings = new();
    private int _step = -1;
    private double _stepStart;
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private double? _lastRpm;
    public const int PumpMinimum = 60;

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

    public FanJob(string kind, string controlId, string name, string? pairedFan, bool pump = false)
    {
        Kind = kind;
        ControlId = controlId;
        ControlName = name;
        PairedFan = pairedFan;
        if (kind == "identify")
        {
            _plan.Add((100, 8, false));
            _plan.Add((pump ? PumpMinimum : 20, 8, false));
        }
        else if (pump)
        {
            // A pump is never slowed down far or stopped: the CPU would overheat within seconds.
            for (int p = 100; p >= PumpMinimum; p -= 10) _plan.Add((p, p == 100 ? 8 : 5, false));
        }
        else
        {
            for (int p = 100; p >= 0; p -= 10) _plan.Add((p, p == 100 ? 8 : p == 0 ? 9 : 5, false));
            for (int p = 5; p <= 60; p += 5) _plan.Add((p, 6, true));
        }
        Message = kind == "identify" ? "Spinning the fan up and down to find its RPM sensor…" : $"Sweeping duty from 100% to {(pump ? PumpMinimum : 0)}%…";
    }

    public void Finish(string state, string? message)
    {
        State = state;
        Message = message;
    }

    /// <summary>
    /// The fan had another speed for a while, so what was measured in this step doesn't count. Looking for the speed at which a stopped fan
    /// starts goes back to stopping it.
    /// </summary>
    public void Repeat(double now)
    {
        if (_step < 0) return;
        _samples.Clear();
        _stepStart = now;
        if (!_plan[_step].Up) return;
        while (_step > 0 && _plan[_step].Up) _step--;
        _readings.RemoveRange(_step, _readings.Count - _step);
        Points.RemoveAt(Points.Count - 1);
    }

    public void Advance(double now, List<string> fanIds, Func<string, float?> get)
    {
        if (_step < 0) { _step = 0; _stepStart = now; }
        var (pct, secs, up) = _plan[_step];
        var elapsed = now - _stepStart;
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
            if (_step > 0 && !reading.ContainsKey(PairedFan))
            {
                Finish("failed", "Stopped: the speed of the fan can't be read any more.");
                return;
            }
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

        // Another fan can slow down just then for its own reasons. One that belongs to this output also speeds up again with it.
        if (Kind == "identify" && _step == 1 && Reacted().Any(x => x.Id != NativeFan)) _plan.Add((100, 8, false));

        _step++;
        _stepStart = now;
        if (_step >= _plan.Count) Complete();
        else if (Kind == "identify" && _step == 2) Message = "Checking at full speed again…";
        else if (Kind == "identify") Message = "Measuring at low speed…";
    }

    /// <summary>The fans that slowed down with the output, the most likely one first, and that sped up again if that was measured too.</summary>
    private List<(string Id, double Drop, double Share)> Reacted()
    {
        var (hi, lo, again) = (_readings[0], _readings[1], _readings.Count > 2 ? _readings[2] : null);
        return hi.Where(x => x.Value > 0)
            .Select(x => (Id: x.Key, Drop: x.Value - lo.GetValueOrDefault(x.Key), Share: (x.Value - lo.GetValueOrDefault(x.Key)) / x.Value))
            .Where(x => x.Drop > 150 && x.Share > 0.2 && (again == null || again.GetValueOrDefault(x.Id) - lo.GetValueOrDefault(x.Id) > x.Drop / 2))
            .OrderByDescending(x => x.Id == NativeFan)
            .ThenByDescending(x => x.Drop)
            .ToList();
    }

    private void Complete()
    {
        if (Kind == "identify" && _readings.Count >= 2)
        {
            var reacted = Reacted();
            var best = reacted.FirstOrDefault();
            ResultPairedFan = best.Id;
            // Wired together means slowing down about as much; a smaller drop is another fan reacting to temperature.
            ResultAlsoReacted = reacted.Skip(1).Where(x => x.Share >= best.Share * 0.6).Select(x => x.Id).ToList();
            Message = best.Id != null ? $"Found it: RPM dropped by {best.Drop:0} when slowed down." : "No RPM sensor reacted to this control.";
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
        TotalSteps = Kind == "identify" ? _plan.Count : _plan.Count(p => !p.Up) + 1,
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
