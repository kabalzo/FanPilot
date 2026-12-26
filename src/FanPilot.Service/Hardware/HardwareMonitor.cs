using FanPilot.Service.Config;
using LibreHardwareMonitor.Hardware;

namespace FanPilot.Service.Hardware;

public sealed record SensorInfo(
    string Id,
    string Name,
    string HardwareId,
    string HardwareName,
    string HardwareType,
    string Type,
    string Unit,
    int Index,
    bool IsControl);

/// <param name="ReadOnlyFans">FanPilot doesn't control this chip's fans, see <see cref="ChipFans.ReadOnly"/>.</param>
public sealed record HardwareNode(string Id, string Name, string Type, string? ParentId, bool ReadOnlyFans = false);

/// <summary>
/// Thin wrapper over LibreHardwareMonitor. NOT thread-safe: only the engine thread may call it.
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    private readonly DeviceGroups _devices;
    private readonly ILogger _log;
    private ISensor[] _sensors = [];
    private HwStat[] _owners = [];
    private SensorInfo[] _infos = [];
    private HardwareNode[] _nodes = [];
    private Dictionary<string, int> _index = new();
    private Dictionary<string, IControl> _controls = new();
    private long _signature = -1;
    private volatile bool _dirty = true;

    private static int _versions;
    /// <summary>Changes whenever the sensor list does. Never repeats, also not across instances, so it is safe to cache by.</summary>
    public int Version { get; private set; }
    public IReadOnlyList<SensorInfo> Sensors => _infos;
    public IReadOnlyList<HardwareNode> Nodes => _nodes;
    public IReadOnlyDictionary<string, int> Index => _index;
    public IReadOnlyDictionary<string, IControl> Controls => _controls;

    public HardwareMonitor(HardwareToggles t, ILogger log)
    {
        _log = log;
        _hideVirtualNics = t.HideVirtualNetwork;
        _devices = new DeviceGroups(t, log, () => _dirty = true);
    }

    /// <param name="fansReady">
    /// Runs when the mainboard is open and has been read, and again after each other group with fans. Whatever has to happen to the fans must
    /// not wait for all the other devices: one of them could block for good.
    /// </param>
    public void Open(Action? fansReady = null)
    {
        Action? ready = fansReady == null ? null : () => { Update(out _, out _, out _); fansReady(); };
        Busy = "Mainboard";
        _devices.OpenBoard();
        ready?.Invoke();
        _devices.OpenRest(name => Busy = name, ready);
        Busy = null;
    }

    private volatile string? _busy;
    /// <summary>The device or group that is being opened, read or written now. May be read from any thread.</summary>
    public string? Busy { get => _busy; private set { _busy = value; _busyDevice = null; } }

    private volatile IHardware? _busyDevice;
    /// <summary>The device of <see cref="Busy"/>, when it is one. Two of the same kind have the same name.</summary>
    public IHardware? BusyDevice => _busyDevice;

    /// <summary>A speed is being written to this device now, or nothing any more (null).</summary>
    public void Writing(IHardware? hw)
    {
        Busy = hw?.Name;
        _busyDevice = hw;
    }

    private volatile bool _opening;
    /// <summary>True while a group is being opened again, which can take much longer than reading. May be read from any thread.</summary>
    public bool Opening => _opening;

    /// <summary>The next thing the user should know about a device that can't be opened, or null.</summary>
    public string? NextProblem() => _devices.Problems.TryDequeue(out var p) ? p : null;

    private sealed class HwStat
    {
        public double EmaMs;
        public long LastMs = -1;
        /// <summary>When Update() started to fail, or -1.</summary>
        public long FailingSince = -1;
        // A driver that stopped answering makes LibreHardwareMonitor keep the last values without an error.
        public float?[] Seen = [];
        public long ChangedMs = -1;
        public bool Frozen;
        public bool Reported;
        // Graphics cards: a temperature that stands still while the power moves (a driver can hang with only that one).
        public float? Temp;
        public long TempMs = -1, SwingMs = -1;
        public double Power, PowerMin, PowerMax;
        /// <summary>The card has reported parts of a watt, so its power moves all the time.</summary>
        public bool Fractions;
        // Fan controllers whose errors the library hides: the duties when the speeds last changed, and since when one is far from that.
        public float?[] Duties = [];
        public long MovedMs = -1;
        public float?[] OtherTemps = [];
        // Drives: their own count of data read and written, and how much there was since it last changed.
        public readonly float?[] Counted = new float?[2];
        public readonly double[] Moved = new double[2];
        // Sensors that didn't get a new value: the last one, and since when.
        public readonly Dictionary<ISensor, long> Silent = new(ReferenceEqualityComparer.Instance);
        public readonly List<(ISensor Sensor, float Value)> Before = new();

        public bool Stale(long now) => Frozen || (FailingSince >= 0 && now - FailingSince >= StaleAfterMs);
    }

    /// <summary>Readings of a device that fails for this long count as missing instead of current.</summary>
    private const long StaleAfterMs = 5000;
    /// <summary>
    /// The clocks, power, voltages and temperatures of a processor, graphics card or fan chip never all stay identical this long
    /// while they are really read: on a real PC at least one of them changed with every reading for days.
    /// </summary>
    private const long FrozenAfterMs = 120_000;

    /// <summary>
    /// A graphics card gets warmer or cooler when its power, averaged over some seconds, has changed by this many watts. A temperature
    /// that is still exactly the same a minute later isn't read any more. Smaller changes prove nothing: temperatures are whole degrees.
    /// </summary>
    private const double PowerSwing = 50;
    private const long SwingMs = 60_000;

    private readonly Dictionary<IHardware, HwStat> _stats = new(ReferenceEqualityComparer.Instance);
    private readonly bool _hideVirtualNics;

    /// <summary>Slow-changing, non-fan-critical devices are refreshed at most this often.</summary>
    private const long SlowDeviceIntervalMs = 3000;

    private static bool IsSlowClass(HardwareType t) =>
        t is HardwareType.Storage or HardwareType.Memory or HardwareType.Network or HardwareType.Psu or HardwareType.Battery;

    /// <summary>NDIS filter drivers, WAN miniports etc. show up as adapters but are just noise.</summary>
    public static bool IsNoiseAdapter(IHardware hw) =>
        hw.HardwareType == HardwareType.Network &&
        (System.Text.RegularExpressions.Regex.IsMatch(hw.Name, @"-\d{4}$") ||
         hw.Name.Contains("Kernel Debugger", StringComparison.OrdinalIgnoreCase) ||
         hw.Name.StartsWith("Local Area Connection*", StringComparison.OrdinalIgnoreCase));

    /// <summary>Per-device update cost, slowest first (diagnostics).</summary>
    public IEnumerable<object> Timings() =>
        _stats.OrderByDescending(kv => kv.Value.EmaMs).Take(12)
            .Select(kv => new { name = kv.Key.Name, type = kv.Key.HardwareType.ToString(), ms = Math.Round(kv.Value.EmaMs, 1) });

    /// <summary>Refreshes every sensor and returns values aligned with <see cref="Sensors"/>.</summary>
    public void Update(out float?[] values, out float?[] min, out float?[] max)
    {
        long sig = 17;
        long now = Processes.Native.AwakeMs; // not the clock: that can be set back, and after sleep every device would look stuck
        try { _devices.Retry(now, name => { Busy = name; _opening = true; }); }
        finally { _opening = false; }
        foreach (var hw in _devices.Hardware) sig = UpdateRec(hw, sig, now);
        Busy = null;
        if (_dirty || sig != _signature) Rebuild(sig);

        var n = _sensors.Length;
        values = new float?[n];
        min = new float?[n];
        max = new float?[n];
        for (int i = 0; i < n; i++)
        {
            var s = _sensors[i];
            bool zero = s.SensorType == SensorType.Temperature && s.Hardware?.HardwareType is (HardwareType.Cpu or HardwareType.GpuNvidia or HardwareType.GpuAmd or HardwareType.GpuIntel or HardwareType.Storage);
            values[i] = _owners[i].Stale(now) ? null : Clean(s.Value, zero);
            min[i] = Clean(s.Min, zero);
            max[i] = Clean(s.Max, zero);
        }
    }

    /// <summary>
    /// A processor, graphics card or drive at 0 °C or less can't be read. The library gives 0 on Ryzen without the PawnIO driver, and for a
    /// drive that reports no temperature or one above 100 °C.
    /// </summary>
    private static float? Clean(float? v, bool zeroIsNone) => v is float f && float.IsFinite(f) && !(zeroIsNone && f <= 0) ? f : null;

    private long UpdateRec(IHardware hw, long sig, long now)
    {
        if (_hideVirtualNics && IsNoiseAdapter(hw)) return sig;
        var st = _stats.TryGetValue(hw, out var s) ? s : _stats[hw] = new HwStat();
        if (st.LastMs < 0 || !IsSlowClass(hw.HardwareType) || now - st.LastMs >= SlowDeviceIntervalMs)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            Exception? error = null;
            Writing(hw);
            TakeValues(hw, st);
            try { hw.Update(); }
            catch (Exception ex) { error = ex; }
            bool silent = FindSilent(hw, st, now, error != null);
            if (error == null) st.FailingSince = -1;
            else if (st.FailingSince < 0) st.FailingSince = now;
            if (error == null && MinReadings(hw.HardwareType) is int min) CheckFrozen(hw, st, now, min);
            else if (error == null && HidesErrors(hw)) CheckDeaf(hw, st, now);
            else if (error == null && hw.HardwareType == HardwareType.Storage) CheckDrive(hw, st, now);
            else if (error == null) st.Frozen = silent;
            if (st.Stale(now)) _devices.Failing(hw, now);
            Report(hw, st, now, error);
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            st.EmaMs = st.LastMs < 0 ? ms : st.EmaMs * 0.9 + ms * 0.1;
            st.LastMs = now;
        }
        sig = unchecked(sig * 31 + hw.Sensors.Length + 7);
        foreach (var sub in hw.SubHardware) sig = UpdateRec(sub, unchecked(sig * 13), now);
        return sig;
    }

    /// <summary>
    /// Many of the library's drivers leave the last value in a sensor when there is no new one: a board temperature whose probe came loose, or
    /// all sensors of a cooler that lost its connection. So the values are taken out before each update, to see which come back.
    /// Never those of fan outputs: some drivers read there which speed they have to send.
    /// </summary>
    private static bool MustComeBack(IHardware hw, ISensor s) => hw.HardwareType switch
    {
        HardwareType.SuperIO => s.SensorType == SensorType.Temperature,
        HardwareType.Cooler or HardwareType.EmbeddedController or HardwareType.PowerMonitor => s.SensorType is SensorType.Temperature or SensorType.Fan or SensorType.Flow,
        HardwareType.Memory => s.SensorType == SensorType.Temperature && s.GetType().Name == "SpdThermalSensor", // the others are limits
        _ => false,
    };

    /// <summary>Memory is read over a slow bus that lighting software uses too, so it may take a while.</summary>
    private static long GraceMs(IHardware hw) => hw.HardwareType == HardwareType.Memory ? 60_000 : StaleAfterMs;

    /// <summary>The library's own class has a setter, the interface doesn't.</summary>
    private static bool SetValue(ISensor s, float? value)
    {
        try
        {
            if (s.GetType().GetProperty(nameof(ISensor.Value)) is not { CanWrite: true } p) return false;
            p.SetValue(s, value);
            return true;
        }
        catch (Exception ex) when (ex is System.Reflection.TargetInvocationException or System.Reflection.AmbiguousMatchException or MethodAccessException) { return false; }
    }

    private static void TakeValues(IHardware hw, HwStat st)
    {
        st.Before.Clear();
        foreach (var s in hw.Sensors)
            if (MustComeBack(hw, s) && s.Value is float v && SetValue(s, null)) st.Before.Add((s, v));
    }

    /// <summary>
    /// A sensor keeps its last value for a few seconds, because drivers skip a reading now and then, and has none after that.
    /// Returns true when that is so for all sensors of the device.
    /// </summary>
    private static bool FindSilent(IHardware hw, HwStat st, long now, bool failed)
    {
        foreach (var (s, last) in st.Before)
        {
            if (s.Value != null) { st.Silent.Remove(s); continue; }
            if (!failed) st.Silent.TryAdd(s, now); // otherwise the whole device counts as failing, see StaleAfterMs
            if (failed || now - st.Silent[s] < GraceMs(hw)) SetValue(s, last);
        }
        if (st.Silent.Count == 0 || failed) return false;
        foreach (var s in st.Silent.Keys.Where(s => s.Value != null && now - st.Silent[s] >= GraceMs(hw) || !hw.Sensors.Contains(s)).ToList()) st.Silent.Remove(s);
        return st.Silent.Count > 0 && hw.HardwareType != HardwareType.SuperIO && hw.Sensors.All(s => !MustComeBack(hw, s) || s.Value == null);
    }

    /// <summary>LibreHardwareMonitor goes on showing the last speeds when the connection to these is lost, and the duty that was asked for.</summary>
    private static bool HidesErrors(IHardware hw) => hw.GetType().Name == "ArcticFanController";

    private const long DeafAfterMs = 60_000, DeafAfterMoveMs = 15_000;
    /// <summary>A fan that turns exactly as fast as before although its duty is quite different: nothing arrives any more.</summary>
    private static void CheckDeaf(IHardware hw, HwStat st, long now)
    {
        float?[] Of(SensorType type) => hw.Sensors.Where(s => s.SensorType == type).OrderBy(s => s.Index).Select(s => s.Value).ToArray();
        var speeds = Of(SensorType.Fan);
        var duties = Of(SensorType.Control);
        if (st.ChangedMs < 0 || !speeds.SequenceEqual(st.Seen) || duties.Length != st.Duties.Length)
        {
            (st.Seen, st.Duties, st.ChangedMs, st.MovedMs) = (speeds, duties, now, -1);
        }
        else if (st.MovedMs < 0)
        {
            for (int i = 0; i < Math.Min(speeds.Length, duties.Length); i++)
                if (speeds[i] > 0 && Math.Abs((duties[i] ?? 0) - (st.Duties[i] ?? 0)) >= 10) st.MovedMs = now;
        }
        st.Frozen = st.MovedMs >= 0 && now - st.MovedMs >= DeafAfterMoveMs && now - st.ChangedMs >= DeafAfterMs;
    }

    private const double DriveStuckAfter = 20e9; // bytes
    /// <summary>
    /// When a drive's own data can't be read, the library repeats the last one. A drive also counts how much was read and written, in GB, and
    /// Windows says how much that is right now: if the drive's count and temperature stand still meanwhile, they are old.
    /// A drive only gets hot when it has much to do, so this is noticed when it matters.
    /// </summary>
    private static void CheckDrive(IHardware hw, HwStat st, long now)
    {
        float? Of(SensorType type, string name) => hw.Sensors.FirstOrDefault(s => s.SensorType == type && s.Name == name)?.Value;
        float?[] temps = hw.Sensors.Where(s => s.SensorType == SensorType.Temperature).Select(s => s.Value).ToArray();
        bool warmer = !temps.SequenceEqual(st.Seen), stuck = false;
        st.Seen = temps;
        double secs = st.LastMs < 0 ? 0 : (now - st.LastMs) / 1000.0;
        for (int i = 0; i < 2; i++)
        {
            float? count = Of(SensorType.Data, i == 0 ? "Data Read" : "Data Written"), rate = Of(SensorType.Throughput, i == 0 ? "Read Rate" : "Write Rate");
            if (warmer || count is null || count != st.Counted[i]) st.Moved[i] = 0;
            else if (rate is > 0 and float r && float.IsFinite(r)) st.Moved[i] += r * Math.Min(secs, 10);
            st.Counted[i] = count;
            stuck |= st.Moved[i] >= DriveStuckAfter;
        }
        st.Frozen = stuck;
    }

    /// <summary>How many readings a device must have before "nothing changes" means anything. Null: not checked.</summary>
    private static int? MinReadings(HardwareType t) => t switch
    {
        HardwareType.GpuNvidia or HardwareType.GpuAmd => 6,
        HardwareType.Cpu => 2,
        HardwareType.SuperIO => 8,
        _ => null,
    };

    /// <summary>
    /// The readings of a processor that are updated together with its temperature. Others go on changing when that is stuck: clocks, load,
    /// the power of single cores, and on Ryzen everything from a second source, which has temperatures too ("SoC", "GFX", …).
    /// </summary>
    private static Func<ISensor, bool> WithTemperature(IHardware cpu)
    {
        static bool Ryzen(ISensor s) => s.Name.Contains("Tctl", StringComparison.Ordinal) || s.Name.Contains("Tdie", StringComparison.Ordinal);
        bool ryzen = cpu.Sensors.Any(s => s.SensorType == SensorType.Temperature && Ryzen(s));
        return s => s.SensorType == SensorType.Temperature && (!ryzen || Ryzen(s)) || s.SensorType == SensorType.Power && s.Name.Contains("Package", StringComparison.Ordinal);
    }

    private static void CheckFrozen(IHardware hw, HwStat st, long now, int min)
    {
        // "D3D" sensors come from Windows, not from the device. A fan's duty only says what was set.
        var values = hw.Sensors.Where(hw.HardwareType == HardwareType.Cpu ? WithTemperature(hw)
            : s => !s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase) && s.SensorType != SensorType.Control).Select(s => s.Value).ToArray();
        bool gpu = hw.HardwareType is HardwareType.GpuNvidia or HardwareType.GpuAmd;
        // An idle card that reports no power, or whole watts like all of AMD's, has only round numbers, which can stay the same for hours.
        // So does a processor without a power reading whose temperatures are whole degrees; the library adds their average.
        // The controller of a server board rounds a lot too, and says so when it can't be read.
        bool steady = gpu ? MayStandStill(hw, st)
            : hw.HardwareType == HardwareType.SuperIO ? ChipFans.IsServerBoard(hw)
            : hw.HardwareType == HardwareType.Cpu && hw.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Name != "Core Average").All(s => s.Value is null || s.Value == MathF.Round(s.Value.Value)) &&
              !hw.Sensors.Any(s => s.SensorType == SensorType.Power && s.Value is not (null or 0));
        if (st.ChangedMs < 0 || steady || values.Count(v => v is not (null or 0)) < min || !values.SequenceEqual(st.Seen))
        {
            st.Seen = values;
            st.ChangedMs = now;
        }
        st.Frozen = now - st.ChangedMs >= FrozenAfterMs || (gpu && TemperatureStuck(hw, st, now));
    }

    /// <summary>Not a card that has something to do, going by its own power or by what Windows says about it.</summary>
    private static bool MayStandStill(IHardware card, HwStat st)
    {
        static bool Windows(ISensor s) => s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase);
        var watts = card.Sensors.Where(s => s.SensorType == SensorType.Power && !Windows(s) && s.Value is not (null or 0)).Select(s => s.Value!.Value).ToList();
        if (watts.Count == 0) return true;
        st.Fractions |= watts.Any(w => w != MathF.Round(w));
        return !st.Fractions && watts.All(w => w < 75) && !card.Sensors.Any(s => s.SensorType == SensorType.Load && Windows(s) && s.Value >= 50);
    }

    private static bool TemperatureStuck(IHardware card, HwStat st, long now)
    {
        var temp = card.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Temperature && s.Name == "GPU Core")?.Value;
        var power = card.Sensors.FirstOrDefault(s => s.SensorType == SensorType.Power && !s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase))?.Value;
        if (temp is null or 0 || power is not float watts || !float.IsFinite(watts)) { st.TempMs = -1; return false; }
        // At its limit a card changes its power to stay at one temperature. The others it has still move then.
        var others = card.Sensors.Where(s => s.SensorType == SensorType.Temperature && s.Name != "GPU Core" && !s.Name.StartsWith("D3D", StringComparison.OrdinalIgnoreCase)).Select(s => s.Value).ToArray();
        bool first = st.TempMs < 0 || !others.SequenceEqual(st.OtherTemps);
        st.OtherTemps = others;
        st.Power = first ? watts : st.Power + (watts - st.Power) * Math.Clamp((now - Math.Max(st.LastMs, 0)) / 15_000.0, 0, 1);
        if (first || temp != st.Temp)
        {
            st.Temp = temp;
            st.TempMs = now;
            st.SwingMs = -1;
            st.PowerMin = st.PowerMax = st.Power;
            return false;
        }
        st.PowerMin = Math.Min(st.PowerMin, st.Power);
        st.PowerMax = Math.Max(st.PowerMax, st.Power);
        if (st.SwingMs < 0 && st.PowerMax - st.PowerMin >= PowerSwing) st.SwingMs = now;
        return st.SwingMs >= 0 && now - st.SwingMs >= SwingMs && now - st.TempMs >= FrozenAfterMs;
    }

    private void Report(IHardware hw, HwStat st, long now, Exception? error)
    {
        bool stale = st.Stale(now);
        if (stale == st.Reported) return;
        st.Reported = stale;
        if (!stale) _log.LogInformation("{Hardware} can be read again", hw.Name);
        else if (error != null) _log.LogWarning(error, "{Hardware} can't be read; its sensors count as missing", hw.Name);
        else if (st.Silent.Count > 0) _log.LogWarning("{Hardware} doesn't answer any more; its sensors count as missing", hw.Name);
        else _log.LogWarning("The temperature or every reading of {Hardware} has been stuck for over {Seconds} s; its sensors count as missing", hw.Name, FrozenAfterMs / 1000);
    }

    private void Rebuild(long sig)
    {
        _dirty = false;
        _signature = sig;
        var sensors = new List<ISensor>();
        var owners = new List<HwStat>();
        var infos = new List<SensorInfo>();
        var nodes = new List<HardwareNode>();
        var index = new Dictionary<string, int>();
        var controls = new Dictionary<string, IControl>();

        void Walk(IHardware hw, string? parent)
        {
            if (_hideVirtualNics && IsNoiseAdapter(hw)) return;
            var hwId = hw.Identifier.ToString();
            bool readOnly = ChipFans.ReadOnly(hw);
            nodes.Add(new HardwareNode(hwId, hw.Name, hw.HardwareType.ToString(), parent, readOnly));
            foreach (var s in hw.Sensors)
            {
                var id = s.Identifier.ToString();
                if (index.ContainsKey(id)) continue;
                // We keep our own history in SQLite; LHM's per-sensor 24h in-memory history would cost hundreds of MB.
                try { s.ValuesTimeWindow = TimeSpan.Zero; } catch { /* older sensor types */ }
                var type = s.SensorType.ToString();
                var isControl = s.SensorType == SensorType.Control && s.Control != null && !readOnly && !ChipFans.NoEffect(hw);
                index[id] = sensors.Count;
                sensors.Add(s);
                owners.Add(_stats.TryGetValue(hw, out var st) ? st : _stats[hw] = new HwStat());
                infos.Add(new SensorInfo(id, s.Name, hwId, hw.Name, hw.HardwareType.ToString(), type, UnitFor(type), s.Index, isControl));
                if (isControl) controls[id] = s.Control!;
            }
            foreach (var sub in hw.SubHardware) Walk(sub, hwId);
        }

        foreach (var hw in _devices.Hardware) Walk(hw, null);
        _sensors = sensors.ToArray();
        _owners = owners.ToArray();
        foreach (var gone in _stats.Where(x => !owners.Contains(x.Value) && !Present(x.Key)).Select(x => x.Key).ToList()) _stats.Remove(gone);
        _infos = infos.ToArray();
        _nodes = nodes.ToArray();
        _index = index;
        _controls = controls;
        Version = Interlocked.Increment(ref _versions);
        _log.LogInformation("Hardware map: {Hw} devices, {Sensors} sensors, {Controls} fan controls",
            nodes.Count, sensors.Count, controls.Count);
    }

    private bool Present(IHardware hw)
    {
        static bool In(IEnumerable<IHardware> list, IHardware hw) => list.Any(x => ReferenceEquals(x, hw) || In(x.SubHardware, hw));
        return In(_devices.Hardware, hw);
    }

    /// <summary>The device doesn't answer or repeats old readings.</summary>
    public bool IsStale(int sensor) => sensor < _owners.Length && _owners[sensor].Stale(Processes.Native.AwakeMs);

    public ISensor? GetSensor(string id) => _index.TryGetValue(id, out var i) ? _sensors[i] : null;

    public void ResetMinMax()
    {
        foreach (var s in _sensors)
        {
            try { s.ResetMin(); s.ResetMax(); } catch { /* some sensors don't track */ }
        }
    }

    public string GetReport()
    {
        try { return _devices.GetReport(); }
        catch (Exception ex) { return "Report failed: " + ex.Message; }
    }

    public static string UnitFor(string sensorType) => sensorType switch
    {
        "Voltage" => "V",
        "Current" => "A",
        "Power" => "W",
        "Clock" => "MHz",
        "Temperature" => "°C",
        "Load" => "%",
        "Frequency" => "Hz",
        "Fan" => "RPM",
        "Flow" => "L/h",
        "Control" => "%",
        "Level" => "%",
        "Factor" => "",
        "Data" => "GB",
        "SmallData" => "MB",
        "Throughput" => "B/s",
        "TimeSpan" => "s",
        "Timing" => "ns",
        "Energy" => "mWh",
        "Noise" => "dBA",
        "Conductivity" => "µS/cm",
        "Humidity" => "%",
        _ => "",
    };

    public void Dispose()
    {
        try { _devices.Close(); } catch (Exception ex) { _log.LogWarning(ex, "Closing hardware failed"); }
    }
}
