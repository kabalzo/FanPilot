using System.Text.RegularExpressions;
using FanPilot.Service.Config;
using FanPilot.Service.Hardware;

namespace FanPilot.Service.Control;

/// <summary>
/// Keep Cool: runs every fan FanPilot can control as quietly as possible while keeping each part in the top
/// third of its cool range (just below "moderate", see <see cref="TempBands"/>).
///
/// Every tick it predicts each part's temperature at other fan speeds and picks the combination with the lowest
/// cost: noise in dB plus a price per °C. The price is zero in the lower half of the target zone, rises to
/// <see cref="Price"/> just below the moderate line and climbs steeply towards hot. So fans stay slow while a part is
/// cool, and when "cool" is out of reach they stop where more speed adds noise but hardly any cooling.
///
/// How much each fan matters to each part starts as an estimate and is refined by short tests: hold everything
/// else, change one fan, and measure. Results are kept in the config.
/// </summary>
internal sealed partial class KeepCool
{
    private const double Ambient = 25;     // °C. Fans can't cool below the room, so cool ranges start here.
    private const double Price = 5;        // dB of noise worth spending per °C once a part reaches the moderate line.
    private const double RoomNoise = 0.17; // Sound energy of a ~700 RPM fan: being quieter than the room gains nothing.
    private const double Step = 2.5;       // % between the speeds considered.
    private const double UnknownStart = 60; // % to begin with when the chip doesn't tell how fast a fan runs.

    /// <summary>One temperature and the limits of its colour band.</summary>
    private sealed class Reading
    {
        public required string Id;
        public required double Lo, Mid, Full, Moderate, Knee, Hot;
        public double? Fast, Slow;
        public double LostFor;
        /// <summary>Fans act over a minute or more, so short bursts are ignored unless they are large.</summary>
        public double? Temp => Slow is double s ? Math.Max(s, Fast!.Value - 10) : null;
    }

    /// <summary>Something to keep cool: the CPU, a GPU, or the rest of the case.</summary>
    private sealed class Part
    {
        public required string Key, Name;
        public required List<Reading> Readings;
        public string? PowerId;
        public double Tau;                 // seconds for a fan change to show in the temperature
        public double? PowerFast, PowerSlow;
        /// <summary>A graphics card that repeats an old temperature, so it may be hot.</summary>
        public bool Stuck;
        /// <summary>The reading closest to (or furthest past) its moderate line.</summary>
        public Reading? Worst => Readings.Where(x => x.Temp != null).OrderByDescending(x => (x.Temp!.Value - x.Lo) / (x.Moderate - x.Lo)).FirstOrDefault();
        public bool SteadyLoad => PowerId == null || (PowerSlow is > 5 and double s && Math.Abs(PowerFast!.Value - s) <= 0.12 * s);
    }

    /// <summary>One fan output, or all fans of one graphics card (they share a heatsink).</summary>
    private sealed class Unit
    {
        public required string Key, Name;
        public required List<string> Ids;
        public required double Floor, Ceil, NoiseWeight;
        public required Func<double, double> Rpm;
        public bool CaseFan, Pump;
        public double MaxRpm;
        public double Out, Goal;
        public bool Started;
        /// <summary>A cool graphics card runs its own fans, because only the card can stop them. See <see cref="Rest"/>.</summary>
        public bool Resting;
        public double RestSince, CoolFor, LoudFor, RestWait = 300;
        // See Watch: does the fan keep running at this speed?
        public required List<string> FanIds;
        public HashSet<string> Running = new();
        public double WatchedAt = -1, Settled, Still, Even, SteadyMin;
        public int Drops;
        public bool SteadySaved;
        public readonly Dictionary<Part, Link> Links = new();
    }

    /// <summary>How a unit affects a part. F is the share of the part's rise over room temperature that depends on this fan.</summary>
    private sealed class Link
    {
        public required double F, Sd, Max;
        public int N;
        public double? Lag1, Lag2;         // the fan's resistance term as the temperature "sees" it now
        public double NextTest;
    }

    private sealed class Test
    {
        public required Unit Unit;
        public required Part Part;
        public required string ReadingId;
        public double From, To, Left;
        public int Stage;                  // 0 measure before, 1 change and settle, 2 measure after
        public double T0, P0, G0, T1, P1, G1;
        public int N0, N1;
    }

    private List<Part> _parts = new();
    private List<Unit> _units = new();
    private AppConfig? _cfg;
    private int _version = -1;
    private HashSet<string> _fans = new();
    private double _time, _quietSince;
    private double _nextTest = 240;
    private Test? _test;

