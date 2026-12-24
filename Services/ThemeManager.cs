using System.Windows;
using System.Windows.Media;
using Microsoft.Win32;
using ColorConverter = System.Windows.Media.ColorConverter;

namespace BleAudioBridge.Services;

/// <summary>
/// 管理浅色/深色/跟随系统主题与强调色。所有画刷以动态资源形式挂在 Application.Resources 上，
/// 换主题时整体替换，界面上的 DynamicResource 会自动刷新。
/// </summary>
public static class ThemeManager
{
    public static bool IsDark { get; private set; }
    public static Color Accent { get; private set; } = Color.FromRgb(0x00, 0x67, 0xC0);

    public static event Action? Changed;

    public static void Apply(string theme, string accentHex)
    {
        IsDark = theme switch
        {
            "dark" => true,
            "light" => false,
            _ => IsSystemDark(),
        };

        Accent = ParseColor(accentHex, Color.FromRgb(0x00, 0x67, 0xC0));
        var r = Application.Current.Resources;
        var p = IsDark ? DarkPalette() : LightPalette();

        foreach (var (key, color) in p) r[key] = Brush(color);

        var accent = Accent;
        r["Accent"] = Brush(accent);
        r["AccentHover"] = Brush(IsDark ? Blend(accent, Colors.White, 0.14) : Blend(accent, Colors.Black, 0.08));
        r["AccentPressed"] = Brush(IsDark ? Blend(accent, Colors.Black, 0.10) : Blend(accent, Colors.Black, 0.16));
        r["AccentForeground"] = Brush(Luminance(accent) > 0.60 ? Color.FromRgb(0, 0, 0) : Colors.White);
        // 强调色用作文字时的颜色：深色主题下把暗色提亮，保证看得清。
        r["AccentText"] = Brush(IsDark ? Blend(accent, Colors.White, 0.55) : accent);
        r["AccentLight"] = Brush(Color.FromArgb(IsDark ? (byte)0x38 : (byte)0x24, accent.R, accent.G, accent.B));
        r["AccentBorder"] = Brush(Color.FromArgb(IsDark ? (byte)0x80 : (byte)0x66, accent.R, accent.G, accent.B));
        r["NavSelectedBackground"] = r["AccentLight"];
        r["BadgeBackground"] = r["AccentLight"];

        Changed?.Invoke();
    }

    public static bool IsSystemDark()
    {
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(
                @"Software\Microsoft\Windows\CurrentVersion\Themes\Personalize", writable: false);
            return key?.GetValue("AppsUseLightTheme") is int v && v == 0;
        }
        catch
        {
            return false;
        }
    }

    private static Dictionary<string, Color> LightPalette() => new()
    {
        ["WindowBackground"] = C("#F3F3F3"),
        ["SidebarBackground"] = C("#ECECEC"),
        ["CardBackground"] = C("#FFFFFF"),
        ["CardBorder"] = C("#E3E3E3"),
        ["Divider"] = C("#DEDEDE"),
        ["TextPrimary"] = C("#1A1A1A"),
        ["TextSecondary"] = C("#5C5C5C"),
        ["TextTertiary"] = C("#8A8A8A"),
        ["ControlBackground"] = C("#FFFFFF"),
        ["ControlHover"] = C("#F2F2F2"),
        ["ControlPressed"] = C("#E8E8E8"),
        ["ControlBorder"] = C("#D2D2D2"),
        ["SliderTrack"] = C("#DFDFDF"),
        ["ToggleTrackOff"] = C("#B4B4B4"),
        ["Danger"] = C("#C42B1C"),
        ["Success"] = C("#0F7B0F"),
        ["Warning"] = C("#9D5D00"),
        ["DangerLight"] = C("#FCE8E6"),
        ["InputBackground"] = C("#FFFFFF"),
    };

    private static Dictionary<string, Color> DarkPalette() => new()
    {
        ["WindowBackground"] = C("#202020"),
        ["SidebarBackground"] = C("#1A1A1A"),
        ["CardBackground"] = C("#2B2B2B"),
        ["CardBorder"] = C("#3A3A3A"),
        ["Divider"] = C("#343434"),
        ["TextPrimary"] = C("#F5F5F5"),
        ["TextSecondary"] = C("#C2C2C2"),
        ["TextTertiary"] = C("#8E8E8E"),
        ["ControlBackground"] = C("#323232"),
        ["ControlHover"] = C("#3D3D3D"),
        ["ControlPressed"] = C("#2C2C2C"),
        ["ControlBorder"] = C("#4C4C4C"),
        ["SliderTrack"] = C("#4A4A4A"),
        ["ToggleTrackOff"] = C("#5A5A5A"),
        ["Danger"] = C("#FF99A4"),
        ["Success"] = C("#6CCB5F"),
        ["Warning"] = C("#F0B85C"),
        ["DangerLight"] = C("#4A2328"),
        ["InputBackground"] = C("#323232"),
    };

    public static Color ParseColor(string? hex, Color fallback)
    {
        try
        {
            if (!string.IsNullOrWhiteSpace(hex) && hex.StartsWith('#'))
            {
                return (Color)ColorConverter.ConvertFromString(hex)!;
            }
        }
        catch
        {
            // 用默认色
        }
        return fallback;
    }

    private static Color C(string hex) => (Color)ColorConverter.ConvertFromString(hex)!;

    private static SolidColorBrush Brush(Color c)
    {
        var b = new SolidColorBrush(c);
        b.Freeze();
        return b;
    }

    private static Color Blend(Color a, Color b, double t) => Color.FromRgb(
        (byte)Math.Round(a.R + (b.R - a.R) * t),
        (byte)Math.Round(a.G + (b.G - a.G) * t),
        (byte)Math.Round(a.B + (b.B - a.B) * t));

    private static double Luminance(Color c) =>
        (0.2126 * c.R + 0.7152 * c.G + 0.0722 * c.B) / 255.0;
}
