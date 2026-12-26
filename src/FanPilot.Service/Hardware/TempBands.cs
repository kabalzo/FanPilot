using System.Collections.Concurrent;
using System.Text.RegularExpressions;
using FanPilot.Service.Config;

namespace FanPilot.Service.Hardware;

/// <summary>
/// Temperature colour bands: cool (blue), moderate (amber) and hot (red), per kind of component.
/// <see cref="All"/> holds the defaults; the user can change any band in Settings
/// (<see cref="AppConfig.TempRanges"/>). The web UI gets the defaults and each sensor's band through
/// /api/meta and applies the user's ranges from the config; the tray gets the computed level in
/// /api/summary. So every view uses the same numbers.
/// </summary>
public static partial class TempBands
{
    /// <summary>Moderate starts at <paramref name="Moderate"/> °C and hot at <paramref name="Hot"/> °C.</summary>
    public sealed record Band(string Key, string Name, double Moderate, double Hot);

    /// <summary>How far (°C) a reading must fall below a threshold before the colour steps down.</summary>
    public const double Hysteresis = 2;

    // Widely used guidance for desktop parts; "hot" sits below each part's own throttle or
    // shutdown limit so red is a warning, not an emergency.
    //   CPU: Intel/AMD throttle at 90–105 °C (Tjmax); sustained 80 °C+ is hot.
    //   GPU core: NVIDIA/AMD slow down around 83–93 °C; gaming loads usually sit at 65–80 °C.
    //   GPU hot spot / junction runs 10–20 °C above the core (AMD's limit is 110 °C).
    //   GDDR6X memory junction throttles near 105–110 °C.
    //   VRM MOSFETs are rated 125–150 °C; 90 °C+ under load means poor airflow over them.
    //   NVMe/SATA drives are specified for 0–70 °C and throttle at 70–80 °C.
    //   DDR4/DDR5 modules are specified to 85 °C, but stability with tight timings drops above 70 °C.
    //   AIO/custom-loop coolant is normally 25–40 °C; 45 °C+ means the radiator is saturated.
    //   Li-ion batteries age fastest above 45 °C.
    public static readonly Band[] All =
    [
        new("cpu", "CPU", 60, 80),
        new("gpu", "GPU core", 60, 80),
        new("gpuHotspot", "GPU hot spot", 70, 90),
        new("gpuMemory", "GPU memory", 70, 95),
        new("vrm", "VRM / MOSFETs", 60, 90),
        new("chipset", "Chipset", 60, 80),
        new("drive", "SSDs and drives", 50, 70),
        new("memory", "Memory (RAM)", 50, 70),
        new("coolant", "Liquid coolant", 35, 45),
        new("battery", "Battery", 35, 45),
        new("system", "Motherboard and other", 45, 60),
    ];

    private static readonly Dictionary<string, Band> ByKey = All.ToDictionary(b => b.Key);
    private static readonly ConcurrentDictionary<string, int> Last = new();

    public const double MinC = -20, MaxC = 150;

    /// <summary>A band with the user's own range applied, if they set one.</summary>
    public static Band Effective(Band band, AppConfig cfg) =>
        cfg.TempRanges.TryGetValue(band.Key, out var r) ? band with { Moderate = r.Moderate, Hot = r.Hot } : band;

    /// <summary>Rejects ranges the Settings page should never send (shown to the user as the error).</summary>
    public static void Validate(Dictionary<string, TempRange> ranges)
    {
        foreach (var (key, r) in ranges)
        {
            if (!ByKey.TryGetValue(key, out var b)) throw new InvalidOperationException($"Unknown temperature band '{key}'.");
            if (r == null || !double.IsFinite(r.Moderate) || !double.IsFinite(r.Hot)) throw new InvalidOperationException($"{b.Name}: enter two temperatures.");
            if (r.Moderate < MinC || r.Hot > MaxC) throw new InvalidOperationException($"{b.Name}: use temperatures between {MinC} and {MaxC} °C.");
            if (r.Hot < r.Moderate + 1) throw new InvalidOperationException($"{b.Name}: hot must start at least 1 °C above moderate.");
        }
    }

