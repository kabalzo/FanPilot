using Microsoft.Win32;

namespace FanPilot.Tray;

/// <summary>Colours matching the web UI tokens (css/app.css).</summary>
internal sealed record Palette(
    bool Dark, Color Bg, Color Surface, Color Surface2, Color Border, Color Text, Color Text2, Color Text3,
    Color Track, Color Accent, Color Warn, Color Crit, Color Good)
{
    public static Palette For(string? theme, string? accent)
    {
        bool dark = theme switch
        {
            "light" => false,
            "system" => !SystemLight(),
            _ => true,
        };
        var acc = ParseColor(accent) ?? Color.FromArgb(0x3b, 0x82, 0xf6);
        return dark
            ? new Palette(true, Hex(0x0e0f12), Hex(0x16181d), Hex(0x1f232b), Hex(0x2c313b), Hex(0xeceef2), Hex(0xa3a9b4), Hex(0x6f7581),
                Hex(0x2a2f39), acc, Hex(0xfbb315), Hex(0xdc3c3d), Hex(0x0aac23))
            : new Palette(false, Hex(0xf3f4f6), Hex(0xffffff), Hex(0xf1f3f6), Hex(0xdfe2e7), Hex(0x191919), Hex(0x5d636d), Hex(0x8b9099),
                Hex(0xe6e8ec), acc, Hex(0xf2a600), Hex(0xdc3c3d), Hex(0x008a17));
    }

    public Color SevColor(int sev) => sev >= 2 ? Crit : sev == 1 ? Warn : Accent;

    public static Color Hex(int rgb) => Color.FromArgb((rgb >> 16) & 255, (rgb >> 8) & 255, rgb & 255);

    public static Color? ParseColor(string? s)
    {
        if (string.IsNullOrWhiteSpace(s) || s[0] != '#' || s.Length != 7) return null;
        try { return Hex(Convert.ToInt32(s[1..], 16)); } catch { return null; }
    }

    /// <summary>True when Windows apps use the light theme.</summary>
    public static bool SystemLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("AppsUseLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    /// <summary>True when the taskbar uses the light theme.</summary>
    public static bool TaskbarLight()
    {
        try
        {
            using var k = Registry.CurrentUser.OpenSubKey(@"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize");
            return k?.GetValue("SystemUsesLightTheme") is int v && v != 0;
        }
        catch { return false; }
    }

    public static Color Mix(Color a, Color b, double t) => Color.FromArgb(
        (int)(a.R + (b.R - a.R) * t), (int)(a.G + (b.G - a.G) * t), (int)(a.B + (b.B - a.B) * t));
}
