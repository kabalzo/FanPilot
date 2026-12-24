using System.ComponentModel;
using System.Diagnostics;

namespace FanPilot.Tray;

/// <summary>Starts the setup program that the service downloaded and verified (UpdateDownloader in the service).</summary>
internal static class UpdateLauncher
{
    private static Process? _setup;

    /// <summary>
    /// Returns what went wrong, or null. Only the version comes from the service; the folder is this program's own,
    /// which only administrators can write to.
    /// </summary>
    public static string? Start(string baseDir, string? version)
    {
        if (!Version.TryParse(version, out var v) || v.Build < 0) return "The update isn't downloaded yet.";
        var file = Path.Combine(baseDir, "updates", $"FanPilot-{v.ToString(3)}-Setup.exe");
        if (!File.Exists(file)) return "The downloaded update is missing. Download it again.";
        try
        {
            if (_setup is { HasExited: false }) return null; // already open, or waiting for the Windows prompt
        }
        catch (Exception ex) when (ex is Win32Exception or InvalidOperationException) { /* no access: treat as closed */ }
        try
        {
            // Without "runas": setup asks for permission itself and then still knows who to start the tray app as.
            _setup = Process.Start(new ProcessStartInfo(file) { UseShellExecute = true });
            return null;
        }
        catch (Win32Exception ex) when (ex.NativeErrorCode == 1223) { return null; } // permission declined
        catch (Win32Exception ex) { return "Setup could not be started: " + ex.Message; }
    }
}
