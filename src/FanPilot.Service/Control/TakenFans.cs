using System.Text.Json;
using FanPilot.Service.Config;

namespace FanPilot.Service.Control;

/// <summary>
/// Remembers on disk which fan outputs FanPilot is driving and what their chip did before, so that a crash (or being killed)
/// doesn't leave a fan stuck at its last speed: the next start puts the chip's own settings back.
/// </summary>
internal sealed class TakenFans(string? path, ILogger log)
{
    private sealed class Data
    {
        /// <summary>Time since the PC started. A lower value later means it was restarted, which resets the chip.</summary>
        public long UptimeMs { get; set; }
        /// <summary>Windows' own count of its starts, which also tells when the PC has been up for longer than before.</summary>
        public int? BootId { get; set; }
        /// <summary>By control id. No settings: they could not be read.</summary>
        public Dictionary<string, Dictionary<string, int>?> Fans { get; set; } = new();
    }

    private Data _data = new();
    private bool _failed;

    /// <summary>What the previous run left behind; empty after a clean stop or a restart of the PC.</summary>
    public Dictionary<string, Dictionary<string, int>?> Load()
    {
        try
        {
            if (path == null || !File.Exists(path)) return new();
            var d = JsonSerializer.Deserialize<Data>(File.ReadAllText(path), Json.Compact);
            if (d?.Fans == null || d.UptimeMs > Environment.TickCount64 || (d.BootId is int then && BootId() is int current && then != current)) return new();
            _data = d;
            return new(d.Fans);
        }
        catch (Exception ex)
        {
            log.LogWarning(ex, "The list of fans in use could not be read");
            return new();
        }
    }

    /// <summary>What is on the list now.</summary>
    public Dictionary<string, Dictionary<string, int>?> Now() => new(_data.Fans);

    public bool Has(string id) => _data.Fans.TryGetValue(id, out var s) && s != null;

    public void Set(string id, Dictionary<string, int>? settings)
    {
        if (_data.Fans.TryGetValue(id, out var old) && (settings == null || old != null)) return;
        _data.Fans[id] = settings;
        Save();
    }

    public void Remove(string id)
    {
        if (_data.Fans.Remove(id)) Save();
    }

    /// <summary>
    /// Call this now and then: Windows may count a start with Fast Startup, which this process sleeps through. The list is still right then,
    /// but after a crash it would look like one from before a restart.
    /// </summary>
    public void Refresh()
    {
        if (_data.Fans.Count > 0 && BootId() != _data.BootId) Save();
    }

    public void Clear()
    {
        _data.Fans.Clear();
        Save();
    }

    private static int? BootId()
    {
        try
        {
            using var k = Microsoft.Win32.Registry.LocalMachine.OpenSubKey(@"SYSTEM\CurrentControlSet\Control\Session Manager\Memory Management\PrefetchParameters");
            return k?.GetValue("BootId") as int?;
        }
        catch { return null; }
    }

    private void Save()
    {
        if (path == null) return;
        try
        {
            if (_data.Fans.Count == 0) { File.Delete(path); return; }
            _data.UptimeMs = Environment.TickCount64;
            _data.BootId = BootId();
            var tmp = path + ".tmp";
            using (var f = new FileStream(tmp, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                JsonSerializer.Serialize(f, _data, Json.Compact);
                f.Flush(flushToDisk: true);
            }
            File.Move(tmp, path, true);
            _failed = false;
        }
        catch (Exception ex)
        {
            if (!_failed) log.LogWarning(ex, "The list of fans in use could not be saved");
            _failed = true;
        }
    }
}