    public KeepCoolStatus? Status { get; private set; }
    /// <summary>Set when a test finished: store it under this key.</summary>
    public (string Key, CoolFit Fit)? Learned { get; private set; }

    /// <summary>Set when a fan's lowest steady speed was found: store it for these controls.</summary>
    public (List<string> Ids, string Name, double Percent)? SteadyFound { get; private set; }

    public void Reset()
    {
        SteadyFound = null;
        _parts.Clear();
        _units.Clear();
        _cfg = null;
        _test = null;
        _time = _quietSince = 0;
        _nextTest = 240;
        Status = null;
        Learned = null;
    }

    /// <summary>
    /// Advances by <paramref name="dt"/> seconds and returns the speed per control id.
    /// A null speed means the hardware's own control should run that fan for now.
    /// </summary>
    /// <param name="full">Something else (boost, safety) runs every fan at 100 %: just keep track.</param>
    /// <param name="testing">The fan a test job is driving, if any. The others keep their speed meanwhile, unless a part gets hot.</param>
    public Dictionary<string, double?> Tick(AppConfig cfg, HardwareMonitor hw, HashSet<string> fans, Func<string, float?> get, double dt, bool full, string? testing)
    {
        bool hold = full || testing != null;
        Learned = null;
        SteadyFound = null;
        if (!ReferenceEquals(cfg, _cfg) || hw.Version != _version || !fans.SetEquals(_fans)) Build(cfg, hw, fans, get);
        _time += dt;

        foreach (var p in _parts)
        {
            Measure(p, get, dt);
            p.Stuck = p.Key.StartsWith("gpu:", StringComparison.Ordinal) && hw.Index.TryGetValue(p.Readings[0].Id, out var i) && hw.IsStale(i);
        }
        foreach (var u in _units)
        {
            // Many chips don't tell the speed while they control a fan themselves, and a test's speed says nothing about what is needed.
            bool tested = testing != null && u.Ids.Contains(testing);
            double? read = tested ? null : u.Ids.Select(i => (double?)get(i)).Where(v => v != null).DefaultIfEmpty(null).Average();
            double duty = read ?? (u.Started ? u.Out : u.Pump ? 100 : UnknownStart);
            if (!u.Started || full)
            {
                u.Out = Math.Max(duty, u.Floor);
                u.Goal = Math.Clamp(duty, u.Floor, u.Ceil);
                // Don't spin up fans that a cool card has stopped already.
                if (!u.Started && read < 1 && OwnPart(u) is { } own && IsCool(own, 0)) StartRest(u);
                u.Started = true;
            }
            if (hold) _quietSince = _time;
            // Too hot to just wait for the end of the test.
            if (testing != null && !full && !tested && !u.Resting && u.Links.Keys.Any(p => p.Readings.Any(r => r.Temp >= r.Knee)))
            {
                u.Goal = u.Ceil;
                Move(u, dt);
            }
            if (!hold) Rest(u, duty, dt);
            double g = Resistance(u, duty);
            foreach (var (part, l) in u.Links)
            {
                // First the hardware's own lag, then the smoothing applied to the reading, so prediction and reading line up.
                l.Lag1 = Follow(l.Lag1, g, dt, part.Tau);
                l.Lag2 = Follow(l.Lag2, l.Lag1.Value, dt, part.Tau * 0.6);
            }
        }

        if (hold) _test = null;
        else
        {
            RunTest(get, dt);
            if (_test == null) Optimize();
            foreach (var u in _units.Where(x => !x.Resting))
            {
                Move(u, dt);
                Watch(u, get, dt);
            }
        }

        Publish(hold);
        return _units.SelectMany(u => u.Ids.Select(id => (id, Out: u.Resting ? (double?)null : u.Out))).ToDictionary(x => x.id, x => x.Out);
    }

    // ------------------------------------------------------------------ graphics cards that stop their fans

    private Part? OwnPart(Unit u) => u.Key.StartsWith("gpu:", StringComparison.Ordinal) ? u.Links.Keys.FirstOrDefault(p => p.Key == u.Key) : null;

    private static bool IsCool(Part p, double margin) => !Lost(p) && p.Readings.All(r => r.Temp is not double t || t < r.Lo - margin);

    private void StartRest(Unit u)
    {
        u.Resting = true;
        u.RestSince = _quietSince = _time;
        u.CoolFor = u.LoudFor = 0;
    }

