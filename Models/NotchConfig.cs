using System.Text.Json.Serialization;
using SkiaSharp;

namespace MyNotch.Models;

public enum IslandMode
{
    Notch,
    Island
}

public enum NotchPlacement
{
    Center,
    Left,
    Right
}

public enum MotionMode
{
    Fluid,
    Balanced,
    BatterySaver
}

public enum RestingFace
{
    Brand,
    Clock,
    ClockDate,
    Battery,
    Cpu,
    MinimalDot
}

public enum VisualizerStyle
{
    Pixels,
    Bars,
    Off
}

public enum ProgressBarStyle
{
    Wave,
    Pixels,
    Comet,
    SongShape,
    Simple
}

public enum MusicAppRuleMode
{
    AllApps,
    ExcludeApps,
    OnlyListedApps
}

public enum CaptureVisibilityMode
{
    Auto,
    AlwaysVisibleInCaptures,
    AlwaysHiddenFromCaptures
}

public enum FullscreenBehavior
{
    TopEdgeHandle,
    FloatingPill,
    ShowNormal,
    Hide,
    GameStrip
}

public enum GameStripBackground
{
    Glass,
    NumbersOnly
}

public enum WidgetKind
{
    Clock,
    Calendar,
    Weather,
    Todo,
    Focus,
    Battery,
    PcStats
}

public enum DefaultTabMode
{
    LastUsed,
    Music,
    Web,
    Notifications,
    Agents,
    Shelf,
    Clipboard,
    Widgets,
    Controls,
    Launcher,
    Calls,
    Deck,
    Status = Widgets
}

/// <summary>
/// Screen recording target. Presets are capped to the monitor's native size (never upscaled).
/// </summary>
public enum RecordingQualityPreset
{
    Auto60,
    Hd1080p60,
    Hd1080p120,
    Qhd1440p60,
    Uhd2160p60
}

public sealed record LauncherSlotConfig(string Label, string TargetPath);
public sealed record WebBookmarkConfig(string Title, string Url, string AccentHex = "#FF1D6FF2");
public sealed record WorldClockPreset(string City, string TimeZoneId, int OffsetHours, string DisplayLabel);

/// <summary>
/// Configuration parameters controlling notch geometry, scale, motion, surface theme, accent, music visuals, and placement.
/// </summary>
public sealed class NotchConfig
{
    public static IReadOnlyList<WorldClockPreset> WorldClockPresets { get; } =
    [
        new("", "", 0, "Local Date & Timezone (Auto)"),
        new("London", "GMT Standard Time", 0, "London (GMT/BST)"),
        new("New York", "Eastern Standard Time", -5, "New York (ET)"),
        new("Dubai", "Arabian Standard Time", 4, "Dubai (GST)"),
        new("Singapore", "Singapore Standard Time", 8, "Singapore (SGT)"),
        new("Tokyo", "Tokyo Standard Time", 9, "Tokyo (JST)"),
        new("San Francisco", "Pacific Standard Time", -8, "San Francisco (PT)")
    ];
    public const int CurrentConfigVersion = 13;
    public const float DefaultCollapsedWidth = 168f;
    public const float DefaultCollapsedHeight = 33f;
    public const float DefaultExpandedWidth = 380f;
    public const float DefaultExpandedHeight = 152f;
    public const float DefaultExpandedRadius = 38f;
    public const float ControlsExpandedMinWidth = 380f;
    public const float ControlsExpandedMinHeight = 152f;

    public int ConfigVersion { get; set; } = CurrentConfigVersion;

    public IslandMode Mode { get; set; } = IslandMode.Notch;
    public bool ConcaveNotchFillets { get; set; } = true;
    public float NotchFilletRadius { get; set; } = 12f;

    // Appearance scales (matching NotchPixel's Size / Open size / Corners %)
    public int SizePercent { get; set; } = 100;       // 75..140
    public int OpenSizePercent { get; set; } = 100;   // 80..150
    public int CornersPercent { get; set; } = 96;     // 0..100
    public MotionMode MotionMode { get; set; } = MotionMode.Fluid;
    public string FontFamily { get; set; } = "Segoe UI";
    public string LyricsFontFamily { get; set; } = "";