    /// <summary>Repairs ranges from an older or hand-edited config; drops any that match the defaults.</summary>
    public static Dictionary<string, TempRange> Normalize(Dictionary<string, TempRange>? ranges)
    {
        var result = new Dictionary<string, TempRange>();
        foreach (var (key, r) in ranges ?? [])
        {
            if (r == null || !double.IsFinite(r.Moderate) || !double.IsFinite(r.Hot) || !ByKey.TryGetValue(key, out var b)) continue;
            double m = Math.Round(Math.Clamp(r.Moderate, MinC, MaxC - 1), 1);
            double h = Math.Round(Math.Clamp(r.Hot, m + 1, MaxC), 1);
            if (m != b.Moderate || h != b.Hot) result[key] = new TempRange { Moderate = m, Hot = h };
        }
        return result;
    }

    /// <summary>The band for a temperature sensor, or null when colours don't apply to it.</summary>
    public static Band? For(SensorInfo s)
    {
        if (s.Type != "Temperature") return null;
        string n = s.Name, t = s.HardwareType;
        // Not readings: fixed limits and settings (a drive's "Critical Temperature", a DIMM's
        // "Thermal Sensor High Limit"), and Intel's "Distance to TjMax", which falls as the CPU heats up.
        if (NotAReading().IsMatch(n)) return null;
        if (Coolant().IsMatch(n)) return ByKey["coolant"];
        if (Vrm().IsMatch(n)) return ByKey["vrm"];
        if (t.StartsWith("Gpu", StringComparison.Ordinal))
            return ByKey[GpuMemory().IsMatch(n) ? "gpuMemory" : HotSpot().IsMatch(n) ? "gpuHotspot" : "gpu"];
        if (t == "Cpu") return ByKey["cpu"];
        if (t == "Storage") return ByKey["drive"];
        if (t == "Memory" || n.Contains("DIMM", StringComparison.OrdinalIgnoreCase)) return ByKey["memory"];
        if (t == "Battery") return ByKey["battery"];
        if (Chipset().IsMatch(n)) return ByKey["chipset"];
        // Motherboard sensors such as "CPU Core" or "CPU Package" read the processor itself. A board
        // sensor called just "CPU" is the socket thermistor (shown as "CPU socket"), which reads well
        // below the die, so it stays with the motherboard sensors.
        if (CpuOnBoard().IsMatch(n)) return ByKey["cpu"];
        return ByKey["system"];
    }

    /// <summary>
    /// 0 cool, 1 moderate, 2 hot, using <paramref name="band"/> as given (pass it through
    /// <see cref="Effective"/> first). An "above" alert rule on the sensor can only make hot start sooner;
    /// when it does, moderate starts at most 5 °C before it.
    /// With <paramref name="sticky"/>, the level steps down only <see cref="Hysteresis"/> °C below the
    /// threshold, so a reading that hovers at a boundary doesn't flicker between colours.
    /// </summary>
    public static int Level(Band band, string sensorId, double celsius, double? alertAbove, bool sticky = true)
    {
        double hot = alertAbove is double a ? Math.Min(band.Hot, a) : band.Hot;
        double moderate = hot < band.Hot ? Math.Min(band.Moderate, hot - 5) : band.Moderate;
        int level = celsius >= hot ? 2 : celsius >= moderate ? 1 : 0;
        if (!sticky) return level;
        if (Last.TryGetValue(sensorId, out int prev) && prev > level && celsius > (prev == 2 ? hot : moderate) - Hysteresis)
            level = prev;
        Last[sensorId] = level;
        return level;
    }

    [GeneratedRegex(@"limit|resolution|threshold|distance to|^(warning|critical) temperature", RegexOptions.IgnoreCase)] private static partial Regex NotAReading();
    [GeneratedRegex(@"liquid|coolant|water", RegexOptions.IgnoreCase)] private static partial Regex Coolant();
    [GeneratedRegex(@"\bvrm?\b|\bmos(fet)?\b", RegexOptions.IgnoreCase)] private static partial Regex Vrm();
    [GeneratedRegex(@"memory|\bmem\b", RegexOptions.IgnoreCase)] private static partial Regex GpuMemory();
    [GeneratedRegex(@"hot ?spot|junction", RegexOptions.IgnoreCase)] private static partial Regex HotSpot();
    [GeneratedRegex(@"chipset|\bpch\b", RegexOptions.IgnoreCase)] private static partial Regex Chipset();
    [GeneratedRegex(@"^cpu\s*(core|package|die|tctl|tdie|ccd)", RegexOptions.IgnoreCase)] private static partial Regex CpuOnBoard();
}
