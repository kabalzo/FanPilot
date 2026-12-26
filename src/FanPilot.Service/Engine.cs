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
    public long Seq { get; set; }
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
    /// <summary>What is wrong right now and worth a notification. The tray app shows it when it starts: nobody saw the events before that.</summary>
    public IReadOnlyList<Problem> Problems { get; init; } = [];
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
    private readonly string?[] _folderProblems;

    public Engine(ConfigStore config, HistoryStore db, Journal events, LiveHub hub, AppPaths paths, IHostApplicationLifetime lifetime, ILogger<Engine> log)
    {
        _lifetime = lifetime;
        _config = config;
        _db = db;
        _events = events;
        _hub = hub;
        _log = log;
        _folderProblems = [paths.Problem, paths.ProgramProblem];
        _fans = new FanController(config, events, log, paths.TakenFansFile);
        _alerts = new AlertEngine(events);
        _toggles = Needed(config.Current);
        _config.Changed += OnConfigChanged;
    }

    public DateTimeOffset StartedAt { get; } = DateTimeOffset.UtcNow;
    public LiveState Live => Volatile.Read(ref _live);

    private bool _temperaturesNeeded;

    /// <summary>
    /// The hardware to read. The processor and graphics cards are always part of it once FanPilot controls a fan: the overheating
    /// protection depends on their temperatures. That stays so until the next start, so that changing modes doesn't reopen everything.
    /// </summary>
    private HardwareToggles Needed(AppConfig c)
    {
        var profile = c.Profiles.FirstOrDefault(p => p.Id == c.ActiveProfileId);
        _temperaturesNeeded |= c.ControlEnabled && (c.KeepCool || profile?.Controls.Any(x => x.Mode != "default") == true);
        var t = ConfigStore.Clone(c.Hardware);
        if (_temperaturesNeeded) t.Cpu = t.Gpu = true;
        return t;
    }

    private readonly object _toggleLock = new();

    private void OnConfigChanged(AppConfig _)
    {
        lock (_toggleLock)
        {
            var t = Needed(_config.Current); // not the argument: of two changes at the same time, the older can be reported last
            if (t.Cpu != _toggles.Cpu || t.Gpu != _toggles.Gpu || t.Motherboard != _toggles.Motherboard || t.Controller != _toggles.Controller ||
                t.Memory != _toggles.Memory || t.Storage != _toggles.Storage || t.Network != _toggles.Network || t.Psu != _toggles.Psu ||
                t.Battery != _toggles.Battery || t.PowerMonitor != _toggles.PowerMonitor || t.HideVirtualNetwork != _toggles.HideVirtualNetwork)
            {
                Volatile.Write(ref _toggles, t);
                _reopen = true;
            }
        }
        _wake.Set(); // apply fan changes immediately
        _hub.Publish(); // and tell the pages, also while this thread waits for a device
    }

    /// <summary>Runs <paramref name="f"/> on the engine thread (the only thread allowed to touch hardware).</summary>
    public Task<T> Invoke<T>(Func<HardwareMonitor, FanController, T> f)
    {
        if (_stop) return Task.FromException<T>(new OperationCanceledException("FanPilot is shutting down."));
        if (_commands.Count >= MaxQueued) return Task.FromException<T>(new TimeoutException("FanPilot is busy. Try again in a moment."));
        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _commands.Enqueue((hw =>
        {
            if (tcs.Task.IsCompleted) return; // nobody is waiting any more
            try { tcs.TrySetResult(f(hw, _fans)); }
            catch (Exception ex) { tcs.TrySetException(ex); }
        }, () => tcs.TrySetCanceled()));
        _wake.Set();
        return Wait();

        async Task<T> Wait()
        {
            if (await Task.WhenAny(tcs.Task, Task.Delay(TimeSpan.FromSeconds(30))) != tcs.Task && tcs.TrySetCanceled())
                throw new TimeoutException("FanPilot is busy reading the hardware. Try again in a moment.");
            return await tcs.Task;
        }
    }

    private const int MaxQueued = 32;

    public Task StartAsync(CancellationToken cancellationToken)
    {
        _thread = new Thread(Loop) { IsBackground = true, Name = "FanPilot.Engine", Priority = ThreadPriority.AboveNormal };
        _thread.Start();
        _watchdog = new Timer(_ => Watch(), null, WatchEvery, WatchEvery);
        // Hand fans back to the BIOS the moment shutdown begins, before the web server drains its connections.
        _lifetime.ApplicationStopping.Register(() => { _stop = true; _wake.Set(); });
        return Task.CompletedTask;
    }

    public Task StopAsync(CancellationToken cancellationToken)
    {
        _stop = true;
        _wake.Set();
        if (_thread != null && !_thread.Join(TimeSpan.FromSeconds(10)))
        {
            var (device, hung) = (_monitor?.Busy, _monitor?.BusyDevice);
            _log.LogWarning("Engine thread did not stop in time ({Device} doesn't answer)", device ?? "a device");
            // Nobody may start FanPilot again to look after them. Also with a time limit: this could hang as well.
            var release = new Thread(() =>
            {
                try { _fans.ReleaseAfterHang(_monitor, hung); }
                catch (Exception ex) { _log.LogError(ex, "Releasing fans failed"); }
            }) { IsBackground = true, Name = "FanPilot.Release" };
            release.Start();
            release.Join(TimeSpan.FromSeconds(2));
        }
        return Task.CompletedTask;
    }

    // ------------------------------------------------------------------ watchdog

    private static readonly TimeSpan WatchEvery = TimeSpan.FromSeconds(5);
    /// <summary>Checks without any progress before giving up: 45 s, or 3 minutes while hardware is being detected.</summary>
    private const int StuckAfter = 9, StuckAfterOpening = 36;
    /// <summary>Failed ticks in a row before the fans go to 100 %, and before the hardware is opened again.</summary>
    private const int FailSafeAfter = 5, ReopenAfter = 60;

    private Timer? _watchdog;
    private long _beat, _seenBeat;
    private int _stuck;
    private volatile bool _opening;
    private bool _wasOpening;

    /// <summary>
    /// A driver call that never returns would leave the fans at their last speed for good. Nothing can interrupt it, so end the
    /// process: the service manager starts it again, and the new one takes care of the fans (see FanController.Recover).
    /// Counts checks, not time, so waking from sleep doesn't look like being stuck.
    /// </summary>
    private void Watch()
    {
        if (_stop) return;
        // What opening the hardware took doesn't count for what comes after it.
        bool opening = _opening || _monitor?.Opening == true, opened = _wasOpening && !opening;
        _wasOpening = opening;
        long beat = Interlocked.Read(ref _beat);
        if (beat != _seenBeat || opened) { _seenBeat = beat; _stuck = 0; return; }
        if (++_stuck < (opening ? StuckAfterOpening : StuckAfter)) return;
        _stuck = int.MinValue / 2;
        var device = _monitor?.Busy;
        _log.LogCritical("The hardware has not answered for a while ({Device}); restarting FanPilot", device ?? "unknown device");
        _events.Add("critical", "service", device == null ? "The hardware stopped answering, so FanPilot restarts itself."
            : $"\"{device}\" stopped answering, so FanPilot restarts itself. If this keeps happening, turn that kind of device off under Settings → Hardware.");
        Thread.Sleep(1000); // let the log and the event reach the disk
        Process.GetCurrentProcess().Kill();
    }

    private volatile HardwareMonitor? _monitor;
    private long _seq;

    private void Publish(LiveState s)
    {
        s.Seq = ++_seq; // every state counts, also "detecting hardware" and errors
        Volatile.Write(ref _live, s);
        _hub.Publish();
    }

    private HardwareMonitor OpenHardware()
    {
        Publish(new LiveState { Status = "Detecting hardware…", Time = DateTimeOffset.UtcNow });
        var sw = Stopwatch.StartNew();
        var hw = new HardwareMonitor(Volatile.Read(ref _toggles), _log);
        _opening = true;
        _monitor = hw;
        try
        {
            hw.Open(fansReady: () =>
            {
                try { _fans.Recover(_config.Current, hw); }
                catch (Exception ex) { _log.LogError(ex, "Giving back the fans of the last run failed"); }
            });
        }
        catch { hw.Dispose(); throw; }
        finally { _opening = false; }
        _log.LogInformation("Hardware opened in {Ms} ms", sw.ElapsedMilliseconds);
        return hw;
    }

    private void Loop()
    {
        HardwareMonitor? hw = null;
        bool failed = false;
        try
        {
            hw = OpenHardware();
            _events.Add("info", "service", $"FanPilot started ({(Environment.IsPrivilegedProcess ? "full hardware access" : "limited: not running as administrator")}).");
            int slotVersion = -1, slotEpoch = -1;
            bool readOnlyReported = false;
            foreach (var folder in _folderProblems) if (folder != null) _events.Add("warning", "service", folder);
            if (_config.LoadProblem is { } problem) _events.Add("warning", "service", problem);
            int[] slots = [];
            double slotRetry = 0;
            var clock = Stopwatch.StartNew();
            double lastT = -1;
            int errors = 0;
            bool wasEnabled = _config.Current.ControlEnabled;

            while (!_stop)
            {
                double t0 = clock.Elapsed.TotalSeconds;
                Interlocked.Increment(ref _beat);
                if (_reopen)
                {
                    // Outside the try below: without hardware there is nothing to go on with.
                    _reopen = false;
                    _fans.ReleaseAll(hw);
                    hw.Dispose();
                    hw = null;
                    hw = OpenHardware();
                    _fans.HardwareReopened();
                    slotVersion = -1;
                }
                try
                {
                    // One per tick, so that no number of requests can keep the fans waiting.
                    if (_commands.TryDequeue(out var cmd)) cmd.Run(hw);

                    var cfg = _config.Current;
                    if (wasEnabled != cfg.ControlEnabled)
                    {
                        _events.Add("info", "control", cfg.ControlEnabled ? "Fan control resumed." : "Fan control paused — all fans returned to BIOS control.");
                        wasEnabled = cfg.ControlEnabled;
                    }

                    hw.Update(out var values, out var min, out var max);
                    while (hw.NextProblem() is { } device) _events.Add("warning", "service", device);
                    if (!_config.Current.DefaultsInitialized)
                    {
                        EnsureDefaults(hw);
                        cfg = _config.Current;
                    }

                    if (!readOnlyReported && hw.Nodes.FirstOrDefault(n => n.ReadOnlyFans) is { } chip)
                    {
                        readOnlyReported = true;
                        _events.Add("warning", "fan", $"FanPilot doesn't control the fans of this mainboard's {chip.Name} chip, because it can't reliably give them back to the BIOS. " +
                            "If a fan seems stuck at one speed, shut the PC down and switch off its power for a few seconds.");
                    }

                    var now = DateTimeOffset.UtcNow;
                    double dt = lastT < 0 ? cfg.PollIntervalMs / 1000.0 : Math.Clamp(t0 - lastT, 0.02, 10);
                    lastT = t0;

                    var controls = _fans.Tick(cfg, hw, values, dt, now);
                    var alerts = _alerts.Evaluate(cfg, hw, values, now);
                    if ((hw.Version != slotVersion || _db.Epoch != slotEpoch) && t0 >= slotRetry)
                    {
                        // History is a nice-to-have: whatever goes wrong with it, the fans come first.
                        try { slotEpoch = _db.Epoch; slots = _db.MapSlots(hw.Sensors); slotVersion = hw.Version; }
                        catch (Exception ex) { slotRetry = t0 + 60; _log.LogWarning(ex, "History can't be recorded for now"); }
                    }
                    if (hw.Version == slotVersion) _db.OnTick(now, values, slots, slotEpoch, cfg);

                    Publish(new LiveState
                    {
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
                        Problems = [.. _fans.Problems(controls), .. alerts.Where(a => a.Notify).Select(a => new Problem(a.Level, "alert", a.Message))],
                        BoostUntil = _fans.BoostUntil,
                        Job = _fans.Job,
                        TickMs = Math.Round((clock.Elapsed.TotalSeconds - t0) * 1000, 1),
                    });
                    if (errors >= FailSafeAfter) _events.Add("info", "service", "Fan control works again.");
                    errors = 0;
                }
                catch (Exception ex)
                {
                    errors++;
                    if (errors <= 5 || errors % 600 == 0) _log.LogError(ex, "Engine tick failed ({Count} in a row)", errors);
                    if (errors == FailSafeAfter)
                    {
                        _events.Add("critical", "service", $"Fan control keeps failing ({ex.Message}). The fans FanPilot controls run at 100% until it works again.");
                    }
                    if (errors >= FailSafeAfter && !_live.Status.StartsWith("Error", StringComparison.Ordinal))
                        Publish(new LiveState { Status = "Error: " + ex.Message, Time = DateTimeOffset.UtcNow });
                    if (errors >= FailSafeAfter && errors % 5 == 0) _fans.FullSpeed(hw);
                    if (errors == ReopenAfter || errors % 600 == 0)
                    {
                        _reopen = true;
                        if (errors == ReopenAfter) _events.Add("critical", "service", "Fan control still fails, so FanPilot opens the hardware again. The fans are back on BIOS control until it works.");
                    }
                }
                if (!_commands.IsEmpty) _wake.Set();

                var cfgNow = _config.Current;
                double elapsedMs = (clock.Elapsed.TotalSeconds - t0) * 1000;
                int waitMs = (int)Math.Max(15, cfgNow.PollIntervalMs - elapsedMs);
                _wake.WaitOne(waitMs);
            }
        }
        catch (Exception ex)
        {
            failed = true;
            _log.LogCritical(ex, "Hardware engine failed");
            Publish(new LiveState { Status = "Error: " + ex.Message, Time = DateTimeOffset.UtcNow });
        }
        finally
        {
            // Fail any command still queued so callers do not wait for their timeout.
            while (_commands.TryDequeue(out var cmd)) cmd.Cancel();
            var stopped = "FanPilot stopped.";
            try
            {
                if (_fans.ReleaseAll(hw) is not { Count: > 0 } kept) stopped = "FanPilot stopped; the BIOS controls the fans.";
                else
                    _events.Add("warning", "fan", $"{string.Join(", ", kept.Select(id => FanController.DisplayName(_config.Current, hw!, id)))} didn't go back to BIOS control and may stay at the last speed until you restart the PC.");
            }
            catch (Exception ex) { _log.LogError(ex, "Releasing fans failed"); }
            _events.Add(failed ? "critical" : "info", "service", failed ? "Fan control failed; FanPilot restarts itself." : stopped);
            hw?.Dispose();
        }
        if (!failed || _stop) return;
        // Without fan control there is no point in staying up: end, so that the service manager starts FanPilot again.
        for (int i = 0; i < 100 && !_stop; i++) { Interlocked.Increment(ref _beat); Thread.Sleep(100); }
        Environment.ExitCode = 4;
        _lifetime.StopApplication();
    }

    /// <summary>First run: starter curves and sensible alert rules based on the detected hardware.</summary>
    private void EnsureDefaults(HardwareMonitor hw)
    {
        if (_config.Current.DefaultsInitialized) return;
        var cpus = SensorPicker.CpuTemps(hw.Sensors);
        var gpu = SensorPicker.GpuTemp(hw.Sensors);
        static List<CurvePoint> Pts(params (double t, double p)[] x) => x.Select(v => new CurvePoint { T = v.t, P = v.p }).ToList();
        _config.Mutate(c =>
        {
            if (c.Alerts.Count == 0)
            {
                foreach (var cpu in cpus) c.Alerts.Add(new AlertRule { Name = cpu == cpus[0] ? "CPU running hot" : $"CPU {cpus.IndexOf(cpu) + 1} running hot", SensorId = cpu, Threshold = 90, DurationSec = 10 });
                if (gpu != null) c.Alerts.Add(new AlertRule { Name = "GPU running hot", SensorId = gpu, Threshold = 85, DurationSec = 10 });
            }
            var p = c.Profiles.First(x => x.Id == c.ActiveProfileId);
            if (p.Curves.Count == 0)
            {
                if (cpus.Count > 0)
                    p.Curves.Add(new CurveDef { Id = "cpu", Name = "CPU · Balanced", Type = "graph", Sensors = [.. cpus], Points = Pts((30, 25), (50, 35), (65, 55), (75, 75), (85, 100)) });
                if (gpu != null)
                    p.Curves.Add(new CurveDef { Id = "gpu", Name = "GPU · Balanced", Type = "graph", Sensors = [gpu], Points = Pts((40, 30), (60, 45), (70, 65), (80, 85), (87, 100)) });
                if (cpus.Count > 0 && gpu != null)
                    p.Curves.Add(new CurveDef { Id = "case", Name = "Case · hottest of CPU/GPU", Type = "mix", CurveIds = ["cpu", "gpu"], MixFunc = "max" });
            }
            c.DefaultsInitialized = true;
        });
    }

    public void Dispose()
    {
        _config.Changed -= OnConfigChanged;
        _watchdog?.Dispose();
        _wake.Dispose();
    }
}