    // Base pill & open card dimensions (logical px before SizePercent / OpenSizePercent)
    public float CollapsedWidth { get; set; } = DefaultCollapsedWidth;
    public float CollapsedHeight { get; set; } = DefaultCollapsedHeight;
    public float CollapsedRadius { get; set; } = 17f;

    public float ExpandedWidth { get; set; } = DefaultExpandedWidth;
    public float ExpandedHeight { get; set; } = DefaultExpandedHeight;
    public float ExpandedRadius { get; set; } = DefaultExpandedRadius;

    // Placement, monitor & offsets (logical px)
    public string MonitorDeviceName { get; set; } = string.Empty;
    public NotchPlacement Placement { get; set; } = NotchPlacement.Center;
    public float IslandTopGap { get; set; } = 10f;
    public float NotchTopGap { get; set; } = 0f;
    public float HorizontalOffset { get; set; } = 0f;
    public float VerticalOffset { get; set; } = 0f;
    public float ShadowPadding { get; set; } = 22f;

    // Resting pill face & hover behavior
    public RestingFace RestingFace { get; set; } = RestingFace.Brand;
    public bool Use24HourClock { get; set; } = true;
    public bool HiddenUntilHover { get; set; } = false;
    public bool ShowSongTitleInClosedPill { get; set; } = false;
    public bool ReverseMouseWheel { get; set; } = false;

    // General & Capture visibility
    public bool HasCompletedOnboarding { get; set; } = false;
    public bool LaunchOnStartup { get; set; } = false;
    public bool EnableGlassTaskbar { get; set; } = false;
    public DefaultTabMode DefaultTab { get; set; } = DefaultTabMode.LastUsed;
    public CaptureVisibilityMode CaptureVisibility { get; set; } = CaptureVisibilityMode.AlwaysVisibleInCaptures;

    // Gaming / Fullscreen behavior
    public FullscreenBehavior FullscreenBehavior { get; set; } = FullscreenBehavior.TopEdgeHandle;
    public bool DetectEveryFullscreenApp { get; set; } = true;
    public bool PillOnMaximizedWindows { get; set; } = true;
    public string FullscreenExcludedApps { get; set; } = string.Empty;
    public GameStripBackground GameStripBackground { get; set; } = GameStripBackground.Glass;
    public bool GameStripShowFps { get; set; } = true;
    public bool GameStripShowGpu { get; set; } = true;
    public bool GameStripShowUsageBars { get; set; } = true;
    public bool GameStripShowNetwork { get; set; } = true;
    public bool GameStripShowClock { get; set; } = true;

    // Global Hotkeys (Settings > Keys)
    public bool EnableGlobalHotkeys { get; set; } = true;
    public string HotkeyToggleIsland { get; set; } = "Ctrl+Alt+N";
    public string HotkeyHideIsland { get; set; } = "Ctrl+Alt+H";
    public string HotkeyPlayPause { get; set; } = "Ctrl+Alt+P";
    public string HotkeyMuteMic { get; set; } = "Ctrl+Alt+M";

    // Active Modules & NotchPixel Feature Suites
    public bool EnableWebModule { get; set; } = true;
    public bool EnableAgentsModule { get; set; } = true;
    public bool EnableShelfModule { get; set; } = true;
    public bool EnableClipboardModule { get; set; } = true;
    public bool EnableWidgetsModule { get; set; } = true;
    public bool EnableControlsModule { get; set; } = true;
    public bool EnableLauncherModule { get; set; } = true;
    public bool EnableCallsModule { get; set; } = true;
    public bool EnableDeckModule { get; set; } = true;
    public bool EnablePrivacySensorDot { get; set; } = true;
    public bool EnableLoopbackApi { get; set; } = true;
    public int LoopbackApiPort { get; set; } = 47823;
    public int FocusDefaultMinutes { get; set; } = 25;
    public int FocusBreakMinutes { get; set; } = 5;
    public string WorldClockCity { get; set; } = string.Empty;
    public string WorldClockTimeZoneId { get; set; } = string.Empty;
    public int WorldClockOffsetHours { get; set; } = 0;
    public List<WidgetKind> WidgetSlots { get; set; } = new()
    {
        WidgetKind.Clock,
        WidgetKind.Todo,
        WidgetKind.Weather,
        WidgetKind.Battery
    };
    public List<LauncherSlotConfig> LauncherSlots { get; set; } = new();
    public RecordingQualityPreset RecordingQualityPreset { get; set; } = RecordingQualityPreset.Auto60;
    public List<WebBookmarkConfig> WebBookmarks { get; set; } = new()
    {
        new("YT Music", "https://music.youtube.com", "#FFEF4444"),
        new("YouTube", "https://www.youtube.com", "#FFDC2626"),
        new("Spotify", "https://open.spotify.com", "#FF22C55E"),
        new("Wikipedia", "https://en.wikipedia.org", "#FF64748B")
    };

