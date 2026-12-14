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

public sealed record HardwareNode(string Id, string Name, string Type, string? ParentId);

/// <summary>
/// Thin wrapper over LibreHardwareMonitor. NOT thread-safe: only the engine thread may call it.
/// </summary>
public sealed class HardwareMonitor : IDisposable
{
    private readonly Computer _computer;
    private readonly ILogger _log;
    private readonly HashSet<string> _failing = new();
    private ISensor[] _sensors = [];
    private SensorInfo[] _infos = [];
    private HardwareNode[] _nodes = [];
    private Dictionary<string, int> _index = new();
    private Dictionary<string, IControl> _controls = new();
    private long _signature = -1;
    private volatile bool _dirty = true;

    public int Version { get; private set; }
    public IReadOnlyList<SensorInfo> Sensors => _infos;
    public IReadOnlyList<HardwareNode> Nodes => _nodes;
    public IReadOnlyDictionary<string, int> Index => _index;
    public IReadOnlyDictionary<string, IControl> Controls => _controls;

    public HardwareMonitor(HardwareToggles t, ILogger log)
    {
        _log = log;
        _hideVirtualNics = t.HideVirtualNetwork;
        _computer = new Computer
        {
            IsCpuEnabled = t.Cpu,
            IsGpuEnabled = t.Gpu,
            IsMotherboardEnabled = t.Motherboard,
            IsControllerEnabled = t.Controller,
            IsMemoryEnabled = t.Memory,
            IsStorageEnabled = t.Storage,
            IsNetworkEnabled = t.Network,
            IsPsuEnabled = t.Psu,
            IsBatteryEnabled = t.Battery,
            IsPowerMonitorEnabled = t.PowerMonitor,
        };
        _computer.HardwareAdded += _ => _dirty = true;
        _computer.HardwareRemoved += _ => _dirty = true;
    }

    public void Open() => _computer.Open();

    private sealed class HwStat
    {
        public double EmaMs;
        public long LastTicks;
    }

    private readonly Dictionary<IHardware, HwStat> _stats = new(ReferenceEqualityComparer.Instance);
    private readonly bool _hideVirtualNics;

    /// <summary>Slow-changing, non-fan-critical devices are refreshed at most this often.</summary>
    private static readonly long SlowDeviceInterval = TimeSpan.FromSeconds(3).Ticks;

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
        long now = DateTime.UtcNow.Ticks;
        foreach (var hw in _computer.Hardware) sig = UpdateRec(hw, sig, now);
        if (_dirty || sig != _signature) Rebuild(sig);

        var n = _sensors.Length;
        values = new float?[n];
        min = new float?[n];
        max = new float?[n];
        for (int i = 0; i < n; i++)
        {
            var s = _sensors[i];
            values[i] = Clean(s.Value);
            min[i] = Clean(s.Min);
            max[i] = Clean(s.Max);
        }
    }

    private static float? Clean(float? v) => v is float f && float.IsFinite(f) ? f : null;

    private long UpdateRec(IHardware hw, long sig, long now)
    {
        if (_hideVirtualNics && IsNoiseAdapter(hw)) return sig;
        var st = _stats.TryGetValue(hw, out var s) ? s : _stats[hw] = new HwStat();
        if (!IsSlowClass(hw.HardwareType) || now - st.LastTicks >= SlowDeviceInterval)
        {
            long t0 = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                hw.Update();
            }
            catch (Exception ex)
            {
                var id = hw.Identifier.ToString();
                if (_failing.Add(id)) _log.LogWarning(ex, "Updating {Hardware} failed", hw.Name);
            }
            double ms = System.Diagnostics.Stopwatch.GetElapsedTime(t0).TotalMilliseconds;
            st.EmaMs = st.LastTicks == 0 ? ms : st.EmaMs * 0.9 + ms * 0.1;
            st.LastTicks = now;
        }
        sig = unchecked(sig * 31 + hw.Sensors.Length + 7);
        foreach (var sub in hw.SubHardware) sig = UpdateRec(sub, unchecked(sig * 13), now);
        return sig;
    }

    private void Rebuild(long sig)
    {
        _dirty = false;
        _signature = sig;
        var sensors = new List<ISensor>();
        var infos = new List<SensorInfo>();
        var nodes = new List<HardwareNode>();
        var index = new Dictionary<string, int>();
        var controls = new Dictionary<string, IControl>();

        void Walk(IHardware hw, string? parent)
        {
            if (_hideVirtualNics && IsNoiseAdapter(hw)) return;
            var hwId = hw.Identifier.ToString();
            nodes.Add(new HardwareNode(hwId, hw.Name, hw.HardwareType.ToString(), parent));
            foreach (var s in hw.Sensors)
            {
                var id = s.Identifier.ToString();
                if (index.ContainsKey(id)) continue;
                // We keep our own history in SQLite; LHM's per-sensor 24h in-memory history would cost hundreds of MB.
                try { s.ValuesTimeWindow = TimeSpan.Zero; } catch { /* older sensor types */ }
                var type = s.SensorType.ToString();
                var isControl = s.SensorType == SensorType.Control && s.Control != null;
                index[id] = sensors.Count;
                sensors.Add(s);
                infos.Add(new SensorInfo(id, s.Name, hwId, hw.Name, hw.HardwareType.ToString(), type, UnitFor(type), s.Index, isControl));
                if (isControl) controls[id] = s.Control!;
            }
            foreach (var sub in hw.SubHardware) Walk(sub, hwId);
        }

        foreach (var hw in _computer.Hardware) Walk(hw, null);
        _sensors = sensors.ToArray();
        _infos = infos.ToArray();
        _nodes = nodes.ToArray();
        _index = index;
        _controls = controls;
        Version++;
        _log.LogInformation("Hardware map: {Hw} devices, {Sensors} sensors, {Controls} fan controls",
            nodes.Count, sensors.Count, controls.Count);
    }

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
        try { return _computer.GetReport(); }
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
        try { _computer.Close(); } catch (Exception ex) { _log.LogWarning(ex, "Closing hardware failed"); }
    }
}
