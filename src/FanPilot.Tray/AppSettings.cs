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
    private const string ApprovedKey = @"Software\Microsoft\Windows\CurrentVersion\Explorer\StartupApproved\Run";
    private const string Name = "FanPilot";

    private static string Command => $"\"{Environment.ProcessPath}\" --background";

    public static bool Enabled
    {
        get
        {
            try
            {
                using var k = Registry.CurrentUser.OpenSubKey(RunKey);
                return k?.GetValue(Name) is string s && s.Length > 0 && !DisabledInWindows();
            }
            catch { return false; }
        }
        set
        {
            try
            {
                using var k = Registry.CurrentUser.CreateSubKey(RunKey);
                if (value)
                {
                    k.SetValue(Name, Command);
                    if (DisabledInWindows()) using (var a = Registry.CurrentUser.OpenSubKey(ApprovedKey, true)) a?.DeleteValue(Name, false);
                }
                else k.DeleteValue(Name, false);
            }
            catch { /* policy may block it */ }
        }
    }

    /// <summary>Turned off in Task Manager or in Settings → Apps → Startup, which leaves the Run entry in place.</summary>
    private static bool DisabledInWindows()
    {
        using var k = Registry.CurrentUser.OpenSubKey(ApprovedKey);
        return k?.GetValue(Name) is byte[] { Length: > 0 } b && (b[0] & 1) != 0;
    }

    /// <summary>
    /// Points the Run entry at this exe when the one it names is gone (FanPilot was moved). While that one exists it stays:
    /// starting another copy, such as a build being tested, must not make it the one that starts with Windows.
    /// </summary>
    public static void Repair()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(RunKey, true);
            if (k?.GetValue(Name) is not string s || s.Length == 0 || string.Equals(s, Command, StringComparison.OrdinalIgnoreCase)) return;
            var exe = s.StartsWith('"') ? s[1..].Split('"')[0] : s.Split(" --")[0];
            if (!File.Exists(Environment.ExpandEnvironmentVariables(exe))) k.SetValue(Name, Command);
        }
        catch { /* ignore */ }
    }
}