    // Visual theme & Glass opacity/blur
    public NotchThemePreset ThemePreset { get; set; } = NotchThemePreset.Glass;
    public bool LiveBackdropBlur { get; set; } = true;
    public int GlassBlurRadius { get; set; } = 4;       // 2..34 (3.5-4px crystal Glass, 14-22px Acrylic)
    public int GlassOpacityPercent { get; set; } = 14;  // 8..100 (14% crystal Glass default)
    public string BackgroundColorHex { get; set; } = "#240D0F15";
    public string BorderColorHex { get; set; } = "#58FFFFFF";
    public string AccentColorHex { get; set; } = "#FF1D6FF2";
    public string TextColorHex { get; set; } = "#FFFFFF";

    // Music Card settings
    public bool AmbientAlbumArtBackground { get; set; } = true;
    public VisualizerStyle VisualizerStyle { get; set; } = VisualizerStyle.Pixels;
    public ProgressBarStyle ProgressBarStyle { get; set; } = ProgressBarStyle.Wave;
    public bool EnableSyncedLyrics { get; set; } = true;
    public MusicAppRuleMode MusicRuleMode { get; set; } = MusicAppRuleMode.AllApps;
    public string MusicAppFilterList { get; set; } = string.Empty;

    // Status HUD Pop-ups & Notification Mirroring
    public bool EnableStatusHudPopups { get; set; } = true;
    public int HudPopupDurationMs { get; set; } = 1500; // 700..4000
    public bool EnableNotificationMirror { get; set; } = true;
    public bool NotificationPopupBanner { get; set; } = true;

    // Motion timings
    public float Smoothing { get; set; } = 0.24f;
    public int OpenDelayMs { get; set; } = 70;
    public int CollapseDelayMs { get; set; } = 180;

    [JsonIgnore] public float EffectiveCollapsedWidth => CollapsedWidth * (SizePercent / 100f);
    [JsonIgnore] public float EffectiveCollapsedHeight => CollapsedHeight * (SizePercent / 100f);
    [JsonIgnore]
    public float EffectiveCollapsedRadius =>
        MathF.Min(EffectiveCollapsedHeight / 2f, CollapsedRadius * (SizePercent / 100f)) * (CornersPercent / 100f);

    [JsonIgnore]
    public float EffectiveExpandedWidth =>
        MathF.Max(EffectiveCollapsedWidth + 60f, ExpandedWidth * (OpenSizePercent / 100f));
    [JsonIgnore]
    public float EffectiveExpandedHeight =>
        MathF.Max(EffectiveCollapsedHeight + 60f, ExpandedHeight * (OpenSizePercent / 100f));
    [JsonIgnore]
    public float EffectiveExpandedRadius =>
        MathF.Min(EffectiveExpandedHeight / 2f, ExpandedRadius * (OpenSizePercent / 100f)) * (CornersPercent / 100f);

    [JsonIgnore]
    public float EffectiveTopMargin =>
        (Mode == IslandMode.Notch ? MathF.Max(0f, NotchTopGap) : MathF.Max(0f, IslandTopGap)) + MathF.Max(0f, VerticalOffset);