    /// <summary>
    /// Many cards stop their fans when cool, but software can't ask for less than a minimum speed. So when a card has been
    /// cool for a while at the slowest speed, its fans go back to the card. Keep Cool takes over again when the card gets
    /// warm, or when the card runs them faster than Keep Cool would. Each short-lived try doubles the wait for the next.
    /// </summary>
    private void Rest(Unit u, double duty, double dt)
    {
        if (OwnPart(u) is not { } own) { u.Resting = false; return; }
        if (!u.Resting)
        {
            u.CoolFor = u.Goal <= u.Floor && u.Out <= u.Floor + 0.5 && _test?.Unit != u && _test?.Part != own && IsCool(own, 5) ? u.CoolFor + dt : 0;
            if (u.CoolFor >= u.RestWait) StartRest(u);
            return;
        }
        u.LoudFor = duty > u.Floor + 2 ? u.LoudFor + dt : 0;
        if (IsCool(own, 0) && u.LoudFor < 30) return;
        u.Resting = false;
        u.RestWait = _time - u.RestSince > 1800 ? 300 : Math.Min(3600, u.RestWait * 2);
        u.Out = Math.Clamp(duty, u.Floor, u.Ceil);
        u.Goal = u.Floor;
        u.CoolFor = 0;
        _quietSince = _time;
    }

    // ------------------------------------------------------------------ setup

