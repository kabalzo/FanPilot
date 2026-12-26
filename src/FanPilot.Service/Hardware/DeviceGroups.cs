using System.Reflection;
using FanPilot.Service.Config;
using LibreHardwareMonitor.Hardware;

namespace FanPilot.Service.Hardware;

/// <summary>
/// The library's devices, opened group by group: the mainboard with its fans first, and so that a device which can't be opened costs
/// only its own group. Groups on USB are opened again when one of their devices stops answering, because the library keeps using the
/// connection it made at the start. NOT thread-safe, like <see cref="HardwareMonitor"/>.
/// </summary>
internal sealed class DeviceGroups
{
    private sealed record Group(string Name, bool Wanted, Action<bool> Switch, string Field, bool Fans = false)
    {
        public int Tries;
        public bool GaveUp;
        public long RetryAt = -1, OpenedAt, FailedAt = -1;
        public readonly HashSet<string> Missing = new();
    }

    /// <summary>Seconds before each new attempt. Then it stops: opening a group interrupts its other devices for a moment.</summary>
    private static readonly int[] Waits = [30, 60, 120, 240, 480, 900];
    private const long QuietMs = 20 * 60_000;

    /// <summary>
    /// When FanPilot takes a fan, the library first sets its remembered speed and then the new one. That would be 0 % to begin with, and stay so
    /// for seconds if the fan chip is busy at the second write.
    /// </summary>
    private sealed class StartSpeed : ISettings
    {
        public bool Contains(string name) => false;
        public string GetValue(string name, string value) => name.EndsWith("/control/value", StringComparison.Ordinal) ? "70" : value;
        public void SetValue(string name, string value) { }
        public void Remove(string name) { }
    }

    private readonly Computer _computer = new(new StartSpeed());
    private readonly ILogger _log;
    private readonly bool _board;
    private readonly Group[] _groups;
    private readonly Group _controllers, _psu;

    public IEnumerable<IHardware> Hardware => _computer.Hardware;
    /// <summary>What the user should know about devices that can't be opened.</summary>
    public Queue<string> Problems { get; } = new();

    public DeviceGroups(HardwareToggles t, ILogger log, Action changed)
    {
        _log = log;
        _board = t.Motherboard;
        _controllers = new("Fan controllers & AIO coolers", t.Controller, on => _computer.IsControllerEnabled = on, "_controllerEnabled", Fans: true);
        _psu = new("Power supplies", t.Psu, on => _computer.IsPsuEnabled = on, "_psuEnabled");
        // The library's own order. Intel graphics need the processor to be open.
        _groups =
        [
            new("Processor", t.Cpu, on => _computer.IsCpuEnabled = on, "_cpuEnabled"),
            new("Memory", t.Memory, on => _computer.IsMemoryEnabled = on, "_memoryEnabled"),
            new("Graphics cards", t.Gpu, on => _computer.IsGpuEnabled = on, "_gpuEnabled", Fans: true),
            new("Power monitors", t.PowerMonitor, on => _computer.IsPowerMonitorEnabled = on, "_powerMonitorEnabled", Fans: true),
            _controllers,
            new("Drives", t.Storage, on => _computer.IsStorageEnabled = on, "_storageEnabled"),
            new("Network", t.Network, on => _computer.IsNetworkEnabled = on, "_networkEnabled"),
            _psu,
            new("Batteries", t.Battery, on => _computer.IsBatteryEnabled = on, "_batteryEnabled"),
        ];
        _computer.HardwareAdded += _ => changed();
        _computer.HardwareRemoved += _ => changed();
    }

    // The library looks for the fan chip only if it gets the chips' bus within 100 ms, and otherwise goes on without any mainboard fans.
    // So FanPilot takes the bus first (it can be taken again by the same thread), and looks again later when that was impossible.
    private const string Bus = "Global\\Access_ISABUS.HTP.Method";
    private long _boardAt = -1;
    private int _boardErrors;
    private bool _boardReported;

    public void OpenBoard()
    {
        _computer.Open(); // nothing is switched on yet; this makes the lock
        if (_board) TryBoard(5000);
    }

