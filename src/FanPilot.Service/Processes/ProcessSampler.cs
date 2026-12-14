using System.Collections.Concurrent;
using System.Diagnostics;
using FanPilot.Service.Config;
using FanPilot.Service.Storage;

namespace FanPilot.Service.Processes;

public sealed record ProcSample(string Name, string? Description, double Cpu, double MemMb, double Gpu, int Instances);

/// <summary>
/// Samples running programs every few seconds (CPU %, memory, GPU %), keeps a live top list,
/// writes per-minute rollups to history and notices other fan-control apps.
/// </summary>
public sealed class ProcessSampler(ConfigStore config, HistoryStore db, ILogger<ProcessSampler> log) : BackgroundService
{
    private sealed class Agg
    {
        public double CpuSum, CpuMax, MemSum, GpuSum, GpuMax;
        public int Seen, MaxInstances;
    }

    private static readonly (string Process, string Label)[] FanApps =
    [
        ("FanControl", "FanControl"),
        ("AsusFanControlService", "ASUS Armoury Crate / Fan Xpert"),
        ("ArmouryCrate.Service", "ASUS Armoury Crate / Fan Xpert"),
        ("MSI.CentralServer", "MSI Center"),
        ("ArgusMonitor", "Argus Monitor"),
        ("speedfan", "SpeedFan"),
        ("iCUE", "Corsair iCUE"),
        ("NZXT CAM", "NZXT CAM"),
        ("GigabyteSIV", "Gigabyte SIV"),
        ("EasyTune", "Gigabyte EasyTune"),
    ];

    private readonly Dictionary<int, (string Name, TimeSpan Cpu)> _prev = new();
    private readonly Dictionary<string, Agg> _minute = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _paths = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, string?> _descriptions = new(StringComparer.OrdinalIgnoreCase);
    private GpuProcessUsage? _gpu;
    private bool _gpuFailed;
    private DateTime _prevTime;
    private long _minuteBucket = -1;
    private int _samplesInMinute;

    public IReadOnlyList<ProcSample> Latest { get; private set; } = [];
    public IReadOnlyList<string> Conflicts { get; private set; } = [];
    public DateTimeOffset LatestAt { get; private set; }

