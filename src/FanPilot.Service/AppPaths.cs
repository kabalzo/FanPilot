namespace FanPilot.Service;

/// <summary>How this process is actually listening (may differ from config until restart).</summary>
public sealed record ServiceInfo(int Port, bool Lan);

public sealed class AppPaths
{
    public AppPaths(string dataDir)
    {
        DataDir = Path.GetFullPath(dataDir);
        Directory.CreateDirectory(DataDir);
        Directory.CreateDirectory(LogDir);
    }

    public string DataDir { get; }
    public string ConfigFile => Path.Combine(DataDir, "config.json");
    public string DbFile => Path.Combine(DataDir, "history.db");
    public string LogDir => Path.Combine(DataDir, "logs");

    public static string DefaultDataDir =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData), "FanPilot");
}
