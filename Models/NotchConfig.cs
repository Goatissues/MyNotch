using SkiaSharp;

namespace MyNotch.Models;

public enum IslandMode
{
    Notch,
    Island
}

/// <summary>
/// Configuration parameters controlling the notch geometry, placement, colors, and motion.
/// </summary>
public sealed class NotchConfig
{
    public IslandMode Mode { get; set; } = IslandMode.Notch;

    // Collapsed pill dimensions (logical px)
    public float CollapsedWidth { get; set; } = 196f;
    public float CollapsedHeight { get; set; } = 32f;
    public float CollapsedRadius { get; set; } = 16f;

    // Expanded panel dimensions (logical px)
    public float ExpandedWidth { get; set; } = 420f;
    public float ExpandedHeight { get; set; } = 156f;
    public float ExpandedRadius { get; set; } = 24f;

    // Placement & offsets (logical px)
    public float IslandTopGap { get; set; } = 10f;
    public float HorizontalOffset { get; set; } = 0f;
    public float VerticalOffset { get; set; } = 0f;
    public float ShadowPadding { get; set; } = 20f;

    // Visual theme (ARGB hex strings)
    public string BackgroundColorHex { get; set; } = "#F00F0F12";
    public string BorderColorHex { get; set; } = "#24FFFFFF";
    public string AccentColorHex { get; set; } = "#FF4F8CFF";
    public string TextColorHex { get; set; } = "#EBEBF0";

    // Motion
    public float Smoothing { get; set; } = 0.24f;
    public int CollapseDelayMs { get; set; } = 180;

    public float EffectiveTopMargin =>
        (Mode == IslandMode.Notch ? 0f : MathF.Max(0f, IslandTopGap)) + MathF.Max(0f, VerticalOffset);

    public float MaxLogicalWidth => MathF.Max(CollapsedWidth, ExpandedWidth) + ShadowPadding * 2f;

    public float MaxLogicalHeight => MathF.Max(CollapsedHeight, ExpandedHeight) + EffectiveTopMargin + ShadowPadding * 2f;

    public SKColor BackgroundColor => ParseColor(BackgroundColorHex, new SKColor(15, 15, 18, 240));
    public SKColor BorderColor => ParseColor(BorderColorHex, new SKColor(255, 255, 255, 36));
    public SKColor AccentColor => ParseColor(AccentColorHex, new SKColor(79, 140, 255, 255));
    public SKColor TextColor => ParseColor(TextColorHex, new SKColor(235, 235, 240, 255));

    public NotchConfig Clone() => (NotchConfig)MemberwiseClone();

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode))
        {
            Mode = IslandMode.Notch;
        }

        CollapsedWidth = ClampFinite(CollapsedWidth, 196f, 110f, 360f);
        CollapsedHeight = ClampFinite(CollapsedHeight, 32f, 22f, 56f);
        CollapsedRadius = ClampFinite(CollapsedRadius, 16f, 0f, 40f);
        ExpandedWidth = ClampFinite(ExpandedWidth, 420f, 260f, 720f);
        ExpandedHeight = ClampFinite(ExpandedHeight, 156f, 90f, 320f);
        ExpandedRadius = ClampFinite(ExpandedRadius, 24f, 0f, 40f);
        IslandTopGap = ClampFinite(IslandTopGap, 10f, 0f, 40f);
        HorizontalOffset = ClampFinite(HorizontalOffset, 0f, -600f, 600f);
        VerticalOffset = ClampFinite(VerticalOffset, 0f, 0f, 80f);
        ShadowPadding = ClampFinite(ShadowPadding, 20f, 0f, 128f);
        Smoothing = ClampFinite(Smoothing, 0.24f, 0.05f, 0.9f);
        CollapseDelayMs = Math.Clamp(CollapseDelayMs, 0, 5000);

        ExpandedWidth = MathF.Max(ExpandedWidth, CollapsedWidth + 20f);
        ExpandedHeight = MathF.Max(ExpandedHeight, CollapsedHeight + 20f);

        BackgroundColorHex = NormalizeColor(BackgroundColorHex, "#F00F0F12");
        BorderColorHex = NormalizeColor(BorderColorHex, "#24FFFFFF");
        AccentColorHex = NormalizeColor(AccentColorHex, "#FF4F8CFF");
        TextColorHex = NormalizeColor(TextColorHex, "#EBEBF0");
    }

    private static float ClampFinite(float value, float fallback, float min, float max) =>
        float.IsFinite(value) ? Math.Clamp(value, min, max) : fallback;

    private static string NormalizeColor(string? value, string fallback) =>
        !string.IsNullOrWhiteSpace(value) && SKColor.TryParse(value.Trim(), out _)
            ? value.Trim()
            : fallback;

    public static SKColor ParseColor(string? hex, SKColor fallback)
    {
        if (!string.IsNullOrWhiteSpace(hex) && SKColor.TryParse(hex.Trim(), out var parsed))
        {
            return parsed;
        }

        return fallback;
    }
}
