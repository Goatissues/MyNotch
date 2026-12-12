using MyNotch.Models;
using SkiaSharp;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DirectComposition;
using Vortice.DXGI;
using static Vortice.Direct3D11.D3D11;
using static Vortice.DirectComposition.DComp;

namespace MyNotch.Rendering;

public enum NotchControlId
{
    None,
    Previous,
    PlayPause,
    Next,
    Progress
}

public readonly record struct NotchHitLayout(
    bool IsInteractive,
    SKRect PreviousButton,
    SKRect PlayPauseButton,
    SKRect NextButton,
    SKRect ProgressTrack,
    SKRect ProgressHitBox);

/// <summary>
/// Renders the notch/island surface via SkiaSharp into a Direct3D 11 / DirectComposition flip-model swap chain.
/// Reuses drawing resources and copies a CPU-rasterized bitmap into a DirectComposition swap chain.
/// </summary>
public sealed class NotchRenderer : IDisposable
{
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;
    private readonly IDXGISwapChain1 _swapChain;
    private readonly IDCompositionDevice _dcompDevice;
    private readonly IDCompositionTarget _dcompTarget;
    private readonly IDCompositionVisual _dcompVisual;

    private readonly SKTypeface _semiBoldTypeface;
    private readonly SKTypeface _regularTypeface;
    private readonly SKFont _compactFont;
    private readonly SKFont _headerFont;
    private readonly SKFont _subFont;
    private readonly SKFont _smallFont;

    private readonly SKPaint _shadowPaint1;
    private readonly SKPaint _shadowPaint2;
    private readonly SKPaint _shadowPaint3;
    private readonly SKPaint _fillPaint;
    private readonly SKPaint _borderPaint;
    private readonly SKPaint _dotPaint;
    private readonly SKPaint _textPaint;
    private readonly SKPaint _chipBgPaint;
    private readonly SKPaint _chipBorderPaint;
    private readonly SKPaint _imagePaint;
    private readonly SKPaint _iconPaint;
    private readonly SKPath _pillPath = new();
    private readonly SKPath _clipPath = new();
    private readonly SKPath _iconPath = new();
    private readonly SKRoundRect _pillRoundRect = new();
    private readonly SKPoint[] _radiiBuffer = new SKPoint[4];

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

        _dcompDevice = DCompositionCreateDevice<IDCompositionDevice>(dxgiDevice);
        _dcompDevice.CreateTargetForHwnd(hwnd, true, out _dcompTarget!).CheckError();
        _dcompVisual = _dcompDevice.CreateVisual();
        _dcompVisual.SetContent(_swapChain);
        _dcompTarget.SetRoot(_dcompVisual);
        _dcompDevice.Commit();

