using System.Text.Json;
using System.Text.Json.Serialization;
using Microsoft.Win32;

namespace FanPilot.Tray;

/// <summary>Per-user window state, stored in %LOCALAPPDATA%\FanPilot\tray.json.</summary>
internal sealed class AppSettings
{
    public int X { get; set; }
    public int Y { get; set; }
    public int Width { get; set; }
    public int Height { get; set; }
    public bool Maximized { get; set; }
    public string? Page { get; set; }

    public static string Dir => Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "FanPilot");
    private static string FilePath => Path.Combine(Dir, "tray.json");
    private static readonly JsonSerializerOptions Opts = new(JsonSerializerDefaults.Web) { WriteIndented = true };

    [JsonIgnore]
    public Rectangle? Bounds => Width > 0 && Height > 0 ? new Rectangle(X, Y, Width, Height) : null;

    public static AppSettings Load()
    {
        try
        {
            if (File.Exists(FilePath)) return JsonSerializer.Deserialize<AppSettings>(File.ReadAllText(FilePath), Opts) ?? new();
        }
        catch { /* corrupt: start fresh */ }
        return new();
    }

    public void Save()
    {
        try
        {
            Directory.CreateDirectory(Dir);
            var tmp = FilePath + ".tmp";
            File.WriteAllText(tmp, JsonSerializer.Serialize(this, Opts));
            File.Move(tmp, FilePath, true);
        }
        catch { /* not critical */ }
    }
}

/// <summary>"Start with Windows" for the current user (HKCU Run key).</summary>
internal static class Startup
{
    private const string RunKey = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string Name = "FanPilot";

    private static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool Enabled
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(Name) is string s && s.Length > 0;
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value) k.SetValue(Name, Command);
                else k.DeleteValue(Name, false);
            }
            catch { /* policy may block it */ }
        }
    }

    /// <summary>Keeps the Run entry pointing at this exe if the app was moved or reinstalled elsewhere.</summary>
    public static void Repair()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue(Name) is string s && s.Length > 0 && !string.Equals(s, Command, StringComparison.OrdinalIgnoreCase))
                k.SetValue(Name, Command);
        }
        catch { /* ignore */ }
    }
}