    private void TryBoard(int waitMs)
    {
        _boardAt = -1;
        Mutex? bus = null;
        bool held = false;
        try
        {
            if (Mutex.TryOpenExisting(Bus, out bus)) held = bus.WaitOne(waitMs);
        }
        catch (AbandonedMutexException) { held = true; }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException) { _log.LogDebug(ex, "The lock for the mainboard's chips can't be used"); }
        try
        {
            _computer.IsMotherboardEnabled = false;
            _computer.IsMotherboardEnabled = true;
            if (held || bus == null || Hardware.Any(b => b.SubHardware.Any(s => s.HardwareType == HardwareType.SuperIO))) return;
            _boardAt = Processes.Native.AwakeMs + 10_000;
            BoardProblem("The mainboard's fan chip is being used by another program, so FanPilot can't see the mainboard's fans yet. It keeps trying. Close other fan or monitoring tools.");
        }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "The mainboard can't be opened");
            if (_boardErrors < Waits.Length) _boardAt = Processes.Native.AwakeMs + Waits[_boardErrors++] * 1000L;
            BoardProblem($"The mainboard can't be opened ({ex.Message}), so its fans and sensors are missing. FanPilot goes on without them and tries again.");
        }
        finally
        {
            // An error can leave the library's own hold on it behind.
            try { while (held) bus!.ReleaseMutex(); }
            catch (ApplicationException) { /* that was the last one */ }
            bus?.Dispose();
        }
    }

    private void BoardProblem(string text)
    {
        if (!_boardReported) Problems.Enqueue(text);
        _boardReported = true;
    }

    /// <param name="fansReady">Runs when a group whose devices can have fan outputs was opened.</param>
    public void OpenRest(Action<string> opening, Action? fansReady = null)
    {
        foreach (var g in _groups.Where(g => g.Wanted))
        {
            opening(g.Name);
            if (!Open(g)) Schedule(g, Processes.Native.AwakeMs);
            else if (g.Fans) fansReady?.Invoke();
        }
    }

    private bool Open(Group g)
    {
        g.OpenedAt = Processes.Native.AwakeMs;
        try { g.Switch(true); return true; }
        catch (Exception ex)
        {
            _log.LogWarning(ex, "{Group} can't be opened", g.Name);
            if (g.Tries == 0) Problems.Enqueue($"{g.Name} can't be opened ({ex.Message}). FanPilot goes on without them and tries again.");
            // The library only closes a group that it believes is on, but it keeps what it had opened before the error.
            typeof(Computer).GetField(g.Field, BindingFlags.NonPublic | BindingFlags.Instance)?.SetValue(_computer, true);
            Close(g);
            return false;
        }
    }

    private void Close(Group g)
    {
        // An error ends it halfway; what is closed already isn't closed again.
        for (int i = 0; i < 10; i++)
        {
            try { g.Switch(false); return; }
            catch (Exception ex) { _log.LogDebug(ex, "Closing {Group}", g.Name); }
        }
    }

    /// <summary>A device doesn't answer any more. Called again and again while that is so.</summary>
    public void Failing(IHardware hw, long now)
    {
        var g = hw.HardwareType switch { HardwareType.Cooler => _controllers, HardwareType.Psu => _psu, _ => null };
        if (g == null) return;
        if (g.RetryAt < 0 && now - g.OpenedAt > QuietMs && (g.FailedAt < 0 || now - g.FailedAt > QuietMs)) { g.Tries = 0; g.GaveUp = false; }
        g.FailedAt = now;
        g.Missing.Add(hw.Identifier.ToString());
        Schedule(g, now);
        if (g.RetryAt < 0) GiveUp(g);
    }

    private void GiveUp(Group g)
    {
        if (!g.GaveUp) Problems.Enqueue($"{g.Name}: a device still doesn't answer. When it is connected again, restart the service under Settings.");
        g.GaveUp = true;
    }

    private static void Schedule(Group g, long now)
    {
        if (g.RetryAt < 0 && g.Tries < Waits.Length) g.RetryAt = now + Waits[g.Tries] * 1000L;
    }

    private long _lastRead;

    /// <summary>Opens a group again when it is time to. Called before each reading of the devices.</summary>
    public void Retry(long now, Action<string> opening)
    {
        long read = _lastRead;
        _lastRead = now;
        if (_boardAt >= 0 && now >= _boardAt) { opening("Mainboard"); TryBoard(100); }
        foreach (var g in _groups)
        {
            if (g.RetryAt < 0 || now < g.RetryAt) continue;
            g.RetryAt = -1;
            bool AllThere() => g.Missing.All(id => _computer.Hardware.Any(h => h.Identifier.ToString() == id));
            if (g.Missing.Count > 0 && now - g.FailedAt > 5000 && g.FailedAt < read && AllThere()) { g.Missing.Clear(); continue; } // it answers again
            opening(g.Name);
            g.Tries++;
            _log.LogInformation("Opening {Group} again (attempt {Count})", g.Name, g.Tries);
            Close(g);
            bool open = Open(g);
            if (open && AllThere()) { g.Missing.Clear(); continue; }
            if (g.Tries < Waits.Length) Schedule(g, now);
            else GiveUp(g);
        }
    }

    public string GetReport()
    {
        try { return _computer.GetReport(); }
        finally { foreach (var hw in _computer.Hardware.SelectMany(h => h.SubHardware)) ChipFans.ReportDone(hw); }
    }

    public void Close() => _computer.Close();
}