    private void Build(AppConfig cfg, HardwareMonitor hw, HashSet<string> fans, Func<string, float?> get)
    {
        var oldParts = _parts.ToDictionary(p => p.Key);
        var oldUnits = _units.ToDictionary(u => u.Key);
        bool same = hw.Version == _version && fans.SetEquals(_fans);
        _cfg = cfg;
        _version = hw.Version;
        _fans = fans;
        if (!same) _test = null;

        // ---- parts
        _parts = new();
        var cpus = SensorPicker.CpuTemps(hw.Sensors);
        Reading? Read(SensorInfo s)
        {
            // Hiding a sensor also keeps it out of this, except the CPU's own: its cooler can't work without it.
            if (TempBands.For(s) is not { } band || (!cpus.Contains(s.Id) && cfg.SensorPrefs.GetValueOrDefault(s.Id)?.Hidden == true)) return null;
            band = TempBands.Effective(band, cfg);
            double span = Math.Max(9, band.Moderate - Ambient), m = band.Moderate;
            var old = oldParts.Values.SelectMany(p => p.Readings).FirstOrDefault(r => r.Id == s.Id);
            return new Reading
            {
                Id = s.Id, Lo = m - span / 3, Mid = m - span / 6, Moderate = m,
                Full = Math.Max(m - span / 6 + 1, m - TempBands.Hysteresis), // a little below the line, so normal jitter stays cool
                Knee = Math.Max(m, band.Hot - 10), Hot = Math.Max(band.Hot, m + 1), Fast = old?.Fast, Slow = old?.Slow, LostFor = old?.LostFor ?? 0,
            };
        }
        void Add(string key, string name, IEnumerable<SensorInfo> sensors, string? power, double tau)
        {
            var readings = sensors.Select(Read).OfType<Reading>().ToList();
            if (readings.Count == 0) return;
            var old = oldParts.GetValueOrDefault(key);
            _parts.Add(new Part { Key = key, Name = name, Readings = readings, PowerId = power, Tau = tau, PowerFast = old?.PowerFast, PowerSlow = old?.PowerSlow });
        }
        bool Is(SensorInfo s, string band) => TempBands.For(s)?.Key == band;
        var temps = hw.Sensors.Where(s => s.Type == "Temperature").ToList();
        for (int n = 0; n < cpus.Count; n++)
        {
            // A second processor is a part of its own: it has its own load, and can lose its sensor by itself.
            var own = hw.Sensors[hw.Index[cpus[n]]];
            Add(n == 0 ? "cpu" : "cpu:" + own.HardwareId, n == 0 ? "CPU" : $"CPU {n + 1}",
                temps.Where(s => s.Id == own.Id).Concat(temps.Where(s => n == 0 && s.HardwareType != "Cpu" && !s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal) && Is(s, "coolant"))),
                SensorPicker.CpuPower(hw.Sensors.Where(s => s.HardwareId == own.HardwareId).ToList()), 75);
        }
        foreach (var gpu in temps.Where(s => s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal) && s.HardwareType != "GpuIntel").GroupBy(s => s.HardwareId))
            Add("gpu:" + gpu.Key, "GPU", gpu.OrderBy(s => Is(s, "gpu") ? 0 : 1),
                hw.Sensors.FirstOrDefault(s => s.HardwareId == gpu.Key && s.Type == "Power" && s.Name.Contains("Package", StringComparison.OrdinalIgnoreCase))?.Id, 30);
        // Motherboards expose unconnected inputs that read anything (AUX at 120 °C), so only trust named parts.
        Add("case", "Drives and board", temps.Where(s => s.HardwareType is "Storage" or "Memory"
            || (s.HardwareType is "SuperIO" or "EmbeddedController" or "Motherboard" && BoardPart().IsMatch(s.Name))), null, 240);

        // ---- fans
        _units = new();
        var infos = fans.Where(hw.Index.ContainsKey).Select(id => hw.Sensors[hw.Index[id]]).Where(s => s.HardwareType != "Psu").ToList();
        var profile = cfg.Profiles.FirstOrDefault(p => p.Id == cfg.ActiveProfileId) ?? cfg.Profiles[0];
        string Label(SensorInfo s) => FanController.DisplayName(cfg, hw, s.Id);
        bool IsGpu(SensorInfo s) => s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal);
        // A name of your own says what is really connected; the header's name only what the board's maker had in mind.
        bool Cooler(SensorInfo s) => CpuCooler().IsMatch(FanController.OwnName(cfg, hw, s.Id) ?? s.Name);
        bool Pump(SensorInfo s) => FanController.IsPump(cfg, hw, s.Id);
        bool anyCooler = infos.Any(s => !IsGpu(s) && Cooler(s) && !Pump(s));
        int caseFans = Math.Max(1, infos.Count(s => !IsGpu(s) && !Cooler(s) && !Pump(s)));

        foreach (var g in infos.GroupBy(s => IsGpu(s) ? "gpu:" + s.HardwareId : s.Id))
        {
            var list = g.ToList();
            var first = list[0];
            bool gpu = IsGpu(first), pump = !gpu && Pump(first);
            double floor = 0, ceil = 100, steady = 0, must = 0;
            foreach (var s in list)
            {
                var def = profile.Controls.FirstOrDefault(c => c.ControlId == s.Id);
                var meta = cfg.ControlMeta.GetValueOrDefault(s.Id);
                double hwMin = 0;
                try { hwMin = hw.Controls[s.Id].MinSoftwareValue; } catch { /* not reported */ }
                // Never stop a fan: starting and stopping is more noticeable than a slow, steady spin.
                double min = pump ? FanJob.PumpMinimum : meta?.StartPercent is double start ? Math.Max(25, start + 5) : 30;
                // A lower maximum doesn't count against these: the pump would run too slowly, or the fan would never start.
                must = Math.Max(must, pump ? FanJob.PumpMinimum : meta?.StartPercent is not null ? min : 0);
                floor = new[] { floor, min, def?.MinPercent ?? 0, def?.ZeroRpmBelow ?? 0, double.IsFinite(hwMin) ? hwMin : 0 }.Max();
                ceil = Math.Min(ceil, def?.MaxPercent ?? 100);
                steady = Math.Max(steady, meta?.SteadyMin ?? 0);
            }
            var old = oldUnits.GetValueOrDefault(g.Key);
            if (old is { SteadySaved: false }) steady = Math.Max(steady, old.SteadyMin); // found, but not confirmed yet
            floor = Math.Max(floor, steady);
            ceil = Math.Clamp(Math.Max(ceil, must), 20, 100);
            floor = Math.Min(floor, ceil);
            var unit = new Unit
            {
                Key = g.Key, Name = gpu && list.Count > 1 ? "GPU fans" : Label(first), Ids = list.Select(s => s.Id).ToList(),
                CaseFan = !gpu && !pump && !Cooler(first), Pump = pump, Floor = floor, Ceil = ceil, NoiseWeight = list.Count * (pump ? 0.03 : 1),
                Rpm = RpmOf(cfg, hw, first, get, old),
                Out = Math.Max(old?.Out ?? 0, floor), Goal = Math.Clamp(old?.Goal ?? 0, floor, ceil), Started = old?.Started ?? false,
                Resting = old?.Resting ?? false, RestSince = old?.RestSince ?? 0, CoolFor = old?.CoolFor ?? 0, LoudFor = old?.LoudFor ?? 0, RestWait = old?.RestWait ?? 300,
                FanIds = list.Select(s => FanController.PairedFan(cfg, hw, s.Id, out _)).OfType<string>().ToList(),
                Running = old?.Running ?? new(), WatchedAt = old?.WatchedAt ?? -1, Settled = old?.Settled ?? 0, Still = old?.Still ?? 0, Even = old?.Even ?? 0,
                Drops = old?.Drops ?? 0, SteadyMin = steady, SteadySaved = old?.SteadySaved ?? true,
            };
            unit.MaxRpm = Math.Max(1, unit.Rpm(100));
            foreach (var p in _parts)
            {
                // Starting estimates; tests correct them.
                double f = gpu ? (p.Key == g.Key ? 0.15 : 0)
                    : pump ? (IsCpu(p) ? 0.05 : 0)
                    : Cooler(first) ? (IsCpu(p) ? 0.15 : 0)
                    : (p.Key == "case" ? 0.2 : IsCpu(p) && !anyCooler ? 0.2 : 0.06) / caseFans;
                if (f <= 0) continue;
                var fit = cfg.CoolFits.GetValueOrDefault(p.Key + "|" + g.Key);
                var was = old?.Links.FirstOrDefault(x => x.Key.Key == p.Key).Value;
                unit.Links[p] = new Link { F = fit?.F ?? f, Sd = fit?.Sd ?? Math.Max(0.03, f * 0.6), N = fit?.N ?? 0, Max = 0.5, Lag1 = was?.Lag1, Lag2 = was?.Lag2, NextTest = was?.NextTest ?? 0 };
            }
            if (unit.Links.Count > 0 || (!gpu && _parts.All(p => p.Key != "cpu"))) _units.Add(unit); // without a CPU sensor: SensorLost
        }
        if (_test != null)
        {
            // A config change (even storing a test result) rebuilds the objects; carry a running test over.
            var u = _units.FirstOrDefault(x => x.Key == _test.Unit.Key);
            var p = _parts.FirstOrDefault(x => x.Key == _test.Part.Key);
            if (u != null && p != null && u.Links.ContainsKey(p)) { _test.Unit = u; _test.Part = p; } else _test = null;
        }
    }

    /// <summary>Speed at a duty: measured by calibration if there is one, otherwise scaled from the current reading.</summary>
    private static Func<double, double> RpmOf(AppConfig cfg, HardwareMonitor hw, SensorInfo s, Func<string, float?> get, Unit? old)
    {
        var points = cfg.ControlMeta.GetValueOrDefault(s.Id)?.Calibration?.OrderBy(p => p.Percent).ToList();
        if (points is { Count: > 2 } && points.Max(p => p.Rpm) > 200)
        {
            double top = 0;
            var pts = points.Select(p => new CurvePoint { T = p.Percent, P = top = Math.Max(top, p.Rpm) }).ToList();
            return d => CurveEngine.Graph(pts, d) ?? 0;
        }
        if (old != null && old.MaxRpm > 1) return d => old.MaxRpm * d / 100;
        double max = s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal) ? 2500 : 1800;
        if (FanController.PairedFan(cfg, hw, s.Id, out _) is { } fan && get(fan) is > 200 and float rpm && get(s.Id) is > 20 and float duty)
            max = Math.Clamp(rpm / duty * 100, 500, 6000);
        return d => max * d / 100;
    }

    // ------------------------------------------------------------------ measuring

    private static double Follow(double? state, double value, double dt, double tau) =>
        state is double s ? s + (1 - Math.Exp(-dt / tau)) * (value - s) : value;

    private static void Measure(Part p, Func<string, float?> get, double dt)
    {
        foreach (var r in p.Readings)
        {
            if (get(r.Id) is not (> 5 and < 125 and float v)) 
            {
                // A warm drive or board that stops answering counts as warm as it was: a drive above 100 °C gives no reading either.
                if (CurveEngine.Lost(r.LostFor += dt, dt) && !(p.Key == "case" && r.Slow >= r.Lo)) r.Fast = r.Slow = null;
                continue;
            }
            r.LostFor = 0;
            r.Fast = Follow(r.Fast, v, dt, 5);
            r.Slow = Follow(r.Slow, v, dt, p.Tau * 0.6);
        }
        if (p.PowerId != null && get(p.PowerId) is float w)
        {
            p.PowerFast = Follow(p.PowerFast, w, dt, 15);
            p.PowerSlow = Follow(p.PowerSlow, w, dt, 90);
        }
    }

    /// <summary>The part of thermal resistance that depends on airflow falls with about speed^0.8. 1 at full speed.</summary>
    private static double Resistance(Unit u, double duty) => Math.Pow(Math.Max(0.15, u.Rpm(duty) / u.MaxRpm), -0.8);

    // ------------------------------------------------------------------ choosing speeds

    private static double PricePerDegree(Reading r, double t) =>
        t <= r.Mid ? 0
        : t < r.Full ? Price * (t - r.Mid) / (r.Full - r.Mid)
        : t <= r.Knee ? Price
        : t < r.Hot ? Price * (1 + 9 * (t - r.Knee) / (r.Hot - r.Knee))
        : Price * 10;

    /// <summary>Total price of being at a temperature: the area under <see cref="PricePerDegree"/>.</summary>
    private static double Cost(Reading r, double t)
    {
        double sum = 0, from = r.Mid;
        foreach (var to in new[] { r.Full, r.Knee, r.Hot })
        {
            if (t <= from) return sum;
            double end = Math.Min(t, to);
            sum += (end - from) * (PricePerDegree(r, from + 1e-9) + PricePerDegree(r, end - 1e-9)) / 2;
            from = to;
        }
        return t > from ? sum + (t - from) * Price * 10 : sum;
    }

    /// <summary>Predicted temperature of a reading once every fan has run at the given speeds for a while.</summary>
    private double Predict(Part p, double now, Func<Unit, double> duty)
    {
        double change = 0;
        foreach (var u in _units)
            if (u.Links.TryGetValue(p, out var l)) change += l.F * (Resistance(u, duty(u)) - (l.Lag2 ?? 1));
        return now + Math.Max(0, now - Ambient) * Math.Max(change, -0.9);
    }

    private double TotalCost(Dictionary<Unit, double> at)
    {
        // Each fan pays for its own noise above the room (sound energy grows with about speed^5). Adding the energies up
        // first would make every other fan nearly free once one is loud. Case fans share the work, so they count as one.
        double cost = 0, caseEnergy = 0;
        foreach (var (u, d) in at)
        {
            double energy = u.NoiseWeight * Math.Pow(u.Rpm(d) / 1000, 5);
            if (u.CaseFan) caseEnergy += energy; else cost += 10 * Math.Log10(1 + energy / RoomNoise);
        }
        cost += 10 * Math.Log10(1 + caseEnergy / RoomNoise);
        foreach (var p in _parts)
        {
            double worst = 0;
            foreach (var r in p.Readings)
                if (r.Temp is double t) worst = Math.Max(worst, Cost(r, Predict(p, t, u => at[u])));
            cost += worst;
        }
        return cost;
    }

    private void Optimize()
    {
        if (_units.Count == 0) return;
        var at = _units.ToDictionary(u => u, u => u.Goal);
        var caseFans = _units.Where(u => u.CaseFan).ToList();
        for (int sweep = 0; sweep < 4; sweep++)
        {
            bool moved = false;
            foreach (var u in _units.Where(x => !x.Resting))
            {
                double best = at[u], bestCost = TotalCost(at);
                for (double d = u.Floor; ; d = Math.Min(u.Ceil, d + Step))
                {
                    at[u] = d;
                    double c = TotalCost(at);
                    if (c < bestCost - 1e-6) { best = d; bestCost = c; moved = true; }
                    if (d >= u.Ceil) break;
                }
                at[u] = best;
            }
            if (caseFans.Count > 1)
            {
                // Also try them all at one speed: together can be worth it where one alone isn't.
                var keep = caseFans.Select(u => at[u]).ToArray();
                double bestCost = TotalCost(at), best = -1;
                for (double d = caseFans.Min(u => u.Floor); d <= 100; d += Step)
                {
                    foreach (var u in caseFans) at[u] = Math.Clamp(d, u.Floor, u.Ceil);
                    double c = TotalCost(at);
                    if (c < bestCost - 1e-6) { best = d; bestCost = c; moved = true; }
                }
                for (int i = 0; i < keep.Length; i++) at[caseFans[i]] = best < 0 ? keep[i] : Math.Clamp(best, caseFans[i].Floor, caseFans[i].Ceil);
            }
            if (!moved) break;
        }
        foreach (var u in _units.Where(x => !x.Resting))
        {
            // Ignore small changes of mind, so speeds settle instead of wandering.
            double diff = Math.Abs(at[u] - u.Goal);
            if (diff < (at[u] <= u.Floor || at[u] >= u.Ceil ? 2 : 4)) continue;
            u.Goal = at[u];
            _quietSince = _time;
        }
    }

    private void Move(Unit u, double dt)
    {
        double up = 0.8, down = 0.5; // %/s: slow enough not to notice
        if (_test?.Unit == u) up = down = 2;
        foreach (var p in u.Links.Keys)
            foreach (var r in p.Readings)
                if (r.Temp is double t) up = Math.Max(up, t >= r.Knee ? 10 : t >= r.Moderate + 5 ? 2 : 0);
        // Lost the CPU or GPU temperature: the caller decides what is safe, so don't slow down meanwhile.
        if (u.Links.Keys.Any(p => Misses(u, p))) down = 0;
        u.Out = u.Out < u.Goal ? Math.Min(u.Goal, u.Out + up * dt) : Math.Max(u.Goal, u.Out - down * dt);
    }

    /// <summary>
    /// Below some speed many fans don't turn slowly: they stop and restart every few seconds. Calibration can miss that,
    /// because it averages. When a fan does it at a constant speed setting, raise its minimum until it keeps running, and
    /// remember the result once it has run without a break. A fan that never runs isn't remembered: that is a stall.
    /// </summary>
    private void Watch(Unit u, Func<string, float?> get, double dt)
    {
        if (Math.Abs(u.Out - u.WatchedAt) >= 0.5)
        {
            u.WatchedAt = u.Out;
            u.Settled = u.Still = u.Even = u.Drops = 0;
            u.Running.Clear();
            return;
        }
        u.Settled += dt;
        if (u.Settled < 8) return;

        bool all = true;
        foreach (var id in u.FanIds)
        {
            if (get(id) is not float rpm) continue;
            if (rpm >= 50) { u.Running.Add(id); continue; }
            all = false;
            if (u.Running.Remove(id)) u.Drops++;
        }
        u.Still = all ? 0 : u.Still + dt;
        u.Even = all ? u.Even + dt : 0;
        if (u.Even > 60) u.Drops = 0; // single bad readings don't add up

        if ((u.Drops >= 3 || u.Still >= 12) && u.Out < 70 && u.Floor < u.Ceil)
        {
            u.SteadyMin = Math.Min(70, Math.Round(u.Out) + 5);
            u.SteadySaved = false;
            u.Floor = Math.Min(u.Ceil, Math.Max(u.Floor, u.SteadyMin));
            u.Goal = Math.Max(u.Goal, u.Floor);
            u.WatchedAt = -1;
            if (_test?.Unit == u) { _test = null; _nextTest = _time + 180; }
            _quietSince = _time;
        }
        else if (!u.SteadySaved && SteadyFound == null && u.Even >= 30 && u.Out <= u.SteadyMin + 1)
        {
            u.SteadySaved = true;
            SteadyFound = (u.Ids, u.Name, u.SteadyMin);
        }
    }

    private static bool IsCpu(Part p) => p.Key == "cpu" || p.Key.StartsWith("cpu:", StringComparison.Ordinal);

    private static bool Lost(Part p) => p.Key != "case" && p.Readings[0].Slow == null;

    /// <summary>
    /// The fan can't do its work without this part's temperature. A card that simply gives none counts only for its own fans: it may be
    /// switched off, or built into the processor.
    /// </summary>
    private static bool Misses(Unit u, Part p) => Lost(p) && (u.Key == p.Key || p.Stuck || !p.Key.StartsWith("gpu:", StringComparison.Ordinal));

    /// <summary>True when a part this fan cools has no temperature reading, or there is no CPU sensor at all.</summary>
    public bool SensorLost(string controlId) => _units.FirstOrDefault(u => u.Ids.Contains(controlId)) is { } u &&
        (u.Links.Keys.Any(p => Misses(u, p)) || (!u.Key.StartsWith("gpu:", StringComparison.Ordinal) && _parts.All(p => p.Key != "cpu")));

    // ------------------------------------------------------------------ tests: how much does this fan matter?

    private void RunTest(Func<string, float?> get, double dt)
    {
        if (_test is not { } t) { StartTest(); return; }
        var r = t.Part.Readings.FirstOrDefault(x => x.Id == t.ReadingId);
        var link = t.Unit.Links[t.Part];
        // Drives and board have no power reading of their own: use 1 W, and rely on the CPU and GPU load staying steady.
        double? temp = r != null ? get(r.Id) : null, power = t.Part.PowerId != null ? get(t.Part.PowerId) : 1;
        bool loadChanged = t.Part.PowerId == null ? !_parts.All(p => p.SteadyLoad)
            : t.N0 > 0 && t.Part.PowerFast is double pf && Math.Abs(pf - t.P0 / t.N0) > 0.2 * t.P0 / t.N0;
        if (r == null || temp == null || power == null || loadChanged || r.Temp >= r.Knee || (t.Stage > 0 && r.Slow > t.T0 / t.N0 + 6))
        {
            End(retryIn: 300);
            return;
        }

        t.Left -= dt;
        if (t.Stage == 0)
        {
            t.T0 += temp.Value; t.P0 += power.Value; t.G0 += link.Lag1!.Value; t.N0++;
            if (t.Left > 0) return;
            t.Stage = 1;
            t.Unit.Goal = t.To;
            t.Left = Math.Abs(t.To - t.From) / 2 + t.Part.Tau * 1.5;
        }
        else if (t.Stage == 1)
        {
            if (t.Left <= 0) { t.Stage = 2; t.Left = 45; }
        }
        else
        {
            t.T1 += temp.Value; t.P1 += power.Value; t.G1 += link.Lag1!.Value; t.N1++;
            if (t.Left > 0) return;
            double t0 = t.T0 / t.N0, p0 = t.P0 / t.N0, rise = t0 - Ambient;
            // Take out what the change in load did, then see what is left for the fan.
            double change = t.T1 / t.N1 - t0 - rise * (t.P1 / t.N1 - p0) / p0;
            double moved = rise * (t.G1 / t.N1 - t.G0 / t.N0);
            if (Math.Abs(moved) > 2)
            {
                double f = change / moved, sd = 0.7 / Math.Abs(moved); // readings are good to about 0.7 °C
                double prior = link.Sd * link.Sd + 0.0001, k = prior / (prior + sd * sd);
                link.F = Math.Clamp(link.F + k * (f - link.F), 0.005, link.Max);
                link.Sd = Math.Max(0.01, Math.Sqrt((1 - k) * prior));
                link.N++;
                Learned = (t.Part.Key + "|" + t.Unit.Key, new CoolFit { F = Math.Round(link.F, 4), Sd = Math.Round(link.Sd, 4), N = link.N });
            }
            End(retryIn: 300 * Math.Pow(2, Math.Min(link.N, 5)));
        }

        void End(double retryIn)
        {
            link.NextTest = _time + retryIn;
            _nextTest = _time + 180;
            if (t.Stage > 0) t.Unit.Goal = t.From;
            _quietSince = _time;
            _test = null;
        }
    }

    private void StartTest()
    {
        if (_time < _nextTest) return;
        foreach (var p in _parts)
        {
            var r = p.PowerId != null ? p.Readings[0] : p.Worst;
            // Only when the load is steady, the fans have settled, and there is enough heat to measure.
            if (!(p.PowerId != null ? p.SteadyLoad : _parts.All(x => x.SteadyLoad))) continue;
            if (r?.Temp is not double temp || temp < Ambient + 12 || temp >= r.Knee || _time - _quietSince < p.Tau * 2) continue;
            var next = _units.Where(u => !u.Resting && u.Links.TryGetValue(p, out var l) && _time >= l.NextTest && Math.Abs(u.Out - u.Goal) < 0.5)
                .OrderBy(u => u.Links[p].N).FirstOrDefault();
            if (next == null) continue;
            if (TestSpeed(next) is not double to) { next.Links[p].NextTest = _time + 600; continue; }
            _test = new Test { Unit = next, Part = p, ReadingId = r.Id, From = next.Goal, To = to, Left = 45 };
            return;
        }
    }

    /// <summary>The nearest speed that changes cooling enough to measure: slower if possible, otherwise faster.</summary>
    private static double? TestSpeed(Unit u)
    {
        double now = Resistance(u, u.Goal), best = u.Goal, change = 0;
        foreach (double step in new[] { -Step, Step })
            for (double d = u.Goal + step; d >= u.Floor && d <= u.Ceil; d += step)
            {
                double c = Math.Abs(Resistance(u, d) - now);
                if (c > change + 0.01) { best = d; change = c; }
                if (c >= 0.5) return d;
            }
        return change >= 0.2 ? best : null;
    }

    // ------------------------------------------------------------------ status

    private void Publish(bool hold)
    {
        var parts = new List<CoolPartStatus>();
        foreach (var p in _parts)
        {
            if (!_units.Any(u => u.Links.ContainsKey(p))) continue;
            if (p.Worst is not { } r) continue;
            double t = r.Temp!.Value;
            parts.Add(new CoolPartStatus
            {
                Name = p.Name, SensorId = r.Id, Temp = Math.Round(t, 1), From = Math.Round(r.Lo, 1), To = r.Moderate,
                AtFullSpeed = t >= r.Moderate ? Math.Round(Math.Min(t, Predict(p, t, u => u.Ceil)), 1) : null,
            });
        }
        Status = new KeepCoolStatus { Fans = _units.Sum(u => u.Ids.Count), Parts = parts, Testing = hold ? null : _test?.Unit.Name,
            Resting = _units.Any(u => u.Resting) };
    }

    [GeneratedRegex(@"cpu|aio|\brad|water|cooler", RegexOptions.IgnoreCase)] private static partial Regex CpuCooler();
    [GeneratedRegex(@"^(motherboard|system|chipset|pch|vrm?|vrm mos|mos(fet)?s?)$", RegexOptions.IgnoreCase)] private static partial Regex BoardPart();
}
