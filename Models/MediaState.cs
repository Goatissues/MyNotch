using SkiaSharp;

namespace MyNotch.Models;

/// <summary>
/// Immutable snapshot of the current Windows media session for rendering.
/// </summary>
public sealed class MediaState
{
    public static MediaState Empty { get; } = new();

    public bool HasSession { get; init; }
    public bool IsPlaying { get; init; }
    public string Title { get; init; } = string.Empty;
    public string Artist { get; init; } = string.Empty;
    public string AlbumTitle { get; init; } = string.Empty;
    public string SourceApp { get; init; } = string.Empty;
    public TimeSpan Position { get; init; }
    public TimeSpan Duration { get; init; }
    public DateTimeOffset LastUpdatedUtc { get; init; }
    public bool CanPlayPause { get; init; }
    public bool CanNext { get; init; }
    public bool CanPrevious { get; init; }
    public bool CanSeek { get; init; }
    public SKImage? AlbumArt { get; init; }
    public SKColor? AmbientColor { get; init; }

    public TimeSpan GetLivePosition()
    {
        if (!HasSession || Duration <= TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        TimeSpan pos = Position;
        if (IsPlaying && LastUpdatedUtc != default)
        {
            pos += DateTimeOffset.UtcNow - LastUpdatedUtc;
        }

        if (pos < TimeSpan.Zero)
        {
            return TimeSpan.Zero;
        }

        return pos > Duration ? Duration : pos;
    }

    public float GetProgressRatio()
    {
        if (!HasSession || Duration <= TimeSpan.Zero)
        {
            return 0f;
        }

        double ratio = GetLivePosition().TotalSeconds / Duration.TotalSeconds;
        return Math.Clamp((float)ratio, 0f, 1f);
    }
}