        _semiBoldTypeface = SKTypeface.FromFamilyName(
            "Segoe UI",
            new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _regularTypeface = SKTypeface.FromFamilyName("Segoe UI", SKFontStyle.Normal);

        _compactFont = new SKFont(_semiBoldTypeface, 12f);
        _headerFont = new SKFont(_semiBoldTypeface, 14f);
        _subFont = new SKFont(_regularTypeface, 12f);
        _smallFont = new SKFont(_regularTypeface, 10.5f);

        _shadowPaint1 = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(0, 0, 0, 18) };
        _shadowPaint2 = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(0, 0, 0, 28) };
        _shadowPaint3 = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill, Color = new SKColor(0, 0, 0, 40) };
        _fillPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _borderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        _dotPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _textPaint = new SKPaint { IsAntialias = true };
        _chipBgPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };
        _chipBorderPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
        _imagePaint = new SKPaint { IsAntialias = true };
        _iconPaint = new SKPaint { IsAntialias = true, Style = SKPaintStyle.Fill };

        _bitmap = CreateBitmap(_pixelWidth, _pixelHeight);
    }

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

        _d3dContext.ClearState();
        _swapChain.ResizeBuffers(2, (uint)_pixelWidth, (uint)_pixelHeight, Format.B8G8R8A8_UNorm, SwapChainFlags.None);
        _bitmap.Dispose();
        _bitmap = CreateBitmap(_pixelWidth, _pixelHeight);
    }

    public NotchHitLayout Render(NotchRenderFrame frame)
    {
        using var canvas = new SKCanvas(_bitmap);
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Scale(frame.DpiScale, frame.DpiScale);

        float logicalCanvasW = _pixelWidth / frame.DpiScale;
        float left = (logicalCanvasW - frame.Width) / 2f;
        float top = frame.TopMargin;
        var rect = new SKRect(left, top, left + frame.Width, top + frame.Height);

        BuildPillPath(rect, frame.Mode, frame.CornerRadius);
        _fillPaint.Color = frame.BackgroundColor;
        canvas.DrawPath(_pillPath, _fillPaint);

        DrawInnerShadow(canvas, rect, frame.Mode, frame.CornerRadius);

        _borderPaint.Color = frame.BorderColor;
        canvas.DrawPath(_pillPath, _borderPaint);

        // Clip interior content to pill shape during expand/collapse transitions
        canvas.Save();
        canvas.ClipPath(_pillPath, SKClipOperation.Intersect, antialias: true);
        NotchHitLayout hitLayout = DrawContent(canvas, rect, frame);
        canvas.Restore();

        canvas.Restore();
        canvas.Flush();

        using var backBuffer = _swapChain.GetBuffer<ID3D11Texture2D>(0);
        _d3dContext.UpdateSubresource(backBuffer, 0, null, _bitmap.GetPixels(), (uint)_bitmap.RowBytes, 0);
        _swapChain.Present(0, PresentFlags.None);

        return hitLayout;
    }

    private void DrawInnerShadow(SKCanvas canvas, SKRect rect, IslandMode mode, float radius)
    {
        DrawShadowLayer(canvas, rect, mode, radius, inset: 0f, strokeWidth: 5f, _shadowPaint1);
        DrawShadowLayer(canvas, rect, mode, radius, inset: 1.5f, strokeWidth: 4f, _shadowPaint2);
        DrawShadowLayer(canvas, rect, mode, radius, inset: 3f, strokeWidth: 3f, _shadowPaint3);
    }

    private void DrawShadowLayer(
        SKCanvas canvas,
        SKRect rect,
        IslandMode mode,
        float radius,
        float inset,
        float strokeWidth,
        SKPaint paint)
    {
        var shadowRect = new SKRect(rect.Left + inset, rect.Top + inset, rect.Right - inset, rect.Bottom - inset);
        BuildPillPath(shadowRect, mode, MathF.Max(0f, radius - inset));
        paint.Style = SKPaintStyle.Stroke;
        paint.StrokeWidth = strokeWidth;
        canvas.DrawPath(_pillPath, paint);
        paint.Style = SKPaintStyle.Fill;
    }

    private void BuildPillPath(SKRect rect, IslandMode mode, float radius)
    {
        float clampedR = Math.Clamp(radius, 0f, MathF.Min(rect.Width, rect.Height) / 2f);
        float topR = mode == IslandMode.Notch ? 0f : clampedR;

        _radiiBuffer[0] = new SKPoint(topR, topR);
        _radiiBuffer[1] = new SKPoint(topR, topR);
        _radiiBuffer[2] = new SKPoint(clampedR, clampedR);
        _radiiBuffer[3] = new SKPoint(clampedR, clampedR);

        _pillRoundRect.SetRectRadii(rect, _radiiBuffer);
        _pillPath.Reset();
        _pillPath.AddRoundRect(_pillRoundRect);
    }

    private NotchHitLayout DrawContent(SKCanvas canvas, SKRect rect, NotchRenderFrame frame)
    {
        float p = frame.ExpandProgress;
        MediaState media = frame.Media;

        if (p < 0.52f)
        {
            float compactAlpha = 1f - Math.Clamp((p - 0.10f) / 0.36f, 0f, 1f);
            DrawCollapsedPill(canvas, rect, frame, media, compactAlpha);
        }

        if (p > 0.25f)
        {
            float expandedAlpha = Math.Clamp((p - 0.25f) / 0.55f, 0f, 1f);
            if (media.HasSession)
            {
                return DrawExpandedNowPlaying(canvas, rect, frame, media, expandedAlpha, p > 0.72f);
            }

            DrawExpandedEmpty(canvas, rect, frame, expandedAlpha);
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

        if (!media.HasSession)
        {
            _dotPaint.Color = frame.AccentColor.WithAlpha((byte)(frame.AccentColor.Alpha * alphaFactor));
            _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);

            canvas.DrawCircle(rect.Left + 18f, rect.MidY, 4.5f, _dotPaint);
            canvas.DrawText("MyNotch", rect.MidX + 4f, rect.MidY + 4.5f, SKTextAlign.Center, _compactFont, _textPaint);
            return;
        }

        // Left: mini rounded album art
        float artSize = Math.Clamp(rect.Height - 10f, 16f, 24f);
        float artLeft = rect.Left + 10f;
        float artTop = rect.MidY - artSize / 2f;
        var artRect = new SKRect(artLeft, artTop, artLeft + artSize, artTop + artSize);
        DrawArtworkOrPlaceholder(canvas, artRect, 5f, media.AlbumArt, frame.AccentColor, alphaFactor);

        // Right: 3 mini equalizer bars
        float eqRight = rect.Right - 12f;
        DrawMiniEqualizer(canvas, eqRight, rect.MidY, media.IsPlaying, frame.AccentColor, frame.TextColor, alphaFactor);

        // Center: truncated track title
        float textLeft = artRect.Right + 8f;
        float textRight = eqRight - 18f;
        float maxTextW = MathF.Max(20f, textRight - textLeft);

        _textPaint.Color = frame.TextColor.WithAlpha(textAlpha);
        string compactTitle = FitTextWithEllipsis(
            string.IsNullOrEmpty(media.Title) ? "Now Playing" : media.Title,
            _compactFont,
            maxTextW);
        canvas.DrawText(compactTitle, textLeft, rect.MidY + 4.2f, SKTextAlign.Left, _compactFont, _textPaint);
    }

    private void DrawExpandedEmpty(SKCanvas canvas, SKRect rect, NotchRenderFrame frame, float alphaFactor)
    {
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(165 * alphaFactor);
        float pad = 20f;

        _dotPaint.Color = frame.AccentColor.WithAlpha((byte)(frame.AccentColor.Alpha * alphaFactor));
        canvas.DrawCircle(rect.Left + pad + 5f, rect.Top + 28f, 5f, _dotPaint);

        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText("MyNotch", rect.Left + pad + 18f, rect.Top + 33f, SKTextAlign.Left, _headerFont, _textPaint);

        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        canvas.DrawText("No media playing — start Spotify, browser audio, or a player", rect.Left + pad, rect.Top + 60f, SKTextAlign.Left, _subFont, _textPaint);

        _chipBgPaint.Color = frame.AccentColor.WithAlpha((byte)(38 * alphaFactor));
        _chipBorderPaint.Color = frame.AccentColor.WithAlpha((byte)(120 * alphaFactor));

        var chipRect = new SKRect(rect.Left + pad, rect.Bottom - 54f, rect.Right - pad, rect.Bottom - 18f);
        canvas.DrawRoundRect(chipRect, 10f, 10f, _chipBgPaint);
        canvas.DrawRoundRect(chipRect, 10f, 10f, _chipBorderPaint);

        _textPaint.Color = frame.TextColor.WithAlpha(a);
        string modeLabel = frame.Mode == IslandMode.Notch
            ? "Notch Mode  •  Right-click for Settings"
            : "Island Mode  •  Right-click for Settings";
        canvas.DrawText(modeLabel, chipRect.MidX, chipRect.MidY + 4.5f, SKTextAlign.Center, _subFont, _textPaint);
    }

    private NotchHitLayout DrawExpandedNowPlaying(
        SKCanvas canvas,
        SKRect rect,
        NotchRenderFrame frame,
        MediaState media,
        float alphaFactor,
        bool isInteractive)
    {
        byte a = (byte)(frame.TextColor.Alpha * alphaFactor);
        byte subA = (byte)(175 * alphaFactor);
        byte dimA = (byte)(125 * alphaFactor);

        float padX = 18f;
        float topPad = frame.Mode == IslandMode.Notch ? 16f : 14f;
        float artSize = Math.Clamp(rect.Height * 0.40f, 44f, 64f);

        var artRect = new SKRect(rect.Left + padX, rect.Top + topPad, rect.Left + padX + artSize, rect.Top + topPad + artSize);
        DrawArtworkOrPlaceholder(canvas, artRect, 11f, media.AlbumArt, frame.AccentColor, alphaFactor);

        // Metadata column
        float metaLeft = artRect.Right + 14f;
        float metaMaxW = MathF.Max(60f, rect.Right - padX - metaLeft);

        string titleText = FitTextWithEllipsis(
            string.IsNullOrEmpty(media.Title) ? "Unknown Track" : media.Title,
            _headerFont,
            metaMaxW);
        _textPaint.Color = frame.TextColor.WithAlpha(a);
        canvas.DrawText(titleText, metaLeft, artRect.Top + 17f, SKTextAlign.Left, _headerFont, _textPaint);

        string artistText = FitTextWithEllipsis(
            string.IsNullOrEmpty(media.Artist) ? "Unknown Artist" : media.Artist,
            _subFont,
            metaMaxW);
        _textPaint.Color = frame.TextColor.WithAlpha(subA);
        canvas.DrawText(artistText, metaLeft, artRect.Top + 36f, SKTextAlign.Left, _subFont, _textPaint);

        string statusLabel = string.IsNullOrEmpty(media.SourceApp)
            ? (media.IsPlaying ? "Playing" : "Paused")
            : $"{media.SourceApp} • {(media.IsPlaying ? "Playing" : "Paused")}";
        _textPaint.Color = frame.AccentColor.WithAlpha((byte)(220 * alphaFactor));
        canvas.DrawText(FitTextWithEllipsis(statusLabel, _smallFont, metaMaxW), metaLeft, artRect.Top + 54f, SKTextAlign.Left, _smallFont, _textPaint);

        // Progress bar row
        float controlsCenterY = rect.Bottom - 25f;
        float progressY = MathF.Min(artRect.Bottom + 18f, controlsCenterY - 26f);
        TimeSpan livePos = media.GetLivePosition();
        float progressRatio = frame.ScrubPreviewRatio ?? media.GetProgressRatio();

        string posText = FormatTime(livePos);
        string durText = media.Duration > TimeSpan.Zero ? FormatTime(media.Duration) : "--:--";

        float timeSlotW = 36f;
        float barLeft = rect.Left + padX + timeSlotW;
        float barRight = rect.Right - padX - timeSlotW;
        if (barRight - barLeft < 40f)
        {
            barLeft = rect.Left + padX;
            barRight = rect.Right - padX;
        }

        _textPaint.Color = frame.TextColor.WithAlpha(dimA);
        canvas.DrawText(posText, rect.Left + padX, progressY + 3.5f, SKTextAlign.Left, _smallFont, _textPaint);
        canvas.DrawText(durText, rect.Right - padX, progressY + 3.5f, SKTextAlign.Right, _smallFont, _textPaint);

        var trackRect = new SKRect(barLeft, progressY - 2f, barRight, progressY + 2f);
        var hitTrackRect = new SKRect(barLeft, progressY - 9f, barRight, progressY + 9f);

        _chipBgPaint.Color = frame.TextColor.WithAlpha((byte)(42 * alphaFactor));
        canvas.DrawRoundRect(trackRect, 2f, 2f, _chipBgPaint);

        float fillRight = barLeft + (barRight - barLeft) * Math.Clamp(progressRatio, 0f, 1f);
        if (fillRight > barLeft + 0.5f)
        {
            var fillRect = new SKRect(barLeft, trackRect.Top, fillRight, trackRect.Bottom);
            _dotPaint.Color = frame.AccentColor.WithAlpha((byte)(240 * alphaFactor));
            canvas.DrawRoundRect(fillRect, 2f, 2f, _dotPaint);
        }

        if (frame.HoveredControl == NotchControlId.Progress || frame.PressedControl == NotchControlId.Progress)
        {
            _dotPaint.Color = frame.TextColor.WithAlpha(a);
            canvas.DrawCircle(fillRight, progressY, 5f, _dotPaint);
        }

        // Transport controls row: Previous | Play/Pause | Next
        float centerX = rect.MidX;
        float btnRadius = 17f;
        float spacing = 46f;

        var prevRect = CreateCenteredRect(centerX - spacing, controlsCenterY, btnRadius * 2f);
        var playRect = CreateCenteredRect(centerX, controlsCenterY, btnRadius * 2f);
        var nextRect = CreateCenteredRect(centerX + spacing, controlsCenterY, btnRadius * 2f);

        DrawSkipButton(
            canvas, prevRect, isNext: false,
            enabled: media.CanPrevious,
            hovered: frame.HoveredControl == NotchControlId.Previous,
            pressed: frame.PressedControl == NotchControlId.Previous,
            frame.TextColor, alphaFactor);

        DrawPlayPauseButton(
            canvas, playRect, media.IsPlaying,
            enabled: media.CanPlayPause,
            hovered: frame.HoveredControl == NotchControlId.PlayPause,
            pressed: frame.PressedControl == NotchControlId.PlayPause,
            frame.AccentColor, frame.TextColor, alphaFactor);

        DrawSkipButton(
            canvas, nextRect, isNext: true,
            enabled: media.CanNext,
            hovered: frame.HoveredControl == NotchControlId.Next,
            pressed: frame.PressedControl == NotchControlId.Next,
            frame.TextColor, alphaFactor);

        return new NotchHitLayout(
            IsInteractive: isInteractive,
            PreviousButton: prevRect,
            PlayPauseButton: playRect,
            NextButton: nextRect,
            ProgressTrack: trackRect,
            ProgressHitBox: hitTrackRect);
    }

    private void DrawArtworkOrPlaceholder(
        SKCanvas canvas,
        SKRect artRect,
        float radius,
        SKImage? art,
        SKColor accent,
        float alphaFactor)
    {
        var rrect = new SKRoundRect(artRect, radius, radius);
        _clipPath.Reset();
        _clipPath.AddRoundRect(rrect);

        canvas.Save();
        canvas.ClipPath(_clipPath, SKClipOperation.Intersect, antialias: true);

        if (art is not null)
        {
            _imagePaint.Color = new SKColor(255, 255, 255, (byte)(255 * alphaFactor));
            canvas.DrawImage(art, artRect, LinearSampling, _imagePaint);
        }
        else
        {
            _chipBgPaint.Color = accent.WithAlpha((byte)(55 * alphaFactor));
            canvas.DrawRect(artRect, _chipBgPaint);

            // Minimal music note glyph
            _iconPaint.Color = accent.WithAlpha((byte)(230 * alphaFactor));
            float cx = artRect.MidX;
            float cy = artRect.MidY;
            canvas.DrawCircle(cx - 3f, cy + 4f, 3.2f, _iconPaint);
            canvas.DrawRect(cx - 0.8f, cy - 6f, 2f, 10f, _iconPaint);
            canvas.DrawRect(cx - 0.8f, cy - 6f, 6.5f, 2.2f, _iconPaint);
        }

        canvas.Restore();

        _borderPaint.Color = new SKColor(255, 255, 255, (byte)(36 * alphaFactor));
        canvas.DrawRoundRect(rrect, _borderPaint);
    }

    private void DrawMiniEqualizer(
        SKCanvas canvas,
        float rightX,
        float midY,
        bool isPlaying,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        _iconPaint.Color = isPlaying
            ? accent.WithAlpha((byte)(235 * alphaFactor))
            : textColor.WithAlpha((byte)(120 * alphaFactor));

        float barW = 2.4f;
        float gap = 2.2f;
        float h1 = isPlaying ? 7f : 4f;
        float h2 = isPlaying ? 12f : 5f;
        float h3 = isPlaying ? 8.5f : 4f;

        DrawEqBar(canvas, rightX - barW * 3 - gap * 2, midY, barW, h1);
        DrawEqBar(canvas, rightX - barW * 2 - gap, midY, barW, h2);
        DrawEqBar(canvas, rightX - barW, midY, barW, h3);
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
            _chipBgPaint.Color = textColor.WithAlpha((byte)((pressed ? 44 : 26) * alphaFactor));
            canvas.DrawCircle(bounds.MidX, bounds.MidY, bounds.Width / 2f, _chipBgPaint);
        }

        byte iconAlpha = (byte)((enabled ? 235 : 90) * alphaFactor);
        _iconPaint.Color = textColor.WithAlpha(iconAlpha);

        float cx = bounds.MidX;
        float cy = bounds.MidY;
        float dir = isNext ? 1f : -1f;

        // Triangle pointing left or right
        _iconPath.Reset();
        _iconPath.MoveTo(cx + dir * 3.5f, cy);
        _iconPath.LineTo(cx - dir * 4.5f, cy - 5.2f);
        _iconPath.LineTo(cx - dir * 4.5f, cy + 5.2f);
        _iconPath.Close();
        canvas.DrawPath(_iconPath, _iconPaint);

        // Vertical skip bar
        float barX = isNext ? cx + 4.2f : cx - 6.2f;
        canvas.DrawRoundRect(new SKRect(barX, cy - 5.2f, barX + 2f, cy + 5.2f), 1f, 1f, _iconPaint);
    }

    private void DrawPlayPauseButton(
        SKCanvas canvas,
        SKRect bounds,
        bool isPlaying,
        bool enabled,
        bool hovered,
        bool pressed,
        SKColor accent,
        SKColor textColor,
        float alphaFactor)
    {
        float radius = (bounds.Width / 2f) * (pressed ? 0.93f : hovered ? 1.05f : 1f);
        byte bgAlpha = (byte)((hovered ? 255 : 230) * alphaFactor);
        _chipBgPaint.Color = accent.WithAlpha(bgAlpha);
        canvas.DrawCircle(bounds.MidX, bounds.MidY, radius, _chipBgPaint);

        byte glyphAlpha = (byte)((enabled ? 255 : 130) * alphaFactor);
        _iconPaint.Color = new SKColor(255, 255, 255, glyphAlpha);

        float cx = bounds.MidX;
        float cy = bounds.MidY;

        if (isPlaying)
        {
            canvas.DrawRoundRect(new SKRect(cx - 4.8f, cy - 5.8f, cx - 1.5f, cy + 5.8f), 1.1f, 1.1f, _iconPaint);
            canvas.DrawRoundRect(new SKRect(cx + 1.5f, cy - 5.8f, cx + 4.8f, cy + 5.8f), 1.1f, 1.1f, _iconPaint);
        }
        else
        {
            _iconPath.Reset();
            _iconPath.MoveTo(cx + 6f, cy);
            _iconPath.LineTo(cx - 4f, cy - 6f);
            _iconPath.LineTo(cx - 4f, cy + 6f);
            _iconPath.Close();
            canvas.DrawPath(_iconPath, _iconPaint);
        }
    }

    private static SKRect CreateCenteredRect(float cx, float cy, float size)
    {
        float half = size / 2f;
        return new SKRect(cx - half, cy - half, cx + half, cy + half);
    }

    private static string FitTextWithEllipsis(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || maxWidth <= 8f)
        {
            return string.Empty;
        }

        if (font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "...";
        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            string candidate = text[..mid] + ellipsis;
            if (font.MeasureText(candidate) <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return lo <= 0 ? ellipsis : text[..lo] + ellipsis;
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
        _iconPath.Dispose();
        _clipPath.Dispose();
        _pillPath.Dispose();
        _pillRoundRect.Dispose();
        _iconPaint.Dispose();
        _imagePaint.Dispose();
        _chipBorderPaint.Dispose();
        _chipBgPaint.Dispose();
        _textPaint.Dispose();
        _dotPaint.Dispose();
        _borderPaint.Dispose();
        _fillPaint.Dispose();
        _shadowPaint3.Dispose();
        _shadowPaint2.Dispose();
        _shadowPaint1.Dispose();
        _smallFont.Dispose();
        _subFont.Dispose();
        _headerFont.Dispose();
        _compactFont.Dispose();
        _regularTypeface.Dispose();
        _semiBoldTypeface.Dispose();
        _bitmap.Dispose();
        _dcompVisual.Dispose();
        _dcompTarget.Dispose();
        _dcompDevice.Dispose();
        _swapChain.Dispose();
        _d3dContext.Dispose();
        _d3dDevice.Dispose();
    }
}

public readonly record struct NotchRenderFrame(
    IslandMode Mode,
    float Width,
    float Height,
    float CornerRadius,
    float TopMargin,
    float DpiScale,
    float ExpandProgress,
    SKColor BackgroundColor,
    SKColor BorderColor,
    SKColor AccentColor,
    SKColor TextColor,
    MediaState Media,
    NotchControlId HoveredControl,
    NotchControlId PressedControl,
    float? ScrubPreviewRatio);
