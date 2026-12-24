using System.Collections.Concurrent;
using System.Diagnostics;
using FanPilot.Service.Config;
using FanPilot.Service.Control;
using FanPilot.Service.Hardware;
using FanPilot.Service.Storage;

namespace FanPilot.Service;

/// <summary>Immutable snapshot published once per tick. API threads read it freely.</summary>
public sealed class LiveState
{
    public long Seq { get; init; }
    public DateTimeOffset Time { get; init; }
    public bool Ready { get; init; }
    public string Status { get; init; } = "starting";
    public int SensorsVersion { get; init; }
    public IReadOnlyList<SensorInfo> Sensors { get; init; } = [];
    public IReadOnlyList<HardwareNode> Hardware { get; init; } = [];
    public IReadOnlyDictionary<string, int> Index { get; init; } = new Dictionary<string, int>();
    public float?[] Values { get; init; } = [];
    public float?[] Min { get; init; } = [];
    public float?[] Max { get; init; } = [];
    public IReadOnlyList<ControlStatus> Controls { get; init; } = [];
    public IReadOnlyDictionary<string, CurveLive> Curves { get; init; } = new Dictionary<string, CurveLive>();
    public SafetyStatus Safety { get; init; } = new();
    public KeepCoolStatus? KeepCool { get; init; }
    public IReadOnlyList<ActiveAlert> Alerts { get; init; } = [];
    public DateTimeOffset? BoostUntil { get; init; }
    public JobStatus? Job { get; init; }
    public double TickMs { get; init; }

    public float? Get(string id) => Index.TryGetValue(id, out var i) && i < Values.Length ? Values[i] : null;
    public SensorInfo? Info(string id) => Index.TryGetValue(id, out var i) ? Sensors[i] : null;
}

/// <summary>Wakes SSE subscribers on every tick.</summary>
public sealed class LiveHub
{
    private TaskCompletionSource _tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    public void Publish() => Interlocked.Exchange(ref _tcs, new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously)).TrySetResult();
    public Task Next(CancellationToken ct) => Volatile.Read(ref _tcs).Task.WaitAsync(ct);
}

/// <summary>
/// Owns the hardware on a single dedicated thread: read sensors → run fan control → alerts → history → publish.
/// Everything that touches LibreHardwareMonitor goes through this thread (see <see cref="Invoke{T}"/>).
/// </summary>
public sealed class Engine : IHostedService, IDisposable
{
    private readonly ConfigStore _config;
    private readonly HistoryStore _db;
    private readonly Journal _events;
    private readonly LiveHub _hub;
    private readonly ILogger _log;
    private readonly ConcurrentQueue<(Action<HardwareMonitor> Run, Action Cancel)> _commands = new();
    private readonly AutoResetEvent _wake = new(false);
    private readonly FanController _fans;
    private readonly AlertEngine _alerts;
    private Thread? _thread;
    private volatile bool _stop;
    private volatile bool _reopen;
    private LiveState _live = new();
    private HardwareToggles _toggles;

    private readonly IHostApplicationLifetime _lifetime;

    public Engine(ConfigStore config, HistoryStore db, Journal events, LiveHub hub, IHostApplicationLifetime lifetime, ILogger<Engine> log)
    {
        _lifetime = lifetime;
        _config = config;
        _db = db;
        _events = events;
        _hub = hub;
        _log = log;
        _fans = new FanController(config, events, log);
        _alerts = new AlertEngine(events);
        _toggles = ConfigStore.Clone(config.Current.Hardware);
        _config.Changed += OnConfigChanged;
    }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public LiveState Live => Volatile.Read(ref _live);