    [JsonIgnore]
    public float FullscreenPillTopMargin =>
        MathF.Max(6f, IslandTopGap) + MathF.Max(0f, VerticalOffset);

    [JsonIgnore]
    public float EffectiveFilletRadius =>
        Mode == IslandMode.Notch && ConcaveNotchFillets && EffectiveTopMargin <= 0.5f
            ? Math.Clamp(NotchFilletRadius * (CornersPercent / 100f), 0f, MathF.Min(16f, ShadowPadding))
            : 0f;

    [JsonIgnore]
    public float WindowSafeMarginX => MathF.Max(ShadowPadding * 2f, EffectiveFilletRadius * 2f + 28f) + 36f;

    [JsonIgnore]
    public float WindowSafeMarginY => (ShadowPadding * 2f) + 36f;

    [JsonIgnore]
    public float MaxLogicalWidth =>
        MathF.Max(
            FullscreenBehavior == FullscreenBehavior.GameStrip ? 620f : 0f,
            MathF.Max(EffectiveCollapsedWidth, MathF.Max(EffectiveExpandedWidth, 432f * (OpenSizePercent / 100f)))) + WindowSafeMarginX;

    [JsonIgnore]
    public float MaxLogicalHeight
    {
        get
        {
            float maxTop = FullscreenBehavior is FullscreenBehavior.FloatingPill or FullscreenBehavior.GameStrip
                ? MathF.Max(EffectiveTopMargin, FullscreenPillTopMargin)
                : EffectiveTopMargin;
            float lyricsExtra = EnableSyncedLyrics ? 72f : 0f;
            float openHeightMax = MathF.Max(EffectiveExpandedHeight + lyricsExtra, 240f * (OpenSizePercent / 100f));
            return MathF.Max(EffectiveCollapsedHeight, openHeightMax) + maxTop + WindowSafeMarginY;
        }
    }

    [JsonIgnore]
    public bool UsesBackdropBlur =>
        LiveBackdropBlur &&
        ThemePreset is NotchThemePreset.Glass
            or NotchThemePreset.Acrylic
            or NotchThemePreset.CandyGlass
            or NotchThemePreset.Rose
            or NotchThemePreset.Lavender
            or NotchThemePreset.Peach
            or NotchThemePreset.Sakura;

    [JsonIgnore]
    public bool ExcludeFromCaptures =>
        CaptureVisibility == CaptureVisibilityMode.AlwaysHiddenFromCaptures;

    [JsonIgnore]
    public SKColor BackgroundColor
    {
        get
        {
            SKColor baseCol = ParseColor(BackgroundColorHex, new SKColor(13, 15, 21, 87));
            if (ThemePreset is NotchThemePreset.Glass
                or NotchThemePreset.Acrylic
                or NotchThemePreset.CandyGlass
                or NotchThemePreset.Rose
                or NotchThemePreset.Lavender
                or NotchThemePreset.Peach
                or NotchThemePreset.Sakura)
            {
                byte alpha = (byte)Math.Clamp((int)MathF.Round(255f * (GlassOpacityPercent / 100f)), 20, 255);
                return baseCol.WithAlpha(alpha);
            }
            return baseCol;
        }
    }

    [JsonIgnore] public SKColor BorderColor => ParseColor(BorderColorHex, new SKColor(255, 255, 255, 88));
    [JsonIgnore] public SKColor AccentColor => ParseColor(AccentColorHex, new SKColor(29, 111, 242, 255));
    [JsonIgnore] public SKColor TextColor => ParseColor(TextColorHex, new SKColor(255, 255, 255, 255));

    public NotchConfig Clone()
    {
        var copy = (NotchConfig)MemberwiseClone();
        copy.LauncherSlots = new List<LauncherSlotConfig>(LauncherSlots);
        copy.WebBookmarks = new List<WebBookmarkConfig>(WebBookmarks);
        copy.WidgetSlots = new List<WidgetKind>(WidgetSlots);
        return copy;
    }

