using System.IO.Pipes;
using System.Security.Principal;

namespace FanPilot.Tray;

internal static class Program
{
    /// <summary>
    /// FanPilot.exe [--background] [--page=history] [--fullscreen|--left|--right|--compact|--layout=NAME] [--url=http://127.0.0.1:47815] [--exit]
    /// </summary>
    [STAThread]
    private static int Main(string[] args)
    {
        bool background = false, exit = false;
        string? page = null, layout = null, url = Environment.GetEnvironmentVariable("FANPILOT_URL");
        for (int i = 0; i < args.Length; i++)
        {
            var a = args[i].Trim();
            string? Val() => a.Contains('=') ? a[(a.IndexOf('=') + 1)..] : i + 1 < args.Length ? args[++i] : null;
            var key = a.Split('=')[0].ToLowerInvariant();
            switch (key)
            {
                case "--background": case "/background": background = true; break;
                case "--open": break;
                case "--page": page = Val()?.Trim('#', '/'); break;
                case "--layout": layout = Val(); break;
                case "--fullscreen": layout = "full"; break;
                case "--left": layout = "left"; break;
                case "--right": layout = "right"; break;
                case "--compact": layout = "compact"; break;
                case "--url": url = Val(); break;
                case "--exit": exit = true; break;
            }
        }

        var sid = WindowsIdentity.GetCurrent().User?.Value ?? Environment.UserName;
        // Before the single-instance check: the self-test runs alongside an installed tray without talking to it.
#if DEBUG
        var selftest = args.FirstOrDefault(a => a.StartsWith("--selftest=", StringComparison.Ordinal));
        if (selftest != null) { ApplicationConfiguration.Initialize(); return SelfTest.Run(selftest[11..], url); }
#endif
        using var mutex = new Mutex(true, @"Local\FanPilot.Tray." + sid, out bool first);
        if (!first)
        {
            // Already running: hand the request to the running instance.
            if (background) return 0;
            Send(exit ? "exit" : $"open|{page}|{layout}");
            return 0;
        }
        if (exit) return 0;

        ApplicationConfiguration.Initialize();
        using var app = new TrayContext(url, page, layout, background);
        Application.Run(app);
        GC.KeepAlive(mutex);
        return 0;
    }

    private static void Send(string command)
    {
        try
        {
            using var client = new NamedPipeClientStream(".", TrayContext.PipeName, PipeDirection.Out);
            client.Connect(2000);
            using var w = new StreamWriter(client) { AutoFlush = true };
            w.WriteLine(command);
        }
        catch { /* the other instance is shutting down */ }
    }
}
