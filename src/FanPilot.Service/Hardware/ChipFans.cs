using System.Reflection;
using LibreHardwareMonitor.Hardware;

namespace FanPilot.Service.Hardware;

/// <summary>
/// What the motherboard's fan chip did before FanPilot took over an output, and whether it is back to that.
///
/// LibreHardwareMonitor reads the chip's own settings when it first writes to an output and puts them back later, but
/// keeps them only in memory: after a crash the next process would read FanPilot's fixed speed as "the BIOS setting".
/// It also gives up silently when another program is using the chip for more than a few milliseconds. It exposes neither,
/// so this reads the private fields involved (all its chip classes name them alike). When a future version differs,
/// <see cref="For"/> or <see cref="Read"/> return null and callers fall back to something safe.
/// </summary>
internal sealed class ChipFans
{
    private const BindingFlags Private = BindingFlags.Instance | BindingFlags.NonPublic;

    private readonly object _chip;
    private readonly int _index;
    private readonly bool[] _taken;
    private readonly List<(string Name, Array Values)> _initial = new();
    // Some Gigabyte boards have a second controller that has to be off while software drives the fans.
    private readonly object? _second;
    private readonly FieldInfo? _secondInitial, _secondNow;
    private const string SecondKey = "secondController";

    private ChipFans(object chip, int index, bool[] taken)
    {
        _chip = chip;
        _index = index;
        _taken = taken;
        foreach (var f in chip.GetType().GetFields(Private).Where(f => f.Name.StartsWith("_initial", StringComparison.Ordinal)))
            if (f.GetValue(chip) is Array { Rank: 1 } a && a is byte[] or bool[] && index < a.Length) _initial.Add((f.Name, a));
        _second = chip.GetType().GetField("_gigabyteController", Private)?.GetValue(chip);
        _secondInitial = _second?.GetType().GetFields(Private)
            .FirstOrDefault(f => f.FieldType == typeof(bool?) && f.Name is "_initialState" or "_restoreEnabled");
        _secondNow = _second?.GetType().GetFields(Private).FirstOrDefault(f => f.FieldType == typeof(bool?) && f.Name is "_current" or "_enabled");
    }

    /// <summary>LibreHardwareMonitor offers a control for this pump's fan output, but doesn't send anything to it.</summary>
    public static bool NoEffect(IHardware hw) => hw.GetType().Name == "AquastreamXT";

    /// <summary>The speed (%) that LibreHardwareMonitor sets instead of an automatic mode, for USB devices without one. Null for all others.</summary>
    public static float? RestPercent(IControl ctl) => Device(ctl) switch
    {
        "KrakenV3" => ctl.Sensor.Index == 0 ? 60 : 40, // pump, fans
        "RazerFanController" => 50,
        "GridV3" => 40,
        "ArcticFanController" => 30,
        _ => null,
    };

    /// <summary>
    /// The library repeats a speed to these until the device reports exactly the same number, and that is a whole one. With a fraction it
    /// never ends, not even when the fan was given back.
    /// </summary>
    public static bool WholePercent(IControl ctl) => Device(ctl) == "KrakenV3";

    private static string? Device(IControl ctl) => ctl.Sensor?.Hardware?.GetType().Name;

    /// <summary>
    /// Whether FanPilot only reads the fans of this chip. It drives a motherboard's fans only when it can hand them back to the BIOS
    /// and check that. LibreHardwareMonitor 0.9.6 can't do it for the NCT668x (many MSI boards), where they would stay at a fixed speed
    /// although it reports success, nor for the Winbond chips of older boards, whose settings it never saves.
    /// </summary>
    public static bool ReadOnly(IHardware hw)
    {
        if (hw.HardwareType != HardwareType.SuperIO) return false;
        try
        {
            if (hw.GetType().GetField("_superIO", Private)?.GetValue(hw) is not { } chip) return true;
            // Server boards: the management controller goes back to its own regulation with a command (always the mode "Optimal", see README).
            if (chip.GetType().Name == "Ipmi") return false;
            var name = chip.GetType().GetProperty("Chip", BindingFlags.Instance | BindingFlags.Public | BindingFlags.NonPublic)?.GetValue(chip)?.ToString();
            return BrokenRestore(hw.Name) || BrokenRestore(name) || TakenOf(chip) is not { Length: > 0 } ||
                !chip.GetType().GetFields(Private).Any(f => f.Name.StartsWith("_initial", StringComparison.Ordinal) && f.GetValue(chip) is Array { Rank: 1, Length: > 0 } and (byte[] or bool[]));
        }
        catch { return true; }
    }

    private static bool BrokenRestore(string? name) => name != null && System.Text.RegularExpressions.Regex.IsMatch(name, "NCT668[367]");

    /// <summary>For each output whether LibreHardwareMonitor still has to put the chip's own settings back.</summary>
    private static bool[]? TakenOf(object chip) => chip.GetType().GetFields(Private)
        .FirstOrDefault(f => f.Name.StartsWith("_restoreDefault", StringComparison.Ordinal) && f.FieldType == typeof(bool[]))?.GetValue(chip) as bool[];

    /// <summary>True when the output belongs to a motherboard chip, which doesn't recover by itself after a crash.</summary>
    public static bool IsChip(IControl control)
    {
        try { return control.Sensor?.Hardware?.HardwareType == HardwareType.SuperIO && !IsServerBoard(control); } catch { return false; }
    }

    /// <summary>
    /// The management controller of a server board (IPMI) takes its fans back when told so, like a graphics card. But
    /// LibreHardwareMonitor only tells it after it has written to a fan itself.
    /// </summary>
    public static bool IsServerBoard(IControl control) => IsServerBoard(control.Sensor?.Hardware);

