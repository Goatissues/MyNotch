using SkiaSharp;

namespace MyNotch.Models;

public enum NotchThemePreset
{
    Black,
    Graphite,
    Glass,
    Acrylic,
    Rose,
    Lavender,
    Peach,
    Sakura,
    CandyGlass,
    PureWhite,
    Custom
}

public sealed record ThemeDefinition(
    NotchThemePreset Preset,
    string DisplayName,
    string BackgroundHex,
    string BorderHex,
    string AccentHex,
    string TextHex,
    bool HasGlassSheen,
    string SettingsWindowBgHex,
    string SettingsSidebarBgHex,
    string SettingsCardBgHex);

public static class NotchThemes
{
    public static IReadOnlyList<ThemeDefinition> BuiltIn { get; } =
    [
        new(NotchThemePreset.Black,      "Black",       "#FF0B0B0C", "#18FFFFFF", "#FF1D6FF2", "#F4F2EE", false, "#0E0E11", "#121216", "#17171C"),
        new(NotchThemePreset.Graphite,   "Graphite",    "#FF1C1C1E", "#1EFFFFFF", "#FF3B66F5", "#F4F2EE", false, "#15161A", "#191A20", "#1E2027"),
        new(NotchThemePreset.Glass,      "Glass",       "#2412141E", "#48FFFFFF", "#FF1D6FF2", "#F4F2EE", true,  "#111218", "#15171E", "#1A1D26"),
        new(NotchThemePreset.Acrylic,    "Acrylic",     "#C416161A", "#26FFFFFF", "#FF38BDF8", "#F4F2EE", true,  "#13151B", "#171920", "#1C1F27"),
        new(NotchThemePreset.Rose,       "Rosé",        "#D8341624", "#54F9A8D4", "#FF7EB3", "#FFF1F2", true,  "#190E14", "#1F1118", "#26161F"),
        new(NotchThemePreset.Lavender,   "Lavender",    "#AC271D40", "#4CC3A6FF", "#FFC3A6FF", "#EFEDE8", true,  "#171324", "#1C172B", "#231D36"),
        new(NotchThemePreset.Peach,      "Peach",       "#AC3A221C", "#4CFFC8A8", "#FFFFB38A", "#EFEDE8", true,  "#211512", "#271915", "#2F1F1A"),
        new(NotchThemePreset.Sakura,     "Sakura",      "#AC2C1522", "#4CFFC4D2", "#FFFFB7C5", "#EFEDE8", true,  "#1E1118", "#24151D", "#2B1923"),
        new(NotchThemePreset.CandyGlass, "Candy glass", "#82341A3A", "#5CFFD2F0", "#FFFF9ECF", "#F8F2F6", true,  "#1B1325", "#21172D", "#271C36"),
        new(NotchThemePreset.PureWhite,  "Pure white",  "#FAF7F7F5", "#200C0C0E", "#FF1D6FF2", "#0C0C0E", true,  "#F3F4F8", "#E9ECF2", "#FFFFFF")
    ];

    public static bool HasAmbience(NotchThemePreset preset) =>
        preset is NotchThemePreset.Rose
            or NotchThemePreset.Lavender
            or NotchThemePreset.Peach
            or NotchThemePreset.Sakura;

    public static IReadOnlyList<string> AccentSwatches { get; } =
    [
        // Row 1: 8 vibrant
        "#FFFFFFFF",
        "#FF1D6FF2",
        "#FF3B66F5",
        "#FF9333EA",
        "#FFEC4899",
        "#FFF97316",
        "#FF22C55E",
        "#FF38BDF8",
        // Row 2: 4 pastel
        "#FFE580A2",
        "#FFB6A6F5",
        "#FFF5BA92",
        "#FFF9AEB8"
    ];

    public static ThemeDefinition Get(NotchThemePreset preset) =>
        BuiltIn.FirstOrDefault(t => t.Preset == preset) ?? BuiltIn[2]; // Glass default

    public static NotchThemePreset NextBuiltIn(NotchThemePreset current)
    {
        for (int i = 0; i < BuiltIn.Count; i++)
        {
            if (BuiltIn[i].Preset == current)
            {
                return BuiltIn[(i + 1) % BuiltIn.Count].Preset;
            }
        }

        return BuiltIn[0].Preset;
    }

    public static void ApplyTo(NotchConfig config, NotchThemePreset preset, bool preserveAccent = true)
    {
        if (preset == NotchThemePreset.Custom)
        {
            config.ThemePreset = NotchThemePreset.Custom;
            return;
        }

        ThemeDefinition def = Get(preset);
        config.ThemePreset = def.Preset;
        config.BackgroundColorHex = def.BackgroundHex;
        config.BorderColorHex = def.BorderHex;
        config.TextColorHex = def.TextHex;

        if (SKColor.TryParse(def.BackgroundHex, out SKColor parsedBg) && parsedBg.Alpha < 250)
        {
            config.GlassOpacityPercent = Math.Clamp((int)MathF.Round(parsedBg.Alpha * 100f / 255f), 8, 100);
        }

        if (preset == NotchThemePreset.Acrylic)
        {
            config.GlassBlurRadius = Math.Clamp(Math.Max(config.GlassBlurRadius, 18), 14, 28);
        }
        else if (preset == NotchThemePreset.Glass)
        {
            config.GlassBlurRadius = 4;
        }
        else if (parsedBg.Alpha < 250)
        {
            config.GlassBlurRadius = Math.Clamp(config.GlassBlurRadius, 8, 18);
        }

        // Soft themes bring their own signature accent unless custom-overridden
        if (!preserveAccent || preset is NotchThemePreset.Rose or NotchThemePreset.Lavender or NotchThemePreset.Peach or NotchThemePreset.Sakura or NotchThemePreset.CandyGlass)
        {
            config.AccentColorHex = def.AccentHex;
        }
    }

    public static bool IsLightTheme(SKColor background)
    {
        float luminance = (0.299f * background.Red + 0.587f * background.Green + 0.114f * background.Blue) / 255f;
        return luminance > 0.52f;
    }
}
