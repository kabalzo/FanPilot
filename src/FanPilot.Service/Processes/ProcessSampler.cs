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
        ("AsusFanControlService", "ASUS Fan Control service"),
        ("ArmouryCrate.Service", "ASUS Armoury Crate"),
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
    private long _gpuRetryAt;
    private bool _gpuReported;
    /// <summary>Programs whose description and path are in the history database.</summary>
    private readonly ConcurrentDictionary<string, bool> _described = new(StringComparer.OrdinalIgnoreCase);
    private long _prevTime;
    private long _minuteBucket = -1;
    private int _samplesInMinute;

    public IReadOnlyList<ProcSample> Latest { get; private set; } = [];
    public IReadOnlyList<string> Conflicts { get; private set; } = [];
    public DateTimeOffset LatestAt { get; private set; }

    public string? PathOf(string name) =>
        (_paths.TryGetValue(name, out var p) && p != null ? p : db.GetProcessPath(name)) is { } path ? LocalPath(path) : null;

    /// <summary>
    /// The path with all links followed, or null when it leads to another computer: opening a file there would sign in with this PC's account.
    /// Looking at a link itself doesn't open what it points to.
    /// </summary>
    internal static string? LocalPath(string path, int links = 0)
    {
        try
        {
            path = Path.GetFullPath(path);
            if (!IsLocal(path) || links > 8) return null;
            var parts = path[3..].Split('\\', StringSplitOptions.RemoveEmptyEntries);
            var at = path[..3];
            for (int i = 0; i < parts.Length; i++)
            {
                var parent = at;
                at = Path.Combine(at, parts[i]);
                if (new FileInfo(at).LinkTarget is { } target)
                    return LocalPath(Path.Combine([Path.GetFullPath(target, parent), .. parts[(i + 1)..]]), links + 1);
            }
            return path;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException) { return null; }
    }

    private static bool IsLocal(string path)
    {
        try { return path.Length > 3 && char.IsAsciiLetter(path[0]) && path[1] == ':' && path[2] == '\\' && new DriveInfo(path[..3]).DriveType is not (DriveType.Network or DriveType.NoRootDirectory); }
        catch { return false; }
    }

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        await Task.Yield();
        db.NamesCleared += _described.Clear;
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
        long now = Stopwatch.GetTimestamp(); // not the clock: that can be set back
        double wall = _prevTime == 0 ? 0 : Stopwatch.GetElapsedTime(_prevTime, now).TotalSeconds;
        int cores = Environment.ProcessorCount;

        Dictionary<int, double>? gpu = null;
        if (cfg.TrackGpuPerProcess && Environment.TickCount64 >= _gpuRetryAt)
        {
            try { gpu = (_gpu ??= new GpuProcessUsage()).Sample(); _gpuReported = false; }
            catch (Exception ex)
            {
                // For example while the graphics driver restarts.
                _gpu = null;
                _gpuRetryAt = Environment.TickCount64 + 300_000;
                if (!_gpuReported) log.LogInformation("Per-process GPU usage unavailable: {Msg}", ex.Message);
                _gpuReported = true;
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

                if (_paths.GetValueOrDefault(name) == null) // also again: the program may have ended just then
                {
                    var path = SafePath(pid);
                    _paths[name] = path;
                    // With links followed, as for the icons: a user can swap a folder of a running program for a link to another one.
                    if (path != null && LocalPath(path) is { } real)
                    {
                        string? desc = null;
                        try { desc = FileVersionInfo.GetVersionInfo(real).FileDescription?.Trim(); } catch { }
                        if (string.IsNullOrWhiteSpace(desc) || string.Equals(desc, name, StringComparison.OrdinalIgnoreCase)) desc = null;
                        _descriptions[name] = desc;
                    }
                }
            }
        }

        _prev.Clear();
        foreach (var kv in seen) _prev[kv.Key] = kv.Value;
        // Installers and build tools use a new name each time.
        if (_paths.Count > 2000)
            foreach (var old in _paths.Keys.Where(n => !byName.ContainsKey(n) && !_minute.ContainsKey(n)).ToList())
            {
                _paths.TryRemove(old, out _);
                _descriptions.TryRemove(old, out _);
                _described.TryRemove(old, out _);
            }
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
        // Only for programs that are in the history, so that names disappear together with their samples.
        foreach (var r in keep)
            if (_paths.GetValueOrDefault(r.Name) is { } path && _described.TryAdd(r.Name, true)) db.SetProcessInfo(r.Name, _descriptions.GetValueOrDefault(r.Name), path);
        _minute.Clear();
        _samplesInMinute = 0;
    }
}