    public static bool IsServerBoard(IHardware? hardware)
    {
        try { return hardware is { HardwareType: HardwareType.SuperIO } hw && hw.GetType().GetField("_superIO", Private)?.GetValue(hw)?.GetType().Name == "Ipmi"; }
        catch { return false; }
    }

    /// <summary>
    /// With every report LibreHardwareMonitor adds a server board's sensors to its list again, and then asks for each of them once more
    /// at every reading. It fills an empty list by itself.
    /// </summary>
    public static void ReportDone(IHardware hardware)
    {
        if (!IsServerBoard(hardware)) return;
        try
        {
            var board = hardware.GetType().GetField("_superIO", Private)?.GetValue(hardware);
            (board?.GetType().GetField("_sdrs", Private)?.GetValue(board) as System.Collections.IList)?.Clear();
        }
        catch { /* only slower */ }
    }

    public static ChipFans? For(IControl control)
    {
        try
        {
            if (!IsChip(control)) return null;
            var hw = control.Sensor.Hardware;
            var chip = hw.GetType().GetField("_superIO", Private)?.GetValue(hw);
            var taken = chip == null ? null : TakenOf(chip);
            int i = control.Sensor.Index;
            return chip != null && taken != null && i >= 0 && i < taken.Length ? new ChipFans(chip, i, taken) : null;
        }
        catch { return null; }
    }

    /// <summary>False once the chip has its own settings back.</summary>
    public bool Taken => _taken[_index];

    /// <summary>The chip's own settings for this output; null until FanPilot has written to it.</summary>
    public Dictionary<string, int>? Read()
    {
        if (!Taken || _initial.Count == 0) return null;
        var d = _initial.ToDictionary(x => x.Name, x => Convert.ToInt32(x.Values.GetValue(_index)));
        if (_second != null)
        {
            // Without this a later process would take "off" for the original state.
            if (_secondInitial?.GetValue(_second) is not bool on) return null;
            d[SecondKey] = on ? 1 : 0;
        }
        return d;
    }

    private const string ModeKey = "_initialFanOutputModeEnabled";
    private bool[]? OwnModes => _initial.FirstOrDefault(x => x.Name == ModeKey).Values as bool[];

    /// <summary>
    /// ITE chips can switch their first three outputs only fully on and off instead of regulating them, each with its own bit. When
    /// LibreHardwareMonitor 0.9.6 saves the original state, it looks at all bits at once. So an output in that mode would ignore FanPilot,
    /// and giving it back would leave it regulated, possibly at 0 %. This reads the right bit. Mode is null for all other outputs.
    /// Returns false while another program uses the chip.
    /// </summary>
    public bool ReadMode(out bool? mode)
    {
        mode = null;
        if (OwnModes == null) return true;
        try
        {
            var read = _chip.GetType().GetMethod("ReadByte", Private, [typeof(byte), typeof(bool).MakeByRefType()]);
            var mutexes = typeof(Computer).Assembly.GetType("LibreHardwareMonitor.Hardware.Mutexes");
            if (read == null || mutexes?.GetMethod("WaitIsaBus") is not { } wait || mutexes.GetMethod("ReleaseIsaBus") is not { } release) return true;
            if (wait.Invoke(null, [10]) is not true) return false;
            try { mode = read.Invoke(_chip, [(byte)0x13, null]) is byte b ? (b & (1 << _index)) != 0 : null; }
            finally { release.Invoke(null, null); }
        }
        catch { /* a future version: as it does it itself */ }
        return true;
    }

    /// <summary>Corrects what LibreHardwareMonitor saved, to what <see cref="ReadMode"/> read before the first write.</summary>
    public void CorrectMode(bool mode)
    {
        if (Taken && OwnModes is { } modes) modes[_index] = mode;
    }

    /// <summary>Makes <see cref="IControl.SetDefault"/> put these settings back, although an earlier process took the output.</summary>
    public bool Prepare(Dictionary<string, int> saved)
    {
        if (_initial.Count == 0 || !_initial.All(x => saved.TryGetValue(x.Name, out var v) && v is >= 0 and <= 255)) return false;
        if (_second != null)
        {
            if (_secondInitial == null || !saved.TryGetValue(SecondKey, out var on)) return false;
            _secondInitial.SetValue(_second, (bool?)(on != 0));
        }
        foreach (var (name, values) in _initial)
            values.SetValue(values is bool[] ? saved[name] != 0 : (object)(byte)saved[name], _index);
        _taken[_index] = true;
        return true;
    }

    /// <summary>
    /// The board may have switched its second controller on again (after sleep, say), but LibreHardwareMonitor remembers it as off and
    /// would never look. Makes it look before the next write. The original state it puts back later is kept.
    /// </summary>
    public void CheckSecondAgain() => _secondNow?.SetValue(_second, null);

    /// <summary>The board's own controller regulates all fans of this chip or none, so taking one fan switches it off for the others too.</summary>
    public bool SharesController => _second != null && _taken.Length > 1 && _secondInitial?.GetValue(_second) is true;

    /// <summary>
    /// The chip has its own settings back for this output and, after the last one, the second controller is as it was too:
    /// LibreHardwareMonitor doesn't say when switching that one on again failed.
    /// </summary>
    public bool HandedBack => !Taken && (_second == null || _taken.Any(t => t) || _secondInitial?.GetValue(_second) is not bool was || Equals(_secondNow?.GetValue(_second), was));

    /// <summary>Leaves the output as it is when the hardware is closed.</summary>
    public void Forget() => _taken[_index] = false;

    public override string ToString() => $"{_chip.GetType().Name} output {_index}";
}
