#if DEBUG
using System.Drawing.Imaging;

namespace FanPilot.Tray;

/// <summary>Debug-only: renders tray visuals off-screen to PNG files so they can be checked without touching the desktop.</summary>
internal static class SelfTest
{
    public static int Run(string dir, string? url)
    {
        Directory.CreateDirectory(dir);
        var log = new List<string>();
        var client = new ServiceClient(url);
        var p = Palette.For("dark", "#3b82f6");

        // 1. tray icons at 16, 20, 24 and 32 px, scaled up 8x for viewing
        var cases = new (string text, int sev)[] { ("67", 0), ("83", 1), ("95", 2), ("100", 2), ("1.2", 0), ("8", 0) };
        int[] sizes = [16, 20, 24, 32];
        using (var sheet = new Bitmap(cases.Length * 300, sizes.Length * 280))
        using (var g = Graphics.FromImage(sheet))
        {
            g.Clear(Color.FromArgb(32, 32, 32));
            g.InterpolationMode = System.Drawing.Drawing2D.InterpolationMode.NearestNeighbor;
            g.PixelOffsetMode = System.Drawing.Drawing2D.PixelOffsetMode.Half;
            for (int i = 0; i < cases.Length; i++)
                for (int j = 0; j < sizes.Length; j++)
                {
                    var (text, sev) = cases[i];
                    var bg = sev >= 2 ? p.Crit : sev == 1 ? p.Warn : p.Accent;
                    var fg = sev == 1 ? Palette.Hex(0x1a1a1a) : Color.White;
                    var h = IconRenderer.Render(text, bg, fg, sizes[j]);
                    using (var ico = Icon.FromHandle(h))
                    using (var bmp = ico.ToBitmap())
                        g.DrawImage(bmp, i * 300 + 10, j * 280 + 10, sizes[j] * 8, sizes[j] * 8);
                    Native.DestroyIcon(h);
                }
            sheet.Save(Path.Combine(dir, "icons.png"), ImageFormat.Png);
        }
        log.Add("icons ok");

        // 2. flyout with live data, dark and light
        Summary? s = null;
        for (int i = 0; i < 20 && s is not { Ready: true }; i++)
        {
            try { s = client.SummaryAsync().GetAwaiter().GetResult(); } catch (Exception ex) { log.Add("summary: " + ex.Message); }
            if (s is not { Ready: true }) Thread.Sleep(500);
        }
        if (s is { Ready: true }) log.Add("tooltip:\n" + TrayContext.BuildTip(s) + $"\n({TrayContext.BuildTip(s).Length} chars)");
        foreach (var theme in new[] { "dark", "light" })
        {
            using var f = new FlyoutForm();
            _ = f.Handle;
            f.SetData(s, Palette.For(theme, s?.Common?.Accent), null);
            using var bmp = f.Snapshot();
            bmp.Save(Path.Combine(dir, $"flyout-{theme}.png"), ImageFormat.Png);
            log.Add($"flyout {theme} {bmp.Width}x{bmp.Height}");
        }
        using (var f = new FlyoutForm())
        {
            _ = f.Handle;
            f.SetData(null, p, "Service not running");
            using var bmp = f.Snapshot();
            bmp.Save(Path.Combine(dir, "flyout-offline.png"), ImageFormat.Png);
        }

        if (Environment.GetEnvironmentVariable("FANPILOT_SELFTEST_NOWINDOW") == "1") { File.WriteAllLines(Path.Combine(dir, "selftest.txt"), log); return 0; }
        // 3. dashboard window off-screen, captured from WebView2 itself
        using var ctx = new TrayContext(url, null, null, background: true);
        var settings = new AppSettings { X = -4000, Y = -4000, Width = 1280, Height = 820 };
        var win = new MainWindow(ctx, settings, "overview", null) { NoActivate = true, Persist = false, ShowInTaskbar = false };
        win.Bounds = new Rectangle(-4000, -4000, 1280, 820);
        win.Shown += async (_, _) =>
        {
            await Task.Delay(9000);
            try
            {
                var web = win.Controls.OfType<Microsoft.Web.WebView2.WinForms.WebView2>().First();
                using var fs = File.Create(Path.Combine(dir, "window.png"));
                await web.CoreWebView2.CapturePreviewAsync(Microsoft.Web.WebView2.Core.CoreWebView2CapturePreviewImageFormat.Png, fs);
                log.Add("window captured: " + web.Source);
                var hostInfo = await web.CoreWebView2.ExecuteScriptAsync("JSON.stringify({host: !!(window.chrome && chrome.webview), btns: document.querySelectorAll('.win-btns button').length, title: document.querySelector('.topbar h1')?.textContent})");
                log.Add("page: " + hostInfo);
            }
            catch (Exception ex) { log.Add("window: " + ex); }
            win.Close();
            ctx.ExitThread();
        };
        win.Show();
        Application.Run(ctx);
        File.WriteAllLines(Path.Combine(dir, "selftest.txt"), log);
        return 0;
    }
}
#endif