    /// <summary>
    /// Upgrades legacy saved configs cleanly while preserving existing user customizations.
    /// </summary>
    public bool MigrateIfNeeded()
    {
        if (ConfigVersion >= CurrentConfigVersion)
        {
            return false;
        }

        if (ConfigVersion < 2)
        {
            CollapsedWidth = DefaultCollapsedWidth;
            CollapsedHeight = DefaultCollapsedHeight;
            CollapsedRadius = 17f;
            ExpandedWidth = DefaultExpandedWidth;
            ExpandedHeight = DefaultExpandedHeight;
            ExpandedRadius = 26f;
            LiveBackdropBlur = true;
            GlassBlurRadius = 20;
            GlassOpacityPercent = 34;
            VisualizerStyle = VisualizerStyle.Pixels;
            ProgressBarStyle = ProgressBarStyle.Wave;
            NotchThemes.ApplyTo(this, ThemePreset == NotchThemePreset.Custom ? NotchThemePreset.Glass : ThemePreset, preserveAccent: true);
        }

        if (ConfigVersion < 3 && FullscreenBehavior == FullscreenBehavior.FloatingPill)
        {
            FullscreenBehavior = FullscreenBehavior.TopEdgeHandle;
        }

        if (ConfigVersion < 4)
        {
            ExpandedWidth = DefaultExpandedWidth;
            ExpandedHeight = DefaultExpandedHeight;
            ExpandedRadius = DefaultExpandedRadius;
            OpenSizePercent = 100;
            ThemePreset = NotchThemePreset.Glass;
            NotchThemes.ApplyTo(this, ThemePreset, preserveAccent: true);
            AmbientAlbumArtBackground = true;
            FontFamily = "Segoe UI";
            PillOnMaximizedWindows = false;
        }

        if (ConfigVersion < 6)
        {
            PillOnMaximizedWindows = true;
            if (FullscreenBehavior == FullscreenBehavior.FloatingPill)
            {
                FullscreenBehavior = FullscreenBehavior.TopEdgeHandle;
            }
        }

        if (ConfigVersion < 7)
        {
            PillOnMaximizedWindows = true;
        }

        if (ConfigVersion < 8 && ThemePreset == NotchThemePreset.Glass)
        {
            GlassOpacityPercent = 14;
            GlassBlurRadius = 4;
            BackgroundColorHex = "#240D0F15";
        }

        if (ConfigVersion < 9)
        {
            if (MathF.Abs(ExpandedWidth - 380f) < 0.01f)
            {
                ExpandedWidth = DefaultExpandedWidth;
            }

            if (MathF.Abs(ExpandedHeight - 152f) < 0.01f)
            {
                ExpandedHeight = DefaultExpandedHeight;
            }

            if (RestingFace == RestingFace.ClockDate)
            {
                RestingFace = RestingFace.Brand;
            }
        }

        if (ConfigVersion < 10)
        {
            CollapsedWidth = DefaultCollapsedWidth;
            CollapsedHeight = DefaultCollapsedHeight;
            CollapsedRadius = 17f;
            ExpandedWidth = DefaultExpandedWidth;
            ExpandedHeight = DefaultExpandedHeight;
            ExpandedRadius = DefaultExpandedRadius;
            HorizontalOffset = 0f;
            VerticalOffset = 0f;
            NotchFilletRadius = 12f;
            SizePercent = 100;
            OpenSizePercent = 100;
        }

        if (ConfigVersion < 11 && ThemePreset == NotchThemePreset.Glass)
        {
            if (GlassBlurRadius <= 2 && GlassOpacityPercent <= 10)
            {
                GlassBlurRadius = 4;
                GlassOpacityPercent = 14;
            }
        }

        if (ConfigVersion < 12)
        {
            // Clear legacy untouched hardcoded "Tokyo" default so Clock card shows real local date/zone unless user chooses a world city
            if (string.Equals(WorldClockCity, "Tokyo", StringComparison.OrdinalIgnoreCase) &&
                WorldClockOffsetHours == 9 &&
                string.IsNullOrEmpty(WorldClockTimeZoneId))
            {
                WorldClockCity = string.Empty;
                WorldClockOffsetHours = 0;
            }

            if (WidgetSlots is null || WidgetSlots.Count == 0)
            {
                WidgetSlots = new List<WidgetKind>
                {
                    WidgetKind.Clock,
                    WidgetKind.Todo,
                    WidgetKind.Weather,
                    WidgetKind.Battery
                };
            }
        }

        if (ConfigVersion < 13)
        {
            if (CaptureVisibility == CaptureVisibilityMode.Auto)
            {
                CaptureVisibility = CaptureVisibilityMode.AlwaysVisibleInCaptures;
            }
            EnableGlassTaskbar = false;
        }

        ConfigVersion = CurrentConfigVersion;
        Normalize();
        return true;
    }

