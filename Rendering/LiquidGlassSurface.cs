using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Rendering;

/// <summary>
/// Shared Skia Liquid Glass surface renderer with cached soft blur, optional SkSL optical lens edge
/// refraction + chromatic dispersion + TIR dark contour, specular top sheen, and Fresnel rim catchlight.
/// Used by floating dock, context menus, live previews, and dock Start / Calendar popouts.
/// </summary>
internal static class LiquidGlassSurface
{
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private static readonly SKColorFilter VibrancyFilter = SKColorFilter.CreateColorMatrix(new[]
    {
        1.22f, -0.11f, -0.11f, 0f, 0.01f,
        -0.11f, 1.22f, -0.11f, 0f, 0.01f,
        -0.11f, -0.11f, 1.22f, 0f, 0.01f,
        0f,     0f,     0f,    1f, 0f
    });

    private static readonly SKRuntimeEffect? OpticalSurfaceEffect = SKRuntimeEffect.CreateShader("""
        uniform shader uSharp;
        uniform shader uSoft;
        uniform float4 uRect;      // left, top, right, bottom (logical px)
        uniform float uRadius;     // corner radius (logical px)

        float sdRoundedRect(float2 p) {
            float2 c = (uRect.xy + uRect.zw) * 0.5;
            float2 hs = (uRect.zw - uRect.xy) * 0.5;
            float2 q = abs(p - c) - (hs - float2(uRadius));
            return length(max(q, 0.0)) + min(max(q.x, q.y), 0.0) - uRadius;
        }

        half4 main(float2 p) {
            float d = sdRoundedRect(p);
            float rimBand = smoothstep(-16.0, 0.0, d);
            if (rimBand <= 0.001) {
                return uSoft.eval(p);
            }

            float2 grad = float2(
                sdRoundedRect(p + float2(1.0, 0.0)) - sdRoundedRect(p - float2(1.0, 0.0)),
                sdRoundedRect(p + float2(0.0, 1.0)) - sdRoundedRect(p - float2(0.0, 1.0))
            );
            float2 n = normalize(grad + float2(1e-4));

            float bend = pow(rimBand, 1.55) * 12.0;
            float ca = pow(rimBand, 1.75) * 2.0;

            float2 pR = p + n * (bend + ca);
            float2 pG = p + n * bend;
            float2 pB = p + n * (bend - ca);

            half4 softCol = half4(uSoft.eval(pR).r, uSoft.eval(pG).g, uSoft.eval(pB).b, 1.0);
            half4 sharpCol = half4(uSharp.eval(pR).r, uSharp.eval(pG).g, uSharp.eval(pB).b, 1.0);

            half4 col = mix(softCol, sharpCol, half(smoothstep(0.06, 0.50, rimBand)));

            float tirGroove = smoothstep(0.10, 0.34, rimBand) * (1.0 - smoothstep(0.45, 0.78, rimBand));
            col.rgb *= half(1.0 - 0.11 * tirGroove);

            float lightCatch = clamp(0.42 + 0.58 * (-n.y * 0.65 - n.x * 0.35), 0.25, 1.0);
            float fresnel = pow(rimBand, 10.5) * 0.28 * lightCatch;
            return half4(clamp(col.rgb + half3(fresnel), 0.0, 1.0), 1.0);
        }
        """, out _);

    public static SKImage? BuildBlurredBackdrop(SKImage? sharpSource, int blurRadius)
    {
        if (sharpSource is null)
        {
            return null;
        }

        int halfW = Math.Max(4, sharpSource.Width / 2);
        int halfH = Math.Max(4, sharpSource.Height / 2);
        var info = new SKImageInfo(halfW, halfH, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(info);
        if (surface is null)
        {
            return null;
        }

        float sigma = MathF.Max(1.6f, blurRadius * 0.52f);
        using var blur = SKImageFilter.CreateBlur(sigma, sigma, SKShaderTileMode.Clamp);
        using var p = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = blur,
            ColorFilter = VibrancyFilter
        };
        surface.Canvas.DrawImage(sharpSource, new SKRect(0, 0, halfW, halfH), LinearSampling, p);
        return surface.Snapshot();
    }

