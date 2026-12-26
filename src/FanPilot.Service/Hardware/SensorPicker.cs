using System.Globalization;

namespace FanPilot.Service.Hardware;

/// <summary>Heuristics that choose sensible default sensors so the app is useful with zero setup.</summary>
public static class SensorPicker
{
    private static bool IsCpu(SensorInfo s) => s.HardwareType == "Cpu";
    private static bool IsGpu(SensorInfo s) => s.HardwareType.StartsWith("Gpu", StringComparison.Ordinal);

    private static string? FirstByName(IEnumerable<SensorInfo> candidates, params string[] names)
    {
        var list = candidates.ToList();
        foreach (var n in names)
        {
            var hit = list.FirstOrDefault(s => s.Name.Equals(n, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Id;
        }
        foreach (var n in names)
        {
            var hit = list.FirstOrDefault(s => s.Name.Contains(n, StringComparison.OrdinalIgnoreCase));
            if (hit != null) return hit.Id;
        }
        return list.FirstOrDefault()?.Id;
    }

    public static string? CpuTemp(IReadOnlyList<SensorInfo> all) =>
        FirstByName(all.Where(s => IsCpu(s) && s.Type == "Temperature"),
            "Core (Tctl/Tdie)", "CPU Package", "Package", "Tctl", "Tdie", "Core Max", "Core Average");

    /// <summary>The same for every processor: a server board can have two. The one of <see cref="CpuTemp"/> comes first.</summary>
    public static List<string> CpuTemps(IReadOnlyList<SensorInfo> all)
    {
        var first = CpuTemp(all);
        return all.Where(IsCpu).GroupBy(s => s.HardwareId).Select(g => CpuTemp(g.ToList())).OfType<string>().OrderBy(id => id == first ? 0 : 1).ToList();
    }

    public static string? GpuTemp(IReadOnlyList<SensorInfo> all) =>
        FirstByName(PreferDiscrete(all).Where(s => IsGpu(s) && s.Type == "Temperature"), "GPU Core", "GPU Hot Spot", "Core");

    public static string? GpuHotSpot(IReadOnlyList<SensorInfo> all) =>
        PreferDiscrete(all).FirstOrDefault(s => IsGpu(s) && s.Type == "Temperature" && s.Name.Contains("Hot Spot", StringComparison.OrdinalIgnoreCase))?.Id;

    public static string? CpuLoad(IReadOnlyList<SensorInfo> all) =>
        FirstByName(all.Where(s => IsCpu(s) && s.Type == "Load"), "CPU Total");

    public static string? GpuLoad(IReadOnlyList<SensorInfo> all) =>
        FirstByName(PreferDiscrete(all).Where(s => IsGpu(s) && s.Type == "Load"), "GPU Core", "D3D 3D");

    public static string? CpuPower(IReadOnlyList<SensorInfo> all) =>
        FirstByName(all.Where(s => IsCpu(s) && s.Type == "Power"), "Package", "CPU Package");

    public static string? GpuPower(IReadOnlyList<SensorInfo> all) =>
        FirstByName(PreferDiscrete(all).Where(s => s.Type == "Power"), "GPU Package", "GPU Power", "Package");

    /// <summary>
    /// Graphics cards first, graphics built into the processor last. Only a card has fans of its own; without any (some laptops) an NVIDIA
    /// one is always a card, and an Intel one hardly ever.
    /// </summary>
    private static IEnumerable<SensorInfo> PreferDiscrete(IReadOnlyList<SensorInfo> all)
    {
        var withFans = all.Where(s => IsGpu(s) && s.Type is "Fan" or "Control").Select(s => s.HardwareId).ToHashSet();
        return all.Where(IsGpu).OrderBy(s => withFans.Contains(s.HardwareId) ? 0 : s.HardwareType switch { "GpuNvidia" => 1, "GpuAmd" => 2, _ => 3 });
    }

    private static IEnumerable<SensorInfo> TotalMemory(IReadOnlyList<SensorInfo> all) =>
        all.Where(s => s.HardwareType == "Memory" && s.HardwareId == "/ram");

    public static string? MemLoad(IReadOnlyList<SensorInfo> all) => FirstByName(TotalMemory(all).Where(s => s.Type == "Load"), "Memory");
    public static string? MemUsed(IReadOnlyList<SensorInfo> all) => TotalMemory(all).FirstOrDefault(s => s.Type == "Data" && s.Name.Contains("Used", StringComparison.OrdinalIgnoreCase))?.Id;
    public static string? MemAvailable(IReadOnlyList<SensorInfo> all) => TotalMemory(all).FirstOrDefault(s => s.Type == "Data" && s.Name.Contains("Available", StringComparison.OrdinalIgnoreCase))?.Id;

    public static List<string> Fans(IReadOnlyList<SensorInfo> all, float?[] values, int max) =>
        all.Select((s, i) => (s, v: i < values.Length ? values[i] : null))
           .Where(x => x.s.Type == "Fan" && x.v is > 0)
           .Take(max).Select(x => x.s.Id).ToList();

    public static List<string> OtherTemps(IReadOnlyList<SensorInfo> all, float?[] values, int max)
    {
        var picks = new List<string>();
        // Motherboard / SuperIO: first couple of plausible readings
        picks.AddRange(all.Select((s, i) => (s, v: values.ElementAtOrDefault(i)))
            .Where(x => x.s.Type == "Temperature" && x.s.HardwareType is "SuperIO" or "Motherboard" or "EmbeddedController"
                        && x.v is > 5 and < 110)
            .OrderBy(x => x.s.Name.Contains("System", StringComparison.OrdinalIgnoreCase) || x.s.Name.Contains("Motherboard", StringComparison.OrdinalIgnoreCase) ? 0 : 1)
            .DistinctBy(x => x.s.Name).Take(2).Select(x => x.s.Id));
        // First drive (NVMe usually)
        var drive = all.FirstOrDefault(s => s.Type == "Temperature" && s.HardwareType == "Storage");
        if (drive != null) picks.Add(drive.Id);
        // Memory modules
        var mem = all.FirstOrDefault(s => s.Type == "Temperature" && s.HardwareType == "Memory");
        if (mem != null) picks.Add(mem.Id);
        return picks.Take(max).ToList();
    }

    public static List<string> DefaultTray(IReadOnlyList<SensorInfo> all, float?[] values)
    {
        var ids = new List<string?>
        {
            CpuTemp(all), GpuTemp(all), GpuHotSpot(all),
        };
        ids.AddRange(OtherTemps(all, values, 2));
        ids.AddRange(Fans(all, values, 6));
        ids.Add(CpuLoad(all));
        ids.Add(GpuLoad(all));
        ids.Add(CpuPower(all));
        ids.Add(GpuPower(all));
        return ids.Where(id => id != null).Select(id => id!).Distinct().ToList();
    }

    public static List<string> DefaultDashboard(IReadOnlyList<SensorInfo> all, float?[] values)
    {
        var ids = new List<string?> { CpuTemp(all), GpuTemp(all), GpuHotSpot(all) };
        ids.AddRange(OtherTemps(all, values, 4));
        return ids.Where(id => id != null).Select(id => id!).Distinct().ToList();
    }
}

public static class Fmt
{
    private static readonly CultureInfo Inv = CultureInfo.InvariantCulture;

    public static double ToUnit(double celsius, string unit) => unit == "F" ? celsius * 9 / 5 + 32 : celsius;

    public static string Value(SensorInfo s, float? value, string tempUnit)
    {
        if (value is not float v) return "—";
        switch (s.Type)
        {
            case "Temperature":
                return ToUnit(v, tempUnit).ToString("0", Inv) + (tempUnit == "F" ? " °F" : " °C");
            case "Fan":
                return v.ToString("#,0", Inv) + " RPM";
            case "Load":
            case "Control":
            case "Level":
            case "Humidity":
                return v.ToString("0", Inv) + " %";
            case "Power":
                return v.ToString(v < 10 ? "0.0" : "0", Inv) + " W";
            case "Clock":
                return v >= 1000 ? (v / 1000).ToString("0.00", Inv) + " GHz" : v.ToString("0", Inv) + " MHz";
            case "Voltage":
                return v.ToString("0.000", Inv) + " V";
            case "Throughput":
                return Bytes(v) + "/s";
            case "Data":
                return v.ToString("0.0", Inv) + " GB";
            case "SmallData":
                return v >= 1024 ? (v / 1024).ToString("0.0", Inv) + " GB" : v.ToString("0", Inv) + " MB";
            default:
                return v.ToString("0.##", Inv) + (string.IsNullOrEmpty(s.Unit) ? "" : " " + s.Unit);
        }
    }

    public static string Bytes(double b)
    {
        string[] u = ["B", "KB", "MB", "GB", "TB"];
        int i = 0;
        while (b >= 1024 && i < u.Length - 1) { b /= 1024; i++; }
        return b.ToString(i == 0 ? "0" : "0.0", Inv) + " " + u[i];
    }
}