    public void Normalize()
    {
        if (!Enum.IsDefined(Mode)) Mode = IslandMode.Notch;
        if (!Enum.IsDefined(Placement)) Placement = NotchPlacement.Center;
        if (!Enum.IsDefined(MotionMode)) MotionMode = MotionMode.Fluid;
        if (!Enum.IsDefined(RestingFace)) RestingFace = RestingFace.Brand;
        if (!Enum.IsDefined(ThemePreset)) ThemePreset = NotchThemePreset.Glass;
        if (!Enum.IsDefined(VisualizerStyle)) VisualizerStyle = VisualizerStyle.Pixels;
        if (!Enum.IsDefined(ProgressBarStyle)) ProgressBarStyle = ProgressBarStyle.Wave;
        if (!Enum.IsDefined(MusicRuleMode)) MusicRuleMode = MusicAppRuleMode.AllApps;
        if (!Enum.IsDefined(CaptureVisibility)) CaptureVisibility = CaptureVisibilityMode.AlwaysVisibleInCaptures;
        if (!Enum.IsDefined(FullscreenBehavior)) FullscreenBehavior = FullscreenBehavior.TopEdgeHandle;
        if (!Enum.IsDefined(GameStripBackground)) GameStripBackground = GameStripBackground.Glass;
        if (!Enum.IsDefined(DefaultTab)) DefaultTab = DefaultTabMode.LastUsed;
        if (!Enum.IsDefined(RecordingQualityPreset)) RecordingQualityPreset = RecordingQualityPreset.Auto60;

        SizePercent = Math.Clamp(SizePercent, 75, 140);
        OpenSizePercent = Math.Clamp(OpenSizePercent, 80, 150);
        CornersPercent = Math.Clamp(CornersPercent, 0, 100);
        GlassBlurRadius = Math.Clamp(GlassBlurRadius, 2, 34);
        GlassOpacityPercent = Math.Clamp(GlassOpacityPercent, 8, 100);

        NotchFilletRadius = ClampFinite(NotchFilletRadius, 12f, 0f, 16f);
        CollapsedWidth = ClampFinite(CollapsedWidth, DefaultCollapsedWidth, 120f, 380f);
        CollapsedHeight = ClampFinite(CollapsedHeight, DefaultCollapsedHeight, 24f, 56f);
        CollapsedRadius = ClampFinite(CollapsedRadius, 17f, 0f, 40f);
        ExpandedWidth = ClampFinite(ExpandedWidth, DefaultExpandedWidth, 340f, 760f);
        ExpandedHeight = ClampFinite(ExpandedHeight, DefaultExpandedHeight, 140f, 360f);
        ExpandedRadius = ClampFinite(ExpandedRadius, DefaultExpandedRadius, 0f, 44f);
        IslandTopGap = ClampFinite(IslandTopGap, 10f, 0f, 40f);
        NotchTopGap = ClampFinite(NotchTopGap, 0f, 0f, 40f);
        HorizontalOffset = ClampFinite(HorizontalOffset, 0f, -600f, 600f);
        VerticalOffset = ClampFinite(VerticalOffset, 0f, 0f, 80f);
        ShadowPadding = ClampFinite(ShadowPadding, 22f, 16f, 128f);
        Smoothing = ClampFinite(Smoothing, 0.24f, 0.05f, 0.9f);
        OpenDelayMs = Math.Clamp(OpenDelayMs, 0, 800);
        CollapseDelayMs = Math.Clamp(CollapseDelayMs, 0, 5000);
        HudPopupDurationMs = Math.Clamp(HudPopupDurationMs, 700, 4000);

        ExpandedWidth = MathF.Max(ExpandedWidth, CollapsedWidth + 40f);
        ExpandedHeight = MathF.Max(ExpandedHeight, CollapsedHeight + 40f);

        FontFamily = string.IsNullOrWhiteSpace(FontFamily) ? "Segoe UI" : FontFamily.Trim();
        LyricsFontFamily = LyricsFontFamily?.Trim() ?? string.Empty;
        MonitorDeviceName = MonitorDeviceName?.Trim() ?? string.Empty;
        MusicAppFilterList = MusicAppFilterList?.Trim() ?? string.Empty;
        FullscreenExcludedApps = FullscreenExcludedApps?.Trim() ?? string.Empty;
        HotkeyToggleIsland = string.IsNullOrWhiteSpace(HotkeyToggleIsland) ? "Ctrl+Alt+N" : HotkeyToggleIsland.Trim();
        HotkeyHideIsland = string.IsNullOrWhiteSpace(HotkeyHideIsland) ? "Ctrl+Alt+H" : HotkeyHideIsland.Trim();
        HotkeyPlayPause = string.IsNullOrWhiteSpace(HotkeyPlayPause) ? "Ctrl+Alt+P" : HotkeyPlayPause.Trim();
        HotkeyMuteMic = string.IsNullOrWhiteSpace(HotkeyMuteMic) ? "Ctrl+Alt+M" : HotkeyMuteMic.Trim();
        LoopbackApiPort = Math.Clamp(LoopbackApiPort, 1024, 65535);
        FocusDefaultMinutes = Math.Clamp(FocusDefaultMinutes, 1, 180);
        FocusBreakMinutes = Math.Clamp(FocusBreakMinutes, 1, 60);
        WorldClockCity = WorldClockCity?.Trim() ?? string.Empty;
        WorldClockTimeZoneId = WorldClockTimeZoneId?.Trim() ?? string.Empty;
        WorldClockOffsetHours = Math.Clamp(WorldClockOffsetHours, -12, 14);
        WidgetSlots ??= new List<WidgetKind>();
        WidgetKind[] defaultSlots = { WidgetKind.Clock, WidgetKind.Todo, WidgetKind.Weather, WidgetKind.Battery };
        while (WidgetSlots.Count < 4)
        {
            WidgetSlots.Add(defaultSlots[WidgetSlots.Count]);
        }
        if (WidgetSlots.Count > 4)
        {
            WidgetSlots.RemoveRange(4, WidgetSlots.Count - 4);
        }
        for (int i = 0; i < 4; i++)
        {
            if (!Enum.IsDefined(WidgetSlots[i]))
            {
                WidgetSlots[i] = defaultSlots[i];
            }
        }
        LauncherSlots ??= new List<LauncherSlotConfig>();
        WebBookmarks ??= new List<WebBookmarkConfig>();

        BackgroundColorHex = NormalizeColor(BackgroundColorHex, "#240D0F15");
        BorderColorHex = NormalizeColor(BorderColorHex, "#58FFFFFF");
        AccentColorHex = NormalizeColor(AccentColorHex, "#FF1D6FF2");
        TextColorHex = NormalizeColor(TextColorHex, "#FFFFFF");
    }

    public bool IsMusicSourceAllowed(string sourceApp)
    {
        if (MusicRuleMode == MusicAppRuleMode.AllApps || string.IsNullOrWhiteSpace(MusicAppFilterList))
        {
            return true;
        }

        string[] tokens = MusicAppFilterList.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (tokens.Length == 0)
        {
            return true;
        }

        bool matches = tokens.Any(token =>
            !string.IsNullOrEmpty(token) &&
            sourceApp.Contains(token, StringComparison.OrdinalIgnoreCase));

        return MusicRuleMode switch
        {
            MusicAppRuleMode.ExcludeApps => !matches,
            MusicAppRuleMode.OnlyListedApps => matches,
            _ => true
        };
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