    public string? PathOf(string name) =>
        _paths.TryGetValue(name, out var p) && p != null ? p : db.GetProcessPath(name);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        while (!ct.IsCancellationRequested)
        {
            try { Sample(); }
            catch (Exception ex) { log.LogWarning(ex, "Process sampling failed"); }
            try { await Task.Delay(TimeSpan.FromSeconds(config.Current.ProcessIntervalSec), ct); }
            catch (OperationCanceledException) { break; }
        }
        FlushMinute();
    }

    private void Sample()
    {
        var cfg = config.Current;
        var now = DateTime.UtcNow;
        double wall = _prevTime == default ? 0 : (now - _prevTime).TotalSeconds;
        int cores = Environment.ProcessorCount;

        Dictionary<int, double>? gpu = null;
        if (cfg.TrackGpuPerProcess && !_gpuFailed)
        {
            try { gpu = (_gpu ??= new GpuProcessUsage()).Sample(); }
            catch (Exception ex)
            {
                _gpuFailed = true;
                log.LogInformation("Per-process GPU usage unavailable: {Msg}", ex.Message);
            }
        }

        var byName = new Dictionary<string, (double Cpu, long Mem, double Gpu, int N)>(StringComparer.OrdinalIgnoreCase);
        var seen = new Dictionary<int, (string, TimeSpan)>();
        foreach (var p in Process.GetProcesses())
        {
            using (p)
            {
                int pid;
                string name;
                try { pid = p.Id; name = p.ProcessName; } catch { continue; }
                if (pid == 0) continue; // Idle

                double cpu = 0;
                try
                {
                    var t = p.TotalProcessorTime;
                    seen[pid] = (name, t);
                    if (wall > 0 && _prev.TryGetValue(pid, out var pv) && pv.Name == name && t >= pv.Cpu)
                        cpu = (t - pv.Cpu).TotalSeconds / (wall * cores) * 100;
                }
                catch { /* access denied for a few protected processes */ }

                long mem = 0;
                try { mem = p.WorkingSet64; } catch { }

                double g = gpu != null && gpu.TryGetValue(pid, out var gv) ? gv : 0;

                var cur = byName.GetValueOrDefault(name);
                byName[name] = (cur.Cpu + cpu, cur.Mem + mem, Math.Min(100, cur.Gpu + g), cur.N + 1);

                if (!_paths.ContainsKey(name))
                {
                    var path = SafePath(pid);
                    _paths[name] = path;
                    if (path != null)
                    {
                        string? desc = null;
                        try { desc = FileVersionInfo.GetVersionInfo(path).FileDescription?.Trim(); } catch { }
                        if (string.IsNullOrWhiteSpace(desc) || string.Equals(desc, name, StringComparison.OrdinalIgnoreCase)) desc = null;
                        _descriptions[name] = desc;
                        db.SetProcessInfo(name, desc, path);
                    }
                }
            }
        }

        _prev.Clear();
        foreach (var kv in seen) _prev[kv.Key] = kv.Value;
        bool firstSample = wall <= 0;
        _prevTime = now;

        Latest = byName
            .Select(kv => new ProcSample(kv.Key, _descriptions.GetValueOrDefault(kv.Key), Math.Round(Math.Min(100, kv.Value.Cpu), 2),
                Math.Round(kv.Value.Mem / 1048576.0, 1), Math.Round(kv.Value.Gpu, 1), kv.Value.N))
            .OrderByDescending(s => s.Cpu + s.Gpu * 0.5).ThenByDescending(s => s.MemMb)
            .Take(40).ToList();
        LatestAt = DateTimeOffset.UtcNow;

        Conflicts = FanApps.Where(a => byName.ContainsKey(a.Process)).Select(a => a.Label).Distinct().ToList();

        if (firstSample) return;
        long bucket = DateTimeOffset.UtcNow.ToUnixTimeSeconds() / 60 * 60;
        if (_minuteBucket != -1 && bucket != _minuteBucket) FlushMinute();
        _minuteBucket = bucket;
        _samplesInMinute++;
        foreach (var (name, v) in byName)
        {
            var a = _minute.TryGetValue(name, out var x) ? x : _minute[name] = new Agg();
            a.CpuSum += v.Cpu;
            a.CpuMax = Math.Max(a.CpuMax, v.Cpu);
            a.MemSum += v.Mem / 1048576.0;
            a.GpuSum += v.Gpu;
            a.GpuMax = Math.Max(a.GpuMax, v.Gpu);
            a.Seen++;
            a.MaxInstances = Math.Max(a.MaxInstances, v.N);
        }
    }

    private static string? SafePath(int pid)
    {
        try { return Native.ProcessPath(pid); } catch { return null; }
    }

    private void FlushMinute()
    {
        if (_minuteBucket < 0 || _samplesInMinute == 0 || _minute.Count == 0) return;
        int n = _samplesInMinute;
        var rows = _minute.Select(kv => new ProcRollup(
                kv.Key, kv.Value.CpuSum / n, kv.Value.CpuMax, kv.Value.MemSum / Math.Max(1, kv.Value.Seen),
                kv.Value.GpuSum / n, kv.Value.GpuMax, kv.Value.MaxInstances))
            .ToList();
        var keep = rows.Where(r => r.Cpu >= 0.05).OrderByDescending(r => r.Cpu).Take(15)
            .Concat(rows.OrderByDescending(r => r.MemMb).Take(6))
            .Concat(rows.Where(r => r.Gpu >= 0.05).OrderByDescending(r => r.Gpu).Take(6))
            .DistinctBy(r => r.Name, StringComparer.OrdinalIgnoreCase)
            .ToList();
        db.WriteProcesses(_minuteBucket, keep);
        _minute.Clear();
        _samplesInMinute = 0;
    }
}