    private void OnConfigChanged(AppConfig c)
    {
        var t = c.Hardware;
        if (t.Cpu != _toggles.Cpu || t.Gpu != _toggles.Gpu || t.Motherboard != _toggles.Motherboard || t.Controller != _toggles.Controller ||
            t.Memory != _toggles.Memory || t.Storage != _toggles.Storage || t.Network != _toggles.Network || t.Psu != _toggles.Psu ||
            t.Battery != _toggles.Battery || t.PowerMonitor != _toggles.PowerMonitor || t.HideVirtualNetwork != _toggles.HideVirtualNetwork)
        {
            _toggles = ConfigStore.Clone(t);
            _reopen = true;
        }
        _wake.Set(); // apply fan changes immediately
    }

    /// <summary>Runs <paramref name="f"/> on the engine thread (the only thread allowed to touch hardware).</summary>
    public Task<T> Invoke<T>(Func<HardwareMonitor, FanController, T> f)
    {
        if (_stop) return Task.FromException<T>(new OperationCanceledException("FanPilot is shutting down."));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Enqueue((hw =>
        {
            try { tcs.SetResult(f(hw, _fans)); }
            catch (Exception ex) { tcs.SetException(ex); }
        }, () => tcs.TrySetCanceled()));
        _wake.Set();
        return tcs.Task.WaitAsync(TimeSpan.FromSeconds(30));
    }

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "FanPilot.Engine", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        // Hand fans back to the BIOS the moment shutdown begins, before the web server drains its connections.
        _lifetime.ApplicationStopping.Register(() => { _stop = true; _wake.Set(); });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop = true;
        _wake.Set();
        if (_thread != null && !_thread.Join(TimeSpan.FromSeconds(12)))
            _log.LogWarning("Engine thread did not stop in time");
        return Task.CompletedTask;
    }

    private void Publish(LiveState s)
    {
        Volatile.Write(ref _live, s);
        _hub.Publish();
    }

    private HardwareMonitor OpenHardware()
    {
        Publish(new LiveState { Status = "Detecting hardware…", Time = DateTimeOffset.UtcNow });
        var sw = Stopwatch.StartNew();
        var hw = new HardwareMonitor(_config.Current.Hardware, _log);
        hw.Open();
        _log.LogInformation("Hardware opened in {Ms} ms", sw.ElapsedMilliseconds);
        return hw;
    }

    private void Loop()
    {
        HardwareMonitor? hw = null;
        try
        {
            hw = OpenHardware();
            _events.Add("info", "service", $"FanPilot started ({(Environment.IsPrivilegedProcess ? "full hardware access" : "limited: not running as administrator")}).");
            int slotVersion = -1;
            int[] slots = [];
            long seq = 0;
            var clock = Stopwatch.StartNew();
            double lastT = -1;
            int errors = 0;
            bool wasEnabled = _config.Current.ControlEnabled;

            while (!_stop)
            {
                double t0 = clock.Elapsed.TotalSeconds;
                try
                {
                    while (_commands.TryDequeue(out var cmd)) cmd.Run(hw);

                    if (_reopen)
                    {
                        _reopen = false;
                        _fans.ReleaseAll(hw);
                        hw.Dispose();
                        hw = OpenHardware();
                        slotVersion = -1;
                    }

                    var cfg = _config.Current;
                    if (wasEnabled != cfg.ControlEnabled)
                    {
                        _events.Add("info", "control", cfg.ControlEnabled ? "Fan control resumed." : "Fan control paused — all fans returned to BIOS control.");
                        wasEnabled = cfg.ControlEnabled;
                    }

                    hw.Update(out var values, out var min, out var max);
                    if (hw.Version != slotVersion)
                    {
                        slots = _db.MapSlots(hw.Sensors);
                        slotVersion = hw.Version;
                        EnsureDefaults(hw);
                        cfg = _config.Current;
                    }

                    var now = DateTimeOffset.UtcNow;
                    double dt = lastT < 0 ? cfg.PollIntervalMs / 1000.0 : Math.Clamp(t0 - lastT, 0.02, 10);
                    lastT = t0;

                    var controls = _fans.Tick(cfg, hw, values, dt, now);
                    var alerts = _alerts.Evaluate(cfg, hw, values, now);
                    _db.OnTick(now, values, slots, cfg.LogIntervalSec);

                    Publish(new LiveState
                    {
                        Seq = ++seq,
                        Time = now,
                        Ready = true,
                        Status = "running",
                        SensorsVersion = hw.Version,
                        Sensors = hw.Sensors,
                        Hardware = hw.Nodes,
                        Index = hw.Index,
                        Values = values,
                        Min = min,
                        Max = max,
                        Controls = controls,
                        Curves = _fans.CurveLive,
                        Safety = _fans.Safety,
                        KeepCool = _fans.Cool,
                        Alerts = alerts,
                        BoostUntil = _fans.BoostUntil,
                        Job = _fans.Job,
                        TickMs = Math.Round((clock.Elapsed.TotalSeconds - t0) * 1000, 1),
                    });
                    errors = 0;
                }
                catch (Exception ex)
                {
                    if (errors++ < 5) _log.LogError(ex, "Engine tick failed");
                }

                var cfgNow = _config.Current;
                double elapsedMs = (clock.Elapsed.TotalSeconds - t0) * 1000;
                int waitMs = (int)Math.Max(15, cfgNow.PollIntervalMs - elapsedMs);
                _wake.WaitOne(waitMs);
            }
        }
        catch (Exception ex)
        {
            _log.LogCritical(ex, "Hardware engine failed");
            Publish(new LiveState { Status = "Error: " + ex.Message, Time = DateTimeOffset.UtcNow });
        }
        finally
        {
            // Fail any command still queued so callers do not wait for their timeout.
            while (_commands.TryDequeue(out var cmd)) cmd.Cancel();
            try { _fans.ReleaseAll(hw); } catch (Exception ex) { _log.LogError(ex, "Releasing fans failed"); }
            try { _events.Add("info", "service", "FanPilot stopped; fans returned to BIOS control."); } catch { /* db may be gone */ }
            hw?.Dispose();
        }
    }

    /// <summary>First run: starter curves and sensible alert rules based on the detected hardware.</summary>
    private void EnsureDefaults(HardwareMonitor hw)
    {
        if (_config.Current.DefaultsInitialized) return;
        var cpu = SensorPicker.CpuTemp(hw.Sensors);
        var gpu = SensorPicker.GpuTemp(hw.Sensors);
        static List<CurvePoint> Pts(params (double t, double p)[] x) => x.Select(v => new CurvePoint { T = v.t, P = v.p }).ToList();
        _config.Mutate(c =>
        {
            if (c.Alerts.Count == 0)
            {
                if (cpu != null) c.Alerts.Add(new AlertRule { Name = "CPU running hot", SensorId = cpu, Threshold = 90, DurationSec = 10 });
                if (gpu != null) c.Alerts.Add(new AlertRule { Name = "GPU running hot", SensorId = gpu, Threshold = 85, DurationSec = 10 });
            }
            var p = c.Profiles.First(x => x.Id == c.ActiveProfileId);
            if (p.Curves.Count == 0)
            {
                if (cpu != null)
                    p.Curves.Add(new CurveDef { Id = "cpu", Name = "CPU · Balanced", Type = "graph", Sensors = [cpu], Points = Pts((30, 25), (50, 35), (65, 55), (75, 75), (85, 100)) });
                if (gpu != null)
                    p.Curves.Add(new CurveDef { Id = "gpu", Name = "GPU · Balanced", Type = "graph", Sensors = [gpu], Points = Pts((40, 30), (60, 45), (70, 65), (80, 85), (87, 100)) });
                if (cpu != null && gpu != null)
                    p.Curves.Add(new CurveDef { Id = "case", Name = "Case · hottest of CPU/GPU", Type = "mix", CurveIds = ["cpu", "gpu"], MixFunc = "max" });
            }
            c.DefaultsInitialized = true;
        });
    }

    public void Dispose()
    {
        _config.Changed -= OnConfigChanged;
        _wake.Dispose();
    }
}
