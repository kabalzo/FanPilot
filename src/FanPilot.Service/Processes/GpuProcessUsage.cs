using System.Diagnostics;
using System.Globalization;

namespace FanPilot.Service.Processes;

/// <summary>
/// Per-process GPU utilisation from the "GPU Engine" performance counters (what Task Manager uses).
/// Returns the busiest engine type per PID, in percent.
/// </summary>
internal sealed class GpuProcessUsage
{
    private readonly PerformanceCounterCategory _cat = new("GPU Engine");
    private Dictionary<string, CounterSample> _prev = new();

    public Dictionary<int, double> Sample()
    {
        var result = new Dictionary<int, double>();
        var data = _cat.ReadCategory();
        var util = data["utilization percentage"] ?? data["Utilization Percentage"];
        if (util == null) return result;

        var next = new Dictionary<string, CounterSample>(util.Count);
        var perEngine = new Dictionary<(int Pid, string Eng), double>();
        foreach (InstanceData inst in util.Values)
        {
            var name = inst.InstanceName;
            var sample = inst.Sample;
            next[name] = sample;
            if (!_prev.TryGetValue(name, out var prev)) continue;
            float v;
            try { v = CounterSample.Calculate(prev, sample); } catch { continue; }
            if (!(v > 0) || !TryParse(name, out var pid, out var eng)) continue;
            var key = (pid, eng);
            perEngine[key] = perEngine.GetValueOrDefault(key) + v;
        }
        _prev = next;

        foreach (var ((pid, _), v) in perEngine)
            result[pid] = Math.Min(100, Math.Max(result.GetValueOrDefault(pid), v));
        return result;
    }

    // pid_1234_luid_0x00000000_0x0000D1B5_phys_0_eng_0_engtype_3D
    private static bool TryParse(string name, out int pid, out string eng)
    {
        pid = 0;
        eng = "";
        if (!name.StartsWith("pid_", StringComparison.Ordinal)) return false;
        int end = name.IndexOf('_', 4);
        if (end < 0 || !int.TryParse(name.AsSpan(4, end - 4), NumberStyles.Integer, CultureInfo.InvariantCulture, out pid)) return false;
        int e = name.IndexOf("engtype_", StringComparison.Ordinal);
        eng = e >= 0 ? name[(e + 8)..] : "";
        return true;
    }
}