    public static void Draw(
        SKCanvas canvas,
        SKRect rect,
        float radius,
        NotchConfig config,
        bool isLight,
        SKImage? sharpBackdrop,
        SKImage? softBackdrop,
        float logicalCanvasW,
        float logicalCanvasH,
        SKPaint fillPaint,
        SKPaint strokePaint,
        float? highlightWaveX = null,
        float hoverStrength = 0f)
    {
        using var rrect = new SKRoundRect(rect, radius, radius);

        // A. Live optical/blurred desktop backdrop clipped cleanly to squircle
        if (sharpBackdrop is not null && softBackdrop is not null)
        {
            canvas.Save();
            canvas.ClipRoundRect(rrect, SKClipOperation.Intersect, antialias: true);

            if ((config.ThemePreset is NotchThemePreset.Glass or NotchThemePreset.CandyGlass) && OpticalSurfaceEffect is not null)
            {
                var sharpMatrix = SKMatrix.CreateScaleTranslation(
                    logicalCanvasW / sharpBackdrop.Width,
                    logicalCanvasH / sharpBackdrop.Height,
                    0f, 0f);
                var softMatrix = SKMatrix.CreateScaleTranslation(
                    logicalCanvasW / softBackdrop.Width,
                    logicalCanvasH / softBackdrop.Height,
                    0f, 0f);

                using var sharpShader = sharpBackdrop.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling, sharpMatrix);
                using var softShader = softBackdrop.ToShader(SKShaderTileMode.Clamp, SKShaderTileMode.Clamp, LinearSampling, softMatrix);

                var uniforms = new SKRuntimeEffectUniforms(OpticalSurfaceEffect)
                {
                    ["uRect"] = new[] { rect.Left, rect.Top, rect.Right, rect.Bottom },
                    ["uRadius"] = Math.Clamp(radius, 0f, MathF.Min(rect.Width, rect.Height) * 0.5f)
                };
                var children = new SKRuntimeEffectChildren(OpticalSurfaceEffect)
                {
                    ["uSharp"] = sharpShader,
                    ["uSoft"] = softShader
                };

                using var optical = OpticalSurfaceEffect.ToShader(uniforms, children);
                using var shaderPaint = new SKPaint { IsAntialias = true, Shader = optical };
                canvas.DrawRoundRect(rrect, shaderPaint);
            }
            else
            {
                using var imgPaint = new SKPaint { IsAntialias = true };
                canvas.DrawImage(softBackdrop, new SKRect(0, 0, logicalCanvasW, logicalCanvasH), LinearSampling, imgPaint);
            }

            canvas.Restore();
        }

        // B. Translucent Liquid Glass tint calibrated using GlassOpacityPercent
        float opacityFactor = Math.Clamp(config.GlassOpacityPercent / 100f, 0.22f, 0.96f);
        bool hasLiveBg = softBackdrop is not null;
        byte glassAlpha = hasLiveBg
            ? (isLight
                ? (byte)Math.Clamp((int)MathF.Round(opacityFactor * 168f), 96, 195)
                : (byte)Math.Clamp((int)MathF.Round(opacityFactor * 128f), 72, 168))
            : (isLight
                ? (byte)Math.Clamp((int)MathF.Round(opacityFactor * 228f), 175, 244)
                : (byte)Math.Clamp((int)MathF.Round(opacityFactor * 222f), 155, 234));
        fillPaint.Color = config.BackgroundColor.WithAlpha(glassAlpha);
        canvas.DrawRoundRect(rrect, fillPaint);

        // C. Specular top-edge liquid sheen
        using (var sheen = SKShader.CreateLinearGradient(
            new SKPoint(rect.MidX, rect.Top),
            new SKPoint(rect.MidX, rect.Bottom),
            new[]
            {
                new SKColor(255, 255, 255, isLight ? (byte)135 : (byte)54),
                new SKColor(255, 255, 255, isLight ? (byte)36 : (byte)12),
                new SKColor(255, 255, 255, 0),
                new SKColor(255, 255, 255, isLight ? (byte)28 : (byte)18)
            },
            new[] { 0f, 0.24f, 0.78f, 1f },
            SKShaderTileMode.Clamp))
        {
            fillPaint.Shader = sheen;
            canvas.DrawRoundRect(rrect, fillPaint);
            fillPaint.Shader = null;
        }

        // D. Cursor-tracking specular hover wave along the top rim
        if (highlightWaveX.HasValue && hoverStrength > 0.05f)
        {
            float wx = Math.Clamp(highlightWaveX.Value, rect.Left + 24f, rect.Right - 24f);
            using var wave = SKShader.CreateRadialGradient(
                new SKPoint(wx, rect.Top + 2f),
                96f,
                new[]
                {
                    new SKColor(255, 255, 255, (byte)((isLight ? 110 : 72) * hoverStrength)),
                    new SKColor(255, 255, 255, 0)
                },
                null,
                SKShaderTileMode.Clamp);
            fillPaint.Shader = wave;
            canvas.DrawRoundRect(rrect, fillPaint);
            fillPaint.Shader = null;
        }

        // E. Crisp outer glass rim + inner top specular catchlight
        strokePaint.StrokeWidth = 1f;
        strokePaint.Color = SKColors.White.WithAlpha(isLight ? (byte)220 : (byte)112);
        canvas.DrawRoundRect(rrect, strokePaint);

        var innerRect = rect;
        innerRect.Inflate(-1f, -1f);
        using (var innerRim = SKShader.CreateLinearGradient(
            new SKPoint(innerRect.MidX, innerRect.Top),
            new SKPoint(innerRect.MidX, innerRect.Bottom),
            new[]
            {
                new SKColor(255, 255, 255, isLight ? (byte)155 : (byte)78),
                new SKColor(255, 255, 255, 0)
            },
            new[] { 0f, 0.42f },
            SKShaderTileMode.Clamp))
        {
            strokePaint.Shader = innerRim;
            canvas.DrawRoundRect(innerRect, MathF.Max(4f, radius - 1f), MathF.Max(4f, radius - 1f), strokePaint);
            strokePaint.Shader = null;
        }
    }
}
