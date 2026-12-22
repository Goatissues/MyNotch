using System.Buffers;
using System.Diagnostics;
using System.Globalization;
using System.Text;
using MyNotch.Models;
using MyNotch.Services;
using SkiaSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;

namespace MyNotch.Rendering;

public enum NotchTab
{
    Music,
    Controls,
    Notifications,
    Widgets,
    Clipboard,
    Shelf,
    Calls,
    Agents,
    Launcher,
    Web,
    Deck,
    Status = Widgets
}

public enum NotchControlId
{
    None,
    Previous,
    PlayPause,
    Next,
    Progress,
    InlineVolumeSlider,
    TabMusic,
    TabControls,
    TabNotifications,
    TabWidgets,
    TabStatus,
    TabClipboard,
    TabShelf,
    TabCalls,
    TabAgents,
    TabLauncher,
    TabWeb,
    TabDeck,
    LyricsToggle,
    PaletteToggle,
    OpenSettings,
    QuickToggleMode,
    VolumeMute,
    VolumeSlider,
    BrightnessSlider,
    OutputDeviceCycle,
    InputDeviceCycle,
    ToggleWifi,
    ToggleBluetooth,
    ToggleNightLight,
    ToggleDnd,
    PowerBatteryMode,
    PowerBalancedMode,
    PowerPerfMode,
    CyclePowerMode,
    QuickRemind5m,
    QuickRemind15m,
    QuickRemind30m,
    ClearAllNotifications,
    CompleteReminder,
    SnoozeReminder,
    DeleteReminder,
    OpenNotificationApp,
    DismissNotification,
    DismissBanner,
    CopyOtp,
    OpenWebSite,
    AddWebSite,
    ClearAgents,
    CopyAgentHook,
    DismissAgent,
    FocusAgent,
    AgentFilterWorking,
    AgentFilterNeedsYou,
    AgentFilterDone,
    ShelfSendToPhone,
    ShelfAddFiles,
    ShelfClearAll,
    ShelfOpenFile,
    ShelfRemoveFile,
    ClipFilterAll,
    ClipFilterText,
    ClipFilterLinks,
    ClipFilterImages,
    ClipFilterFiles,
    ClipFilterSnippets,
    ClipCopyEntry,
    ClipPinEntry,
    ClipDeleteEntry,
    ClipClearAll,
    LaunchScreenshot,
    LaunchSnip,
    LaunchRecord,
    LaunchColorPicker,
    LaunchSlot,
    CallsToggleMicMute,
    CallsToggleCameraPreview,
    CallsTestAudio,
    CallsTestMic,
    FocusToggleStartPause,
    FocusReset,
    FocusAdd5m,
    FocusSub5m,
    WidgetClockCycle,
    WidgetFocusCyclePreset,
    WidgetWeatherEnableOrRefresh,
    DeckTogglePower,
    DeckToggleQr,
    DeckToggleTutorial,
    DeckApprovePairing,
    DeckApproveOnce,
    DeckDenyPairing,
    DeckSaveDevice,
    DeckRemoveDevice,
    DeckForgetDevices,
    DeckOpenFirewall
}

public readonly record struct NotchDynamicHit(
    SKRect Bounds,
    NotchControlId Kind,
    uint NotificationId = 0,
    Guid ReminderId = default,
    string? OtpCode = null,
    Guid ItemId = default,
    int Index = -1,
    string? Url = null);

public readonly record struct NotchHitLayout(
    bool IsInteractive,
    SKRect TabMusic,
    SKRect TabControls,
    SKRect TabNotifications,
    SKRect TabStatus,
    SKRect LyricsToggle,
    SKRect PaletteToggle,
    SKRect OpenSettings,
    SKRect QuickToggleMode,
    SKRect PreviousButton,
    SKRect PlayPauseButton,
    SKRect NextButton,
    SKRect ProgressTrack,
    SKRect ProgressHitBox,
    SKRect VolumeMuteButton,
    SKRect VolumeTrack,
    SKRect VolumeHitBox,
    SKRect BrightnessTrack,
    SKRect BrightnessHitBox,
    SKRect OutputDeviceButton,
    SKRect WifiButton,
    SKRect BluetoothButton,
    SKRect DndButton,
    SKRect PowerModeButton,
    SKRect QuickRemind5mButton,
    SKRect QuickRemind15mButton,
    SKRect QuickRemind30mButton,
    SKRect ClearAllButton,
    IReadOnlyList<NotchDynamicHit>? DynamicHits = null,
    SKRect NightLightButton = default,
    SKRect PowerBatteryButton = default,
    SKRect PowerBalancedButton = default,
    SKRect PowerPerfButton = default,
    SKRect TabClipboard = default,
    SKRect TabDeck = default,
    SKRect InlineVolumeTrack = default,
    SKRect InlineVolumeHitBox = default);

/// <summary>
/// Renders the notch/island surface via SkiaSharp into a Direct3D 11 / DirectComposition swap chain,
/// matching NotchPixel's visual anatomy: concave MacBook fillets, centered icon tab bar with glowing
/// active indicator, 82px album art with corner badge, 5 progress bar styles, pixel/bar visualizers,
/// ambient album streaks, and resting pill faces.
/// </summary>
public sealed partial class NotchRenderer : IDisposable
{
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);
    private static readonly SKShader? AcrylicNoiseShader = CreateAcrylicNoiseShader();

    private static SKShader? CreateAcrylicNoiseShader()
    {
        using var bitmap = new SKBitmap(96, 96, SKColorType.Bgra8888, SKAlphaType.Premul);
        var random = new Random(1337);
        for (int i = 0; i < 96 * 96; i++)
        {
            bool bright = random.Next(0, 2) == 0;
            byte alpha = (byte)(bright ? random.Next(4, 8) : random.Next(2, 5));
            byte channel = bright ? (byte)255 : (byte)0;
            bitmap.SetPixel(i % 96, i / 96, new SKColor(channel, channel, channel, alpha));
        }

        using var image = SKImage.FromBitmap(bitmap);
        return image.ToShader(SKShaderTileMode.Repeat, SKShaderTileMode.Repeat);
    }

    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly CompositionGlassHost _glassHost;
    private readonly DxgiOpticalBackdropService _opticalBackdrop;

    private SKImage? _lastOpticalSource;
    private float _lastOpticalBlur = -1f;
    private SKImage? _cachedOpticalSharp;
    private SKImage? _cachedOpticalSoft;
    private SKShader? _opticalSharpShader;
    private SKShader? _opticalSoftShader;
    private SKShader? _opticalShader;
    private SKImage? _opticalShaderSharpSource;
    private SKRect _opticalShaderDest;
    private (SKRect Rect, float Radius, float TopOpen, float Fillet, float Bezel, float Chromatic) _opticalShaderKey;

    private static readonly SKRuntimeEffect? LiquidGlassOpticalEffect = SKRuntimeEffect.CreateShader("""
        uniform shader uSharp;
        uniform shader uSoft;
        uniform float4 uRect;      // left, top, right, bottom (logical px)
        uniform float uRadius;     // bottom corner radius (logical px)
        uniform float uTopOpen;    // 1.0 = Notch (open at top bezel), 0.0 = Island (all 4 corners)
        uniform float uFillet;     // concave top ear keepout (logical px)
        uniform float uBezelStr;   // 1.0 = full Liquid Glass bend, 0.92 = Candy Glass, 0.25 = Acrylic
        uniform float uChromatic;  // 1.0 = Liquid Glass prism, 1.55 = Candy Glass pearlescent dispersion

        // Smooth continuous rounded-box SDF (extended upward in Notch mode so top bezel ears stay seamless)
        float sdLiquidGlass(float2 p) {
            float r = uRadius * 1.06;
            float2 tl = float2(uRect.x, uRect.y - uTopOpen * 80.0);
            float2 br = float2(uRect.z, uRect.w);
            float2 c = (tl + br) * 0.5;
            float2 hs = (br - tl) * 0.5;
            float2 q = abs(p - c) - (hs - float2(r));
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        half4 main(float2 p) {
            float d = sdLiquidGlass(p);
            float2 size = max(uRect.zw - uRect.xy, float2(1.0));
            float2 center = (uRect.xy + uRect.zw) * 0.5;

            // Fade refraction smoothly out near top bezel ears in Notch mode
            float earFade = uTopOpen > 0.5
                ? smoothstep(uRect.y + uFillet * 0.45, uRect.y + uFillet + 16.0, p.y)
                : 1.0;

            // Subtle interior curved-lens magnification so the center feels like real optical glass
            float2 pLens = mix(p, center + (p - center) * 0.978, clamp(uBezelStr, 0.0, 1.0));

            float rimBand = smoothstep(-24.0, 0.0, d) * earFade;
            if (rimBand <= 0.001 || uBezelStr <= 0.01) {
                half4 baseCol = uSoft.eval(pLens);
                return half4(baseCol.rgb, 1.0);
            }

            // SDF surface normal pointing outward toward the curved glass bezel
            float2 grad = float2(
                sdLiquidGlass(p + float2(1.0, 0.0)) - sdLiquidGlass(p - float2(1.0, 0.0)),
                sdLiquidGlass(p + float2(0.0, 1.0)) - sdLiquidGlass(p - float2(0.0, 1.0))
            );
            float2 n = normalize(grad + float2(1e-4));

            // Thick curved-bevel optical bend + RGB prismatic dispersion
            float bend = pow(rimBand, 1.42) * 19.5 * uBezelStr;
            float ca = pow(rimBand, 1.52) * 3.2 * uChromatic * uBezelStr;

            float2 pR = pLens + n * (bend + ca);
            float2 pG = pLens + n * bend;
            float2 pB = pLens + n * (bend - ca);

            half4 softR = uSoft.eval(pR);
            half4 softG = uSoft.eval(pG);
            half4 softB = uSoft.eval(pB);
            half4 softCol = half4(softR.r, softG.g, softB.b, 1.0);

            half4 sharpR = uSharp.eval(pR);
            half4 sharpG = uSharp.eval(pG);
            half4 sharpB = uSharp.eval(pB);
            half4 sharpCol = half4(sharpR.r, sharpG.g, sharpB.b, 1.0);

            // Crystal-clear sharp refraction along the curved outer bezel wall
            float sharpMix = smoothstep(0.08, 0.56, rimBand) * clamp(uBezelStr * 1.08, 0.0, 1.0);
            half4 col = mix(softCol, sharpCol, half(sharpMix));

            // Subtle total-internal-reflection dark groove inside the thick glass wall
            float tirGroove = smoothstep(0.12, 0.36, rimBand) * (1.0 - smoothstep(0.48, 0.80, rimBand));
            col.rgb *= half(1.0 - 0.14 * tirGroove * uBezelStr);

            // Anisotropic diagonal specular Fresnel highlight catching top-left & bottom-right light
            float diagLight = abs(dot(n, normalize(float2(-0.55, 0.83))));
            float lightCatch = clamp(0.35 + 0.65 * diagLight, 0.25, 1.0);
            float fresnel = pow(rimBand, 7.5) * 0.34 * lightCatch * clamp(uBezelStr + 0.20, 0.0, 1.0);
            return half4(clamp(col.rgb + half3(fresnel), 0.0, 1.0), 1.0);
        }
        """, out _);

    private static readonly SKRuntimeEffect? CandyGlassIridescentEffect = SKRuntimeEffect.CreateShader("""
        uniform float4 uRect;
        uniform float uRadius;
        uniform float uTopOpen;
        uniform float uTime;

        float sdCandy(float2 p) {
            float r = uRadius * 1.06;
            float2 tl = float2(uRect.x, uRect.y - uTopOpen * 80.0);
            float2 br = float2(uRect.z, uRect.w);
            float2 c = (tl + br) * 0.5;
            float2 hs = (br - tl) * 0.5;
            float2 q = abs(p - c) - (hs - float2(r));
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - r;
        }

        half4 main(float2 p) {
            float2 size = max(uRect.zw - uRect.xy, float2(1.0));
            float2 uv = clamp((p - uRect.xy) / size, 0.0, 1.0);
            float d = sdCandy(p);

            // Soft thin-film pearlescent tint — NO spirals, concentrated gently at curved bevels
            float edge = smoothstep(-28.0, 0.0, d);
            float shift = uv.x * 1.15 + uv.y * 0.45 + 0.08 * sin(uTime * 0.25 + uv.x * 2.4);

            float3 rosePearl = float3(1.00, 0.72, 0.89);
            float3 lilacPearl = float3(0.72, 0.76, 1.00);
            float3 aquaPearl = float3(0.62, 0.95, 0.96);

            float3 tint = mix(rosePearl, lilacPearl, smoothstep(0.10, 0.58, shift));
            tint = mix(tint, aquaPearl, smoothstep(0.52, 1.02, shift));

            // Whisper-soft center frost (keeps desktop visible) + pearlescent bevel sheen
            float topGloss = (1.0 - smoothstep(0.0, 0.42, uv.y)) * 0.055;
            float alpha = 0.055 + edge * 0.115 + topGloss;

            // CRITICAL: Skia SKSL requires premultiplied alpha output
            return half4(half3(tint * alpha), half(alpha));
        }
        """, out _);

    private string _activeFontFamily = string.Empty;
    private string _activeLyricsFontFamily = string.Empty;
    private SKTypeface _boldTypeface = null!;
    private SKTypeface _semiBoldTypeface = null!;
    private SKTypeface _mediumTypeface = null!;
    private SKTypeface _regularTypeface = null!;
    private SKTypeface? _emojiTypeface;
    private SKFont _compactFont = null!;
    private readonly SKPaint _recFillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _recStrokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
    private readonly SKPaint _recDotPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _recTextPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKFont _recFont = new(
        SKTypeface.FromFamilyName("Segoe UI Variable", new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright)) ?? SKTypeface.Default,
        11f);

    /// <summary>Live Stop target for the recording capsule (collapsed pill or top-edge bar). Empty when not applicable.</summary>
    public SKRect CollapsedStopRecordRect { get; private set; } = SKRect.Empty;
    private SKFont _headerFont = null!;
    private SKFont _notifTitleFont = null!;
    private readonly Dictionary<string, SKPath> _lucidePathCache = new(StringComparer.Ordinal);
    private SKFont _subFont = null!;
    private SKFont _smallFont = null!;
    private SKFont _smallMediumFont = null!;
    private SKFont _widgetTitleFont = null!;
    private SKFont _widgetSubFont = null!;
    private SKFont _notifBodyFont = null!;
    private static string? _defaultUiFamily;
    private SKFont _bigClockFont = null!;
    private SKTypeface? _lyricSemiBoldTypeface;
    private SKTypeface? _lyricRegularTypeface;
    private SKFont _lyricActiveFont = null!;
    private SKFont _lyricSubFont = null!;
    private readonly SKMaskFilter _lyricGlowMask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 10.5f);
    private readonly SKMaskFilter _lyricTightGlowMask = SKMaskFilter.CreateBlur(SKBlurStyle.Normal, 3.2f);
    private readonly SKPaint _lyricGlowPaint = new() { IsAntialias = true };
    private SKFont _musicTitleFont = null!;
    private SKFont _musicArtistFont = null!;
    private SKFont _musicSmallFont = null!;
    private readonly Dictionary<(int Codepoint, int StyleKey), SKTypeface?> _fallbackTypefaceCache = new();
    private readonly Dictionary<(nint TypefaceHandle, float Size), SKFont> _fallbackFontCache = new();
    private readonly List<(string Text, SKFont Font)> _textRuns = new(8);
    private float _activeMusicFontScale = -1f;

    private readonly SKPaint _fillPaint;
    private readonly SKPaint _shaderPaint;
    private readonly SKPaint _borderPaint;
    private readonly SKPaint _strokePaint;
    private readonly SKPaint _dotPaint;
    private readonly SKPaint _textPaint;
    private readonly SKPaint _chipBgPaint;
    private readonly SKPaint _chipBorderPaint;
    private readonly SKPaint _imagePaint;
    private readonly SKPaint _iconPaint;
    private readonly SKPaint _transitionLayerPaint;
    private readonly SKImageFilter _glassTextShadow =
        SKImageFilter.CreateDropShadow(0f, 1f, 2.2f, 2.2f, new SKColor(0, 0, 0, 120));
    private readonly SKImageFilter _gameNumbersShadow =
        SKImageFilter.CreateDropShadow(0f, 1f, 1.45f, 1.45f, new SKColor(0, 0, 0, 218));
    private readonly SKPath _pillPath = new();
    private readonly SKPath _borderPath = new();
    private readonly SKPath _clipPath = new();
    private readonly SKPath _iconPath = new();
    private readonly SKPath _wavePath = new();
    private readonly SKPath _petalPath = new();
    private readonly SKPath _glintPath = new();
    private readonly SKPath _ringGlyphPath = new();
    private readonly SKPath _badgeOuterPath = new();
    private readonly SKPath _badgeCutPath = new();
    private readonly SKPath _gameSparkLinePath = new();
    private readonly SKPath _gameSparkAreaPath = new();
    private readonly SKPaint _gameSparkPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round, StrokeWidth = 1.45f };
    private readonly SKPaint _gameRingPaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeWidth = 2.2f };

    private readonly float[] _opticalRectBuf = new float[4];
    private SKRuntimeEffectUniforms? _opticalUniforms;
    private SKRuntimeEffectChildren? _opticalChildren;
    private readonly float[] _candyRectBuf = new float[4];
    private SKRuntimeEffectUniforms? _candyUniforms;
    private readonly float[] _rimStopsBuf = new float[4];
    private readonly SKColor[] _rimColorsBuf = new SKColor[4];
    private readonly float[] _lowerEdgeStopsBuf = new float[3];
    private static readonly SKColor[] RimHighlightColors =
    {
        new(255, 255, 255, 65), SKColors.Transparent, new(255, 255, 255, 28), new(255, 255, 255, 78)
    };
    private static readonly SKColor[] CandyRimGradColors =
    {
        new(255, 209, 244), new(159, 168, 255), new(136, 247, 242)
    };
    private static readonly float[] CandyRimGradStops = { 0f, 0.5f, 1f };
    private static readonly SKColor[] LowerEdgeColorsLight =
    {
        SKColors.Transparent, SKColors.Transparent, new(10, 14, 24, 30)
    };
    private static readonly SKColor[] LowerEdgeColorsDark =
    {
        SKColors.Transparent, SKColors.Transparent, new(0, 0, 0, 56)
    };
    private SKRectI _prevClearPhysBounds;
    private IslandMode _prevClearMode;
    private NotchThemePreset _prevClearTheme;

    private SKFont? _gameLabelFont;
    private SKFont? _gameValueFont;
    private SKFont? _gameSubFont;
    private SKImage? _cachedGameStripShell;
    private (NotchThemePreset Preset, SKColor Bg, SKColor Border, IslandMode Mode, int PhysW, int PhysH, float Radius, float Fillet, float Dpi) _cachedGameStripShellKey;

    private SKImage? _lastAlbumArtSource;
    private SKImage? _cachedAlbumArtBackdrop;
    private SKImage? _prevCoverSnapshot;
    private SKImage? _currentCoverSource;
    private long _coverTransitionStartTicks;
    private int _lastLyricIdx = -1;
    private string? _lastLyricTrackKey;
    private long _lyricTransitionStartTicks;
    private TimeSpan _lyricLineStartedAt;

    private SKBitmap _bitmap;
    private int _pixelWidth;
    private int _pixelHeight;

    public NotchRenderer(nint hwnd, int pixelWidth, int pixelHeight)
    {
        _pixelWidth = Math.Max(1, pixelWidth);
        _pixelHeight = Math.Max(1, pixelHeight);

        D3D11CreateDevice(
            null,
            DriverType.Hardware,
            DeviceCreationFlags.BgraSupport,
            new[] { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 },
            out _d3dDevice!,
            out _d3dContext!).CheckError();

        using var dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
        using var adapter = dxgiDevice.GetAdapter();
        using var factory = adapter.GetParent<IDXGIFactory2>();

        var swapDesc = new SwapChainDescription1
        {
            Width = (uint)_pixelWidth,
            Height = (uint)_pixelHeight,
            Format = Format.B8G8R8A8_UNorm,
            Stereo = false,
            SampleDescription = new SampleDescription(1, 0),
            BufferUsage = Usage.RenderTargetOutput,
            BufferCount = 2,
            Scaling = Scaling.Stretch,
            SwapEffect = SwapEffect.FlipSequential,
            AlphaMode = AlphaMode.Premultiplied
        };

        _swapChain = factory.CreateSwapChainForComposition(_d3dDevice, swapDesc);
        _glassHost = new CompositionGlassHost(hwnd, _d3dDevice, _d3dContext, _swapChain, _pixelWidth, _pixelHeight);
        _opticalBackdrop = new DxgiOpticalBackdropService(_d3dDevice, _d3dContext);

        EnsureFonts("Segoe UI", 1f, "");

        _fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _shaderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _borderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        _strokePaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeCap = SKStrokeCap.Round, StrokeJoin = SKStrokeJoin.Round };
        _dotPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _textPaint = new SKPaint { IsAntialias = true };
        _chipBgPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _chipBorderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        _imagePaint = new SKPaint { IsAntialias = true };
        _iconPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _transitionLayerPaint = new SKPaint();

        _bitmap = CreateBitmap(_pixelWidth, _pixelHeight);
    }

    private void EnsureFonts(string familyName, float musicScale, string? lyricsFamilyName = null)
    {
        string target = ResolveUiFontFamily(familyName);
        string lyricsTarget = string.IsNullOrWhiteSpace(lyricsFamilyName) ? target : lyricsFamilyName.Trim();
        float scale = Math.Clamp(musicScale, 0.75f, 1.6f);
        if (string.Equals(target, _activeFontFamily, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(lyricsTarget, _activeLyricsFontFamily, StringComparison.OrdinalIgnoreCase) &&
            MathF.Abs(scale - _activeMusicFontScale) < 0.005f)
        {
            return;
        }

        _activeFontFamily = target;
        _activeLyricsFontFamily = lyricsTarget;
        _activeMusicFontScale = scale;

        _compactFont?.Dispose();
        _headerFont?.Dispose();
        _notifTitleFont?.Dispose();
        _subFont?.Dispose();
        _smallFont?.Dispose();
        _smallMediumFont?.Dispose();
        _widgetTitleFont?.Dispose();
        _widgetSubFont?.Dispose();
        _notifBodyFont?.Dispose();
        _bigClockFont?.Dispose();
        _lyricActiveFont?.Dispose();
        _lyricSubFont?.Dispose();
        _lyricSemiBoldTypeface?.Dispose();
        _lyricRegularTypeface?.Dispose();
        _musicTitleFont?.Dispose();
        _musicArtistFont?.Dispose();
        _musicSmallFont?.Dispose();
        _gameLabelFont?.Dispose();
        _gameValueFont?.Dispose();
        _gameSubFont?.Dispose();
        _regularTypeface?.Dispose();
        _mediumTypeface?.Dispose();
        _semiBoldTypeface?.Dispose();
        _boldTypeface?.Dispose();

        _boldTypeface = SKTypeface.FromFamilyName(
            target,
            new SKFontStyle(SKFontStyleWeight.Bold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _semiBoldTypeface = SKTypeface.FromFamilyName(
            target,
            new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _mediumTypeface = SKTypeface.FromFamilyName(
            target,
            new SKFontStyle(SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _regularTypeface = SKTypeface.FromFamilyName(target, SKFontStyle.Normal);
        _emojiTypeface ??= SKTypeface.FromFamilyName("Segoe UI Emoji") ?? SKFontManager.Default.MatchCharacter(0x1F525);

        _compactFont = CreateRendererFont(_semiBoldTypeface, 12f);
        _headerFont = CreateRendererFont(_semiBoldTypeface, 19f);
        _notifTitleFont = CreateRendererFont(_semiBoldTypeface, 13f);
        _notifBodyFont = CreateRendererFont(_regularTypeface, 12.5f);
        _subFont = CreateRendererFont(_regularTypeface, 13f);
        _smallFont = CreateRendererFont(_regularTypeface, 11.5f);
        _smallMediumFont = CreateRendererFont(_semiBoldTypeface, 11.2f);
        _widgetTitleFont = CreateRendererFont(_semiBoldTypeface, 13f);
        _widgetSubFont = CreateRendererFont(_regularTypeface, 12f);
        _bigClockFont = CreateRendererFont(_semiBoldTypeface, 24f);
        _lyricSemiBoldTypeface = SKTypeface.FromFamilyName(
            lyricsTarget,
            new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _lyricRegularTypeface = SKTypeface.FromFamilyName(lyricsTarget, SKFontStyle.Normal);
        _lyricActiveFont = CreateRendererFont(_lyricSemiBoldTypeface ?? _semiBoldTypeface, 16f);
        _lyricSubFont = CreateRendererFont(_lyricRegularTypeface ?? _regularTypeface, 12f);
        _musicTitleFont = CreateRendererFont(_semiBoldTypeface, 20.5f * scale);
        _musicArtistFont = CreateRendererFont(_regularTypeface, 13.5f * scale);
        _musicSmallFont = CreateRendererFont(_regularTypeface, 11.5f * scale);
        _gameLabelFont = CreateRendererFont(_mediumTypeface, 9.2f);
        _gameValueFont = CreateRendererFont(_semiBoldTypeface, 11.5f);
        _gameSubFont = CreateRendererFont(_semiBoldTypeface, 9.6f);
    }

    private static string ResolveUiFontFamily(string? requested)
    {
        string name = string.IsNullOrWhiteSpace(requested) ? "Segoe UI" : requested.Trim();
        if (!string.Equals(name, "Segoe UI", StringComparison.OrdinalIgnoreCase))
        {
            return name;
        }

        if (_defaultUiFamily is null)
        {
            string? picked = null;
            foreach (string candidate in new[] { "Segoe UI Variable", "Segoe UI Variable Text" })
            {
                foreach (string installed in SKFontManager.Default.FontFamilies)
                {
                    if (string.Equals(installed, candidate, StringComparison.OrdinalIgnoreCase))
                    {
                        picked = candidate;
                        break;
                    }
                }
                if (picked is not null) break;
            }
            _defaultUiFamily = picked ?? "Segoe UI";
        }

        return _defaultUiFamily;
    }

    private static SKFont CreateRendererFont(SKTypeface typeface, float size) => new(typeface, size, 1f, 0f)
    {
        Edging = SKFontEdging.Antialias,
        Subpixel = true,
        Hinting = SKFontHinting.Slight
    };

    public void Resize(int pixelWidth, int pixelHeight)
    {
        int w = Math.Max(1, pixelWidth);
        int h = Math.Max(1, pixelHeight);
        if (w == _pixelWidth && h == _pixelHeight)
        {
            return;
        }

        _pixelWidth = w;
        _pixelHeight = h;
        _prevClearPhysBounds = SKRectI.Empty;

        _d3dContext.ClearState();
        _swapChain.ResizeBuffers(2, (uint)_pixelWidth, (uint)_pixelHeight, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _glassHost.Resize(_pixelWidth, _pixelHeight);
        _cachedGameStripShell?.Dispose();
        _cachedGameStripShell = null;
        _bitmap.Dispose();
        _bitmap = CreateBitmap(_pixelWidth, _pixelHeight);
    }

    public bool RefreshOpticalBackdrop(int screenX, int screenY, int width, int height, bool forceCapture) =>
        _opticalBackdrop.TryCapture(screenX, screenY, width, height, forceCapture);

    public void ClearOpticalBackdrop()
    {
        _opticalBackdrop.ClearCachedFrame();
        _opticalShader?.Dispose();
        _opticalShader = null;
        _opticalSharpShader?.Dispose();
        _opticalSharpShader = null;
        _opticalSoftShader?.Dispose();
        _opticalSoftShader = null;
        _opticalShaderSharpSource = null;
        _cachedOpticalSharp?.Dispose();
        _cachedOpticalSharp = null;
        _cachedOpticalSoft?.Dispose();
        _cachedOpticalSoft = null;
        _lastOpticalSource = null;
        _lastOpticalBlur = -1f;
    }

    /// <summary>
    /// Releases idle Skia/DXGI cached bitmaps and purges Skia's native scratch cache to keep idle RAM low.
    /// </summary>
    public void TrimIdleCaches(bool releaseOpticalBackdrop, bool releaseAlbumBackdrop)
    {
        if (releaseOpticalBackdrop)
        {
            ClearOpticalBackdrop();
        }

        if (releaseAlbumBackdrop && _cachedAlbumArtBackdrop is not null)
        {
            _cachedAlbumArtBackdrop.Dispose();
            _cachedAlbumArtBackdrop = null;
            _lastAlbumArtSource = null;
        }

        if (releaseAlbumBackdrop)
        {
            _currentCoverSource = null;
        }

        if (_prevCoverSnapshot is not null)
        {
            _prevCoverSnapshot.Dispose();
            _prevCoverSnapshot = null;
        }

        SKGraphics.PurgeResourceCache();
    }

    public NotchHitLayout Render(NotchRenderFrame frame)
    {
        EnsureFonts(frame.FontFamily, frame.MusicScale, frame.LyricsFontFamily);
        CollapsedStopRecordRect = SKRect.Empty;

        using var canvas = new SKCanvas(_bitmap);

        float logicalCanvasW = _pixelWidth / frame.DpiScale;
        float left = (logicalCanvasW - frame.Width) / 2f;
        float top = frame.TopMargin;
        var rect = new SKRect(left, top, left + frame.Width, top + frame.Height);

        bool useConcave = frame.Mode == IslandMode.Notch && frame.FilletRadius > 0.5f && frame.Height > 10f;
        float activeFillet = useConcave
            ? MathF.Min(frame.FilletRadius, MathF.Max(0f, (frame.Height - 6f) * 0.35f))
            : 0f;

        float clearBleed = 28f + MathF.Max(activeFillet * 1.4f, frame.Width * 0.04f);
        var curClearPhys = new SKRectI(
            Math.Max(0, (int)MathF.Floor((left - clearBleed) * frame.DpiScale)),
            Math.Max(0, (int)MathF.Floor(MathF.Max(0f, top - 16f) * frame.DpiScale)),
            Math.Min(_pixelWidth, (int)MathF.Ceiling((left + frame.Width + clearBleed) * frame.DpiScale)),
            Math.Min(_pixelHeight, (int)MathF.Ceiling((top + frame.Height + 28f) * frame.DpiScale)));
        if (_prevClearPhysBounds.IsEmpty || frame.Mode != _prevClearMode || frame.ThemePreset != _prevClearTheme)
        {
            canvas.Clear(SKColors.Transparent);
        }
        else
        {
            var clearUnion = SKRectI.Union(_prevClearPhysBounds, curClearPhys);
            canvas.Save();
            canvas.ClipRect(new SKRect(clearUnion.Left, clearUnion.Top, clearUnion.Right, clearUnion.Bottom));
            canvas.Clear(SKColors.Transparent);
            canvas.Restore();
        }
        _prevClearPhysBounds = curClearPhys;
        _prevClearMode = frame.Mode;
        _prevClearTheme = frame.ThemePreset;

        canvas.Save();
        canvas.Scale(frame.DpiScale, frame.DpiScale);

        BuildShellPath(_pillPath, _borderPath, rect, frame.Mode, frame.CornerRadius, activeFillet);

        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        bool useLiveGlass = frame.UseLiveGlass && !isLight;

        if (frame.IsGameStripActive)
        {
            // Keep CompositionGlassHost disabled while gaming so DWM preserves hardware MPO / DirectFlip.
            _glassHost.UpdateGlass(
                enabled: false,
                enableEdgeRefraction: false,
                blurPx: 0f,
                layerOpacity: 1f,
                pillPath: _pillPath,
                borderPath: _borderPath,
                logicalRect: rect,
                cornerRadius: frame.CornerRadius,
                filletRadius: activeFillet,
                dpiScale: frame.DpiScale,
                isNotch: frame.Mode == IslandMode.Notch);

            DrawGameStrip(canvas, rect, activeFillet, frame);
            canvas.Restore();
            canvas.Flush();
            PresentFrame();
            return default;
        }

        byte handleAlpha = (byte)Math.Clamp((int)MathF.Round(frame.HandleProgress * 255f), 0, 255);
        if (handleAlpha == 255 && frame.ExpandProgress < 0.04f)
        {
            _glassHost.UpdateGlass(
                enabled: false,
                enableEdgeRefraction: false,
                blurPx: 0f,
                layerOpacity: 0f,
                pillPath: _pillPath,
                borderPath: _borderPath,
                logicalRect: rect,
                cornerRadius: frame.CornerRadius,
                filletRadius: activeFillet,
                dpiScale: frame.DpiScale,
                isNotch: frame.Mode == IslandMode.Notch);

            DrawHiddenHandle(canvas, rect, frame, handleAlpha);
            canvas.Restore();
            canvas.Flush();
            PresentFrame();
            return default;
        }

        if (!useLiveGlass && (_cachedOpticalSharp is not null || _cachedOpticalSoft is not null || _opticalBackdrop.Latest is not null))
        {
            ClearOpticalBackdrop();
        }

        bool useOpticalDxgi = useLiveGlass && _opticalBackdrop.Latest is not null;

        bool isEdgeRefractPreset = frame.ThemePreset != NotchThemePreset.Acrylic;
        _glassHost.UpdateGlass(
            enabled: useLiveGlass && !useOpticalDxgi,
            enableEdgeRefraction: isEdgeRefractPreset,
            blurPx: Math.Clamp(frame.GlassBlurRadius, 0f, 36f),
            layerOpacity: (255 - handleAlpha) / 255f,
            pillPath: _pillPath,
            borderPath: _borderPath,
            logicalRect: rect,
            cornerRadius: frame.CornerRadius,
            filletRadius: activeFillet,
            dpiScale: frame.DpiScale,
            isNotch: frame.Mode == IslandMode.Notch);

        bool fadeSurface = handleAlpha > 0;
        if (fadeSurface)
        {
            _transitionLayerPaint.Color = new SKColor(255, 255, 255, (byte)(255 - handleAlpha));
            canvas.SaveLayer(_transitionLayerPaint);
        }

        // Clip interior effects & content cleanly to shell shape
        canvas.Save();
        canvas.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);

        if (useOpticalDxgi)
        {
            DrawOpticalLiquidGlass(canvas, rect, activeFillet, frame);
        }

        _fillPaint.Color = frame.BackgroundColor;
        canvas.DrawPath(_pillPath, _fillPaint);

        DrawAlbumArtBackdrop(canvas, rect, activeFillet, frame);

        DrawSurfaceOverlays(canvas, rect, frame);
        DrawAmbientThemeEffects(canvas, rect, frame);

        bool isSettledAnim = frame.ExpandProgress <= 0.03f || frame.ExpandProgress >= 0.96f;
        bool isTabSettled = frame.TabTransitionProgress >= 0.99f;
        bool applyGlassTextShadow = useLiveGlass && !isLight && isSettledAnim && isTabSettled;
        if (applyGlassTextShadow)
        {
            _textPaint.ImageFilter = _glassTextShadow;
            _iconPaint.ImageFilter = _glassTextShadow;
            _strokePaint.ImageFilter = _glassTextShadow;
        }

        NotchHitLayout hitLayout = DrawContent(canvas, rect, frame);

        if (applyGlassTextShadow)
        {
            _textPaint.ImageFilter = null;
            _iconPaint.ImageFilter = null;
            _strokePaint.ImageFilter = null;
        }

        canvas.Restore();

        DrawGlassRim(canvas, rect, activeFillet, frame, useLiveGlass, isLight);

        if (fadeSurface)
        {
            canvas.Restore();
            DrawHiddenHandle(canvas, rect, frame, handleAlpha);
        }

        canvas.Restore();
        canvas.Flush();

        PresentFrame();
        return hitLayout;
    }

    private static readonly float[] OpticalSharpVibrancy = CreateSaturationMatrix(1.42f);
    private static readonly float[] OpticalSoftVibrancy = CreateSaturationMatrix(1.48f);

    private void DrawOpticalLiquidGlass(SKCanvas canvas, SKRect rect, float fillet, NotchRenderFrame frame)
    {
        OpticalBackdropSnapshot? snap = _opticalBackdrop.Latest;
        if (snap is null)
        {
            return;
        }

        float blurScale = frame.ThemePreset == NotchThemePreset.CandyGlass ? 1.18f : 1f;
        float blurPx = Math.Clamp(frame.GlassBlurRadius * blurScale, 0f, 36f);

        EnsureOpticalBackdropCache(snap.Image, blurPx);
        if (_cachedOpticalSoft is null || _cachedOpticalSharp is null)
        {
            return;
        }

        float padL = snap.PadLeft / frame.DpiScale;
        float padT = snap.PadTop / frame.DpiScale;
        float padR = snap.PadRight / frame.DpiScale;
        float padB = snap.PadBottom / frame.DpiScale;
        float logicalW = _pixelWidth / frame.DpiScale;
        float logicalH = _pixelHeight / frame.DpiScale;
        var destRect = new SKRect(-padL, -padT, logicalW + padR, logicalH + padB);

        if (LiquidGlassOpticalEffect is not null)
        {
            var sharpMatrix = SKMatrix.CreateScaleTranslation(
                destRect.Width / _cachedOpticalSharp.Width,
                destRect.Height / _cachedOpticalSharp.Height,
                destRect.Left,
                destRect.Top);
            var softMatrix = SKMatrix.CreateScaleTranslation(
                destRect.Width / _cachedOpticalSoft.Width,
                destRect.Height / _cachedOpticalSoft.Height,
                destRect.Left,
                destRect.Top);

            if (_opticalSharpShader is null || _opticalSoftShader is null ||
                !ReferenceEquals(_opticalShaderSharpSource, _cachedOpticalSharp) ||
                !_opticalShaderDest.Equals(destRect))
            {
                _opticalSharpShader?.Dispose();
                _opticalSoftShader?.Dispose();
                _opticalSharpShader = _cachedOpticalSharp.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling, sharpMatrix);
                _opticalSoftShader = _cachedOpticalSoft.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling, softMatrix);
                _opticalShaderSharpSource = _cachedOpticalSharp;
                _opticalShaderDest = destRect;
                _opticalShader?.Dispose();
                _opticalShader = null;
            }

            float uRadius = Math.Clamp(frame.CornerRadius, 0f, MathF.Min(rect.Width, rect.Height) * 0.5f);
            float uTopOpen = frame.Mode == IslandMode.Notch ? 1f : 0f;
            float uBezelStr = frame.ThemePreset switch
            {
                NotchThemePreset.Glass => 1f,
                NotchThemePreset.CandyGlass => 0.94f,
                NotchThemePreset.Acrylic => 0.25f,
                _ => 0.45f
            };
            float uChromatic = frame.ThemePreset switch
            {
                NotchThemePreset.CandyGlass => 1.55f,
                NotchThemePreset.Glass => 1.05f,
                NotchThemePreset.Acrylic => 0.20f,
                _ => 0.45f
            };
            var uniformKey = (rect, uRadius, uTopOpen, fillet, uBezelStr, uChromatic);
            if (_opticalShader is null || !_opticalShaderKey.Equals(uniformKey))
            {
                _opticalRectBuf[0] = rect.Left;
                _opticalRectBuf[1] = rect.Top;
                _opticalRectBuf[2] = rect.Right;
                _opticalRectBuf[3] = rect.Bottom;

                _opticalUniforms ??= new SKRuntimeEffectUniforms(LiquidGlassOpticalEffect);
                _opticalUniforms["uRect"] = _opticalRectBuf;
                _opticalUniforms["uRadius"] = uRadius;
                _opticalUniforms["uTopOpen"] = uTopOpen;
                _opticalUniforms["uFillet"] = fillet;
                _opticalUniforms["uBezelStr"] = uBezelStr;
                _opticalUniforms["uChromatic"] = uChromatic;

                _opticalChildren ??= new SKRuntimeEffectChildren(LiquidGlassOpticalEffect);
                _opticalChildren["uSharp"] = _opticalSharpShader;
                _opticalChildren["uSoft"] = _opticalSoftShader;

                _opticalShader?.Dispose();
                _opticalShader = LiquidGlassOpticalEffect.ToShader(_opticalUniforms, _opticalChildren);
                _opticalShaderKey = uniformKey;
            }

            _shaderPaint.Shader = _opticalShader;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
            return;
        }

        _imagePaint.Color = SKColors.White;
        canvas.DrawImage(_cachedOpticalSoft, destRect, LinearSampling, _imagePaint);
    }

    private void EnsureOpticalBackdropCache(SKImage source, float blurPx)
    {
        if (ReferenceEquals(_lastOpticalSource, source) &&
            MathF.Abs(_lastOpticalBlur - blurPx) < 0.1f &&
            _cachedOpticalSharp is not null &&
            _cachedOpticalSoft is not null)
        {
            return;
        }

        _cachedOpticalSharp?.Dispose();
        _cachedOpticalSoft?.Dispose();
        _cachedOpticalSharp = null;
        _cachedOpticalSoft = null;
        _lastOpticalSource = source;
        _lastOpticalBlur = blurPx;

        // 1. Crisp vibrant copy (full resolution for glossy bevel edge clarity)
        var sharpInfo = new SKImageInfo(source.Width, source.Height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var sharpSurface = SKSurface.Create(sharpInfo))
        {
            if (sharpSurface is not null)
            {
                using var sat = SKColorFilter.CreateColorMatrix(OpticalSharpVibrancy);
                using var p = new SKPaint { IsAntialias = true, ColorFilter = sat };
                sharpSurface.Canvas.DrawImage(source, new SKRect(0, 0, sharpInfo.Width, sharpInfo.Height), LinearSampling, p);
                _cachedOpticalSharp = sharpSurface.Snapshot();
            }
        }

        // 2. Soft crystal-clear glass center (0.5x downscale for silky bokeh + 4x faster blur)
        int halfW = Math.Max(4, source.Width / 2);
        int halfH = Math.Max(4, source.Height / 2);
        var softInfo = new SKImageInfo(halfW, halfH, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using (var softSurface = SKSurface.Create(softInfo))
        {
            if (softSurface is not null)
            {
                // Half-resolution buffer already halves pixel distance; 0.36x avoids flat grey over-blur
                float sigma = blurPx <= 0.25f ? 0f : blurPx * 0.36f;
                using var blur = sigma > 0.1f ? SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp) : null;
                using var sat = SKColorFilter.CreateColorMatrix(OpticalSoftVibrancy);
                using var p = new SKPaint { IsAntialias = true, ImageFilter = blur, ColorFilter = sat };
                softSurface.Canvas.DrawImage(source, new SKRect(0, 0, halfW, halfH), LinearSampling, p);
                _cachedOpticalSoft = softSurface.Snapshot();
            }
        }
    }

    private void DrawAlbumArtBackdrop(SKCanvas canvas, SKRect rect, float fillet, NotchRenderFrame frame)
    {
        if (!frame.AmbientAlbumArt || !frame.Media.HasSession || frame.Media.AlbumArt is not SKImage albumArt || frame.IsAlertBannerActive || frame.HudPopup.IsActive || frame.Launcher.IsRecording)
        {
            return;
        }

        bool isCollapsed = frame.ExpandProgress < 0.12f;
        if (!isCollapsed && frame.ActiveTab != NotchTab.Music)
        {
            return;
        }

        SKImage? backdrop = GetOrBuildAlbumArtBackdrop(albumArt);
        if (backdrop is null)
        {
            return;
        }

        float pad = frame.Mode == IslandMode.Notch && fillet > 0.5f ? fillet + 2f : 0f;
        var coverRect = new SKRect(rect.Left - pad, rect.Top, rect.Right + pad, rect.Bottom);

        if (isCollapsed)
        {
            byte alpha = frame.UseLiveGlass
                ? (byte)Math.Clamp((int)MathF.Round(46f + frame.BackgroundColor.Alpha * 0.42f), 46, 138)
                : (byte)138;
            _imagePaint.Color = new SKColor(255, 255, 255, alpha);
            canvas.DrawImage(backdrop, coverRect, LinearSampling, _imagePaint);
            _imagePaint.Color = SKColors.White;
            return;
        }

        float expandBlend = Math.Clamp((frame.ExpandProgress - 0.12f) / 0.45f, 0f, 1f);
        float alphaValue = frame.UseLiveGlass
            ? Math.Clamp(78f + frame.BackgroundColor.Alpha * 0.52f, 78f, 206f)
            : 215f;
        byte expandedAlpha = (byte)(alphaValue * expandBlend);
        float driftX = frame.Media.IsPlaying ? MathF.Sin(frame.AnimationPhase * 0.34f) * 11f : 0f;
        float driftY = frame.Media.IsPlaying ? MathF.Cos(frame.AnimationPhase * 0.24f) * 5f : 0f;
        var expandedRect = new SKRect(coverRect.Left - 14f + driftX, coverRect.Top - 8f + driftY, coverRect.Right + 14f + driftX, coverRect.Bottom + 8f + driftY);
        _imagePaint.Color = new SKColor(255, 255, 255, expandedAlpha);
        canvas.DrawImage(backdrop, expandedRect, LinearSampling, _imagePaint);

        _imagePaint.Color = SKColors.White;
    }

    private static readonly float[] VibrancyColorMatrix = CreateDeepVibrancyMatrix(1.68f, 0.78f);

    private static float[] CreateSaturationMatrix(float sat) => CreateDeepVibrancyMatrix(sat, 1f);

    private static float[] CreateDeepVibrancyMatrix(float sat, float gain)
    {
        float inv = 1f - sat;
        const float r = 0.2126f;
        const float g = 0.7152f;
        const float b = 0.0722f;
        float rInv = r * inv;
        float gInv = g * inv;
        float bInv = b * inv;
        return
        [
            (rInv + sat) * gain, gInv * gain,         bInv * gain,         0, 0,
            rInv * gain,         (gInv + sat) * gain, bInv * gain,         0, 0,
            rInv * gain,         gInv * gain,         (bInv + sat) * gain, 0, 0,
            0,                   0,                   0,                   1, 0
        ];
    }

    private SKImage? GetOrBuildAlbumArtBackdrop(SKImage source)
    {
        if (source is null || source.Handle == 0 || source.Width <= 0 || source.Height <= 0)
        {
            return null;
        }

        if (ReferenceEquals(_lastAlbumArtSource, source) && _cachedAlbumArtBackdrop is { Handle: not 0 })
        {
            return _cachedAlbumArtBackdrop;
        }

        _cachedGameStripShell?.Dispose();
        _cachedGameStripShell = null;
        _cachedAlbumArtBackdrop?.Dispose();
        _cachedAlbumArtBackdrop = null;
        _lastAlbumArtSource = source;

        const int width = 280;
        const int height = 160;
        using var surface = SKSurface.Create(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));
        if (surface is null)
        {
            return null;
        }

        // Apple Music-style isotropic velvety mesh: sample full artwork with mirrored Gaussian blur so all palette colors bloom smoothly without streaking
        using var blurFilter = SKImageFilter.CreateBlur(42f, 42f, SKShaderTileMode.Mirror);
        using var saturationFilter = SKColorFilter.CreateColorMatrix(VibrancyColorMatrix);
        using var paint = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = blurFilter,
            ColorFilter = saturationFilter
        };

        surface.Canvas.Clear(new SKColor(12, 13, 18, 255));
        surface.Canvas.DrawImage(source, new SKRect(-26f, -22f, width + 26f, height + 22f), LinearSampling, paint);

        // Soft cinema vignette scrim so white/bright album covers stay velvety & text/lyrics stay razor-legible
        using var scrim = SKShader.CreateRadialGradient(
            new SKPoint(width * 0.24f, height * 0.44f),
            width * 0.92f,
            new[]
            {
                new SKColor(8, 10, 16, 48),
                new SKColor(8, 10, 16, 128),
                new SKColor(6, 8, 12, 192)
            },
            new[] { 0f, 0.56f, 1f },
            SKShaderTileMode.Clamp);
        using var scrimPaint = new SKPaint { IsAntialias = true, Shader = scrim };
        surface.Canvas.DrawRect(new SKRect(0, 0, width, height), scrimPaint);

        _cachedAlbumArtBackdrop = surface.Snapshot();
        return _cachedAlbumArtBackdrop;
    }

    private void PresentFrame()
    {
        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _d3dContext.UpdateSubresource(backBuffer, 0, null, _bitmap.GetPixels(), (uint)_bitmap.RowBytes, 0);
        _swapChain.Present(0, PresentFlags.None);
    }

    private const float GameStripPadX = 12f;
    private const float GameStripDivGap = 12f;
    private const float GameStripBarW = 16f;
    private const float GameStripBarH = 3f;

    public static float MeasureGameStripWidth(
        bool showFps,
        bool showGpu,
        bool hasGpuLoad,
        bool hasGpuTemp,
        bool hasVram,
        bool showMicroDetails,
        bool showNetwork,
        bool showClock,
        bool showMicMuted,
        bool showRecording)
    {
        bool hasGpu = showGpu && (hasGpuLoad || hasGpuTemp || hasVram);
        float width = GameStripPadX * 2f;
        int modules = 0;

        if (showFps)
        {
            // Dot (8) + FPS digits (22) + "FPS" (20) + optional "· 16.6ms" (46)
            width += 50f + (showMicroDetails ? 46f : 0f);
            modules++;
        }

        if (hasGpu)
        {
            // "GPU" (22) + % (29) + optional °C (26) or VRAM (32) + optional hairline bar (21)
            float metricsW = (hasGpuLoad ? 29f : 0f) + (hasGpuTemp ? 26f : (hasVram && !hasGpuLoad ? 32f : 0f));
            width += 22f + MathF.Max(29f, metricsW) + (showMicroDetails && hasGpuLoad ? 5f + GameStripBarW : 0f);
            modules++;
        }

        // CPU (always shown): "CPU" (21) + % (29) + optional hairline bar (21)
        width += 50f + (showMicroDetails ? 5f + GameStripBarW : 0f);
        modules++;

        // RAM (always shown): "RAM" (23) + % (29) + optional ring (15)
        width += 52f + (showMicroDetails ? 15f : 0f);
        modules++;

        if (showNetwork)
        {
            width += 44f;
            modules++;
        }

        if (showMicMuted)
        {
            width += 13f;
            modules++;
        }

        if (showRecording)
        {
            width += 44f;
            modules++;
        }

        if (showClock)
        {
            width += 35f;
            modules++;
        }

        if (modules > 1)
        {
            width += (modules - 1) * GameStripDivGap;
        }

        return MathF.Ceiling(width);
    }

    private SKImage? GetOrBuildGameStripShell(SKRect rect, float fillet, NotchRenderFrame frame)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte minAlpha = isLight ? (byte)222 : (byte)190;
        SKColor effectiveBg = frame.BackgroundColor.WithAlpha(Math.Max(frame.BackgroundColor.Alpha, minAlpha));

        float earPad = frame.Mode == IslandMode.Notch && fillet > 0.5f ? fillet + 2f : 1f;
        float dpi = Math.Max(1f, frame.DpiScale);
        int physW = Math.Max(2, (int)MathF.Ceiling((rect.Width + earPad * 2f) * dpi));
        int physH = Math.Max(2, (int)MathF.Ceiling(rect.Height * dpi));

        var key = (frame.ThemePreset, effectiveBg, frame.BorderColor, frame.Mode, physW, physH, frame.CornerRadius, fillet, dpi);
        if (_cachedGameStripShell is { Handle: not 0 } && _cachedGameStripShellKey.Equals(key))
        {
            return _cachedGameStripShell;
        }

        _cachedGameStripShell?.Dispose();
        _cachedGameStripShell = null;

        var info = new SKImageInfo(physW, physH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            return null;
        }

        SKCanvas sc = surface.Canvas;
        sc.Clear(SKColors.Transparent);
        sc.Save();
        sc.Scale(dpi, dpi);

        var localRect = new SKRect(earPad, 0f, earPad + rect.Width, rect.Height);
        BuildShellPath(_pillPath, _borderPath, localRect, frame.Mode, frame.CornerRadius, fillet);

        bool shellSheen = NotchThemes.Get(frame.ThemePreset).HasGlassSheen || frame.ThemePreset == NotchThemePreset.Custom;
        NotchRenderFrame staticShellFrame = frame with
        {
            BackgroundColor = effectiveBg,
            AmbientAlbumArt = false,
            AnimationPhase = 0.35f,
            UseLiveGlass = shellSheen && !isLight
        };

        sc.Save();
        sc.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);
        _fillPaint.Color = effectiveBg;
        sc.DrawPath(_pillPath, _fillPaint);
        DrawSurfaceOverlays(sc, localRect, staticShellFrame);
        DrawAmbientThemeEffects(sc, localRect, staticShellFrame);
        sc.Restore();

        DrawGlassRim(sc, localRect, fillet, staticShellFrame, useLiveGlass: shellSheen && !isLight, isLight: isLight);
        sc.Restore();

        BuildShellPath(_pillPath, _borderPath, rect, frame.Mode, frame.CornerRadius, fillet);

        _cachedGameStripShell = surface.Snapshot();
        _cachedGameStripShellKey = key;
        return _cachedGameStripShell;
    }

    private void DrawGameStrip(SKCanvas canvas, SKRect rect, float fillet, NotchRenderFrame frame)
    {
        bool isGlassShell = frame.GameStripBackground == GameStripBackground.Glass;
        bool isLightSurface = isGlassShell && NotchThemes.IsLightTheme(frame.BackgroundColor);
        bool hasGameAlert = frame.Notifications.DueReminderBanner is not null || frame.Notifications.ActiveBanner is not null;
        float toastT = Math.Clamp((rect.Height - 28f) / 31f, 0f, 1f);
        float telemetryFade = hasGameAlert
            ? Math.Clamp(1f - toastT / 0.35f, 0f, 1f)
            : Math.Clamp(1f - toastT / 0.55f, 0f, 1f);
        float alertAlpha = hasGameAlert ? Math.Clamp((toastT - 0.35f) / 0.65f, 0f, 1f) : 0f;

        if (isGlassShell)
        {
            SKImage? shell = GetOrBuildGameStripShell(rect, fillet, frame);
            if (shell is { Handle: not 0 })
            {
                float earPad = frame.Mode == IslandMode.Notch && fillet > 0.5f ? fillet + 2f : 1f;
                float dpi = Math.Max(1f, frame.DpiScale);
                var dest = new SKRect(
                    rect.Left - earPad,
                    rect.Top,
                    rect.Left - earPad + shell.Width / dpi,
                    rect.Top + shell.Height / dpi);
                _imagePaint.Color = SKColors.White;
                canvas.DrawImage(shell, dest, LinearSampling, _imagePaint);
            }
        }
        else if (toastT > 0.02f)
        {
            // NumbersOnly keeps telemetry pure floating numbers at rest, then smoothly
            // materializes a clean matte obsidian Dynamic Island capsule for alerts.
            _fillPaint.Color = new SKColor(13, 14, 18, (byte)MathF.Round(224f * toastT));
            canvas.DrawPath(_pillPath, _fillPaint);
            _borderPaint.Shader = null;
            _borderPaint.StrokeWidth = 1f;
            _borderPaint.Color = new SKColor(255, 255, 255, (byte)MathF.Round(30f * toastT));
            canvas.DrawPath(frame.Mode == IslandMode.Notch ? _borderPath : _pillPath, _borderPaint);
        }

        SKColor ink = isGlassShell ? frame.TextColor : new SKColor(246, 248, 252, 255);
        SKColor labelColor = ink.WithAlpha(isLightSurface ? (byte)158 : (byte)138);
        SKColor subValueColor = ink.WithAlpha(isLightSurface ? (byte)176 : (byte)162);
        SKColor valueColor = ink.WithAlpha(246);
        SKColor trackColor = ink.WithAlpha(isLightSurface ? (byte)42 : (byte)36);
        SKColor dividerColor = ink.WithAlpha(isLightSurface ? (byte)38 : (byte)32);

        SKColor emerald = isLightSurface ? new SKColor(5, 150, 105) : new SKColor(52, 211, 153);
        SKColor amber = isLightSurface ? new SKColor(217, 119, 6) : new SKColor(251, 191, 36);
        SKColor crimson = isLightSurface ? new SKColor(220, 38, 38) : new SKColor(248, 113, 113);

        SKFont valFont = _gameValueFont ?? _compactFont;
        SKFont lblFont = _gameLabelFont ?? _smallFont;
        SKFont subFont = _gameSubFont ?? _smallMediumFont;

        bool showMicroDetails = frame.GameStripShowUsageBars;
        bool hasGpuLoad = frame.Status.GpuPercent.HasValue;
        bool hasGpuTemp = frame.Status.GpuTempC.HasValue;
        bool hasVram = frame.Status.VramUsedGb.HasValue;
        bool showGpu = frame.GameStripShowGpu && (hasGpuLoad || hasGpuTemp || hasVram);
        bool showFps = frame.GameStripShowFps && !(frame.Status.FpsPermissionDenied && frame.Status.Fps is null);
        bool showMicMuted = frame.Calls.MicInUse && frame.Calls.IsMicMuted;
        bool showRecording = frame.Launcher.IsRecording;

        float midY = rect.MidY + (frame.Mode == IslandMode.Notch ? -0.3f : 0f);
        float textY = midY + 4.0f;
        float subTextY = midY + 3.4f;
        float x = rect.Left + GameStripPadX;
        bool needDivider = false;

        canvas.Save();
        if (isGlassShell || toastT > 0.02f)
        {
            canvas.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);
        }
        else
        {
            _textPaint.ImageFilter = _gameNumbersShadow;
            _iconPaint.ImageFilter = _gameNumbersShadow;
            canvas.ClipRect(rect);
        }

        if (telemetryFade > 0.02f)
        {
            SKColor tLabel = labelColor.WithAlpha((byte)MathF.Round(labelColor.Alpha * telemetryFade));
            SKColor tSub = subValueColor.WithAlpha((byte)MathF.Round(subValueColor.Alpha * telemetryFade));
            SKColor tVal = valueColor.WithAlpha((byte)MathF.Round(valueColor.Alpha * telemetryFade));
            SKColor tTrack = trackColor.WithAlpha((byte)MathF.Round(trackColor.Alpha * telemetryFade));
            SKColor tDiv = dividerColor.WithAlpha((byte)MathF.Round(dividerColor.Alpha * telemetryFade));
            SKColor tEmerald = emerald.WithAlpha((byte)MathF.Round(emerald.Alpha * telemetryFade));
            SKColor tAmber = amber.WithAlpha((byte)MathF.Round(amber.Alpha * telemetryFade));
            SKColor tCrimson = crimson.WithAlpha((byte)MathF.Round(crimson.Alpha * telemetryFade));

            // 1. FPS hero module + optional frametime ms & hitch dot
            if (showFps)
            {
                int? fps = frame.Status.Fps;
                SKColor fpsAccent = fps is null
                    ? tLabel
                    : fps.Value >= 60 ? tEmerald : fps.Value >= 35 ? tAmber : tCrimson;

                _dotPaint.Color = fpsAccent;
                canvas.DrawCircle(x + 2.2f, midY, 2.2f, _dotPaint);

                string fpsVal = fps is int f ? f.ToString() : "--";
                _textPaint.Color = fps.HasValue ? tVal : tLabel;
                canvas.DrawText(fpsVal, x + 30f, textY, SKTextAlign.Right, valFont, _textPaint);

                _textPaint.Color = tLabel;
                canvas.DrawText("FPS", x + 33f, subTextY, SKTextAlign.Left, lblFont, _textPaint);
                x += 50f;

                if (showMicroDetails)
                {
                    bool hitch = fps is int curFps && frame.Status.OnePercentLowFps is int lowFps && lowFps < curFps * 0.60f;
                    string ftText = frame.Status.FrameTimeMs is float ft ? $"{ft:0.0}ms" : " --.-ms";
                    _textPaint.Color = hitch ? tAmber : tSub;
                    canvas.DrawText(ftText, x + 44f, subTextY, SKTextAlign.Right, subFont, _textPaint);
                    x += 46f;
                }

                needDivider = true;
            }

            // 2. GPU module (load %, temp °C or VRAM GB, optional micro capsule bar)
            if (showGpu)
            {
                if (needDivider)
                {
                    DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                    x += GameStripDivGap;
                }

                _textPaint.Color = tLabel;
                canvas.DrawText("GPU", x, subTextY, SKTextAlign.Left, lblFont, _textPaint);
                x += 22f;

                if (hasGpuLoad)
                {
                    _textPaint.Color = tVal;
                    canvas.DrawText($"{MathF.Round(frame.Status.GpuPercent!.Value):0}%", x + 27f, textY, SKTextAlign.Right, valFont, _textPaint);
                    x += 29f;
                }

                if (hasGpuTemp)
                {
                    int t = frame.Status.GpuTempC!.Value;
                    _textPaint.Color = t >= 92 ? tCrimson : t >= 82 ? tAmber : tSub;
                    canvas.DrawText($"{t}°", x + 24f, textY, SKTextAlign.Right, valFont, _textPaint);
                    x += 26f;
                }
                else if (hasVram && !hasGpuLoad)
                {
                    _textPaint.Color = tSub;
                    canvas.DrawText($"{frame.Status.VramUsedGb!.Value:0.0}G", x + 30f, textY, SKTextAlign.Right, valFont, _textPaint);
                    x += 32f;
                }

                if (showMicroDetails && hasGpuLoad)
                {
                    x += 5f;
                    SKColor barColor = hasGpuTemp && frame.Status.GpuTempC!.Value >= 92 ? tCrimson
                        : hasGpuTemp && frame.Status.GpuTempC!.Value >= 82 ? tAmber
                        : ink.WithAlpha((byte)MathF.Round((isLightSurface ? 204f : 208f) * telemetryFade));
                    DrawGameStripHairlineBar(canvas, x, midY, GameStripBarW, GameStripBarH, frame.Status.GpuPercent!.Value / 100f, barColor, tTrack);
                    x += GameStripBarW;
                }

                needDivider = true;
            }

            // 3. CPU module
            if (needDivider)
            {
                DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                x += GameStripDivGap;
            }
            _textPaint.Color = tLabel;
            canvas.DrawText("CPU", x, subTextY, SKTextAlign.Left, lblFont, _textPaint);
            float cpuPct = Math.Clamp(frame.Status.CpuPercent, 0f, 100f);
            _textPaint.Color = cpuPct >= 95f ? tCrimson : cpuPct >= 88f ? tAmber : tVal;
            canvas.DrawText($"{MathF.Round(cpuPct):0}%", x + 48f, textY, SKTextAlign.Right, valFont, _textPaint);
            x += 50f;
            if (showMicroDetails)
            {
                x += 5f;
                SKColor cpuBar = cpuPct >= 95f ? tCrimson : cpuPct >= 88f ? tAmber : ink.WithAlpha((byte)MathF.Round((isLightSurface ? 204f : 208f) * telemetryFade));
                DrawGameStripHairlineBar(canvas, x, midY, GameStripBarW, GameStripBarH, cpuPct / 100f, cpuBar, tTrack);
                x += GameStripBarW;
            }

            // 4. RAM module
            DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
            x += GameStripDivGap;
            _textPaint.Color = tLabel;
            canvas.DrawText("RAM", x, subTextY, SKTextAlign.Left, lblFont, _textPaint);
            float ramPct = Math.Clamp(frame.Status.RamPercent, 0f, 100f);
            _textPaint.Color = ramPct >= 92f ? tCrimson : tVal;
            canvas.DrawText($"{MathF.Round(ramPct):0}%", x + 50f, textY, SKTextAlign.Right, valFont, _textPaint);
            x += 52f;
            if (showMicroDetails)
            {
                x += 5f;
                SKColor ramRing = ramPct >= 92f ? tCrimson : ramPct >= 82f ? tAmber : ink.WithAlpha((byte)MathF.Round((isLightSurface ? 200f : 205f) * telemetryFade));
                DrawGameStripRamRing(canvas, x + 5.2f, midY, 5.0f, ramPct / 100f, ramRing, tTrack);
                x += 10f;
            }

            // 5. Network download speed (if enabled)
            if (frame.GameStripShowNetwork)
            {
                DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                x += GameStripDivGap;
                DrawGameStripDownArrow(canvas, x + 4.0f, midY, tLabel);
                float down = frame.Status.DownloadMbps;
                string netStr = down >= 10f ? $"{down:0}M" : down >= 1f ? $"{down:0.0}M" : $"{down * 1000f:0}K";
                _textPaint.Color = tSub;
                canvas.DrawText(netStr, x + 42f, subTextY, SKTextAlign.Right, subFont, _textPaint);
                x += 44f;
            }

            // 6. Conditional Mic Muted badge (0px overhead when inactive)
            if (showMicMuted)
            {
                DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                x += GameStripDivGap;
                DrawGameStripMutedMic(canvas, x + 6.5f, midY, tAmber);
                x += 13f;
            }

            // 7. Conditional Recording badge (0px overhead when inactive)
            if (showRecording)
            {
                DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                x += GameStripDivGap;
                _dotPaint.Color = tCrimson;
                canvas.DrawCircle(x + 3.0f, midY, 2.5f, _dotPaint);
                _textPaint.Color = tVal;
                canvas.DrawText(FormatTime(frame.Launcher.RecordingDuration), x + 42f, subTextY, SKTextAlign.Right, subFont, _textPaint);
                x += 44f;
            }

            // 8. Clock
            if (frame.GameStripShowClock)
            {
                DrawGameStripDivider(canvas, x + GameStripDivGap * 0.5f, midY, tDiv);
                DateTime now = frame.Status.LocalNow == default ? DateTime.Now : frame.Status.LocalNow;
                string timeText = frame.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
                _textPaint.Color = tVal;
                canvas.DrawText(timeText, rect.Right - GameStripPadX, textY, SKTextAlign.Right, valFont, _textPaint);
            }
        }

        if (alertAlpha > 0.02f)
        {
            DrawGameStripToastCard(canvas, rect, frame, alertAlpha, isGlassShell, isLightSurface, ink);
        }

        _textPaint.ImageFilter = null;
        _iconPaint.ImageFilter = null;
        canvas.Restore();
    }

    private void DrawGameStripToastCard(
        SKCanvas canvas,
        SKRect rect,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isGlassShell,
        bool isLightSurface,
        SKColor ink)
    {
        var prevTextFilter = _textPaint.ImageFilter;
        var prevIconFilter = _iconPaint.ImageFilter;
        if (!isGlassShell)
        {
            _textPaint.ImageFilter = null;
            _iconPaint.ImageFilter = null;
        }

        const float padX = 14f;
        const float iconSize = 34f;
        const float iconRadius = 9f;

        float cy = rect.MidY + (frame.Mode == IslandMode.Notch ? 0.5f : 0f);
        var ico = new SKRect(rect.Left + padX, cy - iconSize * 0.5f, rect.Left + padX + iconSize, cy + iconSize * 0.5f);
        float textL = ico.Right + 12f;
        float textR = rect.Right - padX;
        float line1Y = cy - 4.5f;
        float line2Y = cy + 12.5f;

        byte a96 = (byte)MathF.Round(245f * alphaFactor);
        byte a74 = (byte)MathF.Round(189f * alphaFactor);
        byte a52 = (byte)MathF.Round(133f * alphaFactor);
        byte a48 = (byte)MathF.Round(122f * alphaFactor);
        byte a255 = (byte)MathF.Round(255f * alphaFactor);

        SKFont titleFont = _notifTitleFont;
        SKFont bodyFont = _smallFont;
        SKFont subFont = _gameSubFont ?? _smallMediumFont;
        SKColor fpsColor = ink.WithAlpha(a48);
        SKColor borderHairline = isLightSurface
            ? new SKColor(0, 0, 0, (byte)MathF.Round(22f * alphaFactor))
            : new SKColor(255, 255, 255, (byte)MathF.Round(28f * alphaFactor));

        string? fpsTag = null;
        float fpsReserve = 0f;
        if (frame.GameStripShowFps && frame.Status.Fps is int liveFps)
        {
            fpsTag = $"{liveFps} FPS";
            fpsReserve = subFont.MeasureText(fpsTag) + 12f;
        }

        if (frame.Notifications.DueReminderBanner is ReminderItem rem)
        {
            var amber = new SKColor(245, 158, 11);
            _dotPaint.Color = amber.WithAlpha((byte)MathF.Round(41f * alphaFactor));
            canvas.DrawRoundRect(ico, iconRadius, iconRadius, _dotPaint);
            _borderPaint.Shader = null;
            _borderPaint.Color = amber.WithAlpha((byte)MathF.Round(88f * alphaFactor));
            _borderPaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(ico, iconRadius, iconRadius, _borderPaint);
            DrawLucideIcon(canvas, Lucide.Bell, ico.MidX, ico.MidY, 16f, amber.WithAlpha(a255), 1.85f);

            if (fpsTag is not null)
            {
                _textPaint.Color = fpsColor;
                canvas.DrawText(fpsTag, textR, line1Y, SKTextAlign.Right, subFont, _textPaint);
            }

            _textPaint.Color = amber.WithAlpha(a255);
            canvas.DrawText("REMINDER", textL, line1Y, SKTextAlign.Left, subFont, _textPaint);

            _textPaint.Color = ink.WithAlpha(a96);
            DrawTextWithFallback(
                canvas,
                FitTextWithEllipsis(rem.Title, titleFont, MathF.Max(40f, textR - textL)),
                textL, line2Y, SKTextAlign.Left, titleFont, _textPaint);
        }
        else if (frame.Notifications.ActiveBanner is MirroredNotification n)
        {
            bool isOtp = OtpCodeExtractor.TryExtract(n.Title, n.Body, out string otpCode);
            var emerald = new SKColor(16, 185, 129);

            if (n.AppIcon is { Handle: not 0 } appIco)
            {
                _dotPaint.Color = new SKColor(20, 23, 32, (byte)MathF.Round(232f * alphaFactor));
                canvas.DrawRoundRect(ico, iconRadius, iconRadius, _dotPaint);
                canvas.Save();
                _clipPath.Reset();
                _clipPath.AddRoundRect(ico, iconRadius, iconRadius);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
                _imagePaint.Color = SKColors.White.WithAlpha(a255);
                canvas.DrawImage(appIco, ico, LinearSampling, _imagePaint);
                _imagePaint.Color = SKColors.White;
                canvas.Restore();
                _borderPaint.Shader = null;
                _borderPaint.Color = isOtp ? emerald.WithAlpha((byte)MathF.Round(155f * alphaFactor)) : borderHairline;
                _borderPaint.StrokeWidth = 1f;
                canvas.DrawRoundRect(ico, iconRadius, iconRadius, _borderPaint);
            }
            else
            {
                bool isCodexBrand = n.AppName.Contains("Codex", StringComparison.OrdinalIgnoreCase) ||
                                    n.AppName.Contains("OpenAI", StringComparison.OrdinalIgnoreCase);
                SKColor badgeColor = isOtp
                    ? emerald
                    : isCodexBrand ? new SKColor(18, 22, 34) : ResolveAppBadgeColor(n.AppName);
                _dotPaint.Color = badgeColor.WithAlpha((byte)MathF.Round(240f * alphaFactor));
                canvas.DrawRoundRect(ico, iconRadius, iconRadius, _dotPaint);
                if (!TryDrawCuratedAppGlyph(canvas, ico, n.AppName, alphaFactor))
                {
                    string glyph = string.IsNullOrWhiteSpace(n.AppName) ? "!" : n.AppName.Trim()[0].ToString().ToUpperInvariant();
                    _textPaint.Color = SKColors.White.WithAlpha(a255);
                    canvas.DrawText(glyph, ico.MidX, ico.MidY + 4.8f, SKTextAlign.Center, titleFont, _textPaint);
                }
                _borderPaint.Shader = null;
                _borderPaint.Color = borderHairline;
                _borderPaint.StrokeWidth = 1f;
                canvas.DrawRoundRect(ico, iconRadius, iconRadius, _borderPaint);
            }

            string cleanApp = SanitizeNotificationText(n.AppName);
            string cleanTitle = SanitizeNotificationText(n.Title);
            string cleanBody = SanitizeNotificationText(n.Body);

            if (isOtp)
            {
                string otpFormatted = OtpCodeExtractor.FormatForDisplay(otpCode);
                float chipW = titleFont.MeasureText(otpFormatted) + 20f;
                var otpChip = new SKRect(textR - chipW, cy - 14f, textR, cy + 14f);
                SKColor chipAccent = frame.AccentColor.Alpha >= 140 ? frame.AccentColor : emerald;
                _dotPaint.Color = chipAccent.WithAlpha((byte)MathF.Round(41f * alphaFactor));
                canvas.DrawRoundRect(otpChip, 8f, 8f, _dotPaint);
                _borderPaint.Shader = null;
                _borderPaint.Color = chipAccent.WithAlpha((byte)MathF.Round(92f * alphaFactor));
                _borderPaint.StrokeWidth = 1f;
                canvas.DrawRoundRect(otpChip, 8f, 8f, _borderPaint);
                _textPaint.Color = ink.WithAlpha(a255);
                canvas.DrawText(otpFormatted, otpChip.MidX, otpChip.MidY + 4.5f, SKTextAlign.Center, titleFont, _textPaint);

                float otpTextMax = MathF.Max(40f, otpChip.Left - 10f - textL);
                string otpPrimary = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (!string.IsNullOrWhiteSpace(cleanApp) ? cleanApp : "Verification");
                _textPaint.Color = ink.WithAlpha(a96);
                DrawTextWithFallback(canvas, FitTextWithEllipsis(otpPrimary, titleFont, otpTextMax), textL, line1Y, SKTextAlign.Left, titleFont, _textPaint);

                string otpSub = string.IsNullOrWhiteSpace(cleanApp) || string.Equals(cleanApp, otpPrimary, StringComparison.OrdinalIgnoreCase)
                    ? "Code copied"
                    : $"Code copied \u00B7 {cleanApp}";
                _textPaint.Color = ink.WithAlpha((byte)MathF.Round(158f * alphaFactor));
                DrawTextWithFallback(canvas, FitTextWithEllipsis(otpSub, bodyFont, otpTextMax), textL, line2Y, SKTextAlign.Left, bodyFont, _textPaint);
            }
            else
            {
                if (fpsTag is not null)
                {
                    _textPaint.Color = fpsColor;
                    canvas.DrawText(fpsTag, textR, line1Y, SKTextAlign.Right, subFont, _textPaint);
                }

                float line1MaxW = MathF.Max(40f, textR - fpsReserve - textL);
                string primary = !string.IsNullOrWhiteSpace(cleanTitle) ? cleanTitle : (!string.IsNullOrWhiteSpace(cleanApp) ? cleanApp : "Notification");
                bool showInlineApp = !string.IsNullOrWhiteSpace(cleanApp) &&
                                     !string.Equals(cleanApp, primary, StringComparison.OrdinalIgnoreCase);

                if (showInlineApp)
                {
                    string appSuffix = $" \u00B7 {cleanApp}";
                    float appW = bodyFont.MeasureText(appSuffix);
                    float maxTitleW = MathF.Max(28f, line1MaxW - MathF.Min(appW, line1MaxW * 0.42f));
                    string fitTitle = FitTextWithEllipsis(primary, titleFont, maxTitleW);
                    _textPaint.Color = ink.WithAlpha(a96);
                    DrawTextWithFallback(canvas, fitTitle, textL, line1Y, SKTextAlign.Left, titleFont, _textPaint);

                    float afterTitle = textL + titleFont.MeasureText(fitTitle);
                    float remainAppW = line1MaxW - (afterTitle - textL);
                    if (remainAppW > 22f)
                    {
                        _textPaint.Color = ink.WithAlpha(a52);
                        DrawTextWithFallback(canvas, FitTextWithEllipsis(appSuffix, bodyFont, remainAppW), afterTitle, line1Y, SKTextAlign.Left, bodyFont, _textPaint);
                    }
                }
                else
                {
                    _textPaint.Color = ink.WithAlpha(a96);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(primary, titleFont, line1MaxW), textL, line1Y, SKTextAlign.Left, titleFont, _textPaint);
                }

                string secondary = !string.IsNullOrWhiteSpace(cleanBody)
                    ? cleanBody
                    : (!string.IsNullOrWhiteSpace(cleanApp) ? cleanApp : string.Empty);
                if (!string.IsNullOrWhiteSpace(secondary))
                {
                    _textPaint.Color = ink.WithAlpha(a74);
                    DrawTextWithFallback(
                        canvas,
                        FitTextWithEllipsis(secondary, bodyFont, MathF.Max(40f, textR - textL)),
                        textL, line2Y, SKTextAlign.Left, bodyFont, _textPaint);
                }
            }
        }

        _textPaint.ImageFilter = prevTextFilter;
        _iconPaint.ImageFilter = prevIconFilter;
    }

    private void DrawGameStripHairlineBar(SKCanvas canvas, float left, float midY, float width, float height, float ratio, SKColor fill, SKColor track)
    {
        float top = midY - height * 0.5f;
        float r = height * 0.5f;
        _chipBgPaint.Color = track;
        canvas.DrawRoundRect(new SKRect(left, top, left + width, top + height), r, r, _chipBgPaint);

        float fillW = Math.Clamp(ratio, 0.06f, 1f) * width;
        _chipBgPaint.Color = fill;
        canvas.DrawRoundRect(new SKRect(left, top, left + fillW, top + height), r, r, _chipBgPaint);
    }

    private void DrawGameStripMutedMic(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _gameSparkPaint.Shader = null;
        _gameSparkPaint.StrokeWidth = 1.25f;
        _gameSparkPaint.Color = color;
        canvas.DrawRoundRect(new SKRect(cx - 1.9f, cy - 4.4f, cx + 1.9f, cy + 0.6f), 1.9f, 1.9f, _gameSparkPaint);
        canvas.DrawArc(new SKRect(cx - 3.6f, cy - 1.6f, cx + 3.6f, cy + 3.0f), 0f, 180f, false, _gameSparkPaint);
        canvas.DrawLine(cx, cy + 3.0f, cx, cy + 4.8f, _gameSparkPaint);
        canvas.DrawLine(cx - 4.2f, cy + 4.2f, cx + 4.2f, cy - 4.2f, _gameSparkPaint);
    }

    private void DrawGameStripDivider(SKCanvas canvas, float cx, float midY, SKColor color)
    {
        _gameSparkPaint.Shader = null;
        _gameSparkPaint.StrokeWidth = 1f;
        _gameSparkPaint.Color = color;
        canvas.DrawLine(cx, midY - 6.5f, cx, midY + 6.5f, _gameSparkPaint);
    }

    private void DrawGameStripDownArrow(SKCanvas canvas, float cx, float midY, SKColor color)
    {
        _gameSparkPaint.Shader = null;
        _gameSparkPaint.StrokeWidth = 1.45f;
        _gameSparkPaint.Color = color;
        canvas.DrawLine(cx, midY - 4.2f, cx, midY + 3.8f, _gameSparkPaint);
        canvas.DrawLine(cx - 2.9f, midY + 1.1f, cx, midY + 4.1f, _gameSparkPaint);
        canvas.DrawLine(cx + 2.9f, midY + 1.1f, cx, midY + 4.1f, _gameSparkPaint);
    }

    private void DrawGameStripRamRing(SKCanvas canvas, float cx, float cy, float radius, float ratio, SKColor fill, SKColor track)
    {
        var oval = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);
        _gameRingPaint.Color = track;
        canvas.DrawOval(oval, _gameRingPaint);

        float sweep = Math.Clamp(ratio, 0.04f, 1f) * 360f;
        _gameRingPaint.Color = fill;
        canvas.DrawArc(oval, -90f, sweep, false, _gameRingPaint);
    }

    private void DrawGameStripSparkline(
        SKCanvas canvas,
        float left,
        float midY,
        float width,
        float height,
        float[]? history,
        float fallbackValue,
        float maxScale,
        SKColor startColor,
        SKColor endColor,
        bool isLightSurface)
    {
        float top = midY - height * 0.5f;
        float bottom = midY + height * 0.5f;
        float safeMax = MathF.Max(1f, maxScale);

        _gameSparkLinePath.Reset();
        _gameSparkAreaPath.Reset();

        int count = history is { Length: >= 2 } ? history.Length : 2;
        float stepX = width / (count - 1);

        for (int i = 0; i < count; i++)
        {
            float v = history is { Length: >= 2 } ? history[i] : fallbackValue;
            float norm = Math.Clamp(v / safeMax, 0.05f, 1f);
            float px = left + i * stepX;
            float py = bottom - norm * (height - 1.5f) - 0.75f;

            if (i == 0)
            {
                _gameSparkLinePath.MoveTo(px, py);
                _gameSparkAreaPath.MoveTo(px, bottom);
                _gameSparkAreaPath.LineTo(px, py);
            }
            else
            {
                _gameSparkLinePath.LineTo(px, py);
                _gameSparkAreaPath.LineTo(px, py);
            }
        }

        _gameSparkAreaPath.LineTo(left + width, bottom);
        _gameSparkAreaPath.Close();

        using var areaShader = SKShader.CreateLinearGradient(
            new SKPoint(left, top),
            new SKPoint(left, bottom),
            new[] { endColor.WithAlpha(isLightSurface ? (byte)64 : (byte)86), endColor.WithAlpha(4) },
            null,
            SKShaderTileMode.Clamp);
        _shaderPaint.Shader = areaShader;
        canvas.DrawPath(_gameSparkAreaPath, _shaderPaint);
        _shaderPaint.Shader = null;

        _gameSparkPaint.StrokeWidth = 1.45f;
        if (startColor != endColor)
        {
            using var strokeShader = SKShader.CreateLinearGradient(
                new SKPoint(left, midY),
                new SKPoint(left + width, midY),
                new[] { startColor, endColor },
                null,
                SKShaderTileMode.Clamp);
            _gameSparkPaint.Shader = strokeShader;
            canvas.DrawPath(_gameSparkLinePath, _gameSparkPaint);
            _gameSparkPaint.Shader = null;
        }
        else
        {
            _gameSparkPaint.Shader = null;
            _gameSparkPaint.Color = endColor;
            canvas.DrawPath(_gameSparkLinePath, _gameSparkPaint);
        }
    }

    private void DrawRecordingTopBar(SKCanvas canvas, SKRect rect, NotchRenderFrame frame, byte opacity)
    {
        const float barW = 148f;
        const float barH = 24f;
        bool notch = frame.Mode == IslandMode.Notch;
        float visualTop = notch ? rect.Top : rect.Top + 3f;
        float radius = notch ? 10f : 12f;
        var visible = new SKRect(rect.MidX - barW / 2f, visualTop, rect.MidX + barW / 2f, visualTop + barH);
        var drawn = new SKRect(visible.Left, visualTop - (notch ? radius : 0f), visible.Right, visible.Bottom);
        CollapsedStopRecordRect = visible;
        DrawRecordingCapsule(canvas, drawn, visible, radius, frame, opacity, topBar: true);
    }

    private void DrawRecordingCapsule(
        SKCanvas canvas,
        SKRect drawn,
        SKRect content,
        float radius,
        NotchRenderFrame frame,
        byte opacity,
        bool topBar)
    {
        bool hovered = frame.IsHoveringRecordStop;

        _recFillPaint.Color = new SKColor(13, 14, 18, ScaleAlpha(255, opacity));
        canvas.DrawRoundRect(drawn, radius, radius, _recFillPaint);
        if (!topBar)
        {
            _recFillPaint.Color = new SKColor(239, 68, 68, ScaleAlpha(hovered ? (byte)87 : (byte)46, opacity));
            canvas.DrawRoundRect(drawn, radius, radius, _recFillPaint);
        }

        _recStrokePaint.StrokeWidth = 1f;
        _recStrokePaint.Color = new SKColor(239, 68, 68, ScaleAlpha(hovered ? (byte)153 : (byte)97, opacity));
        canvas.DrawRoundRect(drawn, radius, radius, _recStrokePaint);

        float cy = content.MidY;
        float dotX = content.Left + 14f;
        float pulse = 0.5f + 0.5f * MathF.Sin(frame.RecordPulsePhase * MathF.Tau);
        _recStrokePaint.StrokeWidth = 1.2f;
        _recStrokePaint.Color = new SKColor(239, 68, 68, ScaleAlpha((byte)(150f * (1f - pulse)), opacity));
        canvas.DrawCircle(dotX, cy, 4.2f + 3.2f * pulse, _recStrokePaint);
        _recDotPaint.Color = new SKColor(239, 68, 68, ScaleAlpha(255, opacity));
        canvas.DrawCircle(dotX, cy, 3.6f, _recDotPaint);

        _recTextPaint.Color = new SKColor(245, 245, 247, ScaleAlpha(hovered ? (byte)255 : (byte)235, opacity));
        canvas.DrawText("REC " + FormatTime(frame.Launcher.RecordingDuration), content.Left + 24f, cy + 4f, SKTextAlign.Left, _recFont, _recTextPaint);

        float squareX = content.Right - 14f;
        _recDotPaint.Color = new SKColor(245, 245, 247, ScaleAlpha(hovered ? (byte)255 : (byte)220, opacity));
        canvas.DrawRoundRect(new SKRect(squareX - 3.5f, cy - 3.5f, squareX + 3.5f, cy + 3.5f), 1.2f, 1.2f, _recDotPaint);
    }

    private void DrawHiddenHandle(SKCanvas canvas, SKRect rect, NotchRenderFrame frame, byte opacity = 255)
    {
        if (frame.IsCollapsing && frame.Launcher.IsRecording)
        {
            DrawRecordingTopBar(canvas, rect, frame, opacity);
            return;
        }

        if (frame.Mode == IslandMode.Notch)
        {
            float handleW = MathF.Min(MathF.Max(rect.Width, 96f), 104f);
            const float handleH = 5.5f;
            float handleTop = rect.Top;
            var handleRect = new SKRect(rect.MidX - handleW / 2f, handleTop, rect.MidX + handleW / 2f, handleTop + handleH);

            float left = handleRect.Left;
            float top = handleRect.Top;
            float right = handleRect.Right;
            float bottom = handleRect.Bottom;
            _borderPath.Reset();
            _borderPath.MoveTo(left - 4.5f, top);
            _borderPath.CubicTo(left - 2.475f, top, left, top + 2.025f, left, bottom - 1.575f);
            _borderPath.CubicTo(left, bottom, left + 2.25f, bottom, left + 4.5f, bottom);
            _borderPath.LineTo(right - 4.5f, bottom);
            _borderPath.CubicTo(right - 2.25f, bottom, right, bottom, right, bottom - 1.575f);
            _borderPath.CubicTo(right, top + 2.025f, right + 2.475f, top, right + 4.5f, top);
            _fillPaint.Color = frame.BackgroundColor.WithAlpha(ScaleAlpha(232, opacity));
            canvas.DrawPath(_borderPath, _fillPaint);
            _borderPaint.Shader = null;
            _borderPaint.StrokeWidth = 1f;
            _borderPaint.Color = SKColors.White.WithAlpha(ScaleAlpha(34, opacity));
            canvas.DrawPath(_borderPath, _borderPaint);

            float barWidth = handleW * 0.36f;
            float barTop = handleTop + 1.5f;
            var bar = new SKRect(rect.MidX - barWidth / 2f, barTop, rect.MidX + barWidth / 2f, barTop + 1.8f);
            _dotPaint.Color = frame.TextColor.WithAlpha(ScaleAlpha(128, opacity));
            canvas.DrawRoundRect(bar, 0.9f, 0.9f, _dotPaint);
            return;
        }

        // Island mode: compact, high-contrast floating Dynamic Island capsule tucked cleanly
        // 2.5px below the top edge (zero inner needle-bar clutter or double-stroke mud).
        float islandW = Math.Clamp(rect.Width * 0.78f, 68f, 80f);
        const float islandH = 6f;
        float islandTop = rect.Top + 2.5f;
        var islandRect = new SKRect(rect.MidX - islandW / 2f, islandTop, rect.MidX + islandW / 2f, islandTop + islandH);
        float radius = islandH * 0.5f;
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);

        // Subtle outer dark halo keeps the capsule legible on bright wallpapers & light title bars
        var haloRect = new SKRect(
            islandRect.Left - 0.6f,
            islandRect.Top - 0.5f,
            islandRect.Right + 0.6f,
            islandRect.Bottom + 0.7f);
        _fillPaint.Color = new SKColor(0, 0, 0, ScaleAlpha(110, opacity));
        canvas.DrawRoundRect(haloRect, radius + 0.6f, radius + 0.6f, _fillPaint);

        // Solid obsidian/theme-tinted capsule body
        SKColor bodyColor = isLight
            ? new SKColor(32, 34, 42, ScaleAlpha(218, opacity))
            : new SKColor(
                (byte)Math.Clamp((frame.BackgroundColor.Red * 2 + 16) / 3, 12, 46),
                (byte)Math.Clamp((frame.BackgroundColor.Green * 2 + 17) / 3, 12, 48),
                (byte)Math.Clamp((frame.BackgroundColor.Blue * 2 + 22) / 3, 15, 56),
                ScaleAlpha(236, opacity));
        _fillPaint.Color = bodyColor;
        canvas.DrawRoundRect(islandRect, radius, radius, _fillPaint);

        // Single crisp inset glass rim so the capsule reads cleanly on dark browser title bars
        var rimRect = new SKRect(
            islandRect.Left + 0.45f,
            islandRect.Top + 0.45f,
            islandRect.Right - 0.45f,
            islandRect.Bottom - 0.45f);
        float rimRadius = MathF.Max(0.5f, radius - 0.45f);
        _borderPaint.Shader = null;
        _borderPaint.StrokeWidth = 0.9f;
        _borderPaint.Color = SKColors.White.WithAlpha(ScaleAlpha(isLight ? (byte)96 : (byte)86, opacity));
        canvas.DrawRoundRect(rimRect, rimRadius, rimRadius, _borderPaint);
        _borderPaint.StrokeWidth = 1f;
    }

    private static byte ScaleAlpha(byte source, byte opacity) =>
        (byte)((source * opacity + 127) / 255);

    private void DrawSurfaceOverlays(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        bool hasGlassSheen = NotchThemes.Get(frame.ThemePreset).HasGlassSheen || frame.ThemePreset == NotchThemePreset.Custom;
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);

        if (frame.ThemePreset == NotchThemePreset.CandyGlass)
        {
            DrawCandyGlassIridescence(canvas, rect, frame);
        }
        else if (frame.ThemePreset is NotchThemePreset.Rose or NotchThemePreset.Lavender or NotchThemePreset.Peach or NotchThemePreset.Sakura)
        {
            SKColor first, middle, outer, highlight;
            SKPoint center;
            switch (frame.ThemePreset)
            {
                case NotchThemePreset.Rose:
                    first = new SKColor(255, 107, 157, 48); middle = new SKColor(122, 31, 66, 26); outer = new SKColor(26, 8, 18, 42); highlight = new SKColor(255, 228, 238, 32);
                    center = new SKPoint(rect.Left + rect.Width * 0.22f, rect.Top + rect.Height * 0.18f); break;
                case NotchThemePreset.Sakura:
                    first = new SKColor(255, 164, 194, 52); middle = new SKColor(92, 34, 66, 26); outer = new SKColor(28, 10, 21, 38); highlight = new SKColor(255, 240, 245, 30);
                    center = new SKPoint(rect.Left + rect.Width * 0.78f, rect.Top + rect.Height * 0.18f); break;
                case NotchThemePreset.Lavender:
                    first = new SKColor(167, 139, 250, 50); middle = new SKColor(75, 47, 135, 28); outer = new SKColor(19, 13, 38, 42); highlight = new SKColor(237, 233, 254, 28);
                    center = new SKPoint(rect.Left + rect.Width * 0.22f, rect.Top + rect.Height * 0.18f); break;
                default:
                    first = new SKColor(255, 174, 123, 52); middle = new SKColor(138, 62, 39, 28); outer = new SKColor(30, 14, 10, 38); highlight = new SKColor(255, 241, 230, 30);
                    center = new SKPoint(rect.Left + rect.Width * 0.22f, rect.Top + rect.Height * 0.18f); break;
            }
            using var themeGlow = SKShader.CreateRadialGradient(center, MathF.Max(rect.Width, rect.Height) * 0.92f,
                new[] { first, middle, outer }, new[] { 0f, 0.48f, 1f }, SKShaderTileMode.Clamp);
            _shaderPaint.Shader = themeGlow;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
            using var themeSheen = SKShader.CreateLinearGradient(new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom),
                new[] { highlight, highlight.WithAlpha(8), new SKColor(255, 255, 255, 0) }, new[] { 0f, 0.32f, 0.8f }, SKShaderTileMode.Clamp);
            _shaderPaint.Shader = themeSheen;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }
        else if (frame.ThemePreset == NotchThemePreset.Graphite)
        {
            using var graphiteSheen = SKShader.CreateLinearGradient(new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom),
                new[] { new SKColor(255, 255, 255, 16), new SKColor(255, 255, 255, 0) }, new[] { 0f, 0.55f }, SKShaderTileMode.Clamp);
            _shaderPaint.Shader = graphiteSheen;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }
        else if (frame.ThemePreset == NotchThemePreset.Acrylic && AcrylicNoiseShader is not null)
        {
            _shaderPaint.Shader = AcrylicNoiseShader;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }
        else if (frame.UseLiveGlass && !isLight)
        {
            // Delicate top-edge optical specular reflection + subtle legibility scrim
            using var topReflect = SKShader.CreateLinearGradient(
                new SKPoint(rect.MidX, rect.Top),
                new SKPoint(rect.MidX, rect.Bottom),
                new[]
                {
                    new SKColor(255, 255, 255, 30),
                    new SKColor(255, 255, 255, 8),
                    new SKColor(0, 0, 0, 8),
                    new SKColor(255, 255, 255, 16)
                },
                new[] { 0f, 0.24f, 0.78f, 1f },
                SKShaderTileMode.Clamp);

            _shaderPaint.Shader = topReflect;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }
        else if (hasGlassSheen)
        {
            byte topAlpha = (byte)(isLight ? 112 : 54);
            byte midAlpha = (byte)(isLight ? 34 : 16);
            using var sheen = SKShader.CreateLinearGradient(
                new SKPoint(rect.MidX, rect.Top),
                new SKPoint(rect.MidX, rect.Bottom),
                new[]
                {
                    new SKColor(255, 255, 255, topAlpha),
                    new SKColor(255, 255, 255, midAlpha),
                    new SKColor(255, 255, 255, 0)
                },
                new[] { 0f, 0.35f, 1f },
                SKShaderTileMode.Clamp);

            _shaderPaint.Shader = sheen;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }

        float ambienceAlpha = frame.UseLiveGlass && frame.BackgroundColor.Alpha < 185 ? 0.24f : 1f;
        // Album-color wash: soft horizontal resting wash when collapsed, radial bloom when expanded on Music
        if (frame.AmbientAlbumArt &&
            frame.Media.HasSession &&
            frame.Media.AmbientColor is SKColor ambient)
        {
            if (frame.ExpandProgress <= 0.20f)
            {
                float restFactor = (1f - Math.Clamp(frame.ExpandProgress / 0.20f, 0f, 1f)) * ambienceAlpha;
                byte washL = (byte)((isLight ? 44 : 68) * restFactor);
                byte washM = (byte)((isLight ? 16 : 26) * restFactor);
                using var wash = SKShader.CreateLinearGradient(
                    new SKPoint(rect.Left, rect.MidY),
                    new SKPoint(rect.Right, rect.MidY),
                    new[]
                    {
                        ambient.WithAlpha(washL),
                        ambient.WithAlpha(washM),
                        ambient.WithAlpha(0)
                    },
                    new[] { 0f, 0.55f, 1f },
                    SKShaderTileMode.Clamp);

                _shaderPaint.Shader = wash;
                canvas.DrawPath(_pillPath, _shaderPaint);
                _shaderPaint.Shader = null;
            }

            if (frame.ActiveTab == NotchTab.Music && frame.ExpandProgress > 0.15f)
            {
                float p = Math.Clamp((frame.ExpandProgress - 0.15f) / 0.65f, 0f, 1f) * ambienceAlpha;
                byte glowAlpha = (byte)((isLight ? 56 : 88) * p);
                byte midGlowAlpha = (byte)((isLight ? 20 : 34) * p);

                var center = new SKPoint(rect.Left + rect.Width * 0.22f, rect.Top + rect.Height * 0.50f);
                float radius = MathF.Max(rect.Width, rect.Height) * 0.90f;
                using var radial = SKShader.CreateRadialGradient(
                    center,
                    radius,
                    new[]
                    {
                        ambient.WithAlpha(glowAlpha),
                        ambient.WithAlpha(midGlowAlpha),
                        ambient.WithAlpha(0)
                    },
                    new[] { 0f, 0.52f, 1f },
                    SKShaderTileMode.Clamp);

                _shaderPaint.Shader = radial;
                canvas.DrawPath(_pillPath, _shaderPaint);
                _shaderPaint.Shader = null;
            }
        }
    }

    private void DrawCandyGlassIridescence(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        if (CandyGlassIridescentEffect is not null)
        {
            _candyRectBuf[0] = rect.Left;
            _candyRectBuf[1] = rect.Top;
            _candyRectBuf[2] = rect.Right;
            _candyRectBuf[3] = rect.Bottom;
            _candyUniforms ??= new SKRuntimeEffectUniforms(CandyGlassIridescentEffect);
            _candyUniforms["uRect"] = _candyRectBuf;
            _candyUniforms["uRadius"] = Math.Clamp(frame.CornerRadius, 0f, MathF.Min(rect.Width, rect.Height) * 0.5f);
            _candyUniforms["uTopOpen"] = frame.Mode == IslandMode.Notch ? 1f : 0f;
            _candyUniforms["uTime"] = frame.AnimationPhase;
            using var iridescence = CandyGlassIridescentEffect.ToShader(_candyUniforms);
            _shaderPaint.Shader = iridescence;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }
        else
        {
            using var fallback = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.Top), new SKPoint(rect.Right, rect.Bottom),
                new[] { new SKColor(255, 184, 227, 24), new SKColor(184, 194, 255, 22), new SKColor(158, 242, 245, 24) },
                new[] { 0f, 0.5f, 1f }, SKShaderTileMode.Clamp);
            _shaderPaint.Shader = fallback;
            canvas.DrawPath(_pillPath, _shaderPaint);
            _shaderPaint.Shader = null;
        }

        // Subtle dark readability scrim so white text stays crisp over bright wallpapers
        using var scrim = SKShader.CreateLinearGradient(
            new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom),
            new[] { new SKColor(10, 12, 20, 16), new SKColor(10, 12, 20, 22), new SKColor(10, 12, 20, 28) },
            new[] { 0f, 0.5f, 1f }, SKShaderTileMode.Clamp);
        _shaderPaint.Shader = scrim;
        canvas.DrawPath(_pillPath, _shaderPaint);
        _shaderPaint.Shader = null;
    }

    private void DrawGlassRim(SKCanvas canvas, SKRect rect, float fillet, NotchRenderFrame frame, bool useLiveGlass, bool isLight)
    {
        bool isNotch = frame.Mode == IslandMode.Notch;
        SKPath edgePath = isNotch ? _borderPath : _pillPath;
        float topFade = isNotch ? Math.Clamp((fillet + 3f) / MathF.Max(1f, rect.Height), 0.06f, 0.34f) : 0.16f;
        float sideFade = Math.Min(0.84f, topFade + 0.28f);
        float[] stops = _rimStopsBuf;
        stops[0] = 0f;
        stops[1] = topFade;
        stops[2] = sideFade;
        stops[3] = 1f;
        SKColor[] colors = _rimColorsBuf;

        if (isLight)
        {
            colors[0] = new SKColor(18, 24, 38, isNotch ? (byte)0 : (byte)62);
            colors[1] = new SKColor(18, 24, 38, 34);
            colors[2] = new SKColor(18, 24, 38, 52);
            colors[3] = new SKColor(18, 24, 38, 72);
        }
        else if (frame.ThemePreset == NotchThemePreset.CandyGlass)
        {
            colors[0] = new SKColor(255, 255, 255, isNotch ? (byte)0 : (byte)168);
            colors[1] = new SKColor(255, 255, 255, useLiveGlass ? (byte)64 : (byte)48);
            colors[2] = new SKColor(255, 255, 255, useLiveGlass ? (byte)154 : (byte)118);
            colors[3] = new SKColor(255, 255, 255, useLiveGlass ? (byte)210 : (byte)172);
        }
        else if (frame.ThemePreset == NotchThemePreset.Rose)
        {
            colors[0] = new SKColor(255, 224, 234, isNotch ? (byte)0 : (byte)142);
            colors[1] = new SKColor(255, 206, 221, useLiveGlass ? (byte)48 : (byte)34);
            colors[2] = new SKColor(238, 164, 188, useLiveGlass ? (byte)132 : (byte)98);
            colors[3] = new SKColor(255, 143, 177, useLiveGlass ? (byte)196 : (byte)156);
        }
        else if (frame.ThemePreset == NotchThemePreset.Sakura)
        {
            colors[0] = new SKColor(255, 240, 245, isNotch ? (byte)0 : (byte)148);
            colors[1] = new SKColor(255, 214, 228, useLiveGlass ? (byte)50 : (byte)36);
            colors[2] = new SKColor(255, 172, 198, useLiveGlass ? (byte)134 : (byte)100);
            colors[3] = new SKColor(255, 143, 175, useLiveGlass ? (byte)196 : (byte)156);
        }
        else if (frame.ThemePreset == NotchThemePreset.Lavender)
        {
            colors[0] = new SKColor(243, 238, 255, isNotch ? (byte)0 : (byte)144);
            colors[1] = new SKColor(216, 196, 255, useLiveGlass ? (byte)48 : (byte)34);
            colors[2] = new SKColor(180, 148, 255, useLiveGlass ? (byte)132 : (byte)98);
            colors[3] = new SKColor(156, 118, 255, useLiveGlass ? (byte)196 : (byte)156);
        }
        else if (frame.ThemePreset == NotchThemePreset.Peach)
        {
            colors[0] = new SKColor(255, 242, 230, isNotch ? (byte)0 : (byte)144);
            colors[1] = new SKColor(255, 214, 184, useLiveGlass ? (byte)50 : (byte)36);
            colors[2] = new SKColor(255, 180, 136, useLiveGlass ? (byte)134 : (byte)100);
            colors[3] = new SKColor(255, 153, 102, useLiveGlass ? (byte)196 : (byte)156);
        }
        else if (frame.ThemePreset is NotchThemePreset.Glass or NotchThemePreset.Acrylic)
        {
            bool acrylic = frame.ThemePreset == NotchThemePreset.Acrylic;
            colors[0] = new SKColor(255, 255, 255, isNotch ? (byte)0 : acrylic ? (byte)68 : (byte)154);
            colors[1] = new SKColor(255, 255, 255, acrylic ? (byte)24 : (byte)38);
            colors[2] = new SKColor(255, 255, 255, acrylic ? (byte)56 : (byte)118);
            colors[3] = new SKColor(255, 255, 255, acrylic ? (byte)86 : (byte)184);
        }
        else
        {
            bool black = frame.ThemePreset == NotchThemePreset.Black;
            SKColor baseColor = black ? SKColors.White : new SKColor(224, 232, 246);
            colors[0] = baseColor.WithAlpha(isNotch ? (byte)0 : black ? (byte)42 : (byte)64);
            colors[1] = baseColor.WithAlpha(black ? (byte)16 : (byte)28);
            colors[2] = baseColor.WithAlpha(black ? (byte)32 : (byte)50);
            colors[3] = baseColor.WithAlpha(black ? (byte)52 : (byte)76);
        }

        SKShader? candyRim = null;
        if (!isLight && frame.ThemePreset == NotchThemePreset.CandyGlass)
        {
            using var colorGradient = SKShader.CreateLinearGradient(
                new SKPoint(rect.Left, rect.MidY), new SKPoint(rect.Right, rect.MidY),
                CandyRimGradColors, CandyRimGradStops, SKShaderTileMode.Clamp);
            using var alphaGradient = SKShader.CreateLinearGradient(
                new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom), colors, stops, SKShaderTileMode.Clamp);
            candyRim = SKShader.CreateCompose(colorGradient, alphaGradient, SKBlendMode.Modulate);
        }

        using (candyRim)
        using (var rim = candyRim ?? SKShader.CreateLinearGradient(new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom), colors, stops, SKShaderTileMode.Clamp))
        {
            canvas.Save();
            canvas.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);
            _borderPaint.Shader = rim;
            _borderPaint.StrokeWidth = 1.85f;
            canvas.DrawPath(edgePath, _borderPaint);

            if (frame.ThemePreset is not (NotchThemePreset.Acrylic or NotchThemePreset.Glass or NotchThemePreset.Black or NotchThemePreset.Graphite) && !isLight)
            {
                using var highlight = SKShader.CreateLinearGradient(
                    new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom),
                    RimHighlightColors, stops, SKShaderTileMode.Clamp);
                _borderPaint.Shader = highlight;
                _borderPaint.StrokeWidth = 1.15f;
                canvas.DrawPath(edgePath, _borderPaint);
            }
            canvas.Restore();
        }

        if (useLiveGlass || isLight)
        {
            if (isNotch)
            {
                _lowerEdgeStopsBuf[0] = 0f;
                _lowerEdgeStopsBuf[1] = topFade;
                _lowerEdgeStopsBuf[2] = Math.Min(0.9f, topFade + 0.16f);
                using var lowerEdge = SKShader.CreateLinearGradient(
                    new SKPoint(rect.MidX, rect.Top), new SKPoint(rect.MidX, rect.Bottom),
                    isLight ? LowerEdgeColorsLight : LowerEdgeColorsDark,
                    _lowerEdgeStopsBuf, SKShaderTileMode.Clamp);
                _borderPaint.Shader = lowerEdge;
                _borderPaint.StrokeWidth = 0.75f;
                canvas.DrawPath(edgePath, _borderPaint);
            }
            else
            {
                _borderPaint.Shader = null;
                _borderPaint.Color = new SKColor(0, 0, 0, isLight ? (byte)28 : (byte)54);
                _borderPaint.StrokeWidth = 0.75f;
                canvas.DrawPath(edgePath, _borderPaint);
            }
        }

        _borderPaint.Shader = null;
        _borderPaint.StrokeWidth = 1f;
    }

    private static SKColor ResolveMusicAccent(NotchRenderFrame frame, MediaState media)
    {
        if (!frame.AmbientAlbumArt || media.AmbientColor is not SKColor ambient)
        {
            return frame.AccentColor;
        }

        float luminance = (0.2126f * ambient.Red + 0.7152f * ambient.Green + 0.0722f * ambient.Blue) / 255f;
        float whiteMix = luminance < 0.25f ? 0.45f : luminance < 0.5f ? 0.30f : 0.18f;
        byte Blend(byte channel) => (byte)Math.Clamp((int)MathF.Round(channel * (1f - whiteMix) + 255f * whiteMix), 0, 255);
        return new SKColor(Blend(ambient.Red), Blend(ambient.Green), Blend(ambient.Blue), ambient.Alpha);
    }

    private void DrawAmbientThemeEffects(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        if (!NotchThemes.HasAmbience(frame.ThemePreset)) return;

        float phase = frame.AnimationPhase;
        float width = rect.Width;
        float height = rect.Height;
        float left = rect.Left;
        float top = rect.Top;

        if (frame.ThemePreset == NotchThemePreset.Rose)
        {
            SKPath petal = _petalPath;
            for (int i = 0; i < 6; i++)
            {
                float seed = i * 1.43f;
                float travel = (phase * (0.12f + (i % 3) * 0.035f) + seed) % 1f;
                float x = left + width * (0.12f + 0.76f * (i * 0.6180339f % 1f)) + MathF.Sin(phase * 1.15f + seed) * 5f;
                float y = top + height * (0.94f - travel * 0.84f);
                byte alpha = (byte)Math.Clamp((int)(MathF.Sin(travel * MathF.PI) * 52f), 0, 255);
                if (alpha <= 3) continue;
                float radius = 2.1f + (i % 3) * 0.55f;
                _dotPaint.Color = new SKColor(255, 134, 178, (byte)(alpha * 0.4f));
                canvas.DrawCircle(x, y, radius * 2f, _dotPaint);
                petal.Reset();
                petal.MoveTo(x, y + radius * 0.9f);
                petal.CubicTo(x - radius * 1.4f, y, x - radius * 1.1f, y - radius, x, y - radius * 0.35f);
                petal.CubicTo(x + radius * 1.1f, y - radius, x + radius * 1.4f, y, x, y + radius * 0.9f);
                _dotPaint.Color = new SKColor(255, 170, 202, alpha);
                canvas.DrawPath(petal, _dotPaint);
            }
            return;
        }

        if (frame.ThemePreset == NotchThemePreset.Lavender)
        {
            SKPath glint = _glintPath;
            for (int i = 0; i < 14; i++)
            {
                float x = left + width * (0.06f + 0.88f * (i * 0.754877f % 1f));
                float y = top + height * (0.12f + 0.78f * (i * 0.56984f % 1f));
                float pulse = 0.5f + 0.5f * MathF.Sin(phase * (2.1f + (i % 4) * 0.55f) + i * 1.9f);
                byte alpha = (byte)Math.Clamp((int)((0.14f + pulse * 0.68f) * 255f), 0, 255);
                float radius = 2.6f + pulse * 3.1f;
                float inset = radius * 0.24f;
                _dotPaint.Color = new SKColor(195, 166, 255, (byte)(alpha * 0.22f));
                canvas.DrawCircle(x, y, radius * 1.4f, _dotPaint);
                glint.Reset();
                glint.MoveTo(x, y - radius);
                glint.QuadTo(x + inset * 0.5f, y - inset * 0.5f, x + radius, y);
                glint.QuadTo(x + inset * 0.5f, y + inset * 0.5f, x, y + radius);
                glint.QuadTo(x - inset * 0.5f, y + inset * 0.5f, x - radius, y);
                glint.QuadTo(x - inset * 0.5f, y - inset * 0.5f, x, y - radius);
                glint.Close();
                _dotPaint.Color = i % 3 == 0 ? new SKColor(246, 243, 255, alpha) : new SKColor(210, 186, 255, alpha);
                canvas.DrawPath(glint, _dotPaint);
            }
            return;
        }

        if (frame.ThemePreset == NotchThemePreset.Peach)
        {
            _strokePaint.StrokeWidth = 1f;
            for (int i = 0; i < 8; i++)
            {
                float seed = i * 2.1f;
                float x = left + width * (0.1f + 0.8f * (i * 0.618f % 1f)) + MathF.Sin(phase * 0.55f + seed) * 14f;
                float y = top + height * (0.18f + 0.64f * (i * 0.414f % 1f)) + MathF.Cos(phase * 0.45f + seed) * 9f;
                float radius = 11f + (i % 3) * 6.5f;
                _dotPaint.Color = i % 2 == 0 ? new SKColor(255, 179, 138, 28) : new SKColor(255, 218, 176, 24);
                canvas.DrawCircle(x, y, radius, _dotPaint);
                _strokePaint.Color = new SKColor(255, 225, 192, 42);
                canvas.DrawCircle(x, y, radius, _strokePaint);
            }
            return;
        }

        for (int i = 0; i < 11; i++)
        {
            float seed = i * 1.19f;
            float travel = (phase * (0.11f + (i % 4) * 0.03f) + seed) % 1f;
            float x = left + width * ((i * 0.618f + travel * 0.28f) % 1f) + MathF.Sin(phase * 1.6f + seed) * 7f;
            float y = top + height * travel;
            byte alpha = (byte)Math.Clamp((int)(MathF.Sin(travel * MathF.PI) * 135f), 0, 255);
            if (alpha <= 2) continue;
            float angle = (phase * (28f + (i % 3) * 14f) + i * 47f) % 360f;
            canvas.Save();
            canvas.Translate(x, y);
            canvas.RotateDegrees(angle);
            _dotPaint.Color = i % 2 == 0 ? new SKColor(255, 198, 214, alpha) : new SKColor(255, 226, 236, (byte)(alpha * 0.85f));
            canvas.DrawOval(0f, 0f, 4.4f, 2.3f, _dotPaint);
            canvas.Restore();
        }
    }

    private void BuildShellPath(SKPath fillTarget, SKPath borderTarget, SKRect rect, IslandMode mode, float radius, float fillet)
    {
        float clampedR = Math.Clamp(radius, 0f, MathF.Min(rect.Width / 2f, MathF.Max(0f, rect.Height - 2f)));

        if (mode == IslandMode.Notch)
        {
            float l = rect.Left;
            float t = rect.Top;
            float r = rect.Right;
            float b = rect.Bottom;

            float notchRadius = Math.Clamp(radius, 0f, MathF.Min(rect.Width / 2f, rect.Height / 2f));
            float f = rect.Height > 10f ? Math.Clamp(fillet, 0f, MathF.Max(0f, rect.Height - notchRadius - 1f)) : 0f;
            float s = Math.Clamp(notchRadius * 1.26f, 0f, MathF.Min(rect.Width / 2f, MathF.Max(0f, rect.Height - f - 1f)));
            const float earHandle = 0.44f;
            const float squircleK = 0.42f;

            borderTarget.Reset();
            if (rect.Height <= 10f)
            {
                borderTarget.MoveTo(l, t);
                borderTarget.LineTo(r, t);
                borderTarget.LineTo(r, b - notchRadius);
                if (notchRadius > 0.5f)
                {
                    borderTarget.CubicTo(r, b - notchRadius + notchRadius * 0.5522848f, r - notchRadius + notchRadius * 0.5522848f, b, r - notchRadius, b);
                    borderTarget.LineTo(l + notchRadius, b);
                    borderTarget.CubicTo(l + notchRadius - notchRadius * 0.5522848f, b, l, b - notchRadius + notchRadius * 0.5522848f, l, b - notchRadius);
                }
                else
                {
                    borderTarget.LineTo(l, b);
                }
                borderTarget.LineTo(l, t);
                fillTarget.Reset();
                fillTarget.AddPath(borderTarget);
                fillTarget.Close();
                return;
            }
            if (f > 0.5f)
            {
                borderTarget.MoveTo(l - f, t);
                borderTarget.CubicTo(
                    l - f * earHandle, t,
                    l, t + f * earHandle,
                    l, t + f);
            }
            else
            {
                borderTarget.MoveTo(l, t);
            }

            borderTarget.LineTo(l, b - s);
            if (s > 0.5f)
            {
                borderTarget.CubicTo(
                    l, b - s * squircleK,
                    l + s * squircleK, b,
                    l + s, b);
            }
            else
            {
                borderTarget.LineTo(l, b);
            }

            borderTarget.LineTo(r - s, b);
            if (s > 0.5f)
            {
                borderTarget.CubicTo(
                    r - s * squircleK, b,
                    r, b - s * squircleK,
                    r, b - s);
            }
            else
            {
                borderTarget.LineTo(r, b);
            }

            if (f > 0.5f)
            {
                borderTarget.LineTo(r, t + f);
                borderTarget.CubicTo(
                    r, t + f * earHandle,
                    r + f * earHandle, t,
                    r + f, t);
            }
            else
            {
                borderTarget.LineTo(r, t);
            }

            fillTarget.Reset();
            fillTarget.AddPath(borderTarget);
            if (rect.Height > 10f)
            {
                float fillTop = t - 0.5f;
                fillTarget.LineTo(r + f, fillTop);
                fillTarget.LineTo(l - f, fillTop);
            }
            fillTarget.Close();
            return;
        }

        // Floating Island mode: all 4 corners use continuous Apple squircle curves
        float il = rect.Left;
        float it = rect.Top;
        float ir = rect.Right;
        float ib = rect.Bottom;
        float isq = Math.Clamp(clampedR * 1.26f, 0f, MathF.Min(rect.Width / 2f, rect.Height / 2f));
        const float ik = 0.42f;

        fillTarget.Reset();
        if (isq <= 0.5f)
        {
            fillTarget.AddRect(rect);
        }
        else
        {
            fillTarget.MoveTo(il + isq, it);
            fillTarget.LineTo(ir - isq, it);
            fillTarget.CubicTo(ir - isq * ik, it, ir, it + isq * ik, ir, it + isq);
            fillTarget.LineTo(ir, ib - isq);
            fillTarget.CubicTo(ir, ib - isq * ik, ir - isq * ik, ib, ir - isq, ib);
            fillTarget.LineTo(il + isq, ib);
            fillTarget.CubicTo(il + isq * ik, ib, il, ib - isq * ik, il, ib - isq);
            fillTarget.LineTo(il, it + isq);
            fillTarget.CubicTo(il, it + isq * ik, il + isq * ik, it, il + isq, it);
            fillTarget.Close();
        }

        borderTarget.Reset();
        borderTarget.AddPath(fillTarget);
    }

    private NotchHitLayout DrawContent(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        if (frame.IsAlertBannerActive)
        {
            return DrawAlertBanner(canvas, rect, frame);
        }

        float p = frame.ExpandProgress;
        MediaState media = frame.Media;

        if (p < 0.46f)
        {
            float fadeT = Math.Clamp((p - 0.08f) / 0.34f, 0f, 1f);
            float compactAlpha = 1f - fadeT * fadeT * (3f - 2f * fadeT);
            if (compactAlpha > 0.02f)
            {
                if (frame.HudPopup.IsActive)
                {
                    DrawHudPopupPill(canvas, rect, frame, compactAlpha);
                }
                else
                {
                    DrawCollapsedPill(canvas, rect, frame, media, compactAlpha);
                }
            }
        }

        float contentFloor = frame.IsCollapsing ? 0.44f : 0.22f;
        if (p > contentFloor)
        {
            // Smooth continuous crossfade + 0.95 -> 1.00 cubic ease-out bloom with zero dead gap frames.
            float rawAlpha = frame.IsCollapsing
                ? Math.Clamp((p - 0.44f) / 0.56f, 0f, 1f)
                : Math.Clamp((p - 0.22f) / 0.78f, 0f, 1f);
            float expandedAlpha = rawAlpha * rawAlpha * (3f - 2f * rawAlpha);
            bool isInteractive = p > 0.72f;

            // Clip to the current animated shell before the bloom transform so the clip edge stays on the pill border.
            canvas.Save();
            canvas.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);

            float bloomT = Math.Clamp((p - 0.22f) / 0.78f, 0f, 1f);
            float bloom = 0.95f + 0.05f * (1f - (1f - bloomT) * (1f - bloomT) * (1f - bloomT));
            canvas.Save();
            canvas.Translate(rect.MidX, rect.MidY);
            canvas.Scale(bloom, bloom);
            canvas.Translate(-rect.MidX, -rect.MidY);
            NotchHitLayout expandedLayout = DrawExpandedCard(canvas, rect, frame, media, expandedAlpha, isInteractive);
            canvas.Restore();
            canvas.Restore();
            return expandedLayout;
        }

        return default;
    }

    private void DrawCollapsedPill(
        SKCanvas canvas,
        SKRect rect,
        NotchRenderFrame frame,
        MediaState media,
        float alphaFactor)
    {
        byte textAlpha = (byte)(frame.TextColor.Alpha * alphaFactor);

        if (frame.Launcher.IsRecording)
        {
            float capsuleH = Math.Max(16f, rect.Height - 10f);
            float capsuleW = Math.Min(112f, rect.Width - 16f);
            var capsule = new SKRect(
                rect.MidX - capsuleW / 2f,
                rect.MidY - capsuleH / 2f,
                rect.MidX + capsuleW / 2f,
                rect.MidY + capsuleH / 2f);
            if (frame.IsCollapsing)
            {
                CollapsedStopRecordRect = capsule;
            }
            DrawRecordingCapsule(canvas, capsule, capsule, capsuleH / 2f, frame, (byte)Math.Clamp(255f * alphaFactor, 0f, 255f), topBar: false);
            return;
        }

        if (frame.Calls.MicInUse)
        {
            SKColor callColor = frame.Calls.IsMicMuted
                ? new SKColor(239, 68, 68)
                : new SKColor(34, 197, 94);
            DrawLucideIcon(
                canvas,
                frame.Calls.IsMicMuted ? Lucide.MicOff : Lucide.Mic,
                rect.Left + 16f,
                rect.MidY,
                13.5f,
                callColor.WithAlpha((byte)(245 * alphaFactor)),
                1.8f);
            _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
            canvas.DrawText(FormatTime(frame.Calls.CallElapsed), rect.Left + 29f, rect.MidY + 4f, SKTextAlign.Left, _compactFont, _textPaint);
            _textPaint.Color = callColor.WithAlpha((byte)(230 * alphaFactor));
            canvas.DrawText(frame.Calls.IsMicMuted ? "muted" : "live", rect.Right - 13f, rect.MidY + 3.8f, SKTextAlign.Right, _smallMediumFont, _textPaint);
            return;
        }

        if (media.HasSession)
        {
            SKColor musicAccent = ResolveMusicAccent(frame, media);
            float artSize = Math.Clamp(rect.Height - 10f, 16f, 26f);
            float artLeft = rect.Left + 10f;
            float artTop = rect.MidY - artSize / 2f;
            var artRect = new SKRect(artLeft, artTop, artLeft + artSize, artTop + artSize);
            DrawAnimatedAlbumArt(canvas, artRect, 6f, media.AlbumArt, musicAccent, alphaFactor);

            float eqRight = rect.Right - 11f;
            if (frame.VisualizerStyle != VisualizerStyle.Off)
            {
                DrawMiniVisualizer(
                    canvas,
                    eqRight,
                    rect.MidY,
                    media.IsPlaying,
                    frame.VisualizerStyle,
                    frame.AnimationPhase,
                    musicAccent,
                    frame.TextColor,
                    alphaFactor);
            }

            if (frame.ShowSongTitleInClosedPill)
            {
                float reservedRight = frame.VisualizerStyle == VisualizerStyle.Off ? 12f : 34f;
                float textLeft = artRect.Right + 8f;
                float maxTextW = MathF.Max(20f, rect.Right - reservedRight - textLeft);

                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                string compactTitle = FitTextWithEllipsis(
                    string.IsNullOrEmpty(media.Title) ? "Now Playing" : media.Title,
                    _compactFont,
                    maxTextW);
                DrawTextWithFallback(canvas, compactTitle, textLeft, rect.MidY + 4.2f, SKTextAlign.Left, _compactFont, _textPaint);
            }

            return;
        }

        if (frame.FocusTimer?.IsRunning == true)
        {
            const float radius = 5.8f;
            float cx = rect.Left + 17f;
            float cy = rect.MidY;
            var timerBounds = new SKRect(cx - radius, cy - radius, cx + radius, cy + radius);
            _strokePaint.Color = frame.TextColor.WithAlpha((byte)(52 * alphaFactor));
            _strokePaint.StrokeWidth = 1.6f;
            canvas.DrawCircle(cx, cy, radius, _strokePaint);
            float ratio = frame.FocusTimer.TotalDuration.TotalSeconds > 0
                ? Math.Clamp((float)(frame.FocusTimer.Remaining.TotalSeconds / frame.FocusTimer.TotalDuration.TotalSeconds), 0f, 1f)
                : 0f;
            _strokePaint.Color = frame.TextColor.WithAlpha((byte)(238 * alphaFactor));
            canvas.DrawArc(timerBounds, -90f, 360f * ratio, false, _strokePaint);
            _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
            canvas.DrawText(FormatTime(frame.FocusTimer.Remaining), rect.Left + 29f, rect.MidY + 4.2f, SKTextAlign.Left, _compactFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha((byte)(185 * alphaFactor));
            canvas.DrawText("focus", rect.Right - 13f, rect.MidY + 3.8f, SKTextAlign.Right, _smallMediumFont, _textPaint);
            return;
        }

        DrawRestingFace(canvas, rect, frame, alphaFactor);

        if (frame.EnablePrivacySensorDot && (frame.Calls.CameraInUse || frame.Calls.MicInUse))
        {
            SKColor privacyColor = frame.Calls.CameraInUse
                ? new SKColor(245, 158, 11)
                : frame.Calls.IsMicMuted ? new SKColor(239, 68, 68) : new SKColor(34, 197, 94);
            _dotPaint.Color = privacyColor.WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawCircle(rect.Right - 7.5f, rect.Top + 7.5f, 2.7f, _dotPaint);
        }
        else if (frame.Notifications.PendingCount > 0 &&
            (!frame.UnreadBadgeCleared || frame.Notifications.DueReminderBanner is not null) &&
            frame.RestingFace != RestingFace.MinimalDot)
        {
            _dotPaint.Color = (frame.Notifications.DueReminderBanner is not null
                ? new SKColor(245, 158, 11)
                : new SKColor(244, 63, 94)).WithAlpha((byte)(235 * alphaFactor));
            canvas.DrawCircle(rect.Right - 8.5f, rect.Top + 8.5f, 2.7f, _dotPaint);
        }
    }

    private void DrawRestingFace(SKCanvas canvas, SKRect rect, NotchRenderFrame frame, float alphaFactor)
    {
        byte textAlpha = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subAlpha = (byte)(165 * alphaFactor);
        byte accentAlpha = (byte)(frame.AccentColor.Alpha * alphaFactor);
        DateTime now = frame.Status.LocalNow == default ? DateTime.Now : frame.Status.LocalNow;
        string timeText = frame.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");

        switch (frame.RestingFace)
        {
            case RestingFace.Clock:
                DrawMiniVectorClock(canvas, rect.Left + 18f, rect.MidY, frame.AccentColor.WithAlpha(accentAlpha));
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(timeText, rect.MidX + 4f, rect.MidY + 4.3f, SKTextAlign.Center, _compactFont, _textPaint);
                break;

            case RestingFace.ClockDate:
                DrawMiniVectorClock(canvas, rect.Left + 15f, rect.MidY, frame.AccentColor.WithAlpha(accentAlpha));
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(timeText, rect.Left + 25f, rect.MidY + 4.3f, SKTextAlign.Left, _compactFont, _textPaint);

                _textPaint.Color = frame.TextColor.WithAlpha(subAlpha);
                string dateText = now.ToString("ddd d");
                canvas.DrawText(dateText, rect.Right - 14f, rect.MidY + 4f, SKTextAlign.Right, _smallFont, _textPaint);
                break;

            case RestingFace.Battery:
                DrawRestingBattery(canvas, rect, frame.Status, frame.AccentColor, frame.TextColor, alphaFactor);
                break;

            case RestingFace.Cpu:
                float cpu = frame.Status.CpuPercent;
                SKColor cpuColor = cpu > 85f
                    ? new SKColor(248, 113, 113)
                    : cpu >= 60f ? new SKColor(251, 191, 36) : frame.AccentColor;
                float cpuX = rect.Left + 15.5f;
                float cpuY = rect.MidY;
                _dotPaint.Color = cpuColor.WithAlpha((byte)(34 * alphaFactor));
                canvas.DrawCircle(cpuX, cpuY, 6.2f, _dotPaint);
                _strokePaint.Color = cpuColor.WithAlpha(accentAlpha);
                _strokePaint.StrokeWidth = 1.15f;
                var cpuCore = new SKRect(cpuX - 3.3f, cpuY - 3.3f, cpuX + 3.3f, cpuY + 3.3f);
                canvas.DrawRoundRect(cpuCore, 1.4f, 1.4f, _strokePaint);
                canvas.DrawLine(cpuX - 1.3f, cpuY - 5f, cpuX - 1.3f, cpuCore.Top, _strokePaint);
                canvas.DrawLine(cpuX + 1.3f, cpuY - 5f, cpuX + 1.3f, cpuCore.Top, _strokePaint);
                canvas.DrawLine(cpuX - 1.3f, cpuCore.Bottom, cpuX - 1.3f, cpuY + 5f, _strokePaint);
                canvas.DrawLine(cpuX + 1.3f, cpuCore.Bottom, cpuX + 1.3f, cpuY + 5f, _strokePaint);
                canvas.DrawLine(cpuX - 5f, cpuY, cpuCore.Left, cpuY, _strokePaint);
                canvas.DrawLine(cpuCore.Right, cpuY, cpuX + 5f, cpuY, _strokePaint);
                _dotPaint.Color = cpuColor.WithAlpha(accentAlpha);
                canvas.DrawRoundRect(new SKRect(cpuX - 1.1f, cpuY - 1.1f, cpuX + 1.1f, cpuY + 1.1f), 0.5f, 0.5f, _dotPaint);
                _textPaint.Color = frame.TextColor.WithAlpha((byte)(195 * alphaFactor));
                canvas.DrawText("CPU", rect.Left + 25f, rect.MidY + 3.9f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                _textPaint.Color = (cpu > 85f ? cpuColor : frame.TextColor).WithAlpha(textAlpha);
                canvas.DrawText($"{MathF.Round(cpu):0}%", rect.Right - 14f, rect.MidY + 4.3f, SKTextAlign.Right, _compactFont, _textPaint);
                break;

            case RestingFace.MinimalDot:
                _dotPaint.Color = frame.AccentColor.WithAlpha((byte)(55 * alphaFactor));
                canvas.DrawCircle(rect.MidX, rect.MidY, 7f, _dotPaint);
                _dotPaint.Color = frame.AccentColor.WithAlpha(accentAlpha);
                canvas.DrawCircle(rect.MidX, rect.MidY, 3.6f, _dotPaint);
                break;

            case RestingFace.Brand:
            default:
                var brandMark = new SKRect(rect.Left + 10f, rect.MidY - 9f, rect.Left + 28f, rect.MidY + 9f);
                _fillPaint.Color = new SKColor(15, 17, 23, (byte)(240 * alphaFactor));
                canvas.DrawRoundRect(brandMark, 5.2f, 5.2f, _fillPaint);
                _borderPaint.Color = frame.TextColor.WithAlpha((byte)(52 * alphaFactor));
                canvas.DrawRoundRect(brandMark, 5.2f, 5.2f, _borderPaint);

                float pixelSize = 2f;
                float pixelLeft = brandMark.Left + 4f;
                float pixelTop = brandMark.Top + 4f;
                for (int i = 0; i < 5; i++)
                {
                    _dotPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                    canvas.DrawRect(pixelLeft, pixelTop + i * pixelSize, pixelSize, pixelSize, _dotPaint);
                    _dotPaint.Color = (i == 4 ? frame.AccentColor.WithAlpha(accentAlpha) : frame.TextColor.WithAlpha(textAlpha));
                    canvas.DrawRect(pixelLeft + 4f * pixelSize, pixelTop + i * pixelSize, pixelSize, pixelSize, _dotPaint);
                }
                _dotPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawRect(pixelLeft + pixelSize, pixelTop + pixelSize, pixelSize, pixelSize, _dotPaint);
                canvas.DrawRect(pixelLeft + 2f * pixelSize, pixelTop + 2f * pixelSize, pixelSize, pixelSize, _dotPaint);
                canvas.DrawRect(pixelLeft + 3f * pixelSize, pixelTop + 3f * pixelSize, pixelSize, pixelSize, _dotPaint);

                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText("NotchPixel", brandMark.Right + 7f, rect.MidY + 4.2f, SKTextAlign.Left, _compactFont, _textPaint);
                break;
        }
    }

    private void DrawRestingBattery(
        SKCanvas canvas,
        SKRect rect,
        SystemStatus status,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        byte textA = (byte)(textColor.Alpha * alphaFactor);
        int pct = status.BatteryPercent ?? 100;
        bool hasBattery = status.BatteryPercent.HasValue;

        SKColor barColor = status.IsCharging
            ? new SKColor(52, 211, 153)
            : pct <= 20
                ? new SKColor(248, 113, 113)
                : accent;

        float iconLeft = rect.Left + 16f;
        float iconTop = rect.MidY - 5.5f;
        var shell = new SKRect(iconLeft, iconTop, iconLeft + 20f, iconTop + 11f);
        _borderPaint.Color = textColor.WithAlpha((byte)(170 * alphaFactor));
        canvas.DrawRoundRect(shell, 2.5f, 2.5f, _borderPaint);
        canvas.DrawRoundRect(new SKRect(shell.Right + 1f, rect.MidY - 2.2f, shell.Right + 2.8f, rect.MidY + 2.2f), 0.8f, 0.8f, _borderPaint);

        float fillMax = shell.Width - 4f;
        float fillW = MathF.Max(2f, fillMax * (pct / 100f));
        _dotPaint.Color = barColor.WithAlpha((byte)(235 * alphaFactor));
        canvas.DrawRoundRect(new SKRect(shell.Left + 2f, shell.Top + 2f, shell.Left + 2f + fillW, shell.Bottom - 2f), 1.2f, 1.2f, _dotPaint);

        string label = hasBattery
            ? (status.IsCharging ? $"{pct}% Charging" : $"{pct}%")
            : "AC Power";

        _textPaint.Color = textColor.WithAlpha(textA);
        canvas.DrawText(label, rect.Right - 14f, rect.MidY + 4.2f, SKTextAlign.Right, _compactFont, _textPaint);
    }

    private NotchHitLayout DrawExpandedCard(
        SKCanvas canvas,
        SKRect rect,
        NotchRenderFrame frame,
        MediaState media,
        float alphaFactor,
        bool isInteractive)
    {
        float scale = frame.MusicScale;
        float padX = rect.Width < 395f ? 16f : 18f;
        float topBarTop = rect.Top + (frame.Mode == IslandMode.Notch ? 6f : 7f);
        const float topBarH = 22f;
        float iconBtnSize = rect.Width < 395f ? 20.5f : 22f;
        float stepGap = rect.Width < 395f ? 0.5f : 1.5f;

        float tabY = topBarTop + (topBarH - iconBtnSize) / 2f;
        var musicAccent = ResolveMusicAccent(frame, media);

        // Build dynamic centered navigation strip matching exact 11-tab Lucide layout
        var tabs = new List<(NotchTab Tab, NotchControlId Ctrl, string LucideIcon, int Badge, bool LiveDot, SKColor Accent)>(12)
        {
            (NotchTab.Music, NotchControlId.TabMusic, Lucide.Music, 0, false, musicAccent)
        };
        if (frame.EnableWebModule) tabs.Add((NotchTab.Web, NotchControlId.TabWeb, Lucide.Globe, 0, false, frame.AccentColor));
        tabs.Add((NotchTab.Notifications, NotchControlId.TabNotifications, Lucide.Bell,
            (frame.UnreadBadgeCleared && frame.Notifications.DueReminderBanner is null) ? 0 : frame.Notifications.PendingCount,
            false,
            frame.AccentColor));
        if (frame.EnableAgentsModule) tabs.Add((NotchTab.Agents, NotchControlId.TabAgents, Lucide.Terminal, frame.Agents?.NeedsYouCount ?? 0, false, frame.AccentColor));
        if (frame.EnableShelfModule) tabs.Add((NotchTab.Shelf, NotchControlId.TabShelf, Lucide.Folder, frame.Shelf?.Files?.Count ?? 0, false, frame.AccentColor));
        if (frame.EnableClipboardModule) tabs.Add((NotchTab.Clipboard, NotchControlId.TabClipboard, Lucide.Clipboard, 0, false, frame.AccentColor));
        if (frame.EnableWidgetsModule) tabs.Add((NotchTab.Widgets, NotchControlId.TabWidgets, Lucide.LayoutGrid, 0, false, frame.AccentColor));
        if (frame.EnableControlsModule) tabs.Add((NotchTab.Controls, NotchControlId.TabControls, Lucide.SlidersHorizontal, 0, false, frame.AccentColor));
        if (frame.EnableLauncherModule) tabs.Add((NotchTab.Launcher, NotchControlId.TabLauncher, Lucide.Grip, 0, frame.Launcher.IsRecording, frame.AccentColor));
        if (frame.EnableCallsModule) tabs.Add((NotchTab.Calls, NotchControlId.TabCalls, Lucide.Headphones, 0, frame.Calls.MicInUse, frame.AccentColor));
        if (frame.EnableDeckModule) tabs.Add((NotchTab.Deck, NotchControlId.TabDeck, Lucide.Smartphone, frame.PcDeck?.PendingApproval is not null ? 1 : 0, (frame.PcDeck?.ConnectedCount ?? 0) > 0, frame.AccentColor));

        // Top-left circular Lyrics icon button (Music tab whenever synced lyrics are enabled, matching top-right Palette button)
        SKRect lyricsRect = default;
        float lyricsSize = rect.Width < 395f ? 22f : 24f;
        if (frame.ActiveTab == NotchTab.Music && frame.EnableSyncedLyrics)
        {
            lyricsRect = new SKRect(rect.Left + padX, tabY, rect.Left + padX + lyricsSize, tabY + lyricsSize);
            bool lyricsHovered = frame.HoveredControl == NotchControlId.LyricsToggle;
            _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)((frame.ShowLyrics ? 38 : lyricsHovered ? 32 : 18) * alphaFactor));
            canvas.DrawCircle(lyricsRect.MidX, lyricsRect.MidY, lyricsSize * 0.5f, _chipBgPaint);
            _chipBorderPaint.Color = frame.TextColor.WithAlpha((byte)((frame.ShowLyrics ? 98 : lyricsHovered ? 72 : 34) * alphaFactor));
            canvas.DrawCircle(lyricsRect.MidX, lyricsRect.MidY, lyricsSize * 0.5f, _chipBorderPaint);
            _textPaint.Color = (frame.ShowLyrics ? SKColors.White : frame.TextColor).WithAlpha((byte)((frame.ShowLyrics ? 250 : lyricsHovered ? 235 : 200) * alphaFactor));
            canvas.DrawText("¶", lyricsRect.MidX, lyricsRect.MidY + 4.3f, SKTextAlign.Center, _compactFont, _textPaint);
        }

        // Right-edge Palette button (Music tab or hovered/active ambient art)
        float paletteSize = rect.Width < 395f ? 22f : 24f;
        var paletteRect = new SKRect(rect.Right - padX - paletteSize, tabY, rect.Right - padX, tabY + paletteSize);
        if (frame.ActiveTab == NotchTab.Music || frame.AmbientAlbumArt || frame.HoveredControl == NotchControlId.PaletteToggle)
        {
            DrawPaletteCircleButton(
                canvas, paletteRect,
                active: frame.AmbientAlbumArt,
                hovered: frame.HoveredControl == NotchControlId.PaletteToggle,
                musicAccent, frame.TextColor, alphaFactor);
        }

        float btnW = iconBtnSize;
        float step = iconBtnSize + stepGap;
        float totalBarW = tabs.Count * iconBtnSize + MathF.Max(0, tabs.Count - 1) * stepGap + 8f + iconBtnSize;
        float barStart = rect.MidX - totalBarW * 0.5f;

        SKRect tabMusicRect = default, tabControlsRect = default, tabNotificationsRect = default, tabWidgetsRect = default, tabClipboardRect = default, tabDeckRect = default;
        var dynamicHits = new List<NotchDynamicHit>(24);
        bool tabMoving = frame.TabTransitionProgress < 1f && frame.PreviousTab != frame.ActiveTab;
        float tabT = Math.Clamp(frame.TabTransitionProgress, 0f, 1f);
        float tabEase = 1f - MathF.Pow(1f - tabT, 3f);
        float dotEase = 1f - (1f + 9f * tabT) * MathF.Exp(-9f * tabT);
        SKRect activeTabRect = default, previousTabRect = default;
        SKColor activeTabAccent = frame.AccentColor;
        int activeIndex = -1, previousIndex = -1;

        for (int i = 0; i < tabs.Count; i++)
        {
            var t = tabs[i];
            float x = barStart + i * step;
            var r = new SKRect(x, tabY, x + iconBtnSize, tabY + iconBtnSize);
            bool isActive = frame.ActiveTab == t.Tab;
            bool isHovered = frame.HoveredControl == t.Ctrl;

            DrawCenteredLucideTabIcon(canvas, r, t.LucideIcon, isActive, isHovered, t.Accent, frame.TextColor, alphaFactor, t.Badge, t.LiveDot, drawIndicator: !tabMoving);
            if (isActive)
            {
                activeTabRect = r;
                activeTabAccent = t.Accent;
                activeIndex = i;
            }
            if (t.Tab == frame.PreviousTab)
            {
                previousTabRect = r;
                previousIndex = i;
            }

            switch (t.Tab)
            {
                case NotchTab.Music: tabMusicRect = r; break;
                case NotchTab.Controls: tabControlsRect = r; break;
                case NotchTab.Notifications: tabNotificationsRect = r; break;
                case NotchTab.Widgets: tabWidgetsRect = r; break;
                case NotchTab.Clipboard: tabClipboardRect = r; break;
                case NotchTab.Deck: tabDeckRect = r; break;
            }
            dynamicHits.Add(new NotchDynamicHit(r, t.Ctrl));
        }

        if (tabMoving && activeTabRect != default)
        {
            float fromX = previousTabRect != default ? previousTabRect.MidX : activeTabRect.MidX;
            float glideX = fromX + (activeTabRect.MidX - fromX) * dotEase;
            var glide = new SKRect(glideX - 1.4f, activeTabRect.Bottom - 2.2f, glideX + 1.4f, activeTabRect.Bottom + 0.6f);
            _dotPaint.Color = activeTabAccent.WithAlpha((byte)(255 * alphaFactor));
            canvas.DrawRoundRect(glide, 0.7f, 0.7f, _dotPaint);
        }

        float dividerX = barStart + tabs.Count * iconBtnSize + MathF.Max(0, tabs.Count - 1) * stepGap + 2f;
        _borderPaint.Color = frame.TextColor.WithAlpha((byte)(48 * alphaFactor));
        canvas.DrawLine(dividerX, tabY + 5f, dividerX, tabY + iconBtnSize - 5f, _borderPaint);

        var settingsRect = new SKRect(dividerX + 5f, tabY, dividerX + 5f + iconBtnSize, tabY + iconBtnSize);
        DrawCenteredLucideTabIcon(
            canvas, settingsRect, Lucide.Settings,
            active: false,
            hovered: frame.HoveredControl == NotchControlId.OpenSettings,
            frame.AccentColor, frame.TextColor, alphaFactor);

        float bodyTop = topBarTop + topBarH + (rect.Height < 170f ? 6f : 8f);
        float bodyBottomInset = rect.Height < 170f ? MathF.Max(12f, frame.CornerRadius * 0.34f) : MathF.Max(16f, frame.CornerRadius * 0.42f);
        var bodyRect = new SKRect(rect.Left + padX, bodyTop, rect.Right - padX, rect.Bottom - bodyBottomInset);

        static NotchHitLayout MergeTabHits(NotchHitLayout layout, List<NotchDynamicHit> tabHits, SKRect clipRect, SKRect deckRect)
        {
            var merged = new List<NotchDynamicHit>(tabHits.Count + (layout.DynamicHits?.Count ?? 0));
            if (layout.DynamicHits is not null) merged.AddRange(layout.DynamicHits);
            merged.AddRange(tabHits);
            return layout with { DynamicHits = merged, TabClipboard = clipRect, TabDeck = deckRect };
        }

        NotchHitLayout DispatchActiveTabBody(NotchRenderFrame frame)
        {
            if (frame.ActiveTab == NotchTab.Web)
            {
                return DrawWebTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Agents)
            {
                return DrawAgentsTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Shelf)
            {
                return DrawShelfTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Clipboard)
            {
                return DrawClipboardTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Launcher)
            {
                return DrawLauncherTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Calls)
            {
                return DrawCallsTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Deck)
            {
                return DrawDeckTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect, dynamicHits)
                    with { TabClipboard = tabClipboardRect, TabDeck = tabDeckRect };
            }

            if (frame.ActiveTab == NotchTab.Controls)
            {
                return MergeTabHits(
                    DrawControlsTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect),
                    dynamicHits, tabClipboardRect, tabDeckRect);
            }

            if (frame.ActiveTab == NotchTab.Notifications)
            {
                return MergeTabHits(
                    DrawNotificationsTab(canvas, bodyRect, frame, alphaFactor, isInteractive, tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, paletteRect, settingsRect),
                    dynamicHits, tabClipboardRect, tabDeckRect);
            }

            if (frame.ActiveTab == NotchTab.Widgets)
            {
                IReadOnlyList<NotchDynamicHit> widgetHits = DrawWidgetsTab(canvas, bodyRect, frame, alphaFactor);
                var merged = new List<NotchDynamicHit>(widgetHits.Count + dynamicHits.Count);
                merged.AddRange(widgetHits);
                merged.AddRange(dynamicHits);
                return new NotchHitLayout(
                    IsInteractive: isInteractive,
                    TabMusic: tabMusicRect,
                    TabControls: tabControlsRect,
                    TabNotifications: tabNotificationsRect,
                    TabStatus: tabWidgetsRect,
                    LyricsToggle: default,
                    PaletteToggle: paletteRect,
                    OpenSettings: settingsRect,
                    QuickToggleMode: default,
                    PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
                    VolumeMuteButton: default, VolumeTrack: default, VolumeHitBox: default, BrightnessTrack: default, BrightnessHitBox: default,
                    OutputDeviceButton: default, WifiButton: default, BluetoothButton: default, DndButton: default, PowerModeButton: default,
                    QuickRemind5mButton: default, QuickRemind15mButton: default, QuickRemind30mButton: default, ClearAllButton: default,
                    DynamicHits: merged,
                    TabClipboard: tabClipboardRect,
                    TabDeck: tabDeckRect);
            }

            if (!media.HasSession)
            {
                DrawExpandedEmptyMusic(canvas, bodyRect, frame, alphaFactor);
                return new NotchHitLayout(
                    IsInteractive: isInteractive,
                    TabMusic: tabMusicRect,
                    TabControls: tabControlsRect,
                    TabNotifications: tabNotificationsRect,
                    TabStatus: tabWidgetsRect,
                    LyricsToggle: lyricsRect,
                    PaletteToggle: paletteRect,
                    OpenSettings: settingsRect,
                    QuickToggleMode: default,
                    PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
                    VolumeMuteButton: default, VolumeTrack: default, VolumeHitBox: default, BrightnessTrack: default, BrightnessHitBox: default,
                    OutputDeviceButton: default, WifiButton: default, BluetoothButton: default, DndButton: default, PowerModeButton: default,
                    QuickRemind5mButton: default, QuickRemind15mButton: default, QuickRemind30mButton: default, ClearAllButton: default,
                    DynamicHits: dynamicHits,
                    TabClipboard: tabClipboardRect,
                    TabDeck: tabDeckRect);
            }

            return MergeTabHits(
                DrawExpandedNowPlaying(
                    canvas, bodyRect, frame, media, alphaFactor, isInteractive,
                    tabMusicRect, tabControlsRect, tabNotificationsRect, tabWidgetsRect, lyricsRect, paletteRect, settingsRect,
                    includeInlineLyrics: frame.ShowLyrics && frame.EnableSyncedLyrics),
                dynamicHits, tabClipboardRect, tabDeckRect);
        }

        if (!tabMoving)
        {
            return DispatchActiveTabBody(frame);
        }

        // 240ms cross-fade: the outgoing body slides away and fades out while the incoming body glides in from the tab-index direction.
        const float tabGlidePx = 12f;
        float glideDir = activeIndex >= 0 && previousIndex >= 0
            ? MathF.Sign(activeIndex - previousIndex)
            : MathF.Sign((int)frame.ActiveTab - (int)frame.PreviousTab);
        int hitMark = dynamicHits.Count;

        canvas.Save();
        canvas.Translate(-glideDir * tabEase * tabGlidePx, 0f);
        _transitionLayerPaint.Color = new SKColor(255, 255, 255, (byte)(255 * (1f - tabEase)));
        canvas.SaveLayer(_transitionLayerPaint);
        DispatchActiveTabBody(frame with { ActiveTab = frame.PreviousTab });
        canvas.Restore();
        canvas.Restore();
        dynamicHits.RemoveRange(hitMark, dynamicHits.Count - hitMark);

        canvas.Save();
        canvas.Translate(glideDir * (1f - tabEase) * tabGlidePx, 0f);
        _transitionLayerPaint.Color = new SKColor(255, 255, 255, (byte)(255 * tabEase));
        canvas.SaveLayer(_transitionLayerPaint);
        NotchHitLayout tabLayout = DispatchActiveTabBody(frame);
        canvas.Restore();
        canvas.Restore();
        return tabLayout;
    }

    private static class Lucide
    {
        public const string ArrowUpRight = "M7 17L17 7 M7 7h10v10";
        public const string Battery = "M4.0 7.0h12.0a2.0 2.0 0 0 1 2.0 2.0v6.0a2.0 2.0 0 0 1 -2.0 2.0h-12.0a2.0 2.0 0 0 1 -2.0 -2.0v-6.0a2.0 2.0 0 0 1 2.0 -2.0zM22.0 11.0L22.0 13.0";
        public const string BatteryCharging = "M15 7h1a2 2 0 0 1 2 2v6a2 2 0 0 1-2 2h-2 M6 7H4a2 2 0 0 0-2 2v6a2 2 0 0 0 2 2h1 M11 7l-3 5h4l-3 5 M22 11v2";
        public const string Bell = "M6 8a6 6 0 0 1 12 0c0 7 3 9 3 9H3s3-2 3-9M10.3 21a1.94 1.94 0 0 0 3.4 0";
        public const string Bluetooth = "M7 7l10 10-5 5V2l5 5L7 17";
        public const string Camera = "M14.5 4h-5L7 7H4a2 2 0 0 0-2 2v9a2 2 0 0 0 2 2h16a2 2 0 0 0 2-2V9a2 2 0 0 0-2-2h-3l-2.5-3z M12 10a3 3 0 1 0 0 6 3 3 0 0 0 0-6z";
        public const string Clipboard = "M9.0 2.0h6.0a1.0 1.0 0 0 1 1.0 1.0v2.0a1.0 1.0 0 0 1 -1.0 1.0h-6.0a1.0 1.0 0 0 1 -1.0 -1.0v-2.0a1.0 1.0 0 0 1 1.0 -1.0zM16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2";
        public const string File = "M14.5 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V7.5L14.5 2z M14 2v6h6";
        public const string Folder = "M20 20a2 2 0 0 0 2-2V8a2 2 0 0 0-2-2h-7.9a2 2 0 0 1-1.69-.9L9.6 3.9A2 2 0 0 0 7.93 3H4a2 2 0 0 0-2 2v13a2 2 0 0 0 2 2Z";
        public const string Globe = "M2.0 12.0a10.0 10.0 0 1 0 20.0 0a10.0 10.0 0 1 0 -20.0 0M12 2a14.5 14.5 0 0 0 0 20 14.5 14.5 0 0 0 0-20M2 12h20";
        public const string Grip = "M11.0 9.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0M18.0 9.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0M4.0 9.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0M11.0 15.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0M18.0 15.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0M4.0 15.0a1.0 1.0 0 1 0 2.0 0a1.0 1.0 0 1 0 -2.0 0";
        public const string Headphones = "M3 14h3a2 2 0 0 1 2 2v3a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-7a9 9 0 0 1 18 0v7a2 2 0 0 1-2 2h-1a2 2 0 0 1-2-2v-3a2 2 0 0 1 2-2h3";
        public const string Image = "M5 3h14a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2V5a2 2 0 0 1 2-2z M9 7a2 2 0 1 0 0 4 2 2 0 0 0 0-4z M21 15l-5-5L5 21";
        public const string LayoutGrid = "M4.0 3.0h5.0a1.0 1.0 0 0 1 1.0 1.0v5.0a1.0 1.0 0 0 1 -1.0 1.0h-5.0a1.0 1.0 0 0 1 -1.0 -1.0v-5.0a1.0 1.0 0 0 1 1.0 -1.0zM15.0 3.0h5.0a1.0 1.0 0 0 1 1.0 1.0v5.0a1.0 1.0 0 0 1 -1.0 1.0h-5.0a1.0 1.0 0 0 1 -1.0 -1.0v-5.0a1.0 1.0 0 0 1 1.0 -1.0zM15.0 14.0h5.0a1.0 1.0 0 0 1 1.0 1.0v5.0a1.0 1.0 0 0 1 -1.0 1.0h-5.0a1.0 1.0 0 0 1 -1.0 -1.0v-5.0a1.0 1.0 0 0 1 1.0 -1.0zM4.0 14.0h5.0a1.0 1.0 0 0 1 1.0 1.0v5.0a1.0 1.0 0 0 1 -1.0 1.0h-5.0a1.0 1.0 0 0 1 -1.0 -1.0v-5.0a1.0 1.0 0 0 1 1.0 -1.0z";
        public const string MessageCircle = "M7.9 20A9 9 0 1 0 4 16.1L2 22Z";
        public const string Mic = "M12 2a3 3 0 0 0-3 3v7a3 3 0 0 0 6 0V5a3 3 0 0 0-3-3z M19 10v2a7 7 0 0 1-14 0v-2 M12 19v3";
        public const string MicOff = "M2 2l20 20 M18.89 13.23A7.12 7.12 0 0 0 19 12v-2 M5 10v2a7 7 0 0 0 12 5 M15 9.34V5a3 3 0 0 0-5.68-1.33 M9 9v3a3 3 0 0 0 5.12 2.12 M12 19v3";
        public const string Moon = "M12 3a6 6 0 0 0 9 9 9 9 0 1 1-9-9Z";
        public const string Music = "M9 18V5l12-2v13M3.0 18.0a3.0 3.0 0 1 0 6.0 0a3.0 3.0 0 1 0 -6.0 0M15.0 16.0a3.0 3.0 0 1 0 6.0 0a3.0 3.0 0 1 0 -6.0 0";
        public const string Palette = "M12 2a10 10 0 0 0 0 20 1.5 1.5 0 0 0 1.1-2.5 1.5 1.5 0 0 1 1.1-2.5H16a6 6 0 0 0 6-6c0-5-4.5-9-10-9z M7.5 10.5h.01 M10.5 7.5h.01 M14.5 7.5h.01 M17.5 10.5h.01";
        public const string Pin = "M12 17v5 M9 10.76a2 2 0 0 1-1.11 1.79l-1.78.9A2 2 0 0 0 5 15.24V16a1 1 0 0 0 1 1h12a1 1 0 0 0 1-1v-.76a2 2 0 0 0-1.11-1.79l-1.78-.9A2 2 0 0 1 15 10.76V7a1 1 0 0 1 1-1 2 2 0 0 0 0-4H8a2 2 0 0 0 0 4 1 1 0 0 1 1 1z";
        public const string Plus = "M5 12h14 M12 5v14";
        public const string RotateCcw = "M3 12a9 9 0 1 0 9-9 9.75 9.75 0 0 0-6.74 2.74L3 8M3 3v5h5";
        public const string Scissors = "M6 3a3 3 0 1 0 0 6 3 3 0 0 0 0-6z M6 15a3 3 0 1 0 0 6 3 3 0 0 0 0-6z M8.12 8.12L12 12 M20 4L8.12 15.88 M14.8 14.8L20 20";
        public const string Settings = "M12.22 2h-.44a2 2 0 0 0-2 2v.18a2 2 0 0 1-1 1.73l-.43.25a2 2 0 0 1-2 0l-.15-.08a2 2 0 0 0-2.73.73l-.22.38a2 2 0 0 0 .73 2.73l.15.1a2 2 0 0 1 1 1.72v.51a2 2 0 0 1-1 1.74l-.15.09a2 2 0 0 0-.73 2.73l.22.38a2 2 0 0 0 2.73.73l.15-.08a2 2 0 0 1 2 0l.43.25a2 2 0 0 1 1 1.73V20a2 2 0 0 0 2 2h.44a2 2 0 0 0 2-2v-.18a2 2 0 0 1 1-1.73l.43-.25a2 2 0 0 1 2 0l.15.08a2 2 0 0 0 2.73-.73l.22-.39a2 2 0 0 0-.73-2.73l-.15-.08a2 2 0 0 1-1-1.74v-.5a2 2 0 0 1 1-1.74l.15-.09a2 2 0 0 0 .73-2.73l-.22-.38a2 2 0 0 0-2.73-.73l-.15.08a2 2 0 0 1-2 0l-.43-.25a2 2 0 0 1-1-1.73V4a2 2 0 0 0-2-2zM9.0 12.0a3.0 3.0 0 1 0 6.0 0a3.0 3.0 0 1 0 -6.0 0";
        public const string SlidersHorizontal = "M21.0 4.0L14.0 4.0M10.0 4.0L3.0 4.0M21.0 12.0L12.0 12.0M8.0 12.0L3.0 12.0M21.0 20.0L16.0 20.0M12.0 20.0L3.0 20.0M14.0 2.0L14.0 6.0M8.0 10.0L8.0 14.0M16.0 18.0L16.0 22.0";
        public const string Smartphone = "M7.0 2.0h10.0a2.0 2.0 0 0 1 2.0 2.0v16.0a2.0 2.0 0 0 1 -2.0 2.0h-10.0a2.0 2.0 0 0 1 -2.0 -2.0v-16.0a2.0 2.0 0 0 1 2.0 -2.0zM12 18h.01";
        public const string Sparkles = "M12 3l1.8 5.2L19 10l-5.2 1.8L12 17l-1.8-5.2L5 10l5.2-1.8L12 3z M19 3v4 M21 5h-4 M5 17v4 M7 19H3";
        public const string Terminal = "M4 17L10 11L4 5M12.0 19.0L20.0 19.0";
        public const string Trash2 = "M3 6h18 M19 6v14a2 2 0 0 1-2 2H7a2 2 0 0 1-2-2V6 M8 6V4a2 2 0 0 1 2-2h4a2 2 0 0 1 2 2v2 M10 11v6 M14 11v6";
        public const string Type = "M4 7V4h16v3 M9 20h6 M12 4v16";
        public const string Upload = "M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4 M17 8l-5-5-5 5 M12 3v12";
        public const string Video = "M23 7l-7 5 7 5V7z M3 5h11a2 2 0 0 1 2 2v10a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V7a2 2 0 0 1 2-2z";
        public const string Volume2 = "M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298zM16 9a5 5 0 0 1 0 6";
        public const string VolumeX = "M11 4.702a.705.705 0 0 0-1.203-.498L6.413 7.587A1.4 1.4 0 0 1 5.416 8H3a1 1 0 0 0-1 1v6a1 1 0 0 0 1 1h2.416a1.4 1.4 0 0 1 .997.413l3.383 3.384A.705.705 0 0 0 11 19.298zM22.0 9.0L16.0 15.0M16.0 9.0L22.0 15.0";
        public const string Wifi = "M12 20h.01M2 8.82a15 15 0 0 1 20 0M5 12.859a10 10 0 0 1 14 0M8.5 16.429a5 5 0 0 1 7 0";
    }

    private void DrawCenteredLucideTabIcon(
        SKCanvas canvas,
        SKRect bounds,
        string lucidePath,
        bool active,
        bool hovered,
        SKColor accent,
        SKColor textColor,
        float alphaFactor,
        int badgeCount = 0,
        bool liveGreenDot = false,
        bool drawIndicator = true)
    {
        if (hovered)
        {
            _chipBgPaint.Color = textColor.WithAlpha((byte)(22 * alphaFactor));
            canvas.DrawRoundRect(bounds, 6.5f, 6.5f, _chipBgPaint);
        }

        byte iconAlpha = (byte)((active ? 255 : hovered ? 225 : 138) * alphaFactor);
        float iconSize = Math.Clamp(bounds.Width * 0.68f, 13.5f, 15.2f);
        DrawLucideIcon(canvas, lucidePath, bounds.MidX, bounds.MidY - 1f, iconSize, textColor.WithAlpha(iconAlpha), 1.75f);

        if (liveGreenDot)
        {
            _dotPaint.Color = new SKColor(34, 197, 94).WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawCircle(bounds.Right - 3.2f, bounds.Top + 3.2f, 1.7f, _dotPaint);
        }
        else if (badgeCount > 0)
        {
            _dotPaint.Color = new SKColor(244, 63, 94).WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawCircle(bounds.Right - 3.2f, bounds.Top + 3.2f, 1.7f, _dotPaint);
        }

        if (active && drawIndicator)
        {
            var indicator = new SKRect(bounds.MidX - 1.4f, bounds.Bottom - 2.2f, bounds.MidX + 1.4f, bounds.Bottom + 0.6f);
            _dotPaint.Color = accent.WithAlpha((byte)(255 * alphaFactor));
            canvas.DrawRoundRect(indicator, 0.7f, 0.7f, _dotPaint);
        }
    }

    private void DrawLucideIcon(SKCanvas canvas, string pathData, float cx, float cy, float size, SKColor color, float strokeWidth = 1.75f)
    {
        if (string.IsNullOrWhiteSpace(pathData)) return;
        if (!_lucidePathCache.TryGetValue(pathData, out SKPath? path))
        {
            path = SKPath.ParseSvgPathData(pathData) ?? new SKPath();
            _lucidePathCache[pathData] = path;
        }
        float scale = size / 24f;
        canvas.Save();
        canvas.Translate(cx - size * 0.5f, cy - size * 0.5f);
        canvas.Scale(scale, scale);
        _strokePaint.Color = color;
        _strokePaint.StrokeWidth = strokeWidth / MathF.Max(0.25f, scale);
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.StrokeJoin = SKStrokeJoin.Round;
        canvas.DrawPath(path, _strokePaint);
        canvas.Restore();
    }

    private static bool ContainsNonAscii(string text)
    {
        foreach (char c in text)
        {
            if (c >= '\u0080' || c < ' ')
                return true;
        }
        return false;
    }

    private static bool IsEmojiCodepoint(int cp)
    {
        return cp is
            (>= 0x23E9 and <= 0x23F3) or
            (>= 0x23F8 and <= 0x23FA) or
            0x2600 or 0x2601 or 0x260E or 0x2614 or 0x2615 or 0x261D or
            0x2620 or 0x2622 or 0x2623 or 0x262E or 0x262F or
            (>= 0x2638 and <= 0x263A) or
            (>= 0x2648 and <= 0x2653) or
            0x2660 or 0x2663 or 0x2665 or 0x2666 or 0x2668 or 0x267B or 0x267F or
            0x2693 or 0x26A0 or 0x26A1 or 0x26BD or 0x26BE or 0x26C4 or 0x26C5 or
            0x26D4 or 0x26EA or 0x26F2 or 0x26F3 or 0x26F5 or 0x26FA or 0x26FD or
            0x2702 or 0x2705 or (>= 0x2708 and <= 0x270D) or 0x2728 or
            0x274C or 0x274E or (>= 0x2753 and <= 0x2755) or 0x2757 or
            0x2763 or 0x2764 or 0x2B50 or 0x2B55;
    }

    private SKFont GetOrCreateFallbackFont(SKTypeface typeface, float size)
    {
        var key = (typeface.Handle, size);
        if (_fallbackFontCache.TryGetValue(key, out SKFont? existing))
            return existing;
        SKFont created = CreateRendererFont(typeface, size);
        _fallbackFontCache[key] = created;
        return created;
    }

    private SKFont ResolveFallbackFont(string element, SKFont primaryFont, out string normalized)
    {
        normalized = element;
        if (element.Length == 1 && element[0] >= ' ' && element[0] < '\u0080')
            return primaryFont;

        if (Rune.DecodeFromUtf16(element, out Rune rune, out int _) != OperationStatus.Done)
            return primaryFont;

        bool forceText = element.Contains('\uFE0E');
        if ((element.Contains('\uFE0F') || element.Contains('\u200D') || element.Contains('\u20E3') ||
             rune.Value >= 0x1F000 || (!forceText && IsEmojiCodepoint(rune.Value))) &&
            _emojiTypeface is not null && _emojiTypeface.GetGlyph(rune.Value) != 0)
        {
            if (element.Length > 1 && (element.Contains('\uFE0F') || element.Contains('\uFE0E')))
                normalized = element.Replace("\uFE0F", string.Empty).Replace("\uFE0E", string.Empty);
            if (normalized.Contains('\u200D') && _emojiTypeface.GetGlyph(0x200D) == 0)
                normalized = normalized.Replace("\u200D", string.Empty);
            return GetOrCreateFallbackFont(_emojiTypeface, primaryFont.Size);
        }

        if (primaryFont.GetGlyph(rune.Value) != 0)
            return primaryFont;

        SKFontStyle style = primaryFont.Typeface?.FontStyle ?? SKFontStyle.Normal;
        int slantCode = style.Slant == SKFontStyleSlant.Italic ? 1 : style.Slant == SKFontStyleSlant.Oblique ? 2 : 0;
        var cacheKey = (rune.Value, (style.Weight << 8) | slantCode);
        if (!_fallbackTypefaceCache.TryGetValue(cacheKey, out SKTypeface? fallbackTf))
        {
            fallbackTf = SKFontManager.Default.MatchCharacter(null, style, null, rune.Value);
            if (_fallbackTypefaceCache.Count > 256)
            {
                foreach (SKTypeface? tf in _fallbackTypefaceCache.Values)
                    tf?.Dispose();
                _fallbackTypefaceCache.Clear();
                foreach (SKFont font in _fallbackFontCache.Values)
                    font.Dispose();
                _fallbackFontCache.Clear();
            }
            _fallbackTypefaceCache[cacheKey] = fallbackTf;
        }

        if (fallbackTf is not null)
            return GetOrCreateFallbackFont(fallbackTf, primaryFont.Size);

        return _emojiTypeface is not null && _emojiTypeface.GetGlyph(rune.Value) != 0
            ? GetOrCreateFallbackFont(_emojiTypeface, primaryFont.Size)
            : primaryFont;
    }

    private void ShapeTextRuns(string text, SKFont primaryFont, out float totalWidth)
    {
        _textRuns.Clear();
        totalWidth = 0f;
        if (string.IsNullOrEmpty(text)) return;

        if (!ContainsNonAscii(text))
        {
            _textRuns.Add((text, primaryFont));
            totalWidth = primaryFont.MeasureText(text);
            return;
        }

        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        var sb = new StringBuilder();
        SKFont? currentFont = null;
        while (enumerator.MoveNext())
        {
            string element = enumerator.GetTextElement();
            SKFont fontForEl = ResolveFallbackFont(element, primaryFont, out string normalizedEl);
            if (string.IsNullOrEmpty(normalizedEl)) continue;

            if (currentFont is null)
            {
                currentFont = fontForEl;
                sb.Append(normalizedEl);
            }
            else if (ReferenceEquals(currentFont, fontForEl))
            {
                sb.Append(normalizedEl);
            }
            else
            {
                string run = sb.ToString();
                _textRuns.Add((run, currentFont));
                totalWidth += currentFont.MeasureText(run);
                sb.Clear();
                sb.Append(normalizedEl);
                currentFont = fontForEl;
            }
        }

        if (currentFont is not null && sb.Length > 0)
        {
            string tail = sb.ToString();
            _textRuns.Add((tail, currentFont));
            totalWidth += currentFont.MeasureText(tail);
        }
    }

    private float MeasureTextWithFallback(string text, SKFont font)
    {
        ShapeTextRuns(text, font, out float width);
        return width;
    }

    private void DrawTextWithFallback(SKCanvas canvas, string text, float x, float y, SKTextAlign align, SKFont font, SKPaint paint)
    {
        if (string.IsNullOrEmpty(text)) return;
        if (!ContainsNonAscii(text))
        {
            canvas.DrawText(text, x, y, align, font, paint);
            return;
        }

        ShapeTextRuns(text, font, out float totalWidth);
        if (_textRuns.Count == 0) return;

        float startX = align == SKTextAlign.Center
            ? x - totalWidth * 0.5f
            : align == SKTextAlign.Right ? x - totalWidth : x;

        for (int i = 0; i < _textRuns.Count; i++)
        {
            var (runText, runFont) = _textRuns[i];
            canvas.DrawText(runText, startX, y, SKTextAlign.Left, runFont, paint);
            startX += runFont.MeasureText(runText);
        }
    }

    private void DrawPaletteCircleButton(
        SKCanvas canvas,
        SKRect bounds,
        bool active,
        bool hovered,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        const float corner = 8f;
        _chipBgPaint.Color = (active ? accent : textColor).WithAlpha((byte)((hovered ? 36 : active ? 28 : 14) * alphaFactor));
        canvas.DrawRoundRect(bounds, corner, corner, _chipBgPaint);

        _chipBorderPaint.Color = (active ? accent : textColor).WithAlpha((byte)((hovered ? 105 : active ? 95 : 52) * alphaFactor));
        canvas.DrawRoundRect(bounds, corner, corner, _chipBorderPaint);

        SKColor ink = (active ? SKColors.White : textColor).WithAlpha((byte)((hovered || active ? 245 : 195) * alphaFactor));
        DrawLucideIcon(canvas, Lucide.Palette, bounds.MidX, bounds.MidY, 13.5f, ink, 1.6f);
    }

    private void DrawUtilityPill(
        SKCanvas canvas,
        SKRect bounds,
        string label,
        bool active,
        bool hovered,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        byte bgA = (byte)((active ? 44 : hovered ? 26 : 14) * alphaFactor);
        _chipBgPaint.Color = (active ? accent : textColor).WithAlpha(bgA);
        canvas.DrawRoundRect(bounds, 11f, 11f, _chipBgPaint);

        if (active)
        {
            _chipBorderPaint.Color = accent.WithAlpha((byte)(125 * alphaFactor));
            canvas.DrawRoundRect(bounds, 11f, 11f, _chipBorderPaint);
        }

        _textPaint.Color = (active ? accent : textColor).WithAlpha((byte)((active ? 255 : 185) * alphaFactor));
        canvas.DrawText(label, bounds.MidX, bounds.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);
    }

    private void DrawExpandedEmptyMusic(SKCanvas canvas, SKRect body, NotchRenderFrame frame, float alphaFactor)
    {
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(160 * alphaFactor);

        float boxSize = Math.Clamp(body.Height * 0.58f, 56f, 84f);
        var artBox = new SKRect(body.Left, body.Top + 4f, body.Left + boxSize, body.Top + 4f + boxSize);
        DrawArtworkOrPlaceholder(canvas, artBox, 15f, null, frame.AccentColor, alphaFactor);

        float textX = artBox.Right + 16f;
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText("Nothing Playing", textX, artBox.Top + 26f, SKTextAlign.Left, _headerFont, _textPaint);

        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        string hint = FitTextWithEllipsis("Play Spotify, YouTube, or any media app", _subFont, body.Right - textX);
        DrawTextWithFallback(canvas, hint, textX, artBox.Top + 46f, SKTextAlign.Left, _subFont, _textPaint);

        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        var pillRect = new SKRect(body.Left, body.Bottom - 30f, body.Right, body.Bottom);
        _chipBgPaint.Color = (isLight ? frame.TextColor : SKColors.White).WithAlpha((byte)((isLight ? 15 : 22) * alphaFactor));
        canvas.DrawRoundRect(pillRect, 15f, 15f, _chipBgPaint);
        if (!isLight)
        {
            _chipBorderPaint.Color = new SKColor(255, 255, 255, (byte)(42 * alphaFactor));
            canvas.DrawRoundRect(pillRect, 15f, 15f, _chipBorderPaint);
        }

        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        string themeName = NotchThemes.Get(frame.ThemePreset).DisplayName;
        string footer = FitTextWithEllipsis($"Surface: {themeName}  •  Click gear icon for Appearance", _smallFont, pillRect.Width - 16f);
        DrawTextWithFallback(canvas, footer, pillRect.MidX, pillRect.MidY + 3.6f, SKTextAlign.Center, _smallFont, _textPaint);
    }

    private static string FormatFocusRemaining(FocusTimerState? focus)
    {
        if (focus is null) return "25:00";
        try
        {
            var t = focus.GetType();
            foreach (var prop in t.GetProperties())
            {
                if (prop.PropertyType == typeof(TimeSpan) && prop.GetValue(focus) is TimeSpan ts)
                {
                    int totalSecs = Math.Max(0, (int)Math.Ceiling(ts.TotalSeconds));
                    return $"{totalSecs / 60:00}:{totalSecs % 60:00}";
                }
            }
            foreach (var prop in t.GetProperties())
            {
                if (prop.PropertyType == typeof(int) && prop.Name.Contains("Remain", StringComparison.OrdinalIgnoreCase) && prop.GetValue(focus) is int secs)
                {
                    int s = Math.Max(0, secs);
                    return $"{s / 60:00}:{s % 60:00}";
                }
            }
        }
        catch { }
        return "25:00";
    }

    private IReadOnlyList<NotchDynamicHit> DrawWidgetsTab(SKCanvas canvas, SKRect body, NotchRenderFrame frame, float alphaFactor)
    {
        if (body.Height < 102f)
        {
            return DrawCompactWidgetsTab(canvas, body, frame, alphaFactor);
        }

        byte textAlpha = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte mutedAlpha = (byte)(192 * alphaFactor);
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        const float gap = 8f;
        float cardWidth = (body.Width - gap) / 2f;
        float cardHeight = (body.Height - gap) / 2f;

        SKRect[] rects =
        [
            new SKRect(body.Left, body.Top, body.Left + cardWidth, body.Top + cardHeight),
            new SKRect(body.Left + cardWidth + gap, body.Top, body.Right, body.Top + cardHeight),
            new SKRect(body.Left, body.Top + cardHeight + gap, body.Left + cardWidth, body.Bottom),
            new SKRect(body.Left + cardWidth + gap, body.Top + cardHeight + gap, body.Right, body.Bottom)
        ];

        WidgetKind[] defaultSlots =
        [
            WidgetKind.Clock,
            WidgetKind.Todo,
            WidgetKind.Weather,
            WidgetKind.Battery
        ];

        var dynamicHits = new List<NotchDynamicHit>(16);
        for (int i = 0; i < 4; i++)
        {
            WidgetKind kind = frame.WidgetSlots is not null && i < frame.WidgetSlots.Count && Enum.IsDefined(frame.WidgetSlots[i])
                ? frame.WidgetSlots[i]
                : defaultSlots[i];
            DrawWidgetSlot(canvas, rects[i], i, kind, frame, alphaFactor, textAlpha, mutedAlpha, isLight, dynamicHits);
        }

        // Center floating circular Bell shortcut (added first so it takes hit priority over card corners)
        const float bellRadius = 16.5f;
        var centerBellRect = new SKRect(body.MidX - bellRadius, body.MidY - bellRadius, body.MidX + bellRadius, body.MidY + bellRadius);
        dynamicHits.Insert(0, new NotchDynamicHit(centerBellRect, NotchControlId.TabNotifications));

        bool hoverBell = frame.HoveredControl == NotchControlId.TabNotifications;
        _dotPaint.Color = (isLight ? new SKColor(238, 240, 246) : new SKColor(20, 21, 26)).WithAlpha((byte)(250 * alphaFactor));
        canvas.DrawCircle(body.MidX, body.MidY, bellRadius + 2.5f, _dotPaint);
        _dotPaint.Color = (hoverBell
            ? (isLight ? new SKColor(210, 216, 228) : new SKColor(50, 53, 62))
            : (isLight ? new SKColor(225, 228, 236) : new SKColor(34, 36, 42))).WithAlpha((byte)(248 * alphaFactor));
        canvas.DrawCircle(body.MidX, body.MidY, bellRadius, _dotPaint);
        _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hoverBell ? 95 : 58) * alphaFactor));
        canvas.DrawCircle(body.MidX, body.MidY, bellRadius, _chipBorderPaint);
        DrawLucideIcon(canvas, Lucide.Bell, body.MidX, body.MidY, 14f, frame.TextColor.WithAlpha((byte)(242 * alphaFactor)));
        if (frame.Notifications.PendingCount > 0)
        {
            _dotPaint.Color = new SKColor(239, 68, 68).WithAlpha((byte)(245 * alphaFactor));
            canvas.DrawCircle(body.MidX + 6.5f, body.MidY - 6.5f, 2.4f, _dotPaint);
        }

        return dynamicHits;
    }

    private void DrawWidgetSlot(
        SKCanvas canvas,
        SKRect card,
        int slotIndex,
        WidgetKind kind,
        NotchRenderFrame frame,
        float alphaFactor,
        byte textAlpha,
        byte mutedAlpha,
        bool isLight,
        List<NotchDynamicHit> dynamicHits)
    {
        DrawGlassCard(canvas, card, 14.5f, isLight, alphaFactor);

        // Notch-center inner clearance so cards never collide with the central floating bell
        float leftPad = slotIndex == 3 ? 21f : 14f;
        float rightPad = slotIndex == 2 ? 21f : 14f;
        float bottomLeftPad = slotIndex == 1 ? 22f : 14f;
        float bottomRightPad = slotIndex == 0 ? 22f : 14f;

        switch (kind)
        {
            case WidgetKind.Clock:
            {
                DateTime now = frame.Status.LocalNow == default ? DateTime.Now : frame.Status.LocalNow;
                string clockText = frame.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm");
                string period = frame.Use24HourClock ? string.Empty : now.ToString("tt");
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(clockText, card.Left + leftPad, card.Top + 31f, SKTextAlign.Left, _bigClockFont, _textPaint);
                if (period.Length > 0)
                {
                    float clockWidth = _bigClockFont.MeasureText(clockText);
                    _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                    canvas.DrawText(period, card.Left + leftPad + 4f + clockWidth, card.Top + 30f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                }

                _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                canvas.DrawText(now.ToString("ddd").ToUpperInvariant(), card.Right - rightPad, card.Top + 21f, SKTextAlign.Right, _smallMediumFont, _textPaint);

                var worldHit = new SKRect(card.Left + 8f, card.Bottom - 26f, card.Right - (slotIndex == 0 ? 18f : 8f), card.Bottom - 4f);
                dynamicHits.Add(new NotchDynamicHit(worldHit, NotchControlId.WidgetClockCycle));
                byte worldAlpha = frame.HoveredControl == NotchControlId.WidgetClockCycle ? textAlpha : mutedAlpha;
                DrawLucideIcon(canvas, Lucide.Globe, card.Left + bottomLeftPad + 5f, card.Bottom - 16f, 11.5f, frame.TextColor.WithAlpha(worldAlpha), 1.6f);

                string worldLabel;
                string worldRight;
                if (!string.IsNullOrWhiteSpace(frame.WorldClockCity))
                {
                    worldLabel = frame.WorldClockCity;
                    DateTime worldDt = ResolveWorldClockTime(frame.WorldClockTimeZoneId, frame.WorldClockOffsetHours);
                    worldRight = frame.Use24HourClock ? worldDt.ToString("HH:mm") : worldDt.ToString("h:mm tt");
                }
                else
                {
                    worldLabel = now.ToString("ddd, MMM d");
                    worldRight = FormatTimeZoneAbbrev(TimeZoneInfo.Local);
                }

                float rightW = _widgetSubFont.MeasureText(worldRight);
                float maxWorldW = MathF.Max(30f, card.Right - bottomRightPad - rightW - 8f - (card.Left + bottomLeftPad + 14f));
                _textPaint.Color = frame.TextColor.WithAlpha(worldAlpha);
                DrawTextWithFallback(canvas, FitTextWithEllipsis(worldLabel, _widgetSubFont, maxWorldW), card.Left + bottomLeftPad + 14f, card.Bottom - 12f, SKTextAlign.Left, _widgetSubFont, _textPaint);
                canvas.DrawText(worldRight, card.Right - bottomRightPad, card.Bottom - 12f, SKTextAlign.Right, _widgetSubFont, _textPaint);
                break;
            }

            case WidgetKind.Calendar:
            {
                DateTime now = frame.Status.LocalNow == default ? DateTime.Now : frame.Status.LocalNow;
                string dayNum = now.Day.ToString();
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(dayNum, card.Left + leftPad, card.Top + 29f, SKTextAlign.Left, _bigClockFont, _textPaint);
                float dayNumW = _bigClockFont.MeasureText(dayNum);
                float metaX = card.Left + leftPad + dayNumW + 7f;
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(now.ToString("ddd").ToUpperInvariant(), metaX, card.Top + 18f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                canvas.DrawText(now.ToString("MMM").ToUpperInvariant(), metaX, card.Top + 29f, SKTextAlign.Left, _smallFont, _textPaint);

                int weekNum = ISOWeek.GetWeekOfYear(now);
                _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                canvas.DrawText($"Week {weekNum}", card.Right - rightPad, card.Top + 19f, SKTextAlign.Right, _smallMediumFont, _textPaint);

                DateTime weekStart = now.Date.AddDays(-(int)now.DayOfWeek);
                float stripLeft = card.Left + bottomLeftPad - 2f;
                float colW = (card.Right - MathF.Max(12f, bottomRightPad - 4f) - stripLeft) / 7f;
                string[] days = ["S", "M", "T", "W", "T", "F", "S"];
                for (int d = 0; d < 7; d++)
                {
                    DateTime cellDay = weekStart.AddDays(d);
                    float cx = stripLeft + (d + 0.5f) * colW;
                    bool isToday = cellDay.Date == now.Date;
                    if (isToday)
                    {
                        var pill = new SKRect(cx - 10f, card.Bottom - 33f, cx + 10f, card.Bottom - 5f);
                        _dotPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(46 * alphaFactor));
                        canvas.DrawRoundRect(pill, 6f, 6f, _dotPaint);
                    }
                    _textPaint.Color = frame.TextColor.WithAlpha(isToday ? textAlpha : mutedAlpha);
                    canvas.DrawText(days[d], cx, card.Bottom - 22f, SKTextAlign.Center, _smallFont, _textPaint);
                    _textPaint.Color = frame.TextColor.WithAlpha(isToday ? textAlpha : (byte)(210 * alphaFactor));
                    canvas.DrawText(cellDay.Day.ToString(), cx, card.Bottom - 9.5f, SKTextAlign.Center, _smallMediumFont, _textPaint);
                }
                break;
            }

            case WidgetKind.Todo:
            {
                var todoRows = BuildTodoDisplayRows(frame.Notifications.Reminders, frame.CompletingReminders, 2);
                int activeCount = frame.Notifications.Reminders.Count(r => !r.IsDone);
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText("To do", card.Left + leftPad, card.Top + 21f, SKTextAlign.Left, _widgetTitleFont, _textPaint);
                float titleW = _widgetTitleFont.MeasureText("To do");
                _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                canvas.DrawText(activeCount.ToString(), card.Left + leftPad + 7f + titleW, card.Top + 21f, SKTextAlign.Left, _smallMediumFont, _textPaint);

                var addBtn = new SKRect(card.Right - 28f, card.Top + 8f, card.Right - 10f, card.Top + 26f);
                dynamicHits.Add(new NotchDynamicHit(addBtn, NotchControlId.QuickRemind15m));
                DrawGlassChip(canvas, addBtn, 9f, active: false, hovered: frame.HoveredControl == NotchControlId.QuickRemind15m, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText("+", addBtn.MidX, addBtn.MidY + 3.8f, SKTextAlign.Center, _smallMediumFont, _textPaint);

                if (todoRows.Count == 0)
                {
                    _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis("Click + for 15m reminder", _widgetSubFont, card.Width - bottomLeftPad - 12f), card.Left + bottomLeftPad, card.Bottom - 14f, SKTextAlign.Left, _widgetSubFont, _textPaint);
                }
                else
                {
                    for (int rIdx = 0; rIdx < todoRows.Count; rIdx++)
                    {
                        var (rem, compProg) = todoRows[rIdx];
                        float rowY = card.Top + 37f + rIdx * 19f;
                        float rowPadL = rIdx == 1 ? bottomLeftPad : 14f;
                        bool isCompleting = compProg >= 0f;
                        float slideY = isCompleting ? -4f * EaseOutCubic(Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f)) : 0f;
                        float fadeRow = isCompleting ? 1f - Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f) : 1f;
                        float rowAlpha = alphaFactor * fadeRow;
                        if (rowAlpha <= 0.02f) continue;

                        if (!isCompleting)
                        {
                            var rowHit = new SKRect(card.Left + rowPadL - 4f, rowY - 9f, card.Right - 10f, rowY + 9f);
                            dynamicHits.Add(new NotchDynamicHit(rowHit, NotchControlId.CompleteReminder, ReminderId: rem.Id));
                        }

                        float cy = rowY - 1f + slideY;
                        float cx = card.Left + rowPadL + 5f;
                        DrawTodoCheckCircleAndEffects(canvas, cx, cy, 5f, compProg, frame.AccentColor, frame.TextColor, rowAlpha);
                        DrawTodoStrikethroughTitle(
                            canvas,
                            rem.Title,
                            _widgetSubFont,
                            card.Left + rowPadL + 15f,
                            rowY + 3f + slideY,
                            cy,
                            card.Width - rowPadL - 24f,
                            frame.TextColor,
                            compProg,
                            rowAlpha);
                    }
                }
                break;
            }

            case WidgetKind.Focus:
            {
                FocusTimerState focus = frame.FocusTimer;
                const float ringR = 23.5f;
                float ringCx = card.Left + MathF.Max(leftPad, bottomLeftPad) + ringR + 2f;
                float ringCy = card.MidY;
                var ringRect = new SKRect(ringCx - ringR, ringCy - ringR, ringCx + ringR, ringCy + ringR);

                _strokePaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)(42 * alphaFactor));
                _strokePaint.StrokeWidth = 3f;
                canvas.DrawCircle(ringCx, ringCy, ringR, _strokePaint);

                float ratio = focus.TotalDuration.TotalSeconds > 0
                    ? (float)Math.Clamp(focus.Remaining.TotalSeconds / focus.TotalDuration.TotalSeconds, 0.0, 1.0)
                    : 1f;
                float sweep = 360f * ratio;
                SKColor ringCol = (focus.IsRunning ? frame.AccentColor : (isLight ? frame.TextColor : SKColors.White)).WithAlpha((byte)(242 * alphaFactor));
                if (sweep > 1f)
                {
                    _strokePaint.Color = ringCol;
                    canvas.DrawArc(ringRect, -90f, sweep, false, _strokePaint);
                }

                float endRad = (-90f + sweep) * (MathF.PI / 180f);
                _dotPaint.Color = (isLight ? frame.TextColor : SKColors.White).WithAlpha(textAlpha);
                canvas.DrawCircle(ringCx + ringR * MathF.Cos(endRad), ringCy + ringR * MathF.Sin(endRad), 2.5f, _dotPaint);

                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText(FormatFocusRemaining(focus), ringCx, ringCy + 4.4f, SKTextAlign.Center, _widgetSubFont, _textPaint);

                float colX = ringCx + ringR + 12f;
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText("Focus", colX, card.Top + 21f, SKTextAlign.Left, _widgetTitleFont, _textPaint);

                int mins = Math.Max(1, (int)Math.Round(focus.TotalDuration.TotalMinutes));
                string presetText = $"{mins} + {focus.BreakMinutes} min";
                var presetHit = new SKRect(colX - 2f, card.Top + 21f, card.Right - 8f, card.Top + 37f);
                dynamicHits.Add(new NotchDynamicHit(presetHit, NotchControlId.WidgetFocusCyclePreset));
                bool hoverPreset = frame.HoveredControl == NotchControlId.WidgetFocusCyclePreset;
                _textPaint.Color = frame.TextColor.WithAlpha(hoverPreset ? textAlpha : mutedAlpha);
                canvas.DrawText(presetText, colX, card.Top + 33f, SKTextAlign.Left, _smallMediumFont, _textPaint);

                const float btnSz = 23f;
                float btnTop = card.Bottom - btnSz - 8.5f;
                var playBtn = new SKRect(colX, btnTop, colX + btnSz, btnTop + btnSz);
                var resetBtn = new SKRect(playBtn.Right + 8f, btnTop, playBtn.Right + 8f + btnSz, btnTop + btnSz);
                dynamicHits.Add(new NotchDynamicHit(playBtn, NotchControlId.FocusToggleStartPause));
                dynamicHits.Add(new NotchDynamicHit(resetBtn, NotchControlId.FocusReset));

                bool hoverPlay = frame.HoveredControl == NotchControlId.FocusToggleStartPause;
                bool hoverReset = frame.HoveredControl == NotchControlId.FocusReset;
                _dotPaint.Color = (isLight ? frame.TextColor : SKColors.White).WithAlpha((byte)((hoverPlay ? 255 : 238) * alphaFactor));
                canvas.DrawCircle(playBtn.MidX, playBtn.MidY, btnSz * 0.5f, _dotPaint);
                SKColor playGlyphCol = isLight ? SKColors.White : new SKColor(18, 19, 24);
                var playGlyphRect = new SKRect(playBtn.MidX - 8.5f, playBtn.MidY - 8.5f, playBtn.MidX + 8.5f, playBtn.MidY + 8.5f);
                DrawMinimalPlayPauseButton(canvas, playGlyphRect, focus.IsRunning, enabled: true, hovered: false, pressed: false, playGlyphCol, alphaFactor);

                _dotPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hoverReset ? 54 : 32) * alphaFactor));
                canvas.DrawCircle(resetBtn.MidX, resetBtn.MidY, btnSz * 0.5f, _dotPaint);
                DrawLucideIcon(canvas, Lucide.RotateCcw, resetBtn.MidX, resetBtn.MidY, 12.5f, frame.TextColor.WithAlpha((byte)(235 * alphaFactor)));
                break;
            }

            case WidgetKind.Weather:
            {
                var weatherHit = new SKRect(card.Left + 4f, card.Top + 4f, card.Right - 4f, card.Bottom - 4f);
                dynamicHits.Add(new NotchDynamicHit(weatherHit, NotchControlId.WidgetWeatherEnableOrRefresh));
                bool isSunny = frame.Status.WeatherCode is int wc && (uint)wc <= 1u;
                SKColor glowInner = frame.Status.TemperatureC.HasValue
                    ? (isSunny ? new SKColor(234, 155, 28, (byte)(126 * alphaFactor)) : new SKColor(56, 148, 224, (byte)(108 * alphaFactor)))
                    : new SKColor(45, 95, 165, (byte)(82 * alphaFactor));

                canvas.Save();
                _clipPath.Reset();
                _clipPath.AddRoundRect(card, 14.5f, 14.5f);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
                using (SKShader? grad = SKShader.CreateRadialGradient(
                    new SKPoint(card.Left + 26f, card.Top + 24f),
                    card.Width * 0.88f,
                    new[] { glowInner, new SKColor(24, 52, 92, (byte)(52 * alphaFactor)), SKColors.Transparent },
                    new[] { 0f, 0.56f, 1f },
                    SKShaderTileMode.Clamp))
                {
                    _shaderPaint.Shader = grad;
                    canvas.DrawRect(card, _shaderPaint);
                    _shaderPaint.Shader = null;
                }
                canvas.Restore();

                DrawWeatherPanel(canvas, card, frame.Status, frame.TextColor, alphaFactor, compact: false, isLight: isLight, hovered: frame.HoveredControl == NotchControlId.WidgetWeatherEnableOrRefresh);
                break;
            }

            case WidgetKind.PcStats:
            {
                float xL = card.Left + leftPad;
                float xR = card.Right - 13f;
                bool hasGpu = frame.Status.GpuPercent.HasValue;
                float startY = card.Top + (hasGpu ? 14.5f : 19f);
                float rowStep = hasGpu ? 14.5f : 19f;
                float tempReserve = frame.Status.GpuTempC.HasValue ? _smallMediumFont.MeasureText("100°") + 6f : 0f;
                float pctR = xR - tempReserve;

                DrawStatSparkline(canvas, xL, startY, xR, pctR, "CPU", frame.Status.CpuPercent, null, frame.Status.CpuHistory, new SKColor(242, 244, 248), frame.TextColor, alphaFactor, textAlpha, mutedAlpha);
                int rowIndex = 1;
                if (frame.Status.GpuPercent is float gpuPct)
                {
                    DrawStatSparkline(canvas, xL, startY + rowStep * rowIndex, xR, pctR, "GPU", gpuPct, frame.Status.GpuTempC, frame.Status.GpuHistory, new SKColor(192, 118, 255), frame.TextColor, alphaFactor, textAlpha, mutedAlpha);
                    rowIndex++;
                }
                DrawStatSparkline(canvas, xL, startY + rowStep * rowIndex, xR, pctR, "RAM", frame.Status.RamPercent, null, frame.Status.RamHistory, new SKColor(245, 166, 35), frame.TextColor, alphaFactor, textAlpha, mutedAlpha);

                float netL = card.Left + (slotIndex == 3 ? 21f : bottomLeftPad);
                _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                canvas.DrawText($"↓ {FormatBitrate(frame.Status.DownloadMbps)}", netL, card.Bottom - 8.5f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                canvas.DrawText($"↑ {FormatBitrate(frame.Status.UploadMbps)}", xR, card.Bottom - 8.5f, SKTextAlign.Right, _smallMediumFont, _textPaint);
                break;
            }

            case WidgetKind.Battery:
            default:
            {
                float batX = card.Left + (slotIndex == 3 ? 21f : 14f);
                string batIcon = (frame.Status.IsCharging || frame.Status.OnAcPower) ? Lucide.BatteryCharging : Lucide.Battery;
                DrawLucideIcon(canvas, batIcon, batX + 7f, card.MidY, 14.5f, frame.TextColor.WithAlpha(mutedAlpha), 1.6f);
                _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
                canvas.DrawText("This PC", batX + 19f, card.MidY + 4f, SKTextAlign.Left, _widgetSubFont, _textPaint);

                if (frame.Status.BatteryPercent is int batPct)
                {
                    string batLabel = $"{batPct}%";
                    SKColor batCol = batPct <= 15 && !frame.Status.IsCharging
                        ? new SKColor(239, 68, 68)
                        : batPct <= 25 && !frame.Status.IsCharging
                            ? new SKColor(245, 158, 11)
                            : new SKColor(32, 212, 83);
                    _textPaint.Color = batCol.WithAlpha((byte)(245 * alphaFactor));
                    canvas.DrawText(batLabel, card.Right - 14f, card.MidY + 4f, SKTextAlign.Right, _widgetSubFont, _textPaint);

                    float batLabelW = _widgetSubFont.MeasureText(batLabel);
                    float pcLabelW = _widgetSubFont.MeasureText("This PC");
                    var barTrack = new SKRect(batX + 26f + pcLabelW, card.MidY - 3f, card.Right - batLabelW - 22f, card.MidY + 3f);
                    if (barTrack.Width > 16f)
                    {
                        _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)(34 * alphaFactor));
                        canvas.DrawRoundRect(barTrack, 3f, 3f, _chipBgPaint);
                        float fillW = barTrack.Width * Math.Clamp(batPct / 100f, 0f, 1f);
                        if (fillW > 0f)
                        {
                            _dotPaint.Color = batCol.WithAlpha((byte)(242 * alphaFactor));
                            canvas.DrawRoundRect(new SKRect(barTrack.Left, barTrack.Top, barTrack.Left + fillW, barTrack.Bottom), 3f, 3f, _dotPaint);
                        }
                    }
                }
                else
                {
                    _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
                    canvas.DrawText("AC Power", card.Right - 14f, card.MidY + 4f, SKTextAlign.Right, _widgetSubFont, _textPaint);
                }
                break;
            }
        }
    }

    private void DrawStatSparkline(
        SKCanvas canvas,
        float xL,
        float baselineY,
        float xR,
        float pctR,
        string label,
        float valuePct,
        int? tempC,
        float[]? history,
        SKColor lineCol,
        SKColor textColor,
        float alphaFactor,
        byte textAlpha,
        byte mutedAlpha)
    {
        _textPaint.Color = textColor.WithAlpha(mutedAlpha);
        canvas.DrawText(label, xL, baselineY, SKTextAlign.Left, _smallMediumFont, _textPaint);

        if (tempC is int tc)
        {
            SKColor tCol = tc >= 80 ? new SKColor(245, 158, 11) : textColor;
            _textPaint.Color = tCol.WithAlpha((byte)(235 * alphaFactor));
            canvas.DrawText($"{tc}°", xR, baselineY, SKTextAlign.Right, _smallMediumFont, _textPaint);
        }

        _textPaint.Color = textColor.WithAlpha(textAlpha);
        canvas.DrawText($"{MathF.Round(Math.Clamp(valuePct, 0f, 100f)):0}%", pctR, baselineY, SKTextAlign.Right, _smallMediumFont, _textPaint);

        float pctReserve = _smallMediumFont.MeasureText("100%") + 7f;
        float sparkL = xL + 30f;
        float sparkR = MathF.Max(sparkL + 18f, pctR - pctReserve);
        float sparkTop = baselineY - 8.5f;
        float sparkBot = baselineY + 0.5f;

        _strokePaint.Color = lineCol.WithAlpha((byte)(235 * alphaFactor));
        _strokePaint.StrokeWidth = 1.5f;

        if (history is not null && history.Length >= 2)
        {
            _iconPath.Reset();
            int count = history.Length;
            float endX = sparkR;
            float endY = sparkBot;
            for (int i = 0; i < count; i++)
            {
                float sx = sparkL + (sparkR - sparkL) * (i / (float)(count - 1));
                float t = Math.Clamp(history[i] / 100f, 0f, 1f);
                float sy = sparkBot - (sparkBot - sparkTop) * t;
                if (i == 0) _iconPath.MoveTo(sx, sy);
                else _iconPath.LineTo(sx, sy);
                endX = sx;
                endY = sy;
            }
            canvas.DrawPath(_iconPath, _strokePaint);
            _dotPaint.Color = lineCol.WithAlpha((byte)(250 * alphaFactor));
            canvas.DrawCircle(endX, endY, 2.2f, _dotPaint);
        }
        else
        {
            float t = Math.Clamp(valuePct / 100f, 0f, 1f);
            float endY = sparkBot - (sparkBot - sparkTop) * t;
            canvas.DrawLine(sparkL, sparkBot - 1f, sparkR, endY, _strokePaint);
            _dotPaint.Color = lineCol.WithAlpha((byte)(250 * alphaFactor));
            canvas.DrawCircle(sparkR, endY, 2.2f, _dotPaint);
        }
    }

    private static DateTime ResolveWorldClockTime(string? timeZoneId, int offsetHours)
    {
        if (!string.IsNullOrWhiteSpace(timeZoneId))
        {
            try
            {
                TimeZoneInfo tz = TimeZoneInfo.FindSystemTimeZoneById(timeZoneId);
                return TimeZoneInfo.ConvertTimeFromUtc(DateTime.UtcNow, tz);
            }
            catch { }
        }
        return DateTime.UtcNow.AddHours(offsetHours);
    }

    private static string FormatTimeZoneAbbrev(TimeZoneInfo tz)
    {
        TimeSpan offset = tz.GetUtcOffset(DateTime.Now);
        if (offset == TimeSpan.Zero) return "UTC";
        string sign = offset >= TimeSpan.Zero ? "+" : "-";
        TimeSpan dur = offset.Duration();
        return dur.Minutes != 0 ? $"UTC{sign}{dur.Hours}:{dur.Minutes:00}" : $"UTC{sign}{dur.Hours}";
    }

    private static string FormatBitrate(float mbps)
    {
        if (mbps < 1f)
            return $"{Math.Max(0, (int)MathF.Round(mbps * 1000f))} Kbps";
        return mbps >= 100f ? $"{mbps:0} Mbps" : $"{mbps:0.0} Mbps";
    }

    private IReadOnlyList<NotchDynamicHit> DrawCompactWidgetsTab(SKCanvas canvas, SKRect body, NotchRenderFrame frame, float alphaFactor)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte textAlpha = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte mutedAlpha = (byte)(165 * alphaFactor);
        const float gap = 6f;
        float panelWidth = (body.Width - gap) / 2f;
        float panelHeight = (body.Height - gap) / 2f;
        var clockCard = new SKRect(body.Left, body.Top, body.Left + panelWidth, body.Top + panelHeight);
        var todoCard = new SKRect(clockCard.Right + gap, body.Top, body.Right, clockCard.Bottom);
        var weatherCard = new SKRect(body.Left, clockCard.Bottom + gap, clockCard.Right, body.Bottom);
        var pcCard = new SKRect(weatherCard.Right + gap, weatherCard.Top, body.Right, body.Bottom);
        var dynamicHits = new List<NotchDynamicHit>(4);
        DrawGlassCard(canvas, clockCard, 11f, isLight, alphaFactor);
        DrawGlassCard(canvas, todoCard, 11f, isLight, alphaFactor);
        DrawGlassCard(canvas, weatherCard, 11f, isLight, alphaFactor);
        DrawGlassCard(canvas, pcCard, 11f, isLight, alphaFactor);

        DateTime now = frame.Status.LocalNow == default ? DateTime.Now : frame.Status.LocalNow;
        string time = frame.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
        _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
        canvas.DrawText(time, clockCard.Left + 10f, clockCard.Top + 21f, SKTextAlign.Left, _compactFont, _textPaint);
        _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
        canvas.DrawText(now.ToString("ddd, MMM d"), clockCard.Right - 9f, clockCard.Top + 20f, SKTextAlign.Right, _smallFont, _textPaint);

        string clockFoot;
        if (!string.IsNullOrWhiteSpace(frame.WorldClockCity))
        {
            DateTime wDt = ResolveWorldClockTime(frame.WorldClockTimeZoneId, frame.WorldClockOffsetHours);
            string wTime = frame.Use24HourClock ? wDt.ToString("HH:mm") : wDt.ToString("h:mm tt");
            clockFoot = $"{frame.WorldClockCity} {wTime}";
        }
        else
        {
            clockFoot = $"{now:ddd, MMM d} · {FormatTimeZoneAbbrev(TimeZoneInfo.Local)}";
        }
        DrawTextWithFallback(canvas, FitTextWithEllipsis(clockFoot, _smallFont, clockCard.Width - 18f), clockCard.Left + 10f, clockCard.Bottom - 7f, SKTextAlign.Left, _smallFont, _textPaint);

        var todoRows = BuildTodoDisplayRows(frame.Notifications.Reminders, frame.CompletingReminders, 1);
        int activeTodoCount = frame.Notifications.Reminders.Count(item => !item.IsDone);
        _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
        canvas.DrawText("To do", todoCard.Left + 10f, todoCard.Top + 17f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
        canvas.DrawText(activeTodoCount > 0 ? activeTodoCount.ToString() : "0", todoCard.Right - 10f, todoCard.Top + 17f, SKTextAlign.Right, _smallFont, _textPaint);
        float todoTextWidth = todoCard.Width - 20f;
        if (todoRows.Count == 0)
        {
            canvas.DrawText("No reminders yet", todoCard.Left + 10f, todoCard.Bottom - 8f, SKTextAlign.Left, _smallFont, _textPaint);
        }
        else
        {
            var (reminder, compProg) = todoRows[0];
            bool isCompleting = compProg >= 0f;
            float slideY = isCompleting ? -3.5f * EaseOutCubic(Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f)) : 0f;
            float fadeRow = isCompleting ? 1f - Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f) : 1f;
            float rowAlpha = alphaFactor * fadeRow;
            if (!isCompleting)
            {
                var reminderHit = new SKRect(todoCard.Left + 6f, todoCard.Top + 20f, todoCard.Right - 6f, todoCard.Bottom - 2f);
                dynamicHits.Add(new NotchDynamicHit(reminderHit, NotchControlId.CompleteReminder, ReminderId: reminder.Id));
            }
            if (rowAlpha > 0.02f)
            {
                float cy = todoCard.Bottom - 11.5f + slideY;
                DrawTodoCheckCircleAndEffects(canvas, todoCard.Left + 14f, cy, 3.8f, compProg, frame.AccentColor, frame.TextColor, rowAlpha);
                DrawTodoStrikethroughTitle(canvas, reminder.Title, _smallFont, todoCard.Left + 23f, todoCard.Bottom - 8f + slideY, cy, todoTextWidth - 16f, frame.TextColor, compProg, rowAlpha);
            }
        }

        DrawWeatherPanel(canvas, weatherCard, frame.Status, frame.TextColor, alphaFactor, compact: true, isLight: isLight, hovered: false);

        var focusHit = new SKRect(pcCard.Left + 8f, pcCard.Top + 4f, pcCard.Right - 36f, pcCard.Top + 26f);
        dynamicHits.Add(new NotchDynamicHit(focusHit, NotchControlId.FocusToggleStartPause));
        var add5Hit = new SKRect(pcCard.Right - 34f, pcCard.Top + 4f, pcCard.Right - 6f, pcCard.Top + 24f);
        dynamicHits.Add(new NotchDynamicHit(add5Hit, NotchControlId.FocusAdd5m));

        _textPaint.Color = (frame.FocusTimer.IsRunning ? frame.AccentColor : frame.TextColor).WithAlpha(textAlpha);
        canvas.DrawText($"Focus {FormatFocusRemaining(frame.FocusTimer)}", pcCard.Left + 10f, pcCard.Top + 17f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        DrawGlassChip(canvas, add5Hit, 6f, active: false, hovered: frame.HoveredControl == NotchControlId.FocusAdd5m, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
        canvas.DrawText("+5m", add5Hit.MidX, add5Hit.MidY + 3.2f, SKTextAlign.Center, _smallFont, _textPaint);

        string batStr = frame.Status.BatteryPercent is int batVal ? $"{batVal}%" : "AC";
        _textPaint.Color = frame.TextColor.WithAlpha(mutedAlpha);
        canvas.DrawText("This PC", pcCard.Left + 10f, pcCard.Bottom - 8f, SKTextAlign.Left, _smallFont, _textPaint);
        _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
        canvas.DrawText(batStr, pcCard.Right - 10f, pcCard.Bottom - 8f, SKTextAlign.Right, _smallMediumFont, _textPaint);
        if (frame.Status.BatteryPercent is int batteryPct)
        {
            var batteryTrack = new SKRect(pcCard.Left + 56f, pcCard.Bottom - 13f, pcCard.Right - 42f, pcCard.Bottom - 9f);
            if (batteryTrack.Width > 16f)
            {
                _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)(34 * alphaFactor));
                canvas.DrawRoundRect(batteryTrack, 2f, 2f, _chipBgPaint);
                SKColor batteryColor = batteryPct <= 15 && !frame.Status.IsCharging ? new SKColor(239, 68, 68) : new SKColor(34, 197, 94);
                _dotPaint.Color = batteryColor.WithAlpha((byte)(235 * alphaFactor));
                float fillWidth = batteryTrack.Width * Math.Clamp(batteryPct / 100f, 0f, 1f);
                if (fillWidth > 0f) canvas.DrawRoundRect(new SKRect(batteryTrack.Left, batteryTrack.Top, batteryTrack.Left + fillWidth, batteryTrack.Bottom), 2f, 2f, _dotPaint);
            }
        }

        return dynamicHits;
    }

    private void DrawWeatherPanel(SKCanvas canvas, SKRect card, SystemStatus status, SKColor textColor, float alphaFactor, bool compact, bool isLight = false, bool hovered = false)
    {
        byte primaryAlpha = (byte)(textColor.Alpha * alphaFactor);
        byte secondaryAlpha = (byte)(212 * alphaFactor);
        float iconSize = compact ? 16f : (card.Height < 86f ? 26f : 32f);
        float iconX = card.Left + (compact ? 15f : 26f);
        float iconY = compact ? card.Top + 16f : (card.Height < 86f ? card.Top + 23f : card.Top + 32f);

        if (!status.TemperatureC.HasValue)
        {
            DrawWeatherIcon(canvas, iconX, iconY, iconSize, 2, alphaFactor);
            _textPaint.Color = textColor.WithAlpha(primaryAlpha);
            canvas.DrawText("Weather", card.Left + (compact ? 31f : 48f), compact ? card.Top + 20f : card.Top + 28f, SKTextAlign.Left, compact ? _compactFont : _widgetTitleFont, _textPaint);

            var actionBtn = new SKRect(card.Left + 14f, card.Bottom - 29f, card.Right - 14f, card.Bottom - 9f);
            DrawGlassChip(canvas, actionBtn, 10f, active: false, hovered: hovered, new SKColor(56, 189, 248), textColor, isLight, alphaFactor);
            _textPaint.Color = textColor.WithAlpha(primaryAlpha);
            canvas.DrawText(status.LocationStatus == "Allowed" ? "Refresh weather" : "Enable location", actionBtn.MidX, actionBtn.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            return;
        }

        if (status.WeatherCode is int code)
            DrawWeatherIcon(canvas, iconX, iconY, iconSize, code, alphaFactor);

        string temperature = $"{MathF.Round(status.TemperatureC.Value):0}°";
        _textPaint.Color = textColor.WithAlpha(primaryAlpha);
        if (compact)
        {
            canvas.DrawText(temperature, card.Left + 31f, card.Top + 21f, SKTextAlign.Left, _compactFont, _textPaint);
            string detail = string.IsNullOrWhiteSpace(status.LocalArea) ? "Weather" : status.LocalArea;
            if (!string.IsNullOrWhiteSpace(status.WeatherDescription)) detail += $" · {status.WeatherDescription}";
            _textPaint.Color = textColor.WithAlpha(secondaryAlpha);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(detail, _smallFont, card.Width - 18f), card.Left + 10f, card.Bottom - 8f, SKTextAlign.Left, _smallFont, _textPaint);
            return;
        }

        float tempY = card.Height < 86f ? card.Top + 31f : card.Top + 36f;
        canvas.DrawText(temperature, card.Left + 50f, tempY, SKTextAlign.Left, _bigClockFont, _textPaint);
        string description = string.IsNullOrWhiteSpace(status.WeatherDescription) ? "Current" : status.WeatherDescription;
        string area = string.IsNullOrWhiteSpace(status.LocalArea) ? "Local area" : status.LocalArea;
        string rangeText = status.HighTempC is float hi && status.LowTempC is float lo
            ? $"H {MathF.Round(hi):0}°  L {MathF.Round(lo):0}°"
            : string.Empty;
        float rangeReserve = rangeText.Length > 0 ? _smallFont.MeasureText(rangeText) + 8f : 0f;
        float maxDescW = MathF.Max(40f, card.Width - 28f - rangeReserve);
        _textPaint.Color = textColor.WithAlpha(secondaryAlpha);
        DrawTextWithFallback(canvas, FitTextWithEllipsis($"{description} · {area}", _smallMediumFont, maxDescW), card.Left + 14f, card.Bottom - 11.5f, SKTextAlign.Left, _smallMediumFont, _textPaint);
        if (rangeText.Length > 0)
        {
            canvas.DrawText(rangeText, card.Right - 14f, card.Bottom - 11.5f, SKTextAlign.Right, _smallFont, _textPaint);
        }
    }

    private void DrawWeatherIcon(SKCanvas canvas, float x, float y, float size, int code, float alphaFactor)
    {
        bool clear = code == 0;
        SKColor color = (clear ? new SKColor(253, 186, 116) : new SKColor(226, 232, 240)).WithAlpha((byte)(245 * alphaFactor));
        _dotPaint.Color = color;
        if (clear)
        {
            canvas.DrawCircle(x, y, size * 0.22f, _dotPaint);
            _strokePaint.Color = color;
            _strokePaint.StrokeWidth = MathF.Max(1.2f, size * 0.07f);
            for (int i = 0; i < 8; i++)
            {
                float angle = i * MathF.PI / 4f;
                float inner = size * 0.32f;
                float outer = size * 0.44f;
                canvas.DrawLine(x + MathF.Cos(angle) * inner, y + MathF.Sin(angle) * inner,
                    x + MathF.Cos(angle) * outer, y + MathF.Sin(angle) * outer, _strokePaint);
            }
            return;
        }

        float cloudScale = size / 32f;
        canvas.DrawCircle(x - 5f * cloudScale, y + 1f * cloudScale, 6f * cloudScale, _dotPaint);
        canvas.DrawCircle(x + 1f * cloudScale, y - 3f * cloudScale, 8f * cloudScale, _dotPaint);
        canvas.DrawCircle(x + 8f * cloudScale, y + 2f * cloudScale, 5f * cloudScale, _dotPaint);
        canvas.DrawRoundRect(new SKRect(x - 11f * cloudScale, y, x + 12f * cloudScale, y + 8f * cloudScale), 4f * cloudScale, 4f * cloudScale, _dotPaint);
        if (code >= 51)
        {
            _strokePaint.Color = new SKColor(96, 190, 255).WithAlpha((byte)(230 * alphaFactor));
            _strokePaint.StrokeWidth = MathF.Max(1f, size * 0.055f);
            canvas.DrawLine(x - 5f * cloudScale, y + 10f * cloudScale, x - 7f * cloudScale, y + 14f * cloudScale, _strokePaint);
            canvas.DrawLine(x + 3f * cloudScale, y + 10f * cloudScale, x + 1f * cloudScale, y + 14f * cloudScale, _strokePaint);
        }
    }

    private NotchHitLayout DrawExpandedNowPlaying(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        MediaState media,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabStatus,
        SKRect lyricsToggle,
        SKRect paletteToggle,
        SKRect openSettings,
        bool includeInlineLyrics)
    {
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(212 * alphaFactor);
        byte dimA = (byte)(172 * alphaFactor);
        float scale = frame.MusicScale;
        SKColor musicAccent = ResolveMusicAccent(frame, media);

        // Large rounded-square album art on the left (matching NotchPixel's signature proportion)
        float artReserve = (includeInlineLyrics ? 86f : 34f) * scale;
        float artMin = 32f * scale;
        float artMax = MathF.Max(artMin, MathF.Min((includeInlineLyrics ? 76f : 112f) * scale, body.Height - artReserve));
        float artSize = Math.Clamp(body.Height * (includeInlineLyrics ? 0.36f : 0.62f), artMin, artMax);
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        var artRect = new SKRect(body.Left, body.Top + 2f * scale, body.Left + artSize, body.Top + 2f * scale + artSize);
        DrawAnimatedAlbumArt(canvas, artRect, 15f * scale, media.AlbumArt, musicAccent, alphaFactor);

        // Transparent frosted glass media app badge overlapping bottom-right corner
        float badgeSize = Math.Clamp(artSize * 0.32f, 20f * scale, 34f * scale);
        var badgeRect = new SKRect(artRect.Right - badgeSize + 4f * scale, artRect.Bottom - badgeSize + 4f * scale, artRect.Right + 4f * scale, artRect.Bottom + 4f * scale);
        float badgeR = 7.5f * scale;
        _borderPaint.StrokeWidth = 1.6f * scale;
        _borderPaint.Color = new SKColor(0, 0, 0, (byte)(210 * alphaFactor));
        canvas.DrawRoundRect(badgeRect, badgeR, badgeR, _borderPaint);
        _borderPaint.StrokeWidth = 1f;
        _fillPaint.Color = (isLight ? new SKColor(255, 255, 255, (byte)(170 * alphaFactor)) : new SKColor(22, 24, 30, (byte)(155 * alphaFactor)));
        canvas.DrawRoundRect(badgeRect, badgeR, badgeR, _fillPaint);
        _chipBgPaint.Color = musicAccent.WithAlpha((byte)(76 * alphaFactor));
        canvas.DrawRoundRect(badgeRect, badgeR, badgeR, _chipBgPaint);
        _borderPaint.Color = SKColors.White.WithAlpha((byte)((isLight ? 195 : 135) * alphaFactor));
        canvas.DrawRoundRect(badgeRect, badgeR, badgeR, _borderPaint);

        _iconPaint.Color = (isLight ? musicAccent : SKColors.White).WithAlpha((byte)(248 * alphaFactor));
        canvas.DrawCircle(badgeRect.MidX - 1.5f * scale, badgeRect.MidY + 2.3f * scale, 1.8f * scale, _iconPaint);
        canvas.DrawRect(badgeRect.MidX, badgeRect.MidY - 3.8f * scale, 1.4f * scale, 6f * scale, _iconPaint);
        canvas.DrawRect(badgeRect.MidX, badgeRect.MidY - 3.8f * scale, 3.8f * scale, 1.4f * scale, _iconPaint);

        // Right-aligned transport controls on the same row as Title/Artist
        float btnSize = 36f * scale;
        float btnGap = 10f * scale;
        float controlsCy = artRect.MidY;
        var nextRect = new SKRect(body.Right - btnSize, controlsCy - btnSize / 2f, body.Right, controlsCy + btnSize / 2f);
        var playRect = new SKRect(nextRect.Left - btnGap - btnSize, controlsCy - btnSize / 2f, nextRect.Left - btnGap, controlsCy + btnSize / 2f);
        var prevRect = new SKRect(playRect.Left - btnGap - btnSize, controlsCy - btnSize / 2f, playRect.Left - btnGap, controlsCy + btnSize / 2f);

        DrawSkipButton(
            canvas, prevRect, isNext: false,
            enabled: media.CanPrevious,
            hovered: frame.HoveredControl == NotchControlId.Previous,
            pressed: frame.PressedControl == NotchControlId.Previous,
            frame.TextColor, alphaFactor);

        DrawMinimalPlayPauseButton(
            canvas, playRect, media.IsPlaying,
            enabled: media.CanPlayPause,
            hovered: frame.HoveredControl == NotchControlId.PlayPause,
            pressed: frame.PressedControl == NotchControlId.PlayPause,
            frame.TextColor, alphaFactor);

        DrawSkipButton(
            canvas, nextRect, isNext: true,
            enabled: media.CanNext,
            hovered: frame.HoveredControl == NotchControlId.Next,
            pressed: frame.PressedControl == NotchControlId.Next,
            frame.TextColor, alphaFactor);

        // Metadata column between art & transport controls
        float metaLeft = artRect.Right + 15f * scale;
        float metaMaxW = MathF.Max(50f * scale, prevRect.Left - 12f * scale - metaLeft);


        string titleText = FitTextWithEllipsis(
            string.IsNullOrEmpty(media.Title) ? "Unknown Track" : media.Title,
            _musicTitleFont,
            metaMaxW);
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        DrawTextWithFallback(canvas, titleText, metaLeft, artRect.MidY - 5f * scale, SKTextAlign.Left, _musicTitleFont, _textPaint);

        string artistText = FitTextWithEllipsis(
            string.IsNullOrEmpty(media.Artist) ? "Unknown Artist" : media.Artist,
            _musicArtistFont,
            metaMaxW);
        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        DrawTextWithFallback(canvas, artistText, metaLeft, artRect.MidY + 14f * scale, SKTextAlign.Left, _musicArtistFont, _textPaint);

        // Full-width scrubber bar directly below the album art row (with timestamps neatly underneath)
        float maxProgressY = MathF.Max(artRect.Bottom + 10f * scale, body.Bottom - (includeInlineLyrics ? 68f : 16f) * scale);
        float progressY = includeInlineLyrics
            ? MathF.Min(maxProgressY, artRect.Bottom + 14f * scale)
            : Math.Clamp(body.Bottom - 22f * scale, artRect.Bottom + 10f * scale, maxProgressY);

        TimeSpan livePos = media.GetLivePosition();
        float progressRatio = frame.ScrubPreviewRatio ?? media.GetProgressRatio();
        TimeSpan displayPos = frame.ScrubPreviewRatio is float previewRatio && media.Duration > TimeSpan.Zero
            ? TimeSpan.FromTicks((long)(media.Duration.Ticks * Math.Clamp(previewRatio, 0f, 1f)))
            : livePos;
        string posText = FormatTime(displayPos);
        string durText = media.Duration > TimeSpan.Zero
            ? "-" + FormatTime(TimeSpan.FromTicks(Math.Max(0, (media.Duration - displayPos).Ticks)))
            : "--:--";

        var trackRect = new SKRect(body.Left, progressY - 1.5f * scale, body.Right, progressY + 1.5f * scale);
        var hitTrackRect = new SKRect(body.Left, progressY - 11f * scale, body.Right, progressY + 11f * scale);

        DrawNotchPixelProgressBar(
            canvas,
            trackRect,
            progressY,
            progressRatio,
            frame.ProgressBarStyle,
            frame.ThemePreset,
            media.IsPlaying,
            frame.AnimationPhase,
            musicAccent,
            frame.TextColor,
            alphaFactor,
            showThumb: frame.HoveredControl == NotchControlId.Progress || frame.PressedControl == NotchControlId.Progress,
            hoverTimeLabel: posText);

        float timeY = includeInlineLyrics
            ? progressY + 16f * scale
            : MathF.Min(progressY + 15f * scale, body.Bottom);
        _textPaint.Color = frame.TextColor.WithAlpha(dimA);
        float timeInset = 10f * scale;
        canvas.DrawText(posText, body.Left + timeInset, timeY, SKTextAlign.Left, _musicSmallFont, _textPaint);
        canvas.DrawText(durText, body.Right - timeInset, timeY, SKTextAlign.Right, _musicSmallFont, _textPaint);

        // Centered inline speaker + horizontal volume slider between timestamps
        SKRect inlineVolTrack = default;
        SKRect inlineVolHit = default;
        SKRect inlineMuteBtn = default;
        float sliderW = Math.Clamp(body.Width * 0.28f, 68f, 132f);
        float volumeX = body.MidX - sliderW * 0.5f - 10f;
        float volRowMidY = timeY - 3.6f * scale;
        if (body.Width >= 180f)
        {
            inlineMuteBtn = new SKRect(volumeX - 10f, volRowMidY - 9f, volumeX + 8f, volRowMidY + 9f);
            bool isMuted = frame.Controls.IsMuted || frame.Controls.VolumePercent <= 0.5f;
            bool hoverMute = frame.HoveredControl == NotchControlId.VolumeMute;
            DrawLucideIcon(
                canvas,
                isMuted ? Lucide.VolumeX : Lucide.Volume2,
                volumeX,
                volRowMidY,
                15f,
                frame.TextColor.WithAlpha((byte)((hoverMute ? 255 : 190) * alphaFactor)),
                1.8f);

            float trackLeft = volumeX + 11f;
            float trackH = 3.6f * scale;
            inlineVolTrack = new SKRect(trackLeft, volRowMidY - trackH * 0.5f, trackLeft + sliderW, volRowMidY + trackH * 0.5f);
            inlineVolHit = new SKRect(trackLeft - 4f, volRowMidY - 9f, trackLeft + sliderW + 4f, volRowMidY + 9f);

            _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)(48 * alphaFactor));
            canvas.DrawRoundRect(inlineVolTrack, 1.8f, 1.8f, _chipBgPaint);

            float volRatio = isMuted ? 0f : Math.Clamp(frame.Controls.VolumePercent / 100f, 0f, 1f);
            if (volRatio > 0.01f)
            {
                float fillW = MathF.Max(trackH, inlineVolTrack.Width * volRatio);
                bool volActive = frame.HoveredControl == NotchControlId.InlineVolumeSlider || frame.PressedControl == NotchControlId.InlineVolumeSlider;
                _dotPaint.Color = (volActive ? musicAccent : frame.TextColor).WithAlpha((byte)((volActive ? 255 : 230) * alphaFactor));
                canvas.DrawRoundRect(new SKRect(inlineVolTrack.Left, inlineVolTrack.Top, inlineVolTrack.Left + fillW, inlineVolTrack.Bottom), 1.8f, 1.8f, _dotPaint);
            }
        }

        // Optional inline synced lyrics right below the scrubber
        if (includeInlineLyrics)
        {
            var lyricsBox = new SKRect(body.Left, timeY + 8f, body.Right, body.Bottom);
            DrawInlineLyricsBlock(canvas, lyricsBox, frame, media, alphaFactor);
        }

        return new NotchHitLayout(
            IsInteractive: isInteractive,
            TabMusic: tabMusic,
            TabControls: tabControls,
            TabNotifications: tabNotifications,
            TabStatus: tabStatus,
            LyricsToggle: lyricsToggle,
            PaletteToggle: paletteToggle,
            OpenSettings: openSettings,
            QuickToggleMode: default,
            PreviousButton: prevRect,
            PlayPauseButton: playRect,
            NextButton: nextRect,
            ProgressTrack: trackRect,
            ProgressHitBox: hitTrackRect,
            VolumeMuteButton: inlineMuteBtn,
            VolumeTrack: default,
            VolumeHitBox: default,
            BrightnessTrack: default,
            BrightnessHitBox: default,
            OutputDeviceButton: default,
            WifiButton: default,
            BluetoothButton: default,
            DndButton: default,
            PowerModeButton: default,
            QuickRemind5mButton: default,
            QuickRemind15mButton: default,
            QuickRemind30mButton: default,
            ClearAllButton: default,
            InlineVolumeTrack: inlineVolTrack,
            InlineVolumeHitBox: inlineVolHit);
    }

    private enum ControlBadgeKind { Wifi, Bluetooth, Moon, Focus, Mute, Battery }

    private NotchHitLayout DrawControlsTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabStatus,
        SKRect paletteToggle,
        SKRect openSettings)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        QuickControlsState ctrl = frame.Controls;

        // 1. Bottom Full-Width Segmented Power Mode Pill Bar: Battery | Balanced | Performance
        float barH = body.Height < 126f ? 24f : 29f;
        float sectionGap = body.Height < 126f ? 6f : 9f;
        var powerBar = new SKRect(body.Left, body.Bottom - barH, body.Right, body.Bottom);
        float savedBorderW = _chipBorderPaint.StrokeWidth;
        _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 14 : 13) * alphaFactor));
        _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 24 : 20) * alphaFactor));
        _chipBorderPaint.StrokeWidth = 0.75f;
        canvas.DrawRoundRect(powerBar, barH * 0.5f, barH * 0.5f, _chipBgPaint);
        canvas.DrawRoundRect(powerBar, barH * 0.5f, barH * 0.5f, _chipBorderPaint);
        _chipBorderPaint.StrokeWidth = savedBorderW;

        float segW = powerBar.Width / 3f;
        var batSeg = new SKRect(powerBar.Left, powerBar.Top, powerBar.Left + segW, powerBar.Bottom);
        var balSeg = new SKRect(batSeg.Right, powerBar.Top, batSeg.Right + segW, powerBar.Bottom);
        var perfSeg = new SKRect(balSeg.Right, powerBar.Top, powerBar.Right, powerBar.Bottom);

        DrawPowerSegment(canvas, batSeg, "Battery", ctrl.PowerMode == PowerProfileKind.PowerSaver,
            frame.HoveredControl == NotchControlId.PowerBatteryMode, isLight, frame.TextColor, alphaFactor);
        DrawPowerSegment(canvas, balSeg, "Balanced", ctrl.PowerMode == PowerProfileKind.Balanced,
            frame.HoveredControl == NotchControlId.PowerBalancedMode, isLight, frame.TextColor, alphaFactor);
        DrawPowerSegment(canvas, perfSeg, "Performance", ctrl.PowerMode == PowerProfileKind.HighPerformance,
            frame.HoveredControl == NotchControlId.PowerPerfMode, isLight, frame.TextColor, alphaFactor);

        // 2. Main Area above power bar
        float topH = MathF.Max(46f, powerBar.Top - sectionGap - body.Top);
        float sliderW = Math.Clamp(body.Width * 0.14f, 48f, 58f);
        float sliderGap = body.Width < 380f ? 6f : 8f;
        float gridGap = body.Width < 380f || topH < 100f ? 5f : 7f;

        // Left: Two tall vertical sliders (Brightness | Volume)
        var briPill = new SKRect(body.Left, body.Top, body.Left + sliderW, body.Top + topH);
        var volPill = new SKRect(briPill.Right + sliderGap, body.Top, briPill.Right + sliderGap + sliderW, body.Top + topH);

        float briRatio = ctrl.HasBrightnessControl ? Math.Clamp(ctrl.BrightnessPercent / 100f, 0f, 1f) : 0f;
        DrawVerticalControlSlider(
            canvas, briPill, briRatio,
            ctrl.HasBrightnessControl ? $"{ctrl.BrightnessPercent}%" : "N/A",
            isBrightness: true, isMuted: false,
            hovered: frame.HoveredControl == NotchControlId.BrightnessSlider,
            enabled: ctrl.HasBrightnessControl,
            isLight, frame.TextColor, alphaFactor);

        float volRatio = ctrl.IsMuted ? 0f : Math.Clamp(ctrl.VolumePercent / 100f, 0f, 1f);
        DrawVerticalControlSlider(
            canvas, volPill, volRatio,
            $"{MathF.Round(ctrl.IsMuted ? 0f : ctrl.VolumePercent):0}%",
            isBrightness: false, isMuted: ctrl.IsMuted,
            hovered: frame.HoveredControl == NotchControlId.VolumeSlider,
            enabled: true,
            isLight, frame.TextColor, alphaFactor);

        // Right: 3 x 2 Grid (Wi-Fi | Bluetooth | Night light / Focus | Mute | Battery)
        float gridLeft = volPill.Right + sliderGap;
        float tileW = (body.Right - gridLeft - gridGap * 2f) / 3f;
        float tileH = (topH - gridGap) / 2f;
        float r1Top = body.Top;
        float r2Top = r1Top + tileH + gridGap;

        var wifiBtn = new SKRect(gridLeft, r1Top, gridLeft + tileW, r1Top + tileH);
        var btBtn = new SKRect(wifiBtn.Right + gridGap, r1Top, wifiBtn.Right + gridGap + tileW, r1Top + tileH);
        var nightBtn = new SKRect(btBtn.Right + gridGap, r1Top, body.Right, r1Top + tileH);

        var dndBtn = new SKRect(gridLeft, r2Top, gridLeft + tileW, r2Top + tileH);
        var muteBtn = new SKRect(dndBtn.Right + gridGap, r2Top, dndBtn.Right + gridGap + tileW, r2Top + tileH);
        var batTile = new SKRect(muteBtn.Right + gridGap, r2Top, body.Right, r2Top + tileH);

        bool wifiOn = ctrl.WifiEnabled == true;
        DrawControlTile(
            canvas, wifiBtn, ControlBadgeKind.Wifi,
            title: "Wi-Fi",
            subtitle: wifiOn ? "On" : (ctrl.WifiEnabled == false ? "Off" : "N/A"),
            active: wifiOn,
            hovered: frame.HoveredControl == NotchControlId.ToggleWifi,
            tileTint: new SKColor(10, 132, 255),
            badgeColor: new SKColor(10, 132, 255),
            frame.TextColor, isLight, frame.UseLiveGlass, alphaFactor);

        bool btOn = ctrl.BluetoothEnabled == true;
        DrawControlTile(
            canvas, btBtn, ControlBadgeKind.Bluetooth,
            title: "Bluetooth",
            subtitle: btOn ? "On" : (ctrl.BluetoothEnabled == false ? "Off" : "N/A"),
            active: btOn,
            hovered: frame.HoveredControl == NotchControlId.ToggleBluetooth,
            tileTint: new SKColor(10, 132, 255),
            badgeColor: new SKColor(10, 132, 255),
            frame.TextColor, isLight, frame.UseLiveGlass, alphaFactor);

        DrawControlTile(
            canvas, nightBtn, ControlBadgeKind.Moon,
            title: "Night light",
            subtitle: ctrl.NightLightEnabled ? "On" : "Off",
            active: ctrl.NightLightEnabled,
            hovered: frame.HoveredControl == NotchControlId.ToggleNightLight,
            tileTint: new SKColor(255, 159, 10),
            badgeColor: new SKColor(255, 159, 10),
            frame.TextColor, isLight, frame.UseLiveGlass, alphaFactor);

        DrawControlTile(
            canvas, dndBtn, ControlBadgeKind.Focus,
            title: "Focus",
            subtitle: ctrl.DoNotDisturb ? "On" : "Off",
            active: ctrl.DoNotDisturb,
            hovered: frame.HoveredControl == NotchControlId.ToggleDnd,
            tileTint: new SKColor(191, 90, 242),
            badgeColor: new SKColor(191, 90, 242),
            frame.TextColor, isLight, frame.UseLiveGlass, alphaFactor);

        DrawControlTile(
            canvas, muteBtn, ControlBadgeKind.Mute,
            title: "Mute",
            subtitle: ctrl.IsMuted ? "Muted" : "Sound on",
            active: ctrl.IsMuted,
            hovered: frame.HoveredControl == NotchControlId.VolumeMute,
            tileTint: new SKColor(255, 69, 58),
            badgeColor: new SKColor(255, 69, 58),
            frame.TextColor, isLight, frame.UseLiveGlass, alphaFactor);

        SystemStatus st = frame.Status;
        int batPct = st.BatteryPercent ?? 100;
        bool hasBat = st.BatteryPercent.HasValue;
        SKColor batBadgeColor = !hasBat || st.IsCharging || st.OnAcPower || batPct > 30
            ? new SKColor(48, 209, 88)
            : batPct <= 15
                ? new SKColor(255, 69, 58)
                : new SKColor(255, 159, 10);
        string batTitle = hasBat ? $"{batPct}%" : "AC Power";
        string batSub = hasBat ? (st.IsCharging || st.OnAcPower ? "Plugged in" : "On battery") : "Desktop";
        DrawControlTile(
            canvas, batTile, ControlBadgeKind.Battery,
            title: batTitle,
            subtitle: batSub,
            active: false,
            hovered: false,
            tileTint: batBadgeColor,
            badgeColor: batBadgeColor,
            textColor: frame.TextColor,
            isLight: isLight,
            useLiveGlass: frame.UseLiveGlass,
            alphaFactor: alphaFactor,
            forceBadgeColor: true,
            batteryCharging: st.IsCharging || st.OnAcPower);

        return new NotchHitLayout(
            IsInteractive: isInteractive,
            TabMusic: tabMusic,
            TabControls: tabControls,
            TabNotifications: tabNotifications,
            TabStatus: tabStatus,
            LyricsToggle: default,
            PaletteToggle: paletteToggle,
            OpenSettings: openSettings,
            QuickToggleMode: default,
            PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
            VolumeMuteButton: muteBtn,
            VolumeTrack: volPill,
            VolumeHitBox: volPill,
            BrightnessTrack: briPill,
            BrightnessHitBox: ctrl.HasBrightnessControl ? briPill : default,
            OutputDeviceButton: default,
            WifiButton: wifiBtn,
            BluetoothButton: btBtn,
            DndButton: dndBtn,
            PowerModeButton: default,
            QuickRemind5mButton: default, QuickRemind15mButton: default, QuickRemind30mButton: default, ClearAllButton: default,
            DynamicHits: null,
            NightLightButton: nightBtn,
            PowerBatteryButton: batSeg,
            PowerBalancedButton: balSeg,
            PowerPerfButton: perfSeg);
    }

    private void DrawVerticalControlSlider(
        SKCanvas canvas,
        SKRect pill,
        float ratio,
        string label,
        bool isBrightness,
        bool isMuted,
        bool hovered,
        bool enabled,
        bool isLight,
        SKColor textColor,
        float alphaFactor)
    {
        const float radius = 15.5f;
        float clamped = Math.Clamp(ratio, 0f, 1f);
        float fillH = enabled && clamped > 0.005f ? pill.Height * clamped : 0f;
        float fillTop = pill.Bottom - fillH;

        float savedBorderW = _chipBorderPaint.StrokeWidth;
        _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hovered ? 24 : 15) * alphaFactor));
        _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((hovered ? 48 : 22) * alphaFactor));
        _chipBorderPaint.StrokeWidth = 0.75f;
        canvas.DrawRoundRect(pill, radius, radius, _chipBgPaint);

        if (fillH > 0.5f)
        {
            canvas.Save();
            _clipPath.Reset();
            _clipPath.AddRoundRect(pill, radius, radius);
            canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

            _dotPaint.Color = (isLight ? new SKColor(28, 30, 36) : new SKColor(242, 242, 247)).WithAlpha((byte)(246 * alphaFactor));
            canvas.DrawRect(new SKRect(pill.Left, fillTop, pill.Right, pill.Bottom), _dotPaint);
            canvas.Restore();
        }

        canvas.DrawRoundRect(pill, radius, radius, _chipBorderPaint);
        _chipBorderPaint.StrokeWidth = savedBorderW;

        SKColor darkInk = isLight ? SKColors.White : new SKColor(18, 18, 22);
        SKColor softLightInk = isLight ? textColor : new SKColor(235, 235, 245);
        // Flip label ink only when the fill actually covers the top text midpoint (prevents dark-on-dark at ~80-86%)
        float textBaselineY = pill.Top + 18f;
        bool textOverFill = fillH > 0.5f && fillTop <= (textBaselineY - 4f);
        SKColor topTextColor = (textOverFill ? darkInk : softLightInk).WithAlpha((byte)((enabled ? 238 : 115) * alphaFactor));
        SKImageFilter? savedTextFilter = _textPaint.ImageFilter;
        if (textOverFill && !isLight) _textPaint.ImageFilter = null;
        _textPaint.Color = topTextColor;
        canvas.DrawText(label, pill.MidX, textBaselineY, SKTextAlign.Center, _compactFont, _textPaint);
        _textPaint.ImageFilter = savedTextFilter;

        float icoY = pill.Bottom - 16.5f;
        bool iconOverFill = fillH > 0.5f && fillTop <= icoY;
        SKColor iconColor = (iconOverFill ? darkInk : softLightInk).WithAlpha((byte)((enabled ? 238 : 115) * alphaFactor));
        SKImageFilter? savedStrokeFilter = _strokePaint.ImageFilter;
        SKImageFilter? savedIconFilter = _iconPaint.ImageFilter;
        if (iconOverFill && !isLight)
        {
            _strokePaint.ImageFilter = null;
            _iconPaint.ImageFilter = null;
        }
        if (isBrightness)
        {
            DrawSunIcon(canvas, pill.MidX, icoY, iconColor);
        }
        else
        {
            DrawSpeakerIcon(canvas, pill.MidX - 1f, icoY, isMuted, iconColor);
        }
        _strokePaint.ImageFilter = savedStrokeFilter;
        _iconPaint.ImageFilter = savedIconFilter;
    }

    private void DrawControlTile(
        SKCanvas canvas,
        SKRect rect,
        ControlBadgeKind kind,
        string title,
        string subtitle,
        bool active,
        bool hovered,
        SKColor tileTint,
        SKColor badgeColor,
        SKColor textColor,
        bool isLight,
        bool useLiveGlass,
        float alphaFactor,
        bool forceBadgeColor = false,
        bool batteryCharging = false)
    {
        const float radius = 15f;
        float savedBorderW = _chipBorderPaint.StrokeWidth;
        SKColor baseTone = isLight ? SKColors.Black : SKColors.White;

        // Native macOS Control Center surface: elevation via subtle neutral lightness, never neon outlines
        byte bgAlpha = (byte)((active
            ? (hovered ? 36 : 28)
            : (hovered ? 26 : 16)) * alphaFactor);
        byte borderAlpha = (byte)((active
            ? (hovered ? 56 : 36)
            : (hovered ? 44 : 21)) * alphaFactor);

        _chipBgPaint.Color = baseTone.WithAlpha(bgAlpha);
        _chipBorderPaint.Color = baseTone.WithAlpha(borderAlpha);
        _chipBorderPaint.StrokeWidth = 0.75f;

        canvas.DrawRoundRect(rect, radius, radius, _chipBgPaint);
        canvas.DrawRoundRect(rect, radius, radius, _chipBorderPaint);
        _chipBorderPaint.StrokeWidth = savedBorderW;

        bool compactTile = rect.Height < 78f;
        float cx = rect.Left + (compactTile ? 19f : 24f);
        float cy = rect.Top + (compactTile ? 16.5f : 24f);
        float badgeR = compactTile ? 10.5f : 14.5f;
        float glyphScale = compactTile ? 1.05f : 1.4f;
        bool coloredBadge = active || forceBadgeColor;
        _dotPaint.Color = (coloredBadge ? badgeColor : baseTone).WithAlpha((byte)((coloredBadge ? 245 : 26) * alphaFactor));
        canvas.DrawCircle(cx, cy, badgeR, _dotPaint);

        SKColor glyphColor = (coloredBadge
            ? SKColors.White
            : (isLight ? textColor : new SKColor(235, 235, 245))).WithAlpha((byte)((coloredBadge ? 248 : 190) * alphaFactor));
        canvas.Save();
        canvas.Translate(cx, cy);
        canvas.Scale(glyphScale);
        canvas.Translate(-cx, -cy);
        DrawTileBadgeGlyph(canvas, cx, cy, kind, active, batteryCharging, glyphColor);
        canvas.Restore();

        SKColor primaryInk = isLight ? textColor : new SKColor(235, 235, 245);
        byte titleA = (byte)((active ? 246 : 228) * alphaFactor);
        byte subA = (byte)((active ? 200 : 160) * alphaFactor);
        float padX = compactTile ? 10.5f : 12.5f;
        float maxW = MathF.Max(20f, rect.Width - padX * 2f);
        float titleY = compactTile ? MathF.Max(rect.Top + 36f, rect.Bottom - 19f) : rect.Top + 54f;
        float subY = compactTile ? rect.Bottom - 6.5f : rect.Top + 70f;

        _textPaint.Color = primaryInk.WithAlpha(titleA);
        canvas.DrawText(FitTextWithEllipsis(title, _compactFont, maxW), rect.Left + padX, titleY, SKTextAlign.Left, _compactFont, _textPaint);

        _textPaint.Color = primaryInk.WithAlpha(subA);
        canvas.DrawText(FitTextWithEllipsis(subtitle, _smallMediumFont, maxW), rect.Left + padX, subY, SKTextAlign.Left, _smallMediumFont, _textPaint);
    }

    private void DrawTileBadgeGlyph(SKCanvas canvas, float cx, float cy, ControlBadgeKind kind, bool active, bool batteryCharging, SKColor color)
    {
        float savedW = _strokePaint.StrokeWidth;
        SKStrokeCap savedCap = _strokePaint.StrokeCap;
        SKStrokeJoin savedJoin = _strokePaint.StrokeJoin;
        _strokePaint.Color = color;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.StrokeJoin = SKStrokeJoin.Round;
        _iconPaint.Color = color;
        _dotPaint.Color = color;

        switch (kind)
        {
            case ControlBadgeKind.Wifi:
            {
                // SF-style 3-arc concentric Wi-Fi glyph
                _strokePaint.StrokeWidth = 1.35f;
                float baseY = cy + 3.35f;
                canvas.DrawArc(new SKRect(cx - 6.1f, baseY - 6.1f, cx + 6.1f, baseY + 6.1f), -134f, 88f, false, _strokePaint);
                canvas.DrawArc(new SKRect(cx - 4.0f, baseY - 4.0f, cx + 4.0f, baseY + 4.0f), -134f, 88f, false, _strokePaint);
                canvas.DrawArc(new SKRect(cx - 1.95f, baseY - 1.95f, cx + 1.95f, baseY + 1.95f), -132f, 84f, false, _strokePaint);
                canvas.DrawCircle(cx, baseY - 0.15f, 0.95f, _dotPaint);
                break;
            }

            case ControlBadgeKind.Bluetooth:
            {
                // Optically centered, balanced SF-style Bluetooth rune
                _strokePaint.StrokeWidth = 1.38f;
                float bx = cx - 0.35f;
                _iconPath.Reset();
                _iconPath.MoveTo(bx - 2.35f, cy - 2.15f);
                _iconPath.LineTo(bx + 2.45f, cy + 2.15f);
                _iconPath.LineTo(bx, cy + 4.45f);
                _iconPath.LineTo(bx, cy - 4.45f);
                _iconPath.LineTo(bx + 2.45f, cy - 2.15f);
                _iconPath.LineTo(bx - 2.35f, cy + 2.15f);
                canvas.DrawPath(_iconPath, _strokePaint);
                break;
            }

            case ControlBadgeKind.Moon:
            {
                // macOS Night Shift warm-sun glyph: solid core + 8 crisp round rays
                canvas.DrawCircle(cx, cy, 2.25f, _iconPaint);
                _strokePaint.StrokeWidth = 1.25f;
                for (int i = 0; i < 8; i++)
                {
                    float ang = i * MathF.PI / 4f;
                    float cos = MathF.Cos(ang);
                    float sin = MathF.Sin(ang);
                    canvas.DrawLine(cx + cos * 3.55f, cy + sin * 3.55f, cx + cos * 4.75f, cy + sin * 4.75f, _strokePaint);
                }
                break;
            }

            case ControlBadgeKind.Focus:
            {
                // macOS Control Center Focus glyph: exact geometric crescent moon (circle minus circle)
                _badgeOuterPath.Reset();
                _badgeCutPath.Reset();
                _badgeOuterPath.AddCircle(cx, cy, 4.35f);
                _badgeCutPath.AddCircle(cx + 2.15f, cy - 1.55f, 3.65f);
                canvas.Save();
                canvas.ClipPath(_badgeCutPath, SKClipOperation.Difference, antialias: true);
                canvas.DrawPath(_badgeOuterPath, _iconPaint);
                canvas.Restore();
                break;
            }

            case ControlBadgeKind.Mute:
            {
                // Solid SF-style speaker silhouette matching the Volume slider + crisp waves or X
                float sx = cx - 0.6f;
                _iconPath.Reset();
                _iconPath.MoveTo(sx - 3.6f, cy - 1.55f);
                _iconPath.LineTo(sx - 1.65f, cy - 1.55f);
                _iconPath.LineTo(sx + 0.85f, cy - 3.7f);
                _iconPath.QuadTo(sx + 1.35f, cy - 4.0f, sx + 1.35f, cy - 3.35f);
                _iconPath.LineTo(sx + 1.35f, cy + 3.35f);
                _iconPath.QuadTo(sx + 1.35f, cy + 4.0f, sx + 0.85f, cy + 3.7f);
                _iconPath.LineTo(sx - 1.65f, cy + 1.55f);
                _iconPath.LineTo(sx - 3.6f, cy + 1.55f);
                _iconPath.QuadTo(sx - 4.2f, cy + 1.55f, sx - 4.2f, cy + 0.95f);
                _iconPath.LineTo(sx - 4.2f, cy - 0.95f);
                _iconPath.QuadTo(sx - 4.2f, cy - 1.55f, sx - 3.6f, cy - 1.55f);
                _iconPath.Close();
                canvas.DrawPath(_iconPath, _iconPaint);

                _strokePaint.StrokeWidth = 1.25f;
                if (active)
                {
                    canvas.DrawLine(sx + 2.65f, cy - 1.75f, sx + 5.25f, cy + 1.75f, _strokePaint);
                    canvas.DrawLine(sx + 5.25f, cy - 1.75f, sx + 2.65f, cy + 1.75f, _strokePaint);
                }
                else
                {
                    canvas.DrawArc(new SKRect(sx + 0.8f, cy - 2.25f, sx + 3.7f, cy + 2.25f), -48f, 96f, false, _strokePaint);
                    canvas.DrawArc(new SKRect(sx + 1.2f, cy - 3.55f, sx + 5.3f, cy + 3.55f), -48f, 96f, false, _strokePaint);
                }
                break;
            }

            case ControlBadgeKind.Battery:
            {
                // SF-style pill battery body + rounded terminal cap + crisp internal level/bolt
                _strokePaint.StrokeWidth = 1.15f;
                var bodyRect = new SKRect(cx - 5.15f, cy - 3.0f, cx + 3.65f, cy + 3.0f);
                canvas.DrawRoundRect(bodyRect, 1.9f, 1.9f, _strokePaint);
                canvas.DrawRoundRect(new SKRect(cx + 4.25f, cy - 1.25f, cx + 5.35f, cy + 1.25f), 0.55f, 0.55f, _iconPaint);
                if (batteryCharging)
                {
                    _iconPath.Reset();
                    _iconPath.MoveTo(cx - 0.15f, cy - 2.15f);
                    _iconPath.LineTo(cx - 2.05f, cy + 0.35f);
                    _iconPath.LineTo(cx - 0.55f, cy + 0.35f);
                    _iconPath.LineTo(cx - 1.15f, cy + 2.15f);
                    _iconPath.LineTo(cx + 0.95f, cy - 0.35f);
                    _iconPath.LineTo(cx - 0.55f, cy - 0.35f);
                    _iconPath.Close();
                    canvas.DrawPath(_iconPath, _iconPaint);
                }
                else
                {
                    canvas.DrawRoundRect(new SKRect(cx - 3.75f, cy - 1.55f, cx + 1.65f, cy + 1.55f), 0.75f, 0.75f, _iconPaint);
                }
                break;
            }
        }

        _strokePaint.StrokeWidth = savedW;
        _strokePaint.StrokeCap = savedCap;
        _strokePaint.StrokeJoin = savedJoin;
    }

    private void DrawPowerSegment(
        SKCanvas canvas,
        SKRect rect,
        string label,
        bool selected,
        bool hovered,
        bool isLight,
        SKColor textColor,
        float alphaFactor)
    {
        var inset = SKRect.Inflate(rect, -2.5f, -2.5f);
        float segRadius = MathF.Max(8f, inset.Height * 0.5f);
        SKColor baseTone = isLight ? SKColors.Black : SKColors.White;

        if (selected)
        {
            float savedBorderW = _chipBorderPaint.StrokeWidth;
            _chipBgPaint.Color = baseTone.WithAlpha((byte)((isLight ? 36 : 42) * alphaFactor));
            _chipBorderPaint.Color = baseTone.WithAlpha((byte)((isLight ? 44 : 52) * alphaFactor));
            _chipBorderPaint.StrokeWidth = 0.75f;
            canvas.DrawRoundRect(inset, segRadius, segRadius, _chipBgPaint);
            canvas.DrawRoundRect(inset, segRadius, segRadius, _chipBorderPaint);
            _chipBorderPaint.StrokeWidth = savedBorderW;

            _textPaint.Color = (isLight ? textColor : new SKColor(245, 245, 247)).WithAlpha((byte)(248 * alphaFactor));
            canvas.DrawText(label, rect.MidX, rect.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            return;
        }

        if (hovered)
        {
            _chipBgPaint.Color = baseTone.WithAlpha((byte)(18 * alphaFactor));
            canvas.DrawRoundRect(inset, segRadius, segRadius, _chipBgPaint);
        }

        _textPaint.Color = (isLight ? textColor : new SKColor(235, 235, 245)).WithAlpha((byte)((hovered ? 225 : 155) * alphaFactor));
        canvas.DrawText(label, rect.MidX, rect.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
    }


    private NotchHitLayout DrawNotificationsTab(
        SKCanvas canvas,
        SKRect body,
        NotchRenderFrame frame,
        float alphaFactor,
        bool isInteractive,
        SKRect tabMusic,
        SKRect tabControls,
        SKRect tabNotifications,
        SKRect tabStatus,
        SKRect paletteToggle,
        SKRect openSettings)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(240 * alphaFactor);
        NotificationFeedState feed = frame.Notifications;
        var dynamicHits = new List<NotchDynamicHit>(16);

        // Spacious 2-card notification + reminder list (scrollable via wheel)
        var displayReminders = BuildTodoDisplayRows(feed.Reminders, frame.CompletingReminders, 32);
        int totalItems = feed.Notifications.Count + displayReminders.Count;
        bool compact = body.Height < 140f;
        int maxVisible = compact ? 2 : 3;
        int maxScroll = Math.Max(0, totalItems - maxVisible);
        int startIdx = Math.Clamp(frame.NotificationScrollOffset, 0, maxScroll);
        int endIdx = Math.Min(totalItems, startIdx + maxVisible);

        float footerReserve = compact ? 18f : 22f;
        float rowGap = compact ? 5f : 7f;
        float availListH = MathF.Max(60f, body.Height - footerReserve);
        float rowH = compact
            ? MathF.Min(34f, (availListH - rowGap) / 2f)
            : MathF.Min(54f, (availListH - rowGap * 2f) / 3f);
        float listTop = body.Top;
        float listRight = totalItems > maxVisible ? body.Right - 7f : body.Right;

        for (int flatIdx = startIdx; flatIdx < endIdx; flatIdx++)
        {
            int slot = flatIdx - startIdx;
            var row = new SKRect(body.Left, listTop + slot * (rowH + rowGap), listRight, listTop + slot * (rowH + rowGap) + rowH);

            bool isNotif = flatIdx < feed.Notifications.Count;
            float iconSize = compact ? 26f : 36f;
            float iconLeft = row.Left + (compact ? 7f : 11f);
            var icoRect = new SKRect(iconLeft, row.MidY - iconSize / 2f, iconLeft + iconSize, row.MidY + iconSize / 2f);

            if (isNotif)
            {
                MirroredNotification n = feed.Notifications[flatIdx];
                bool canOpen = !string.IsNullOrWhiteSpace(n.AppUserModelId) && !n.IsLocalAlert;
                bool hasOtp = OtpCodeExtractor.TryExtract(n.Title, n.Body, out string otpCode);
                bool rowHovered = frame.HoveredNotificationId == n.Id &&
                    frame.HoveredControl is NotchControlId.OpenNotificationApp or NotchControlId.DismissNotification or NotchControlId.CopyOtp;

                // Spacious dark glass card
                DrawGlassCard(canvas, row, compact ? 9f : 11.5f, isLight, alphaFactor * (rowHovered ? 1.18f : 1f));

                // Right-side dismiss '×' button
                float closeSz = compact ? 16f : 20f;
                var closeRect = new SKRect(row.Right - closeSz - 9f, row.MidY - closeSz / 2f, row.Right - 9f, row.MidY + closeSz / 2f);
                bool hoverClose = frame.HoveredControl == NotchControlId.DismissNotification && frame.HoveredNotificationId == n.Id;
                dynamicHits.Add(new NotchDynamicHit(closeRect, NotchControlId.DismissNotification, NotificationId: n.Id));

                float textRightLimit = closeRect.Left - 8f;

                // Dedicated open-app '↗' arrow button right beside '×'
                SKRect openRect = SKRect.Empty;
                if (canOpen)
                {
                    openRect = new SKRect(closeRect.Left - closeSz - 4f, row.MidY - closeSz / 2f, closeRect.Left - 4f, row.MidY + closeSz / 2f);
                    bool hoverOpen = frame.HoveredControl == NotchControlId.OpenNotificationApp && frame.HoveredNotificationId == n.Id;
                    dynamicHits.Add(new NotchDynamicHit(openRect, NotchControlId.OpenNotificationApp, NotificationId: n.Id));
                    DrawLucideIcon(canvas, Lucide.ArrowUpRight, openRect.MidX, openRect.MidY, 12.5f, frame.TextColor.WithAlpha((byte)((hoverOpen ? 255 : 188) * alphaFactor)), 1.65f);
                    textRightLimit = openRect.Left - 8f;
                }

                // Inline OTP copy pill when a verification code is detected
                if (hasOtp && !compact)
                {
                    bool isCopied = string.Equals(frame.CopiedOtpCode, otpCode, StringComparison.Ordinal);
                    string otpLabel = isCopied ? "Copied \u2713" : $"Copy {otpCode}";
                    float pillW = MathF.Max(68f, _smallMediumFont.MeasureText(otpLabel) + 18f);
                    float pillH = 22f;
                    float otpRight = canOpen ? openRect.Left : closeRect.Left;
                    var otpRect = new SKRect(otpRight - pillW - 6f, row.MidY - pillH / 2f, otpRight - 6f, row.MidY + pillH / 2f);
                    bool hoverOtp = frame.HoveredControl == NotchControlId.CopyOtp && frame.HoveredNotificationId == n.Id;
                    dynamicHits.Add(new NotchDynamicHit(otpRect, NotchControlId.CopyOtp, NotificationId: n.Id, OtpCode: otpCode));

                    var emerald = new SKColor(16, 185, 129);
                    DrawGlassChip(canvas, otpRect, 11f, active: true, hovered: hoverOtp, emerald, frame.TextColor, isLight, alphaFactor);
                    _textPaint.Color = (isLight && !isCopied ? frame.TextColor : SKColors.White).WithAlpha((byte)(248 * alphaFactor));
                    canvas.DrawText(otpLabel, otpRect.MidX, otpRect.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);

                    textRightLimit = otpRect.Left - 8f;
                }

                // Clicking the row opens the source app if launchable, otherwise dismisses local alerts
                var bodyHit = new SKRect(row.Left, row.Top, textRightLimit + 4f, row.Bottom);
                dynamicHits.Add(new NotchDynamicHit(
                    bodyHit,
                    canOpen ? NotchControlId.OpenNotificationApp : NotchControlId.DismissNotification,
                    NotificationId: n.Id));

                DrawNotificationAppBadge(canvas, icoRect, n.AppIcon, n.AppName, alphaFactor);

                DrawNotificationRowText(
                    canvas, row, icoRect.Right + (compact ? 8f : 12f),
                    string.IsNullOrWhiteSpace(n.Title) ? n.AppName : n.Title,
                    n.Body,
                    FormatRelativeNotificationTime(n.Timestamp),
                    frame.TextColor, a, subA, compact,
                    customRightEdge: textRightLimit);

                // Draw crisp dismiss button
                if (hoverClose || rowHovered)
                {
                    DrawGlassChip(canvas, closeRect, closeSz / 2f, active: false, hovered: hoverClose, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
                }
                _textPaint.Color = frame.TextColor.WithAlpha((byte)((hoverClose ? 255 : rowHovered ? 215 : 155) * alphaFactor));
                canvas.DrawText("\u00D7", closeRect.MidX, closeRect.MidY + 3.6f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            }
            else
            {
                var (r, compProg) = displayReminders[flatIdx - feed.Notifications.Count];
                bool isCompleting = compProg >= 0f;
                float slideY = isCompleting ? -5f * EaseOutCubic(Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f)) : 0f;
                float fadeCard = isCompleting ? 1f - Math.Clamp((compProg - 0.64f) / 0.36f, 0f, 1f) : 1f;
                float cardAlpha = alphaFactor * fadeCard;
                if (cardAlpha <= 0.02f) continue;

                var cardRow = MathF.Abs(slideY) > 0.05f ? new SKRect(row.Left, row.Top + slideY, row.Right, row.Bottom + slideY) : row;
                var cardIco = MathF.Abs(slideY) > 0.05f ? new SKRect(icoRect.Left, icoRect.Top + slideY, icoRect.Right, icoRect.Bottom + slideY) : icoRect;

                bool due = r.IsTriggered || r.DueAt <= DateTimeOffset.Now;
                bool remHovered = !isCompleting && frame.HoveredReminderId == r.Id &&
                    frame.HoveredControl is NotchControlId.CompleteReminder or NotchControlId.SnoozeReminder;

                DrawGlassCard(canvas, cardRow, compact ? 9f : 11.5f, isLight, cardAlpha * (remHovered ? 1.18f : 1f));
                if (isCompleting)
                {
                    float shimmer = MathF.Sin(Math.Clamp(compProg / 0.65f, 0f, 1f) * MathF.PI);
                    _dotPaint.Color = new SKColor(16, 185, 129, (byte)MathF.Round(42f * shimmer * cardAlpha));
                    canvas.DrawRoundRect(cardRow, compact ? 9f : 11.5f, compact ? 9f : 11.5f, _dotPaint);
                }

                float doneSz = compact ? 18f : 22f;
                var doneRect = new SKRect(cardRow.Right - doneSz - 7f, cardRow.MidY - doneSz / 2f, cardRow.Right - 7f, cardRow.MidY + doneSz / 2f);
                bool hoverDone = !isCompleting && frame.HoveredControl == NotchControlId.CompleteReminder && frame.HoveredReminderId == r.Id;
                if (!isCompleting)
                {
                    dynamicHits.Add(new NotchDynamicHit(doneRect, NotchControlId.CompleteReminder, ReminderId: r.Id));
                }

                float snoozeW = compact ? 30f : 38f;
                var snoozeRect = new SKRect(doneRect.Left - snoozeW - 5f, cardRow.MidY - doneSz / 2f, doneRect.Left - 5f, cardRow.MidY + doneSz / 2f);
                bool hoverSnooze = !isCompleting && frame.HoveredControl == NotchControlId.SnoozeReminder && frame.HoveredReminderId == r.Id;
                if (!isCompleting)
                {
                    dynamicHits.Add(new NotchDynamicHit(snoozeRect, NotchControlId.SnoozeReminder, ReminderId: r.Id));
                    var rowBodyHit = new SKRect(cardRow.Left, cardRow.Top, snoozeRect.Left - 4f, cardRow.Bottom);
                    dynamicHits.Add(new NotchDynamicHit(rowBodyHit, NotchControlId.CompleteReminder, ReminderId: r.Id));
                }

                DrawNotificationAppBadge(canvas, cardIco, null, "Reminder", cardAlpha, overrideColor: isCompleting ? new SKColor(16, 185, 129) : new SKColor(217, 119, 6));
                DrawNotificationRowText(
                    canvas, cardRow, cardIco.Right + (compact ? 8f : 12f),
                    r.Title,
                    isCompleting ? "Completed" : (due ? "Reminder due now" : $"Reminder \u00B7 {r.DueAt.LocalDateTime:h:mm tt}"),
                    isCompleting ? "done" : (due ? "now" : FormatFutureReminderTime(r.DueAt)),
                    frame.TextColor, (byte)(a * fadeCard), (byte)(subA * fadeCard), compact,
                    customRightEdge: snoozeRect.Left - 8f);

                if (isCompleting)
                {
                    float strikeT = EaseOutCubic(Math.Clamp((compProg - 0.14f) / 0.36f, 0f, 1f));
                    if (strikeT > 0.01f)
                    {
                        float textX = cardIco.Right + (compact ? 8f : 12f);
                        string timeLbl = "done";
                        float timeW = _smallFont.MeasureText(timeLbl);
                        float maxTitleW = MathF.Max(20f, snoozeRect.Left - 8f - timeW - 8f - textX);
                        SKFont titleFont = compact ? _smallMediumFont : _notifTitleFont;
                        float measuredW = MathF.Min(maxTitleW, titleFont.MeasureText(FitTextWithEllipsis(r.Title, titleFont, maxTitleW)));
                        float strikeY = compact
                            ? cardRow.Top + 9.2f
                            : cardRow.Top + MathF.Max(21f, cardRow.Height * 0.42f) - 4.2f;
                        _strokePaint.Color = new SKColor(16, 185, 129, (byte)MathF.Round(210f * cardAlpha));
                        _strokePaint.StrokeWidth = 1.3f;
                        canvas.DrawLine(textX, strikeY, textX + measuredW * strikeT, strikeY, _strokePaint);
                    }
                    DrawTodoCheckCircleAndEffects(canvas, doneRect.MidX, doneRect.MidY, doneSz * 0.5f, compProg, frame.AccentColor, frame.TextColor, cardAlpha);
                }
                else
                {
                    DrawGlassChip(canvas, snoozeRect, doneSz / 2f, active: false, hovered: hoverSnooze, frame.AccentColor, frame.TextColor, isLight, cardAlpha);
                    _textPaint.Color = frame.TextColor.WithAlpha((byte)((hoverSnooze ? 250 : 195) * cardAlpha));
                    canvas.DrawText("+5m", snoozeRect.MidX, snoozeRect.MidY + 3.4f, SKTextAlign.Center, _smallFont, _textPaint);

                    DrawGlassChip(canvas, doneRect, doneSz / 2f, active: due || hoverDone, hovered: hoverDone, new SKColor(16, 185, 129), frame.TextColor, isLight, cardAlpha);
                    DrawVectorCheckmark(canvas, doneRect.MidX, doneRect.MidY, doneSz * 0.34f, (due || hoverDone ? SKColors.White : frame.TextColor).WithAlpha((byte)(240 * cardAlpha)), 1.65f);
                }
            }
        }

        // Slim vertical scroll thumb when more items exist off-screen
        if (totalItems > maxVisible)
        {
            float trackTop = listTop + 3f;
            float trackH = MathF.Max(20f, rowH * maxVisible + rowGap * (maxVisible - 1) - 6f);
            float thumbH = MathF.Max(18f, trackH * ((float)maxVisible / totalItems));
            float scrollFrac = maxScroll > 0 ? (float)startIdx / maxScroll : 0f;
            float thumbY = trackTop + (trackH - thumbH) * scrollFrac;

            _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)(34 * alphaFactor));
            canvas.DrawRoundRect(new SKRect(body.Right - 3f, trackTop, body.Right, trackTop + trackH), 1.5f, 1.5f, _chipBgPaint);
            _dotPaint.Color = frame.TextColor.WithAlpha((byte)(135 * alphaFactor));
            canvas.DrawRoundRect(new SKRect(body.Right - 3f, thumbY, body.Right, thumbY + thumbH), 1.5f, 1.5f, _dotPaint);
        }

        if (totalItems == 0)
        {
            var emptyCard = new SKRect(body.Left, listTop, body.Right, MathF.Min(body.Bottom - footerReserve, listTop + rowH * maxVisible + rowGap * (maxVisible - 1)));
            DrawGlassCard(canvas, emptyCard, compact ? 9f : 13f, isLight, alphaFactor);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("All caught up", emptyCard.MidX, emptyCard.MidY - 3f, SKTextAlign.Center, _compactFont, _textPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            string emptySub = feed.IsListenerConnected ? "No unread notifications" : feed.ListenerStatus;
            canvas.DrawText(FitTextWithEllipsis(emptySub, _smallFont, emptyCard.Width - 20f), emptyCard.MidX, emptyCard.MidY + 13f, SKTextAlign.Center, _smallFont, _textPaint);
        }

        // Footer bar: quick reminder chips on left (+5m, +15m, +30m), count + Clear all on right
        float footerY = body.Bottom - 2f;
        float chipH = 17f;
        float chipTop = body.Bottom - chipH;
        var q5 = new SKRect(body.Left, chipTop, body.Left + 34f, body.Bottom);
        var q15 = new SKRect(q5.Right + 4f, chipTop, q5.Right + 42f, body.Bottom);
        var q30 = new SKRect(q15.Right + 4f, chipTop, q15.Right + 42f, body.Bottom);

        DrawQuickReminderChip(canvas, q5, "+5m", frame.HoveredControl == NotchControlId.QuickRemind5m, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        DrawQuickReminderChip(canvas, q15, "+15m", frame.HoveredControl == NotchControlId.QuickRemind15m, frame.AccentColor, frame.TextColor, isLight, alphaFactor);
        DrawQuickReminderChip(canvas, q30, "+30m", frame.HoveredControl == NotchControlId.QuickRemind30m, frame.AccentColor, frame.TextColor, isLight, alphaFactor);

        SKRect clearBtn = default;
        if (totalItems > 0)
        {
            bool canClear = feed.Notifications.Count > 0;
            const string clearLabel = "Clear all";
            float clearW = canClear ? _smallMediumFont.MeasureText(clearLabel) : 0f;
            float rightCursor = body.Right;

            if (canClear)
            {
                float clearX = rightCursor - clearW;
                clearBtn = new SKRect(clearX - 6f, footerY - 13f, rightCursor + 4f, body.Bottom + 2f);
                bool hoverClear = frame.HoveredControl == NotchControlId.ClearAllNotifications;
                _textPaint.Color = frame.TextColor.WithAlpha((byte)((hoverClear ? 255 : 220) * alphaFactor));
                canvas.DrawText(clearLabel, clearX, footerY, SKTextAlign.Left, _smallMediumFont, _textPaint);
                rightCursor = clearX - 12f;
            }

            string countText = totalItems > maxVisible
                ? $"{startIdx + 1}-{endIdx} of {totalItems}"
                : $"{totalItems} {(totalItems == 1 ? "item" : "items")}";
            _textPaint.Color = frame.TextColor.WithAlpha((byte)(170 * alphaFactor));
            canvas.DrawText(countText, rightCursor, footerY, SKTextAlign.Right, _smallFont, _textPaint);
        }

        return new NotchHitLayout(
            IsInteractive: isInteractive,
            TabMusic: tabMusic,
            TabControls: tabControls,
            TabNotifications: tabNotifications,
            TabStatus: tabStatus,
            LyricsToggle: default,
            PaletteToggle: paletteToggle,
            OpenSettings: openSettings,
            QuickToggleMode: default,
            PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
            VolumeMuteButton: default, VolumeTrack: default, VolumeHitBox: default, BrightnessTrack: default, BrightnessHitBox: default,
            OutputDeviceButton: default, WifiButton: default, BluetoothButton: default, DndButton: default, PowerModeButton: default,
            QuickRemind5mButton: q5, QuickRemind15mButton: q15, QuickRemind30mButton: q30,
            ClearAllButton: clearBtn,
            DynamicHits: dynamicHits);
    }

    private static float EaseOutCubic(float t)
    {
        float u = 1f - Math.Clamp(t, 0f, 1f);
        return 1f - u * u * u;
    }

    private static List<(ReminderItem Item, float Progress)> BuildTodoDisplayRows(
        IReadOnlyList<ReminderItem> activeReminders,
        IReadOnlyList<CompletingReminder>? completing,
        int maxRows)
    {
        var result = new List<(ReminderItem, float)>(maxRows);
        var seen = new HashSet<Guid>();
        if (completing is not null)
        {
            for (int i = 0; i < completing.Count && result.Count < maxRows; i++)
            {
                CompletingReminder c = completing[i];
                if (c.Progress < 1f && seen.Add(c.Item.Id))
                {
                    result.Add((c.Item, c.Progress));
                }
            }
        }
        for (int i = 0; i < activeReminders.Count && result.Count < maxRows; i++)
        {
            ReminderItem r = activeReminders[i];
            if (!r.IsDone && seen.Add(r.Id))
            {
                result.Add((r, -1f));
            }
        }
        return result;
    }

    private void DrawTodoCheckCircleAndEffects(
        SKCanvas canvas,
        float cx,
        float cy,
        float radius,
        float completionProgress,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        if (completionProgress < 0f)
        {
            _strokePaint.Color = textColor.WithAlpha((byte)(150 * alphaFactor));
            _strokePaint.StrokeWidth = 1.4f;
            canvas.DrawCircle(cx, cy, radius, _strokePaint);
            return;
        }

        var emerald = new SKColor(16, 185, 129);
        float p = Math.Clamp(completionProgress, 0f, 1f);

        // 1. Expanding concentric ripple + radial sparkle dots
        float burstT = Math.Clamp(p / 0.45f, 0f, 1f);
        if (burstT > 0.01f && burstT < 1f)
        {
            float ringR = radius * (1.0f + 1.25f * EaseOutCubic(burstT));
            byte ringA = (byte)MathF.Round((1f - burstT) * 150f * alphaFactor);
            _strokePaint.Color = emerald.WithAlpha(ringA);
            _strokePaint.StrokeWidth = 1.2f * (1f - burstT * 0.5f);
            canvas.DrawCircle(cx, cy, ringR, _strokePaint);

            for (int i = 0; i < 5; i++)
            {
                float ang = i * (MathF.PI * 2f / 5f) - MathF.PI * 0.5f;
                float dist = radius * (1.0f + 1.20f * EaseOutCubic(burstT));
                float dotR = MathF.Max(0.55f, 1.3f * (1f - burstT * 0.65f));
                SKColor sparkCol = (i % 2 == 0 ? emerald : accent).WithAlpha((byte)MathF.Round((1f - burstT) * 215f * alphaFactor));
                _dotPaint.Color = sparkCol;
                canvas.DrawCircle(cx + MathF.Cos(ang) * dist, cy + MathF.Sin(ang) * dist, dotR, _dotPaint);
            }
        }

        // 2. Micro-spring scale pop + emerald circle fill
        float popScale = 1f + 0.30f * MathF.Sin(Math.Clamp(p / 0.28f, 0f, 1f) * MathF.PI);
        float fillAlpha = Math.Clamp(p / 0.14f, 0f, 1f);
        float curR = radius * popScale;
        _dotPaint.Color = emerald.WithAlpha((byte)MathF.Round(248f * fillAlpha * alphaFactor));
        canvas.DrawCircle(cx, cy, curR, _dotPaint);

        // 3. Progressively trimmed crisp white checkmark
        float checkT = Math.Clamp((p - 0.06f) / 0.22f, 0f, 1f);
        if (checkT > 0.02f)
        {
            float x0 = cx - curR * 0.42f, y0 = cy + curR * 0.02f;
            float x1 = cx - curR * 0.08f, y1 = cy + curR * 0.38f;
            float x2 = cx + curR * 0.46f, y2 = cy - curR * 0.32f;

            _iconPath.Reset();
            _iconPath.MoveTo(x0, y0);
            if (checkT <= 0.42f)
            {
                float seg = checkT / 0.42f;
                _iconPath.LineTo(x0 + (x1 - x0) * seg, y0 + (y1 - y0) * seg);
            }
            else
            {
                float seg = (checkT - 0.42f) / 0.58f;
                _iconPath.LineTo(x1, y1);
                _iconPath.LineTo(x1 + (x2 - x1) * seg, y1 + (y2 - y1) * seg);
            }

            _strokePaint.Color = SKColors.White.WithAlpha((byte)MathF.Round(250f * alphaFactor));
            _strokePaint.StrokeWidth = MathF.Max(1.35f, radius * 0.28f);
            canvas.DrawPath(_iconPath, _strokePaint);
        }
    }

    private void DrawTodoStrikethroughTitle(
        SKCanvas canvas,
        string title,
        SKFont font,
        float x,
        float baselineY,
        float cy,
        float maxWidth,
        SKColor textColor,
        float completionProgress,
        float alphaFactor)
    {
        string fit = FitTextWithEllipsis(title, font, maxWidth);
        if (completionProgress < 0f)
        {
            _textPaint.Color = textColor.WithAlpha((byte)(textColor.Alpha * alphaFactor));
            DrawTextWithFallback(canvas, fit, x, baselineY, SKTextAlign.Left, font, _textPaint);
            return;
        }

        float p = Math.Clamp(completionProgress, 0f, 1f);
        float dimT = Math.Clamp((p - 0.14f) / 0.34f, 0f, 1f);
        float textAlphaFactor = (1f - 0.54f * dimT) * alphaFactor;
        _textPaint.Color = textColor.WithAlpha((byte)MathF.Round(textColor.Alpha * textAlphaFactor));
        DrawTextWithFallback(canvas, fit, x, baselineY, SKTextAlign.Left, font, _textPaint);

        float strikeT = EaseOutCubic(Math.Clamp((p - 0.14f) / 0.36f, 0f, 1f));
        if (strikeT > 0.01f)
        {
            float w = MathF.Min(maxWidth, font.MeasureText(fit));
            if (w > 2f)
            {
                _strokePaint.Color = new SKColor(16, 185, 129, (byte)MathF.Round(215f * alphaFactor));
                _strokePaint.StrokeWidth = 1.25f;
                canvas.DrawLine(x, cy, x + w * strikeT, cy, _strokePaint);
            }
        }
    }

    private void DrawVectorCheckmark(SKCanvas canvas, float cx, float cy, float size, SKColor color, float strokeWidth)
    {
        _iconPath.Reset();
        _iconPath.MoveTo(cx - size * 0.65f, cy + size * 0.05f);
        _iconPath.LineTo(cx - size * 0.12f, cy + size * 0.58f);
        _iconPath.LineTo(cx + size * 0.72f, cy - size * 0.48f);
        _strokePaint.Color = color;
        _strokePaint.StrokeWidth = strokeWidth;
        canvas.DrawPath(_iconPath, _strokePaint);
    }

    private void DrawQuickReminderChip(
        SKCanvas canvas,
        SKRect rect,
        string label,
        bool hovered,
        SKColor accent,
        SKColor textColor,
        bool isLight,
        float alphaFactor)
    {
        DrawGlassChip(canvas, rect, 8.5f, active: false, hovered: hovered, accent, textColor, isLight, alphaFactor);
        _textPaint.Color = textColor.WithAlpha((byte)((hovered ? 250 : 175) * alphaFactor));
        canvas.DrawText(label, rect.MidX, rect.MidY + 3.4f, SKTextAlign.Center, _smallFont, _textPaint);
    }

    private void DrawNotificationAppBadge(
        SKCanvas canvas,
        SKRect icoRect,
        SKImage? appIcon,
        string appName,
        float alphaFactor,
        SKColor? overrideColor = null)
    {
        float rad = Math.Clamp(icoRect.Width * 0.27f, 6.5f, 10f);
        SKColor badgeColor = overrideColor ?? ResolveAppBadgeColor(appName);

        if (appIcon is not null)
        {
            // Clean rounded squircle container so transparent glyphs (Codex cloud, Snipping Tool) pop sharply
            _dotPaint.Color = new SKColor(20, 23, 32, (byte)(235 * alphaFactor));
            canvas.DrawRoundRect(icoRect, rad, rad, _dotPaint);
            _strokePaint.Color = SKColors.White.WithAlpha((byte)(34 * alphaFactor));
            _strokePaint.StrokeWidth = 0.9f;
            canvas.DrawRoundRect(icoRect, rad, rad, _strokePaint);

            canvas.Save();
            _clipPath.Reset();
            _clipPath.AddRoundRect(icoRect, rad, rad);
            canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
            _imagePaint.Color = SKColors.White.WithAlpha((byte)(255 * alphaFactor));
            canvas.DrawImage(appIcon, icoRect, LinearSampling, _imagePaint);
            _imagePaint.Color = SKColors.White;
            canvas.Restore();
        }
        else
        {
            bool isCodexBrand = appName.Contains("Codex", StringComparison.OrdinalIgnoreCase) ||
                                appName.Contains("OpenAI", StringComparison.OrdinalIgnoreCase);
            _dotPaint.Color = (isCodexBrand ? new SKColor(18, 22, 34) : badgeColor).WithAlpha((byte)(244 * alphaFactor));
            canvas.DrawRoundRect(icoRect, rad, rad, _dotPaint);

            if (!TryDrawCuratedAppGlyph(canvas, icoRect, appName, alphaFactor))
            {
                string glyph = string.IsNullOrWhiteSpace(appName)
                    ? "!"
                    : appName.Trim()[0].ToString().ToUpperInvariant();
                _textPaint.Color = SKColors.White.WithAlpha((byte)(250 * alphaFactor));
                canvas.DrawText(glyph, icoRect.MidX, icoRect.MidY + 4.8f, SKTextAlign.Center, _compactFont, _textPaint);
            }
        }
    }

    private void DrawMiniVectorClock(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.Color = color;
        _strokePaint.StrokeWidth = 1.35f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        canvas.DrawCircle(cx, cy, 4.4f, _strokePaint);
        canvas.DrawLine(cx, cy, cx, cy - 2.3f, _strokePaint);
        canvas.DrawLine(cx, cy, cx + 1.9f, cy + 0.9f, _strokePaint);
    }

    private bool TryDrawCuratedAppGlyph(SKCanvas canvas, SKRect icoRect, string appName, float alphaFactor)
    {
        if (string.IsNullOrWhiteSpace(appName)) return false;
        float iconSz = icoRect.Width * 0.56f;
        SKColor ink = SKColors.White.WithAlpha((byte)(248 * alphaFactor));

        if (appName.Contains("Codex", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            var cloudBox = new SKRect(icoRect.Left + 2.5f, icoRect.Top + 2.5f, icoRect.Right - 2.5f, icoRect.Bottom - 2.5f);
            DrawCodexCloudIcon(canvas, cloudBox, (byte)(250 * alphaFactor));
            return true;
        }
        if (appName.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.MessageCircle, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Snip", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("ScreenSketch", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Screenshot", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Scissors, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Terminal", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("PowerShell", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Terminal, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Phone", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("MyNotch", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Smartphone, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Spotify", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Music", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Music, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Reminder", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Security", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Bell, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }
        if (appName.Contains("Chrome", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Edge", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Mail", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("Outlook", StringComparison.OrdinalIgnoreCase))
        {
            DrawLucideIcon(canvas, Lucide.Globe, icoRect.MidX, icoRect.MidY, iconSz, ink, 1.9f);
            return true;
        }

        return false;
    }

    private static string SanitizeNotificationText(string? text)
    {
        if (string.IsNullOrEmpty(text)) return string.Empty;
        var sb = new System.Text.StringBuilder(text.Length);
        bool prevSpace = false;
        foreach (char c in text)
        {
            // Strip invisible Unicode BiDi marks/isolates (WhatsApp), zero-width/BOM, and inline media/sticker replacement chars (keep \u200D ZWJ for emojis)
            if (c is '\u200B' or '\u200C' or '\u200E' or '\u200F' or '\u2060' or '\u00AD' or '\uFEFF' or '\uFFFC' or '\uFFFD'
                or (>= '\u202A' and <= '\u202E')
                or (>= '\u2066' and <= '\u2069'))
            {
                continue;
            }
            if (c is '\r' or '\n' or '\t')
            {
                if (!prevSpace && sb.Length > 0)
                {
                    sb.Append(' ');
                    prevSpace = true;
                }
                continue;
            }
            if (char.IsControl(c)) continue;
            bool isSpace = c == ' ';
            if (isSpace && prevSpace) continue;
            sb.Append(c);
            prevSpace = isSpace;
        }
        return sb.ToString().Trim();
    }

    private void DrawNotificationRowText(
        SKCanvas canvas,
        SKRect row,
        float textLeft,
        string title,
        string body,
        string timeLabel,
        SKColor textColor,
        byte titleAlpha,
        byte bodyAlpha,
        bool compact = false,
        float? customRightEdge = null)
    {
        title = SanitizeNotificationText(title);
        body = SanitizeNotificationText(body);

        float timeW = _smallFont.MeasureText(timeLabel);
        float rightEdge = customRightEdge ?? (row.Right - 11f);
        float maxTitleW = MathF.Max(20f, rightEdge - timeW - 8f - textLeft);
        byte timeAlpha = (byte)(bodyAlpha * 0.78f);

        if (compact)
        {
            _textPaint.Color = textColor.WithAlpha(timeAlpha);
            canvas.DrawText(timeLabel, rightEdge, row.MidY + 3.5f, SKTextAlign.Right, _smallFont, _textPaint);
            float titleRight = rightEdge - timeW - 7f;
            _textPaint.Color = textColor.WithAlpha(titleAlpha);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(title, _smallMediumFont, MathF.Max(20f, titleRight - textLeft)), textLeft, row.Top + 13f, SKTextAlign.Left, _smallMediumFont, _textPaint);
            if (!string.IsNullOrWhiteSpace(body))
            {
                _textPaint.Color = textColor.WithAlpha(bodyAlpha);
                DrawTextWithFallback(canvas, FitTextWithEllipsis(body, _smallFont, MathF.Max(20f, rightEdge - textLeft)), textLeft, row.Bottom - 4f, SKTextAlign.Left, _smallFont, _textPaint);
            }
            return;
        }

        float titleY = row.Top + MathF.Max(21f, row.Height * 0.42f);
        float bodyY = row.Top + MathF.Min(row.Height - 10f, row.Height * 0.76f);

        _textPaint.Color = textColor.WithAlpha(timeAlpha);
        canvas.DrawText(timeLabel, rightEdge, titleY - 1f, SKTextAlign.Right, _smallFont, _textPaint);

        _textPaint.Color = textColor.WithAlpha(titleAlpha);
        DrawTextWithFallback(canvas, FitTextWithEllipsis(title, _notifTitleFont, maxTitleW), textLeft, titleY, SKTextAlign.Left, _notifTitleFont, _textPaint);

        if (!string.IsNullOrWhiteSpace(body))
        {
            float maxBodyW = MathF.Max(20f, rightEdge - textLeft);
            _textPaint.Color = textColor.WithAlpha(bodyAlpha);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(body, _notifBodyFont, maxBodyW), textLeft, bodyY, SKTextAlign.Left, _notifBodyFont, _textPaint);
        }
    }

    private static SKColor ResolveAppBadgeColor(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return new SKColor(225, 29, 72);
        if (appName.Contains("WhatsApp", StringComparison.OrdinalIgnoreCase)) return new SKColor(34, 197, 94);
        if (appName.Contains("Snip", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("ScreenSketch", StringComparison.OrdinalIgnoreCase)) return new SKColor(14, 165, 233);
        if (appName.Contains("Instagram", StringComparison.OrdinalIgnoreCase)) return new SKColor(225, 48, 108);
        if (appName.Contains("Discord", StringComparison.OrdinalIgnoreCase)) return new SKColor(88, 101, 242);
        if (appName.Contains("Telegram", StringComparison.OrdinalIgnoreCase)) return new SKColor(14, 165, 233);
        if (appName.Contains("Spotify", StringComparison.OrdinalIgnoreCase)) return new SKColor(29, 185, 84);
        if (appName.Contains("Terminal", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("PowerShell", StringComparison.OrdinalIgnoreCase)) return new SKColor(225, 29, 72);

        SKColor[] palette =
        {
            new(225, 29, 72),
            new(217, 119, 6),
            new(37, 99, 235),
            new(16, 185, 129),
            new(147, 51, 234)
        };
        uint hash = 2166136261;
        foreach (char c in appName)
        {
            hash = (hash ^ c) * 16777619;
        }
        return palette[hash % (uint)palette.Length];
    }

    private static string FormatRelativeNotificationTime(DateTimeOffset timestamp)
    {
        TimeSpan age = DateTimeOffset.Now - timestamp;
        if (age < TimeSpan.Zero) age = TimeSpan.Zero;
        if (age.TotalSeconds < 60) return "now";
        if (age.TotalMinutes < 60) return $"{(int)age.TotalMinutes}m";
        if (age.TotalHours < 24) return $"{(int)age.TotalHours}h";
        return $"{Math.Max(1, (int)age.TotalDays)}d";
    }

    private static string FormatFutureReminderTime(DateTimeOffset dueAt)
    {
        TimeSpan rem = dueAt - DateTimeOffset.Now;
        if (rem < TimeSpan.Zero) rem = TimeSpan.Zero;
        if (rem.TotalSeconds <= 60) return "now";
        if (rem.TotalMinutes < 60) return $"{(int)Math.Ceiling(rem.TotalMinutes)}m";
        if (rem.TotalHours < 24) return $"{(int)rem.TotalHours}h";
        return $"{Math.Max(1, (int)rem.TotalDays)}d";
    }

    private void DrawHudPopupPill(SKCanvas canvas, SKRect rect, NotchRenderFrame frame, float alphaFactor)
    {
        HudPopupState hud = frame.HudPopup;
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);

        if (hud.Kind == HudPopupKind.ColorPicker && SKColor.TryParse(hud.Subtitle, out SKColor pickedColor))
        {
            float luminance = (pickedColor.Red * 0.2126f + pickedColor.Green * 0.7152f + pickedColor.Blue * 0.0722f) / 255f;
            SKColor contrastRim = (luminance > 0.52f ? new SKColor(12, 16, 24) : SKColors.White).WithAlpha((byte)(225 * alphaFactor));
            float swatchX = rect.Left + 19f;
            float swatchY = rect.MidY;
            const float swatchRadius = 7.2f;

            _dotPaint.Color = pickedColor.WithAlpha((byte)(255 * alphaFactor));
            canvas.DrawCircle(swatchX, swatchY, swatchRadius, _dotPaint);
            _strokePaint.Color = contrastRim;
            _strokePaint.StrokeWidth = 1.25f;
            canvas.DrawCircle(swatchX, swatchY, swatchRadius + 0.65f, _strokePaint);
            _strokePaint.Color = (luminance > 0.52f ? SKColors.White : new SKColor(12, 16, 24)).WithAlpha((byte)(135 * alphaFactor));
            _strokePaint.StrokeWidth = 0.65f;
            canvas.DrawCircle(swatchX, swatchY, swatchRadius - 0.8f, _strokePaint);

            string hex = $"#{pickedColor.Red:X2}{pickedColor.Green:X2}{pickedColor.Blue:X2}";
            float badgeWidth = MathF.Max(52f, _smallMediumFont.MeasureText("Copied") + 16f);
            var copiedBadge = new SKRect(rect.Right - badgeWidth - 11f, rect.MidY - 9.5f, rect.Right - 11f, rect.MidY + 9.5f);
            SKColor copiedInk = luminance > 0.52f ? new SKColor(16, 18, 24) : SKColors.White;

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(hex, copiedBadge.Left - 8f, rect.MidY + 4f, SKTextAlign.Right, _compactFont, _textPaint);
            _chipBgPaint.Color = pickedColor.WithAlpha((byte)(72 * alphaFactor));
            canvas.DrawRoundRect(copiedBadge, 9.5f, 9.5f, _chipBgPaint);
            _chipBorderPaint.Color = pickedColor.WithAlpha((byte)(150 * alphaFactor));
            canvas.DrawRoundRect(copiedBadge, 9.5f, 9.5f, _chipBorderPaint);
            _textPaint.Color = copiedInk.WithAlpha(a);
            canvas.DrawText("Copied", copiedBadge.MidX, copiedBadge.MidY + 3.5f, SKTextAlign.Center, _smallMediumFont, _textPaint);
            return;
        }

        if (hud.Kind == HudPopupKind.Bluetooth)
        {
            bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
            bool disconnected = hud.IsWarning;
            SKColor statusAccent = disconnected
                ? frame.TextColor.WithAlpha((byte)(130 * alphaFactor))
                : new SKColor(48, 209, 88, (byte)(245 * alphaFactor));

            float hRatio = Math.Clamp(rect.Height / 33f, 0.80f, 1.32f);
            // Left: subtle recessed hardware medallion with clean monochrome Headphones icon
            float medR = MathF.Min(11.5f * hRatio, rect.Height * 0.38f);
            float medCx = rect.Left + medR + 9.5f;
            float medCy = rect.MidY;
            _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 16 : 22) * alphaFactor));
            canvas.DrawCircle(medCx, medCy, medR, _chipBgPaint);
            _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 24 : 34) * alphaFactor));
            canvas.DrawCircle(medCx, medCy, medR, _chipBorderPaint);
            DrawLucideIcon(canvas, Lucide.Headphones, medCx, medCy, 12.5f * hRatio, frame.TextColor.WithAlpha((byte)((disconnected ? 165 : 242) * alphaFactor)), 1.75f);

            // Right: Apple-style minimal circular connection ring (emerald check on connect, subtle muted ring on disconnect)
            float ringR = MathF.Min(8.2f * hRatio, rect.Height * 0.28f);
            float ringCx = rect.Right - ringR - 11.5f;
            float ringCy = rect.MidY;
            _chipBgPaint.Color = disconnected
                ? frame.TextColor.WithAlpha((byte)(14 * alphaFactor))
                : new SKColor(48, 209, 88, (byte)(28 * alphaFactor));
            canvas.DrawCircle(ringCx, ringCy, ringR, _chipBgPaint);

            _strokePaint.Color = statusAccent;
            _strokePaint.StrokeWidth = 1.65f;
            canvas.DrawCircle(ringCx, ringCy, ringR, _strokePaint);

            {
                SKPath glyphPath = _ringGlyphPath;
                glyphPath.Reset();
                if (!disconnected)
                {
                    glyphPath.MoveTo(ringCx - 3.3f, ringCy + 0.2f);
                    glyphPath.LineTo(ringCx - 0.9f, ringCy + 2.6f);
                    glyphPath.LineTo(ringCx + 3.5f, ringCy - 2.3f);
                }
                else
                {
                    glyphPath.MoveTo(ringCx - 2.5f, ringCy - 2.5f);
                    glyphPath.LineTo(ringCx + 2.5f, ringCy + 2.5f);
                    glyphPath.MoveTo(ringCx + 2.5f, ringCy - 2.5f);
                    glyphPath.LineTo(ringCx - 2.5f, ringCy + 2.5f);
                }
                _strokePaint.StrokeWidth = 1.6f;
                canvas.DrawPath(glyphPath, _strokePaint);
            }

            // Center: refined two-line hardware typography (device name + subtle status, no boxy pill)
            float textL = medCx + medR + 9.5f;
            float textMaxW = MathF.Max(28f, (ringCx - ringR - 10f) - textL);
            string deviceLabel = string.IsNullOrWhiteSpace(hud.Title) ? "Bluetooth Audio" : hud.Title;
            string statusLabel = string.IsNullOrWhiteSpace(hud.Subtitle) ? (disconnected ? "Disconnected" : "Connected") : hud.Subtitle;

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(deviceLabel, _compactFont, textMaxW), textL, rect.MidY - 1.2f, SKTextAlign.Left, _compactFont, _textPaint);

            _textPaint.Color = disconnected
                ? frame.TextColor.WithAlpha((byte)(145 * alphaFactor))
                : new SKColor(134, 239, 172, (byte)(215 * alphaFactor));
            canvas.DrawText(statusLabel, textL, rect.MidY + 10.6f, SKTextAlign.Left, _smallFont, _textPaint);
            return;
        }
        SKColor hudAccent = hud.IsWarning
            ? new SKColor(245, 158, 11)
            : hud.Kind == HudPopupKind.Brightness
                ? new SKColor(251, 191, 36)
                : hud.Kind == HudPopupKind.Bluetooth
                    ? new SKColor(59, 130, 246)
                    : frame.AccentColor;

        float leftX = rect.Left + 14f;
        SKColor iconInk = hudAccent.WithAlpha(a);
        switch (hud.Kind)
        {
            case HudPopupKind.Volume:
                DrawSpeakerIcon(canvas, leftX + 4f, rect.MidY, hud.IsWarning, iconInk);
                break;
            case HudPopupKind.Brightness:
                DrawSunIcon(canvas, leftX + 4f, rect.MidY, iconInk);
                break;
            case HudPopupKind.MicMute:
                DrawLucideIcon(canvas, hud.IsWarning ? Lucide.MicOff : Lucide.Mic, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.AgentNudge:
                DrawLucideIcon(canvas, Lucide.Terminal, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.Screenshot:
                DrawLucideIcon(canvas, Lucide.Camera, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.ColorPicker:
                DrawLucideIcon(canvas, Lucide.Palette, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.Clipboard:
                DrawLucideIcon(canvas, Lucide.Clipboard, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.Power:
                DrawLucideIcon(canvas, Lucide.BatteryCharging, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            case HudPopupKind.Bluetooth:
                DrawLucideIcon(canvas, Lucide.Bluetooth, leftX + 4f, rect.MidY, 13.5f, iconInk, 1.85f);
                break;
            case HudPopupKind.CapsLock:
            case HudPopupKind.NumLock:
            case HudPopupKind.ScrollLock:
                DrawLucideIcon(canvas, Lucide.Type, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
            default:
                DrawLucideIcon(canvas, Lucide.Bell, leftX + 4f, rect.MidY, 13f, iconInk, 1.8f);
                break;
        }

        if (hud.LevelPercent is float lvl)
        {
            string title = hud.Title ?? string.Empty;
            string subtitle = hud.Subtitle ?? string.Empty;
            float titleX = leftX + 16f;
            float subtitleRight = rect.Right - 14f;
            float subtitleW = _compactFont.MeasureText(subtitle);
            const float barGap = 10f;
            const float minTrackW = 36f;
            float maxTitleW = MathF.Max(28f, (subtitleRight - subtitleW - barGap - minTrackW - barGap) - titleX);
            string fittedTitle = FitTextWithEllipsis(title, _smallFont, maxTitleW);
            float titleW = _smallFont.MeasureText(fittedTitle);

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            DrawTextWithFallback(canvas, fittedTitle, titleX, rect.MidY + 4f, SKTextAlign.Left, _smallFont, _textPaint);

            float trackL = titleX + titleW + barGap;
            float trackR = subtitleRight - subtitleW - barGap;
            if (trackR - trackL > 18f)
            {
                var tr = new SKRect(trackL, rect.MidY - 2.5f, trackR, rect.MidY + 2.5f);
                DrawControlSliderBar(canvas, tr, Math.Clamp(lvl / 100f, 0f, 1f), hudAccent, frame.TextColor, alphaFactor);
            }

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(subtitle, subtitleRight, rect.MidY + 4f, SKTextAlign.Right, _compactFont, _textPaint);
        }
        else
        {
            float badgeW = MathF.Max(41f, _smallFont.MeasureText(hud.Subtitle) + 16f);
            var badge = new SKRect(rect.Right - badgeW - 11f, rect.MidY - 9.5f, rect.Right - 11f, rect.MidY + 9.5f);
            float titleMaxW = MathF.Max(20f, badge.Left - 8f - (leftX + 16f));
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(hud.Title, _compactFont, titleMaxW), leftX + 16f, rect.MidY + 4f, SKTextAlign.Left, _compactFont, _textPaint);

            _chipBgPaint.Color = hudAccent.WithAlpha((byte)(52 * alphaFactor));
            canvas.DrawRoundRect(badge, 9.5f, 9.5f, _chipBgPaint);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText(hud.Subtitle, badge.MidX, badge.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);
        }
    }

    private NotchHitLayout DrawAlertBanner(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        byte a = frame.TextColor.Alpha;
        const byte subA = 240;
        var dynamicHits = new List<NotchDynamicHit>(4);

        var body = new SKRect(rect.Left + 18f, rect.Top + 10f, rect.Right - 18f, rect.Bottom - 10f);

        if (frame.Notifications.DueReminderBanner is ReminderItem rem)
        {
            var amber = new SKColor(245, 158, 11);
            DrawLucideIcon(canvas, Lucide.Bell, body.Left + 6f, body.Top + 10f, 11.5f, amber, 1.9f);

            _textPaint.Color = amber;
            canvas.DrawText("REMINDER DUE", body.Left + 16f, body.Top + 13.5f, SKTextAlign.Left, _smallFont, _textPaint);

            _textPaint.Color = frame.TextColor.WithAlpha(a);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(rem.Title, _headerFont, body.Width - 150f), body.Left, body.Top + 37f, SKTextAlign.Left, _headerFont, _textPaint);

            var doneBtn = new SKRect(body.Right - 58f, body.Bottom - 26f, body.Right, body.Bottom);
            var snoozeBtn = new SKRect(doneBtn.Left - 74f, body.Bottom - 26f, doneBtn.Left - 6f, body.Bottom);

            dynamicHits.Add(new NotchDynamicHit(snoozeBtn, NotchControlId.SnoozeReminder, ReminderId: rem.Id));
            dynamicHits.Add(new NotchDynamicHit(doneBtn, NotchControlId.CompleteReminder, ReminderId: rem.Id));

            bool hoverSnooze = frame.HoveredControl == NotchControlId.SnoozeReminder;
            bool hoverDone = frame.HoveredControl == NotchControlId.CompleteReminder;

            DrawGlassChip(canvas, snoozeBtn, 11f, active: false, hovered: hoverSnooze, frame.AccentColor, frame.TextColor, isLight, 1f);
            DrawGlassChip(canvas, doneBtn, 11f, active: true, hovered: hoverDone, new SKColor(16, 185, 129), frame.TextColor, isLight, 1f);
            _textPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawText("Snooze 5m", snoozeBtn.MidX, snoozeBtn.MidY + 3.5f, SKTextAlign.Center, _smallFont, _textPaint);
            _textPaint.Color = SKColors.White.WithAlpha(248);
            canvas.DrawText("Done", doneBtn.MidX, doneBtn.MidY + 3.5f, SKTextAlign.Center, _smallMediumFont, _textPaint);
        }
        else if (frame.Notifications.ActiveBanner is MirroredNotification n)
        {
            bool isOtp = OtpCodeExtractor.TryExtract(n.Title, n.Body, out string otpCode);
            var dismissBtn = new SKRect(body.Right - 24f, body.Top, body.Right, body.Top + 24f);
            bool hoverDismiss = frame.HoveredControl == NotchControlId.DismissBanner;
            dynamicHits.Add(new NotchDynamicHit(dismissBtn, NotchControlId.DismissBanner));

            var ico = new SKRect(body.Left, body.MidY - 19f, body.Left + 38f, body.MidY + 19f);
            if (n.AppIcon is not null)
            {
                _dotPaint.Color = new SKColor(20, 23, 32, 235);
                canvas.DrawRoundRect(ico, 10f, 10f, _dotPaint);
                _strokePaint.Color = SKColors.White.WithAlpha(36);
                _strokePaint.StrokeWidth = 0.9f;
                canvas.DrawRoundRect(ico, 10f, 10f, _strokePaint);

                canvas.Save();
                _clipPath.Reset();
                _clipPath.AddRoundRect(ico, 10f, 10f);
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);
                _imagePaint.Color = SKColors.White;
                canvas.DrawImage(n.AppIcon, ico, LinearSampling, _imagePaint);
                canvas.Restore();
            }
            else
            {
                bool isCodexBrand = n.AppName.Contains("Codex", StringComparison.OrdinalIgnoreCase) ||
                                    n.AppName.Contains("OpenAI", StringComparison.OrdinalIgnoreCase);
                SKColor badgeColor = isOtp
                    ? new SKColor(16, 185, 129)
                    : isCodexBrand ? new SKColor(18, 22, 34) : ResolveAppBadgeColor(n.AppName);
                _dotPaint.Color = badgeColor.WithAlpha(242);
                canvas.DrawRoundRect(ico, 10f, 10f, _dotPaint);
                if (!TryDrawCuratedAppGlyph(canvas, ico, n.AppName, 1f))
                {
                    string glyph = string.IsNullOrWhiteSpace(n.AppName) ? "!" : n.AppName.Trim()[0].ToString().ToUpperInvariant();
                    _textPaint.Color = SKColors.White.WithAlpha(248);
                    canvas.DrawText(glyph, ico.MidX, ico.MidY + 5f, SKTextAlign.Center, _headerFont, _textPaint);
                }
            }

            if (isOtp)
            {
                var emerald = new SKColor(16, 185, 129);
                _borderPaint.Color = emerald.WithAlpha(185);
                _borderPaint.StrokeWidth = 1.6f;
                canvas.DrawRoundRect(ico, 10f, 10f, _borderPaint);
                _borderPaint.StrokeWidth = 1f;

                bool isCopied = string.Equals(frame.CopiedOtpCode, otpCode, StringComparison.Ordinal);
                string copyLabel = isCopied ? "Copied \u2713" : "Copy";
                float copyW = isCopied ? 74f : 62f;
                var copyBtn = new SKRect(dismissBtn.Left - copyW - 8f, body.MidY - 14f, dismissBtn.Left - 8f, body.MidY + 14f);
                bool hoverCopy = frame.HoveredControl == NotchControlId.CopyOtp;
                dynamicHits.Add(new NotchDynamicHit(copyBtn, NotchControlId.CopyOtp, NotificationId: n.Id, OtpCode: otpCode));

                DrawGlassChip(canvas, copyBtn, 14f, active: true, hovered: hoverCopy, emerald, frame.TextColor, isLight, 1f);
                _textPaint.Color = SKColors.White.WithAlpha(250);
                canvas.DrawText(copyLabel, copyBtn.MidX, copyBtn.MidY + 4f, SKTextAlign.Center, _smallMediumFont, _textPaint);

                float textL = ico.Right + 12f;
                float maxW = MathF.Max(40f, copyBtn.Left - 10f - textL);

                _textPaint.Color = emerald;
                string eyebrow = $"{n.AppName.ToUpperInvariant()} \u00B7 VERIFICATION CODE";
                DrawTextWithFallback(canvas, FitTextWithEllipsis(eyebrow, _smallFont, maxW), textL, body.Top + 12f, SKTextAlign.Left, _smallFont, _textPaint);

                _textPaint.Color = frame.TextColor.WithAlpha(a);
                canvas.DrawText(OtpCodeExtractor.FormatForDisplay(otpCode), textL, body.Top + 36f, SKTextAlign.Left, _headerFont, _textPaint);

                string sub = SanitizeNotificationText(!string.IsNullOrWhiteSpace(n.Title) ? n.Title : n.Body);
                if (!string.IsNullOrWhiteSpace(sub))
                {
                    _textPaint.Color = frame.TextColor.WithAlpha(subA);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(sub, _smallFont, maxW), textL, body.Top + 53f, SKTextAlign.Left, _smallFont, _textPaint);
                }
            }
            else
            {
                bool canOpen = !string.IsNullOrWhiteSpace(n.AppUserModelId) && !n.IsLocalAlert;
                if (canOpen)
                {
                    var openHit = new SKRect(body.Left, body.Top, dismissBtn.Left - 6f, body.Bottom);
                    dynamicHits.Add(new NotchDynamicHit(openHit, NotchControlId.OpenNotificationApp, NotificationId: n.Id));
                }

                float textL = ico.Right + 12f;
                float maxW = MathF.Max(40f, dismissBtn.Left - 10f - textL);
                _textPaint.Color = frame.AccentColor;
                DrawTextWithFallback(canvas, FitTextWithEllipsis(n.AppName.ToUpperInvariant(), _smallMediumFont, maxW), textL, body.Top + 12f, SKTextAlign.Left, _smallMediumFont, _textPaint);
                string cleanTitle = SanitizeNotificationText(n.Title);
                string cleanBody = SanitizeNotificationText(n.Body);
                _textPaint.Color = frame.TextColor.WithAlpha(a);
                DrawTextWithFallback(canvas, FitTextWithEllipsis(cleanTitle, _notifTitleFont, maxW), textL, body.Top + 31f, SKTextAlign.Left, _notifTitleFont, _textPaint);
                if (!string.IsNullOrWhiteSpace(cleanBody))
                {
                    _textPaint.Color = frame.TextColor.WithAlpha(subA);
                    DrawTextWithFallback(canvas, FitTextWithEllipsis(cleanBody, _compactFont, maxW), textL, body.Top + 49f, SKTextAlign.Left, _compactFont, _textPaint);
                }
            }

            DrawGlassChip(canvas, dismissBtn, 8f, active: false, hovered: hoverDismiss, frame.AccentColor, frame.TextColor, isLight, 1f);
            _textPaint.Color = frame.TextColor.WithAlpha(hoverDismiss ? a : subA);
            canvas.DrawText("\u00D7", dismissBtn.MidX, dismissBtn.MidY + 3.8f, SKTextAlign.Center, _compactFont, _textPaint);
        }

        return new NotchHitLayout(
            IsInteractive: true,
            TabMusic: default, TabControls: default, TabNotifications: default, TabStatus: default,
            LyricsToggle: default, PaletteToggle: default, OpenSettings: default, QuickToggleMode: default,
            PreviousButton: default, PlayPauseButton: default, NextButton: default, ProgressTrack: default, ProgressHitBox: default,
            VolumeMuteButton: default, VolumeTrack: default, VolumeHitBox: default, BrightnessTrack: default, BrightnessHitBox: default,
            OutputDeviceButton: default, WifiButton: default, BluetoothButton: default, DndButton: default, PowerModeButton: default,
            QuickRemind5mButton: default, QuickRemind15mButton: default, QuickRemind30mButton: default, ClearAllButton: default,
            DynamicHits: dynamicHits);
    }

    private void DrawGlassCard(SKCanvas canvas, SKRect rect, float radius, bool isLight, float alphaFactor)
    {
        _chipBgPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 14 : 22) * alphaFactor));
        _chipBorderPaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha((byte)((isLight ? 24 : 42) * alphaFactor));
        canvas.DrawRoundRect(rect, radius, radius, _chipBgPaint);
        canvas.DrawRoundRect(rect, radius, radius, _chipBorderPaint);
    }

    private void DrawGlassChip(
        SKCanvas canvas,
        SKRect rect,
        float radius,
        bool active,
        bool hovered,
        SKColor accent,
        SKColor textColor,
        bool isLight,
        float alphaFactor)
    {
        byte bgA = active ? (byte)(64 * alphaFactor) : hovered ? (byte)(36 * alphaFactor) : (byte)(20 * alphaFactor);
        _chipBgPaint.Color = (active ? accent : (isLight ? textColor : SKColors.White)).WithAlpha(bgA);
        _chipBorderPaint.Color = (active ? accent : (isLight ? textColor : SKColors.White)).WithAlpha((byte)((active ? 135 : 40) * alphaFactor));
        canvas.DrawRoundRect(rect, radius, radius, _chipBgPaint);
        canvas.DrawRoundRect(rect, radius, radius, _chipBorderPaint);
    }

    private void DrawControlSliderBar(SKCanvas canvas, SKRect track, float ratio, SKColor accent, SKColor textColor, float alphaFactor)
    {
        _chipBgPaint.Color = textColor.WithAlpha((byte)(38 * alphaFactor));
        canvas.DrawRoundRect(track, track.Height / 2f, track.Height / 2f, _chipBgPaint);

        if (ratio > 0.005f)
        {
            float fw = MathF.Max(track.Height, track.Width * Math.Clamp(ratio, 0f, 1f));
            _dotPaint.Color = accent.WithAlpha((byte)(240 * alphaFactor));
            canvas.DrawRoundRect(new SKRect(track.Left, track.Top, track.Left + fw, track.Bottom), track.Height / 2f, track.Height / 2f, _dotPaint);
        }
    }

    private void DrawSpeakerIcon(SKCanvas canvas, float cx, float cy, bool muted, SKColor color)
    {
        float savedW = _strokePaint.StrokeWidth;
        SKStrokeCap savedCap = _strokePaint.StrokeCap;
        _iconPaint.Color = color;
        _strokePaint.Color = color;
        _strokePaint.StrokeWidth = 1.55f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;

        float sx = cx - 0.6f;
        _iconPath.Reset();
        _iconPath.MoveTo(sx - 4.6f, cy - 2.1f);
        _iconPath.LineTo(sx - 2.2f, cy - 2.1f);
        _iconPath.LineTo(sx + 0.9f, cy - 4.7f);
        _iconPath.QuadTo(sx + 1.55f, cy - 5.1f, sx + 1.55f, cy - 4.25f);
        _iconPath.LineTo(sx + 1.55f, cy + 4.25f);
        _iconPath.QuadTo(sx + 1.55f, cy + 5.1f, sx + 0.9f, cy + 4.7f);
        _iconPath.LineTo(sx - 2.2f, cy + 2.1f);
        _iconPath.LineTo(sx - 4.6f, cy + 2.1f);
        _iconPath.QuadTo(sx - 5.35f, cy + 2.1f, sx - 5.35f, cy + 1.35f);
        _iconPath.LineTo(sx - 5.35f, cy - 1.35f);
        _iconPath.QuadTo(sx - 5.35f, cy - 2.1f, sx - 4.6f, cy - 2.1f);
        _iconPath.Close();
        canvas.DrawPath(_iconPath, _iconPaint);

        if (muted)
        {
            canvas.DrawLine(sx + 3.4f, cy - 2.25f, sx + 6.9f, cy + 2.25f, _strokePaint);
            canvas.DrawLine(sx + 6.9f, cy - 2.25f, sx + 3.4f, cy + 2.25f, _strokePaint);
        }
        else
        {
            canvas.DrawArc(new SKRect(sx + 1.0f, cy - 3.0f, sx + 4.7f, cy + 3.0f), -48f, 96f, false, _strokePaint);
            canvas.DrawArc(new SKRect(sx + 1.6f, cy - 4.7f, sx + 6.8f, cy + 4.7f), -48f, 96f, false, _strokePaint);
        }

        _strokePaint.StrokeWidth = savedW;
        _strokePaint.StrokeCap = savedCap;
    }

    private void DrawSunIcon(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        float savedW = _strokePaint.StrokeWidth;
        SKStrokeCap savedCap = _strokePaint.StrokeCap;
        _iconPaint.Color = color;
        _strokePaint.Color = color;
        _strokePaint.StrokeWidth = 1.65f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;

        // Solid Apple Control Center sun core + 8 crisp round-capped rays
        canvas.DrawCircle(cx, cy, 3.15f, _iconPaint);
        for (int i = 0; i < 8; i++)
        {
            float a = i * MathF.PI / 4f;
            float cos = MathF.Cos(a);
            float sin = MathF.Sin(a);
            canvas.DrawLine(cx + cos * 4.85f, cy + sin * 4.85f, cx + cos * 6.45f, cy + sin * 6.45f, _strokePaint);
        }

        _strokePaint.StrokeWidth = savedW;
        _strokePaint.StrokeCap = savedCap;
    }

    private void DrawInlineLyricsBlock(
        SKCanvas canvas,
        SKRect lyricsBox,
        NotchRenderFrame frame,
        MediaState media,
        float alphaFactor)
    {
        bool isLight = NotchThemes.IsLightTheme(frame.BackgroundColor);
        SKColor musicAccent = ResolveMusicAccent(frame, media);
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(145 * alphaFactor);

        // Borderless, boxless floating lyrics directly on the notch surface
        LyricsSnapshot lyrics = frame.Lyrics;
        if (!lyrics.HasSyncedLyrics)
        {
            _textPaint.Color = frame.TextColor.WithAlpha(subA);
            string msg = string.IsNullOrEmpty(lyrics.StatusMessage) ? "No synced lyrics available" : lyrics.StatusMessage;
            canvas.DrawText(msg, lyricsBox.MidX, lyricsBox.MidY + 4f, SKTextAlign.Center, _lyricSubFont, _textPaint);
            return;
        }

        // Subtle +60ms perceptual lead so vocals & active lyric stay tightly locked
        TimeSpan livePos = media.GetLivePosition() + TimeSpan.FromMilliseconds(60);
        int targetIdx = lyrics.FindActiveIndex(livePos);
        string trackKey = $"{media.Title}|{media.Artist}";
        long nowTicks = Stopwatch.GetTimestamp();
        float sinceLast = (float)((nowTicks - _lyricTransitionStartTicks) / (double)Stopwatch.Frequency);

        if (!string.Equals(trackKey, _lastLyricTrackKey, StringComparison.Ordinal))
        {
            _lastLyricTrackKey = trackKey;
            _lastLyricIdx = targetIdx;
            _lyricTransitionStartTicks = nowTicks;
            _lyricLineStartedAt = livePos;
        }
        else if (targetIdx != _lastLyricIdx)
        {
            // Sequential 1-by-1 stepping on fast songs so rapid lines never get skipped; snap immediately on seek/jump
            if (targetIdx > _lastLyricIdx + 1 && targetIdx - _lastLyricIdx <= 3 && _lastLyricIdx >= 0)
            {
                if (sinceLast >= 0.09f)
                {
                    _lastLyricIdx++;
                    _lyricTransitionStartTicks = nowTicks;
                    _lyricLineStartedAt = livePos;
                }
            }
            else
            {
                _lastLyricIdx = targetIdx;
                _lyricTransitionStartTicks = nowTicks;
                _lyricLineStartedAt = livePos;
            }
        }

        int activeIdx = Math.Clamp(_lastLyricIdx, -1, lyrics.Lines.Count - 1);
        float transElapsed = (float)((nowTicks - _lyricTransitionStartTicks) / (double)Stopwatch.Frequency);
        float transDur = (targetIdx > activeIdx) ? 0.13f : 0.24f;
        float transT = Math.Clamp(transElapsed / transDur, 0f, 1f);
        float ease = 1f - MathF.Pow(1f - transT, 3f);
        // Responsive scale anchored to 380x152 baseline (lyricsBox ~344x66) so resizing width/height keeps typography & spacing perfectly balanced
        float hScale = Math.Clamp(lyricsBox.Height / 66f, 0.72f, 1.55f);
        float wScale = Math.Clamp(lyricsBox.Width / 344f, 0.82f, 1.45f);
        float lyricScale = MathF.Min(hScale, wScale);
        bool showSideLines = lyricsBox.Height >= 46f;

        float slideY = (1f - ease) * (11f * lyricScale);

        float maxLineW = MathF.Max(60f, lyricsBox.Width - 14f);
        string prevLine = activeIdx > 0 ? lyrics.Lines[activeIdx - 1].Text : string.Empty;
        string curLine = activeIdx >= 0 ? lyrics.Lines[activeIdx].Text : string.Empty;
        string nextLine = activeIdx + 1 < lyrics.Lines.Count ? lyrics.Lines[activeIdx + 1].Text : string.Empty;

        // Auto-fit active lyric: scale down gently or wrap cleanly to 2 balanced lines so full lyric ALWAYS shows without '...' at any width/height
        float savedActiveSize = _lyricActiveFont.Size;
        float targetActiveSize = savedActiveSize * lyricScale;
        float minSingleLineSize = 12.4f * MathF.Min(1.25f, lyricScale);
        float wrapTargetSize = 13.4f * lyricScale;
        float minWrapSize = 10.6f * MathF.Min(1.15f, lyricScale);
        _lyricActiveFont.Size = targetActiveSize;

        string curLine1 = curLine;
        string curLine2 = string.Empty;
        bool isTwoLine = false;
        if (!string.IsNullOrWhiteSpace(curLine) && curLine != "♪")
        {
            float baseW = MeasureTextWithFallback(curLine, _lyricActiveFont);
            if (baseW > maxLineW && baseW > 1f)
            {
                float fittedSize = targetActiveSize * (maxLineW / baseW);
                if (fittedSize >= minSingleLineSize || lyricsBox.Height < 52f)
                {
                    _lyricActiveFont.Size = MathF.Max(minWrapSize, fittedSize);
                }
                else
                {
                    // Word-wrap into 2 balanced lines so every word is readable and never truncated
                    _lyricActiveFont.Size = wrapTargetSize;
                    int mid = curLine.Length / 2;
                    int split = -1;
                    int bestDist = int.MaxValue;
                    for (int idx = 0; idx < curLine.Length; idx++)
                    {
                        if (curLine[idx] == ' ')
                        {
                            int dist = Math.Abs(idx - mid);
                            if (dist < bestDist)
                            {
                                bestDist = dist;
                                split = idx;
                            }
                        }
                    }
                    if (split > 0 && split < curLine.Length - 1)
                    {
                        curLine1 = curLine[..split].Trim();
                        curLine2 = curLine[(split + 1)..].Trim();
                        float maxWrapW = MathF.Max(MeasureTextWithFallback(curLine1, _lyricActiveFont), MeasureTextWithFallback(curLine2, _lyricActiveFont));
                        if (maxWrapW > maxLineW && maxWrapW > 1f)
                        {
                            _lyricActiveFont.Size = MathF.Max(minWrapSize, _lyricActiveFont.Size * (maxLineW / maxWrapW));
                        }
                        isTwoLine = true;
                    }
                    else
                    {
                        _lyricActiveFont.Size = MathF.Max(minWrapSize, targetActiveSize * (maxLineW / baseW));
                    }
                }
            }
        }

        // Soft clip region preventing overlap with volume bar above without any visible box edge
        var clipRect = new SKRect(lyricsBox.Left - 8f, lyricsBox.Top - 2f, lyricsBox.Right + 8f, lyricsBox.Bottom + 6f);
        canvas.Save();
        canvas.ClipRect(clipRect, SKClipOperation.Intersect, antialias: true);

        // Soft diffused radial ambient aura floating behind the active line (blended into surface, zero rectangle)
        if (!isLight && !string.IsNullOrWhiteSpace(curLine))
        {
            byte auraR = (byte)((musicAccent.Red * 2 + 235) / 3);
            byte auraG = (byte)((musicAccent.Green * 2 + 245) / 3);
            byte auraB = (byte)((musicAccent.Blue * 2 + 245) / 3);
            float auraRx = MathF.Max(100f, lyricsBox.Width * 0.44f);
            float auraRy = MathF.Max(24f, lyricsBox.Height * 0.48f);
            var auraMatrix = SKMatrix.CreateScaleTranslation(1f, auraRy / auraRx, lyricsBox.MidX, lyricsBox.MidY + 2f);
            using var aura = SKShader.CreateRadialGradient(
                SKPoint.Empty,
                auraRx,
                new[]
                {
                    new SKColor(auraR, auraG, auraB, (byte)(44f * alphaFactor)),
                    new SKColor(auraR, auraG, auraB, (byte)(18f * alphaFactor)),
                    new SKColor(auraR, auraG, auraB, 0)
                },
                new[] { 0f, 0.48f, 1f },
                SKShaderTileMode.Clamp,
                auraMatrix);
            _shaderPaint.Shader = aura;
            canvas.DrawRect(clipRect, _shaderPaint);
            _shaderPaint.Shader = null;
        }

        float savedSubSize = _lyricSubFont.Size;
        float targetSubSize = savedSubSize * lyricScale;
        float minSubSize = 9.6f * MathF.Min(1.15f, lyricScale);
        float sideOffset = MathF.Max((isTwoLine ? 23f : 19f) * lyricScale, lyricsBox.Height * (isTwoLine ? 0.37f : 0.32f));

        if (showSideLines && !string.IsNullOrEmpty(prevLine))
        {
            _lyricSubFont.Size = targetSubSize;
            float prevW = MeasureTextWithFallback(prevLine, _lyricSubFont);
            if (prevW > maxLineW && prevW > 1f)
            {
                _lyricSubFont.Size = MathF.Max(minSubSize, targetSubSize * (maxLineW / prevW));
            }
            byte prevA = (byte)((134f - 32f * ease) * alphaFactor);
            float prevY = lyricsBox.MidY - sideOffset + slideY * 0.65f;
            _textPaint.Color = frame.TextColor.WithAlpha(prevA);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(prevLine, _lyricSubFont, maxLineW), lyricsBox.MidX, prevY, SKTextAlign.Center, _lyricSubFont, _textPaint);
            _lyricSubFont.Size = savedSubSize;
        }

        if (string.IsNullOrWhiteSpace(curLine) || curLine == "♪")
        {
            // Softly breathing instrumental dots
            for (int d = -1; d <= 1; d++)
            {
                float pulse = 0.45f + 0.55f * MathF.Sin(frame.AnimationPhase * 3.8f - d * 0.85f);
                _dotPaint.Color = musicAccent.WithAlpha((byte)((105 + 135 * pulse) * alphaFactor));
                canvas.DrawCircle(lyricsBox.MidX + d * (11f * lyricScale), lyricsBox.MidY + 1f, (2.4f + pulse * 0.85f) * lyricScale, _dotPaint);
            }
        }
        else
        {
            float curFade = 0.65f + 0.35f * ease;
            float halfWrap = _lyricActiveFont.Size * 0.58f;
            float line1Y = isTwoLine ? (lyricsBox.MidY - halfWrap + 3.5f * lyricScale + slideY) : (lyricsBox.MidY + _lyricActiveFont.Size * 0.34f + slideY);
            float line2Y = lyricsBox.MidY + halfWrap + 3.5f * lyricScale + slideY;

            // Visible, soothing dual-layer halo behind the active lyric line(s)
            if (!isLight)
            {
                byte glowR = (byte)((musicAccent.Red + 255 * 2) / 3);
                byte glowG = (byte)((musicAccent.Green + 255 * 2) / 3);
                byte glowB = (byte)((musicAccent.Blue + 255 * 2) / 3);

                _lyricGlowPaint.Color = new SKColor(glowR, glowG, glowB, (byte)(150f * curFade * alphaFactor));
                _lyricGlowPaint.MaskFilter = _lyricGlowMask;
                DrawTextWithFallback(canvas, curLine1, lyricsBox.MidX, line1Y, SKTextAlign.Center, _lyricActiveFont, _lyricGlowPaint);
                if (isTwoLine) DrawTextWithFallback(canvas, curLine2, lyricsBox.MidX, line2Y, SKTextAlign.Center, _lyricActiveFont, _lyricGlowPaint);

                _lyricGlowPaint.Color = new SKColor(255, 255, 255, (byte)(165f * curFade * alphaFactor));
                _lyricGlowPaint.MaskFilter = _lyricTightGlowMask;
                DrawTextWithFallback(canvas, curLine1, lyricsBox.MidX, line1Y, SKTextAlign.Center, _lyricActiveFont, _lyricGlowPaint);
                if (isTwoLine) DrawTextWithFallback(canvas, curLine2, lyricsBox.MidX, line2Y, SKTextAlign.Center, _lyricActiveFont, _lyricGlowPaint);

                _lyricGlowPaint.MaskFilter = null;
            }

            // Crisp pure-white foreground active lyric line(s)
            _textPaint.Color = (isLight ? frame.TextColor : SKColors.White).WithAlpha((byte)(a * curFade));
            DrawTextWithFallback(canvas, curLine1, lyricsBox.MidX, line1Y, SKTextAlign.Center, _lyricActiveFont, _textPaint);
            if (isTwoLine) DrawTextWithFallback(canvas, curLine2, lyricsBox.MidX, line2Y, SKTextAlign.Center, _lyricActiveFont, _textPaint);
        }
        _lyricActiveFont.Size = savedActiveSize;

        if (showSideLines && !string.IsNullOrEmpty(nextLine))
        {
            _lyricSubFont.Size = targetSubSize;
            float nextW = MeasureTextWithFallback(nextLine, _lyricSubFont);
            if (nextW > maxLineW && nextW > 1f)
            {
                _lyricSubFont.Size = MathF.Max(minSubSize, targetSubSize * (maxLineW / nextW));
            }
            byte nextA = (byte)((96f + 42f * ease) * alphaFactor);
            float nextY = lyricsBox.MidY + sideOffset + (4.5f * lyricScale) + slideY * 0.72f;
            _textPaint.Color = frame.TextColor.WithAlpha(nextA);
            DrawTextWithFallback(canvas, FitTextWithEllipsis(nextLine, _lyricSubFont, maxLineW), lyricsBox.MidX, nextY, SKTextAlign.Center, _lyricSubFont, _textPaint);
            _lyricSubFont.Size = savedSubSize;
        }

        canvas.Restore();
    }

    private void DrawNotchPixelProgressBar(
        SKCanvas canvas,
        SKRect trackRect,
        float progressY,
        float ratio,
        ProgressBarStyle style,
        NotchThemePreset theme,
        bool isPlaying,
        float phase,
        SKColor accent,
        SKColor textColor,
        float alphaFactor,
        bool showThumb,
        string? hoverTimeLabel = null)
    {
        float clampedRatio = Math.Clamp(ratio, 0f, 1f);
        float fillRight = trackRect.Left + trackRect.Width * clampedRatio;

        // Soft theme signature tracks (Rosé hearts / Lavender sparkles) when Wave is active
        if (style == ProgressBarStyle.Wave && theme == NotchThemePreset.Rose)
        {
            DrawHeartProgressBar(canvas, trackRect, progressY, fillRight, accent, textColor, alphaFactor);
            DrawPlayheadPill(canvas, trackRect, fillRight, progressY, textColor, alphaFactor, showThumb, hoverTimeLabel);
            return;
        }

        if (style == ProgressBarStyle.Wave && theme == NotchThemePreset.Lavender)
        {
            DrawSparkleProgressBar(canvas, trackRect, progressY, fillRight, accent, textColor, alphaFactor);
            DrawPlayheadPill(canvas, trackRect, fillRight, progressY, textColor, alphaFactor, showThumb, hoverTimeLabel);
            return;
        }

        if (style == ProgressBarStyle.SongShape)
        {
            int count = Math.Max(12, (int)(trackRect.Width / 5f));
            float step = trackRect.Width / count;
            for (int i = 0; i < count; i++)
            {
                float x = trackRect.Left + i * step + step * 0.2f;
                float barW = MathF.Max(2f, step * 0.55f);
                float h = 3f + 7f * MathF.Abs(MathF.Sin(i * 0.72f + 0.4f) * MathF.Cos(i * 0.31f));
                bool played = x <= fillRight;
                _dotPaint.Color = played
                    ? accent.WithAlpha((byte)(240 * alphaFactor))
                    : textColor.WithAlpha((byte)(48 * alphaFactor));
                canvas.DrawRoundRect(new SKRect(x, progressY - h / 2f, x + barW, progressY + h / 2f), 1f, 1f, _dotPaint);
            }

            DrawPlayheadPill(canvas, trackRect, fillRight, progressY, textColor, alphaFactor, showThumb, hoverTimeLabel);
            return;
        }

        // Unplayed base track
        _chipBgPaint.Color = textColor.WithAlpha((byte)(45 * alphaFactor));
        canvas.DrawRoundRect(new SKRect(fillRight, trackRect.Top, trackRect.Right, trackRect.Bottom), 1.5f, 1.5f, _chipBgPaint);

        if (fillRight > trackRect.Left + 0.5f)
        {
            switch (style)
            {
                case ProgressBarStyle.Wave:
                {
                    // Rich smooth squiggle matching NotchPixel's wave scrubber (gentler wave when paused, animated when playing)
                    float amp = isPlaying ? 3.8f : 1.6f;
                    const float wavelength = 15.5f;
                    float freq = (2f * MathF.PI) / wavelength;
                    float speed = isPlaying ? phase * 5.0f : 0f;
                    float waveEnd = MathF.Max(trackRect.Left, fillRight - 2f);

                    _wavePath.Reset();
                    _wavePath.MoveTo(trackRect.Left, progressY + MathF.Sin(trackRect.Left * freq - speed) * amp);
                    for (float x = trackRect.Left + 1.5f; x <= waveEnd; x += 1.5f)
                    {
                        _wavePath.LineTo(x, progressY + MathF.Sin(x * freq - speed) * amp);
                    }
                    _wavePath.LineTo(waveEnd, progressY + MathF.Sin(waveEnd * freq - speed) * amp);

                    _strokePaint.Color = accent.WithAlpha((byte)(250 * alphaFactor));
                    _strokePaint.StrokeWidth = 2.6f;
                    canvas.DrawPath(_wavePath, _strokePaint);
                    break;
                }

                case ProgressBarStyle.Pixels:
                {
                    float step = 5f;
                    for (float x = trackRect.Left; x < fillRight - 1f; x += step)
                    {
                        float shimmer = isPlaying ? 0.65f + 0.35f * MathF.Sin(phase * 8f + x * 0.25f) : 0.85f;
                        byte pAlpha = (byte)(240 * shimmer * alphaFactor);
                        _dotPaint.Color = accent.WithAlpha(pAlpha);
                        canvas.DrawRoundRect(new SKRect(x, progressY - 2f, MathF.Min(fillRight, x + 3.2f), progressY + 2f), 0.8f, 0.8f, _dotPaint);
                    }
                    break;
                }

                case ProgressBarStyle.Comet:
                {
                    var glowRect = new SKRect(MathF.Max(trackRect.Left, fillRight - 22f), progressY - 3f, fillRight, progressY + 3f);
                    _dotPaint.Color = accent.WithAlpha((byte)(70 * alphaFactor));
                    canvas.DrawRoundRect(glowRect, 3f, 3f, _dotPaint);

                    _dotPaint.Color = accent.WithAlpha((byte)(245 * alphaFactor));
                    canvas.DrawRoundRect(new SKRect(trackRect.Left, trackRect.Top, fillRight, trackRect.Bottom), 1.5f, 1.5f, _dotPaint);

                    if (isPlaying)
                    {
                        float sparkX = fillRight - 5f - ((phase * 24f) % 12f);
                        if (sparkX > trackRect.Left)
                        {
                            _dotPaint.Color = textColor.WithAlpha((byte)(180 * alphaFactor));
                            canvas.DrawCircle(sparkX, progressY - 3.2f, 1.1f, _dotPaint);
                        }
                    }
                    break;
                }

                case ProgressBarStyle.Simple:
                default:
                    _dotPaint.Color = accent.WithAlpha((byte)(240 * alphaFactor));
                    canvas.DrawRoundRect(new SKRect(trackRect.Left, trackRect.Top, fillRight, trackRect.Bottom), 1.5f, 1.5f, _dotPaint);
                    break;
            }
        }

        DrawPlayheadPill(canvas, trackRect, fillRight, progressY, textColor, alphaFactor, showThumb, hoverTimeLabel);
    }

    private void DrawPlayheadPill(SKCanvas canvas, SKRect trackRect, float x, float midY, SKColor textColor, float alphaFactor, bool enlarged, string? hoverTimeLabel)
    {
        float w = enlarged ? 3.6f : 2.6f;
        float h = enlarged ? 15f : 13f;
        _dotPaint.Color = textColor.WithAlpha((byte)(250 * alphaFactor));
        canvas.DrawRoundRect(new SKRect(x - w / 2f, midY - h / 2f, x + w / 2f, midY + h / 2f), w / 2f, w / 2f, _dotPaint);

        if (enlarged && !string.IsNullOrEmpty(hoverTimeLabel))
        {
            float textW = _musicSmallFont.MeasureText(hoverTimeLabel);
            float pillW = MathF.Max(34f, textW + 14f);
            float pillH = 18f;
            float cx = Math.Clamp(x, trackRect.Left + pillW / 2f, trackRect.Right - pillW / 2f);
            var badge = new SKRect(cx - pillW / 2f, midY - h / 2f - pillH - 5f, cx + pillW / 2f, midY - h / 2f - 5f);

            _chipBgPaint.Color = new SKColor(255, 255, 255, (byte)(242 * alphaFactor));
            canvas.DrawRoundRect(badge, 6f, 6f, _chipBgPaint);

            _textPaint.Color = new SKColor(17, 19, 24, (byte)(255 * alphaFactor));
            canvas.DrawText(hoverTimeLabel, badge.MidX, badge.MidY + 3.6f, SKTextAlign.Center, _musicSmallFont, _textPaint);
        }
    }

    private void DrawHeartProgressBar(SKCanvas canvas, SKRect trackRect, float midY, float fillRight, SKColor accent, SKColor textColor, float alphaFactor)
    {
        float step = 11f;
        for (float x = trackRect.Left + 4f; x <= trackRect.Right - 4f; x += step)
        {
            bool filled = x <= fillRight;
            _iconPath.Reset();
            float s = 3.2f;
            _iconPath.MoveTo(x, midY + s * 0.9f);
            _iconPath.CubicTo(x - s * 1.4f, midY, x - s * 1.1f, midY - s, x, midY - s * 0.35f);
            _iconPath.CubicTo(x + s * 1.1f, midY - s, x + s * 1.4f, midY, x, midY + s * 0.9f);

            if (filled)
            {
                _iconPaint.Color = accent.WithAlpha((byte)(245 * alphaFactor));
                canvas.DrawPath(_iconPath, _iconPaint);
            }
            else
            {
                _strokePaint.Color = textColor.WithAlpha((byte)(80 * alphaFactor));
                _strokePaint.StrokeWidth = 1f;
                canvas.DrawPath(_iconPath, _strokePaint);
            }
        }
    }

    private void DrawSparkleProgressBar(SKCanvas canvas, SKRect trackRect, float midY, float fillRight, SKColor accent, SKColor textColor, float alphaFactor)
    {
        float step = 11f;
        for (float x = trackRect.Left + 4f; x <= trackRect.Right - 4f; x += step)
        {
            bool filled = x <= fillRight;
            float r = filled ? 3.5f : 2.6f;
            _iconPath.Reset();
            _iconPath.MoveTo(x, midY - r);
            _iconPath.QuadTo(x, midY, x + r, midY);
            _iconPath.QuadTo(x, midY, x, midY + r);
            _iconPath.QuadTo(x, midY, x - r, midY);
            _iconPath.QuadTo(x, midY, x, midY - r);

            _iconPaint.Color = filled
                ? accent.WithAlpha((byte)(245 * alphaFactor))
                : textColor.WithAlpha((byte)(65 * alphaFactor));
            canvas.DrawPath(_iconPath, _iconPaint);
        }
    }

    private void DrawAnimatedAlbumArt(
        SKCanvas canvas,
        SKRect artRect,
        float radius,
        SKImage? art,
        SKColor accent,
        float alphaFactor)
    {
        if (art is not null && art.Handle == 0)
        {
            art = null;
        }

        if (!ReferenceEquals(_currentCoverSource, art))
        {
            if (_currentCoverSource is { Handle: not 0 } prevSrc && art is not null)
            {
                _prevCoverSnapshot?.Dispose();
                _prevCoverSnapshot = SnapshotCoverForTransition(prevSrc);
                _coverTransitionStartTicks = Stopwatch.GetTimestamp();
            }
            else if (art is null)
            {
                _prevCoverSnapshot?.Dispose();
                _prevCoverSnapshot = null;
            }
            _currentCoverSource = art;
        }

        if (_prevCoverSnapshot is { Handle: not 0 } && art is not null)
        {
            float elapsed = (float)((Stopwatch.GetTimestamp() - _coverTransitionStartTicks) / (double)Stopwatch.Frequency);
            float rawT = Math.Clamp(elapsed / 0.28f, 0f, 1f);
            if (rawT < 1f)
            {
                float ease = 1f - MathF.Pow(1f - rawT, 3f);
                _clipPath.Reset();
                _clipPath.AddRoundRect(artRect, radius, radius);

                canvas.Save();
                canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

                // Outgoing cover fades out gently
                _imagePaint.Color = new SKColor(255, 255, 255, (byte)(255 * alphaFactor * (1f - ease)));
                canvas.DrawImage(_prevCoverSnapshot, artRect, LinearSampling, _imagePaint);

                // Incoming cover settles in from 0.94x -> 1.00x scale
                float scaleIn = 0.94f + 0.06f * ease;
                canvas.Save();
                canvas.Translate(artRect.MidX, artRect.MidY);
                canvas.Scale(scaleIn, scaleIn);
                canvas.Translate(-artRect.MidX, -artRect.MidY);
                _imagePaint.Color = new SKColor(255, 255, 255, (byte)(255 * alphaFactor * ease));
                canvas.DrawImage(art, artRect, LinearSampling, _imagePaint);
                canvas.Restore();

                canvas.Restore();
                _imagePaint.Color = SKColors.White;

                _borderPaint.Color = new SKColor(255, 255, 255, (byte)(36 * alphaFactor));
                canvas.DrawRoundRect(artRect, radius, radius, _borderPaint);
                return;
            }

            _prevCoverSnapshot.Dispose();
            _prevCoverSnapshot = null;
        }

        DrawArtworkOrPlaceholder(canvas, artRect, radius, art, accent, alphaFactor);
    }

    private static SKImage? SnapshotCoverForTransition(SKImage source)
    {
        if (source is null || source.Handle == 0 || source.Width <= 0 || source.Height <= 0)
        {
            return null;
        }
        try
        {
            var info = new SKImageInfo(96, 96, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var surface = SKSurface.Create(info);
            if (surface is null) return null;
            surface.Canvas.Clear(SKColors.Transparent);
            surface.Canvas.DrawImage(source, new SKRect(0, 0, 96, 96), LinearSampling);
            return surface.Snapshot();
        }
        catch
        {
            return null;
        }
    }

    private void DrawArtworkOrPlaceholder(
        SKCanvas canvas,
        SKRect artRect,
        float radius,
        SKImage? art,
        SKColor accent,
        float alphaFactor)
    {
        _clipPath.Reset();
        _clipPath.AddRoundRect(artRect, radius, radius);

        canvas.Save();
        canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

        if (art is { Handle: not 0 })
        {
            _imagePaint.Color = new SKColor(255, 255, 255, (byte)(255 * alphaFactor));
            canvas.DrawImage(art, artRect, LinearSampling, _imagePaint);
        }
        else
        {
            _chipBgPaint.Color = accent.WithAlpha((byte)(55 * alphaFactor));
            canvas.DrawRect(artRect, _chipBgPaint);

            _iconPaint.Color = accent.WithAlpha((byte)(230 * alphaFactor));
            float cx = artRect.MidX;
            float cy = artRect.MidY;
            canvas.DrawCircle(cx - 3f, cy + 4f, 3.2f, _iconPaint);
            canvas.DrawRect(cx - 0.8f, cy - 6f, 2f, 10f, _iconPaint);
            canvas.DrawRect(cx - 0.8f, cy - 6f, 6.5f, 2.2f, _iconPaint);
        }

        canvas.Restore();

        _borderPaint.Color = new SKColor(255, 255, 255, (byte)(36 * alphaFactor));
        canvas.DrawRoundRect(artRect, radius, radius, _borderPaint);
    }

    private void DrawMiniVisualizer(
        SKCanvas canvas,
        float rightX,
        float midY,
        bool isPlaying,
        VisualizerStyle style,
        float phase,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        _iconPaint.Color = isPlaying
            ? accent.WithAlpha((byte)(240 * alphaFactor))
            : textColor.WithAlpha((byte)(120 * alphaFactor));

        if (style == VisualizerStyle.Pixels)
        {
            const int cols = 5;
            const int rows = 4;
            float dotSize = 2.4f;
            float gap = 1.6f;
            float totalW = cols * dotSize + (cols - 1) * gap;
            float startX = rightX - totalW;

            for (int c = 0; c < cols; c++)
            {
                float level = isPlaying
                    ? 0.45f + 0.55f * MathF.Sin(phase * 7.2f + c * 1.35f)
                    : (c % 2 == 0 ? 0.35f : 0.6f);
                int litRows = Math.Clamp((int)MathF.Round(level * rows), 1, rows);

                for (int r = 0; r < rows; r++)
                {
                    bool lit = (rows - 1 - r) < litRows;
                    if (!lit) continue;

                    float dx = startX + c * (dotSize + gap);
                    float dy = midY - ((rows * dotSize + (rows - 1) * gap) / 2f) + r * (dotSize + gap);
                    canvas.DrawRect(new SKRect(dx, dy, dx + dotSize, dy + dotSize), _iconPaint);
                }
            }
            return;
        }

        float barW = 2.4f;
        float barGap = 2.2f;
        for (int i = 0; i < 5; i++)
        {
            float h = isPlaying
                ? 4.5f + 9.5f * (0.5f + 0.5f * MathF.Sin(phase * 7.4f + i * 1.25f))
                : (i == 2 ? 6.5f : 4f);
            float bx = rightX - (5 - i) * barW - (4 - i) * barGap;
            DrawEqBar(canvas, bx, midY, barW, h);
        }
    }

    private void DrawEqBar(SKCanvas canvas, float x, float midY, float w, float h)
    {
        var r = new SKRect(x, midY - h / 2f, x + w, midY + h / 2f);
        canvas.DrawRoundRect(r, 1.2f, 1.2f, _iconPaint);
    }

    private void DrawSkipButton(
        SKCanvas canvas,
        SKRect bounds,
        bool isNext,
        bool enabled,
        bool hovered,
        bool pressed,
        SKColor textColor,
        float alphaFactor)
    {
        if (hovered || pressed)
        {
            _chipBgPaint.Color = textColor.WithAlpha((byte)((pressed ? 42 : 24) * alphaFactor));
            canvas.DrawCircle(bounds.MidX, bounds.MidY, bounds.Width / 2f, _chipBgPaint);
        }

        byte iconAlpha = (byte)((enabled ? 225 : 85) * alphaFactor);
        _iconPaint.Color = textColor.WithAlpha(iconAlpha);

        float cx = bounds.MidX;
        float cy = bounds.MidY;
        float dir = isNext ? 1f : -1f;
        float scale = bounds.Width / 34f;

        // Bold double chevrons << / >> matching NotchPixel
        for (int pair = 0; pair < 2; pair++)
        {
            float tipX = pair == 0 ? cx + dir * 7.2f * scale : cx - dir * 0.2f * scale;
            float backX = tipX - dir * 6.8f * scale;
            _iconPath.Reset();
            _iconPath.MoveTo(tipX, cy);
            _iconPath.LineTo(backX, cy - 5.4f * scale);
            _iconPath.LineTo(backX, cy + 5.4f * scale);
            _iconPath.Close();
            canvas.DrawPath(_iconPath, _iconPaint);
        }
    }

    private void DrawMinimalPlayPauseButton(
        SKCanvas canvas,
        SKRect bounds,
        bool isPlaying,
        bool enabled,
        bool hovered,
        bool pressed,
        SKColor textColor,
        float alphaFactor)
    {
        if (hovered || pressed)
        {
            _chipBgPaint.Color = textColor.WithAlpha((byte)((pressed ? 46 : 26) * alphaFactor));
            canvas.DrawCircle(bounds.MidX, bounds.MidY, bounds.Width / 2f, _chipBgPaint);
        }

        byte glyphAlpha = (byte)((enabled ? 255 : 100) * alphaFactor);
        _iconPaint.Color = textColor.WithAlpha(glyphAlpha);

        float cx = bounds.MidX;
        float cy = bounds.MidY;
        float scale = bounds.Width / 36f;

        if (isPlaying)
        {
            canvas.DrawRoundRect(new SKRect(cx - 7.0f * scale, cy - 10.5f * scale, cx - 2.2f * scale, cy + 10.5f * scale), 1.6f * scale, 1.6f * scale, _iconPaint);
            canvas.DrawRoundRect(new SKRect(cx + 2.2f * scale, cy - 10.5f * scale, cx + 7.0f * scale, cy + 10.5f * scale), 1.6f * scale, 1.6f * scale, _iconPaint);
        }
        else
        {
            _iconPath.Reset();
            _iconPath.MoveTo(cx + 9.2f * scale, cy);
            _iconPath.LineTo(cx - 5.8f * scale, cy - 10.5f * scale);
            _iconPath.LineTo(cx - 5.8f * scale, cy + 10.5f * scale);
            _iconPath.Close();
            canvas.DrawPath(_iconPath, _iconPaint);
        }
    }

    private string FitTextWithEllipsis(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8f)
        {
            return string.Empty;
        }

        if (!ContainsNonAscii(text))
        {
            if (font.MeasureText(text) <= maxWidth)
                return text;

            const string asciiEllipsis = "...";
            int lo = 0;
            int hi = text.Length;
            while (lo < hi)
            {
                int mid = (lo + hi + 1) / 2;
                if (font.MeasureText(text[..mid] + asciiEllipsis) <= maxWidth)
                    lo = mid;
                else
                    hi = mid - 1;
            }
            return lo <= 0 ? asciiEllipsis : text[..lo] + asciiEllipsis;
        }

        if (MeasureTextWithFallback(text, font) <= maxWidth)
            return text;

        const string ellipsis = "...";
        float ellipsisW = font.MeasureText(ellipsis);
        if (ellipsisW > maxWidth) return ellipsis;

        int fitEnd = 0;
        float usedW = 0f;
        TextElementEnumerator enumerator = StringInfo.GetTextElementEnumerator(text);
        while (enumerator.MoveNext())
        {
            string element = enumerator.GetTextElement();
            SKFont elFont = ResolveFallbackFont(element, font, out string normalized);
            float elW = string.IsNullOrEmpty(normalized) ? 0f : elFont.MeasureText(normalized);
            if (usedW + elW + ellipsisW > maxWidth)
                break;
            usedW += elW;
            fitEnd = enumerator.ElementIndex + element.Length;
        }

        return fitEnd <= 0 ? ellipsis : text[..fitEnd] + ellipsis;
    }

    private static string FormatTime(TimeSpan time)
    {
        if (time < TimeSpan.Zero)
        {
            time = TimeSpan.Zero;
        }

        return time.TotalHours >= 1
            ? $"{(int)time.TotalHours}:{time.Minutes:00}:{time.Seconds:00}"
            : $"{(int)time.TotalMinutes}:{time.Seconds:00}";
    }

    private static SKBitmap CreateBitmap(int width, int height) =>
        new(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Premul));

    public void Dispose()
    {
        ClearOpticalBackdrop();
        _opticalBackdrop.Dispose();
        _cachedGameStripShell?.Dispose();
        _cachedGameStripShell = null;
        _cachedAlbumArtBackdrop?.Dispose();
        _cachedAlbumArtBackdrop = null;
        _lastAlbumArtSource = null;
        _prevCoverSnapshot?.Dispose();
        _prevCoverSnapshot = null;
        _currentCoverSource = null;
        _wavePath.Dispose();
        _petalPath.Dispose();
        _glintPath.Dispose();
        _ringGlyphPath.Dispose();
        _badgeOuterPath.Dispose();
        _badgeCutPath.Dispose();
        _iconPath.Dispose();
        _clipPath.Dispose();
        _borderPath.Dispose();
        _pillPath.Dispose();
        _iconPaint.Dispose();
        _imagePaint.Dispose();
        _chipBorderPaint.Dispose();
        _gameSparkLinePath.Dispose();
        _gameSparkAreaPath.Dispose();
        _gameSparkPaint.Dispose();
        _gameRingPaint.Dispose();
        _chipBgPaint.Dispose();
        _gameNumbersShadow.Dispose();
        _glassTextShadow.Dispose();
        _transitionLayerPaint.Dispose();
        _textPaint.Dispose();
        _recFillPaint.Dispose();
        _recStrokePaint.Dispose();
        _recDotPaint.Dispose();
        _recTextPaint.Dispose();
        _recFont.Dispose();
        _dotPaint.Dispose();
        _strokePaint.Dispose();
        _borderPaint.Dispose();
        _shaderPaint.Dispose();
        _fillPaint.Dispose();
        _lyricActiveFont.Dispose();
        _lyricSubFont.Dispose();
        _lyricSemiBoldTypeface?.Dispose();
        _lyricRegularTypeface?.Dispose();
        _lyricGlowMask.Dispose();
        _lyricTightGlowMask.Dispose();
        _lyricGlowPaint.Dispose();
        _musicTitleFont.Dispose();
        _musicArtistFont.Dispose();
        _musicSmallFont.Dispose();
        _gameLabelFont?.Dispose();
        _gameValueFont?.Dispose();
        _gameSubFont?.Dispose();
        _bigClockFont.Dispose();
        _smallMediumFont.Dispose();
        _widgetTitleFont.Dispose();
        _widgetSubFont.Dispose();
        _notifBodyFont.Dispose();
        _smallFont.Dispose();
        _subFont.Dispose();
        _headerFont.Dispose();
        _compactFont.Dispose();
        foreach (SKFont fallbackFont in _fallbackFontCache.Values) fallbackFont.Dispose();
        _fallbackFontCache.Clear();
        foreach (SKTypeface? fallbackTf in _fallbackTypefaceCache.Values) fallbackTf?.Dispose();
        _fallbackTypefaceCache.Clear();
        _emojiTypeface?.Dispose();
        _regularTypeface.Dispose();
        _mediumTypeface.Dispose();
        _semiBoldTypeface.Dispose();
        _boldTypeface.Dispose();
        _bitmap.Dispose();
        _glassHost.Dispose();
        _swapChain.Dispose();
        _d3dContext.Dispose();
        _d3dDevice.Dispose();
    }
}

public readonly record struct NotchRenderFrame(
    IslandMode Mode,
    NotchThemePreset ThemePreset,
    NotchTab ActiveTab,
    RestingFace RestingFace,
    bool Use24HourClock,
    bool HiddenUntilHover,
    float HandleProgress,
    bool ShowSongTitleInClosedPill,
    VisualizerStyle VisualizerStyle,
    ProgressBarStyle ProgressBarStyle,
    bool AmbientAlbumArt,
    bool EnableSyncedLyrics,
    bool ShowLyrics,
    string FontFamily,
    int GlassBlurRadius,
    bool UseLiveGlass,
    bool IsGameStripActive,
    GameStripBackground GameStripBackground,
    bool GameStripShowFps,
    bool GameStripShowGpu,
    bool GameStripShowUsageBars,
    bool GameStripShowNetwork,
    bool GameStripShowClock,
    float FilletRadius,
    float Width,
    float Height,
    float CornerRadius,
    float TopMargin,
    float DpiScale,
    float ExpandProgress,
    float MusicScale,
    float AnimationPhase,
    SKColor BackgroundColor,
    SKColor BorderColor,
    SKColor AccentColor,
    SKColor TextColor,
    MediaState Media,
    SystemStatus Status,
    LyricsSnapshot Lyrics,
    QuickControlsState Controls,
    NotificationFeedState Notifications,
    HudPopupState HudPopup,
    string MonitorLabel,
    NotchPlacement Placement,
    NotchControlId HoveredControl,
    NotchControlId PressedControl,
    float? ScrubPreviewRatio,
    int NotificationScrollOffset = 0,
    uint HoveredNotificationId = 0,
    Guid HoveredReminderId = default,
    string? CopiedOtpCode = null,
    bool UnreadBadgeCleared = false,
    ClipboardState ClipboardState = null!,
    FileShelfState Shelf = null!,
    CallsPrivacyState Calls = null!,
    AgentsState Agents = null!,
    LauncherState Launcher = null!,
    FocusTimerState FocusTimer = null!,
    IReadOnlyList<WebBookmarkConfig>? WebBookmarks = null,
    bool EnableWebModule = true,
    bool EnableAgentsModule = true,
    bool EnableShelfModule = true,
    bool EnableClipboardModule = true,
    bool EnableWidgetsModule = true,
    bool EnableControlsModule = true,
    bool EnableLauncherModule = true,
    bool EnableCallsModule = true,
    bool EnableDeckModule = true,
    bool EnablePrivacySensorDot = true,
    string WorldClockCity = "",
    int WorldClockOffsetHours = 0,
    Guid HoveredItemId = default,
    string? CopiedClipTitle = null,
    int HoveredIndex = -1,
    IReadOnlyDictionary<string, SKImage>? WebIcons = null,
    PcDeckState PcDeck = null!,
    IReadOnlyList<WidgetKind>? WidgetSlots = null,
    string WorldClockTimeZoneId = "",
    AgentRunStatus? AgentStatusFilter = null,
    int AgentScrollOffset = 0,
    bool CopiedAgentHook = false,
    IReadOnlySet<string>? OpenWebHosts = null,
    string LyricsFontFamily = "",
    NotchTab PreviousTab = NotchTab.Music,
    float TabTransitionProgress = 1f,
    bool IsCollapsing = false,
    bool IsHoveringRecordStop = false,
    float RecordPulsePhase = 0f,
    IReadOnlyList<CompletingReminder>? CompletingReminders = null)
{
    public bool IsAlertBannerActive =>
        ExpandProgress < 0.25f &&
        (Notifications.DueReminderBanner is not null || Notifications.ActiveBanner is not null);
}