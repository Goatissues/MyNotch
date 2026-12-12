using System.Windows.Threading;
using MyNotch.Models;
using SkiaSharp;
using Windows.Media.Control;
using Windows.Storage.Streams;

namespace MyNotch.Services;

/// <summary>
/// Listens to Windows GlobalSystemMediaTransportControls (SMTC) for Now Playing metadata,
/// album art, timeline progress, and transport actions without polling.
/// </summary>
public sealed class MediaService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _sessionLock = new();

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    private string _lastArtKey = string.Empty;
    private SKImage? _cachedAlbumArt;
    private bool _disposed;

    public MediaState CurrentState { get; private set; } = MediaState.Empty;

    public event Action<MediaState>? StateChanged;

    public MediaService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public async Task InitializeAsync()
    {
        try
        {
            _manager = await GlobalSystemMediaTransportControlsSessionManager.RequestAsync();
            if (_disposed)
            {
                return;
            }

            _manager.CurrentSessionChanged += OnCurrentSessionChanged;
            AttachSession(_manager.GetCurrentSession());
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Initialize media service", ex);
        }
    }

    private void OnCurrentSessionChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        CurrentSessionChangedEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        AttachSession(sender.GetCurrentSession());
        _ = RefreshStateAsync();
    }

    private void AttachSession(GlobalSystemMediaTransportControlsSession? session)
    {
        lock (_sessionLock)
        {
            if (ReferenceEquals(_currentSession, session))
            {
                return;
            }

            if (_currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged -= OnSessionChanged;
                _currentSession.PlaybackInfoChanged -= OnSessionChanged;
                _currentSession.TimelinePropertiesChanged -= OnSessionChanged;
            }

            _currentSession = session;

            if (_currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged += OnSessionChanged;
                _currentSession.PlaybackInfoChanged += OnSessionChanged;
                _currentSession.TimelinePropertiesChanged += OnSessionChanged;
            }
        }
    }

    private GlobalSystemMediaTransportControlsSession? GetCurrentSession()
    {
        lock (_sessionLock)
        {
            return _currentSession;
        }
    }

    private void OnSessionChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        if (!_disposed)
        {
            _ = RefreshStateAsync();
        }
    }

    public async Task RefreshStateAsync()
    {
        if (_disposed)
        {
            return;
        }

        await _syncLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (_disposed)
            {
                return;
            }

            var session = GetCurrentSession();
            if (session is null)
            {
                if (GetCurrentSession() is not null)
                {
                    return;
                }

                DisposeAlbumArtOnUiThread();
                PublishState(MediaState.Empty);
                return;
            }

            GlobalSystemMediaTransportControlsSessionMediaProperties? props = null;
            try
            {
                props = await session.TryGetMediaPropertiesAsync();
            }
            catch (Exception ex)
            {
                AppLog.Write("Read media properties", ex);
            }

            if (_disposed || !ReferenceEquals(session, GetCurrentSession()))
            {
                return;
            }

            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();

            string title = props?.Title?.Trim() ?? string.Empty;
            string artist = props?.Artist?.Trim() ?? string.Empty;
            string album = props?.AlbumTitle?.Trim() ?? string.Empty;
            string source = FormatSourceApp(session.SourceAppUserModelId);

            if (string.IsNullOrEmpty(title) && string.IsNullOrEmpty(artist))
            {
                DisposeAlbumArtOnUiThread();
                PublishState(MediaState.Empty);
                return;
            }

            string artKey = $"{source}|{title}|{artist}|{album}";
            SKImage? artImage = _cachedAlbumArt;
            SKImage? oldArtToDispose = null;

            if (!string.Equals(artKey, _lastArtKey, StringComparison.Ordinal))
            {
                SKImage? decoded = await LoadThumbnailAsync(props?.Thumbnail).ConfigureAwait(false);
                if (_disposed || !ReferenceEquals(session, GetCurrentSession()))
                {
                    decoded?.Dispose();
                    return;
                }

                _lastArtKey = artKey;
                oldArtToDispose = _cachedAlbumArt;
                _cachedAlbumArt = decoded;
                artImage = decoded;
            }

            TimeSpan duration = timeline.EndTime > timeline.StartTime
                ? timeline.EndTime - timeline.StartTime
                : timeline.EndTime;
            TimeSpan position = timeline.Position - timeline.StartTime;
            if (position < TimeSpan.Zero)
            {
                position = TimeSpan.Zero;
            }

            var controls = playback.Controls;
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;

            var snapshot = new MediaState
            {
                HasSession = true,
                IsPlaying = isPlaying,
                Title = title,
                Artist = artist,
                AlbumTitle = album,
                SourceApp = source,
                Position = position,
                Duration = duration,
                LastUpdatedUtc = timeline.LastUpdatedTime == default ? DateTimeOffset.UtcNow : timeline.LastUpdatedTime,
                CanPlayPause = controls.IsPlayPauseToggleEnabled || (isPlaying ? controls.IsPauseEnabled : controls.IsPlayEnabled),
                CanNext = controls.IsNextEnabled,
                CanPrevious = controls.IsPreviousEnabled,
                CanSeek = controls.IsPlaybackPositionEnabled && duration > TimeSpan.Zero,
                AlbumArt = artImage
            };

            PublishState(snapshot, oldArtToDispose);
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        var session = GetCurrentSession();
        if (session is null)
        {
            return;
        }

        try
        {
            var playback = session.GetPlaybackInfo();
            if (playback.Controls.IsPlayPauseToggleEnabled)
            {
                await session.TryTogglePlayPauseAsync();
            }
            else if (playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing && playback.Controls.IsPauseEnabled)
            {
                await session.TryPauseAsync();
            }
            else if (playback.Controls.IsPlayEnabled)
            {
                await session.TryPlayAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle media playback", ex);
        }
    }

    public async Task NextAsync()
    {
        var session = GetCurrentSession();
        if (session is null)
        {
            return;
        }

        try
        {
            if (session.GetPlaybackInfo().Controls.IsNextEnabled)
            {
                await session.TrySkipNextAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Skip to next track", ex);
        }
    }

    public async Task PreviousAsync()
    {
        var session = GetCurrentSession();
        if (session is null)
        {
            return;
        }

        try
        {
            if (session.GetPlaybackInfo().Controls.IsPreviousEnabled)
            {
                await session.TrySkipPreviousAsync();
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Skip to previous track", ex);
        }
    }

    public async Task SeekToRatioAsync(float ratio)
    {
        var session = GetCurrentSession();
        var state = CurrentState;
        if (session is null || !state.HasSession || !state.CanSeek || state.Duration <= TimeSpan.Zero)
        {
            return;
        }

        try
        {
            var timeline = session.GetTimelineProperties();
            double clamped = Math.Clamp(ratio, 0f, 1f);
            TimeSpan target = timeline.StartTime + TimeSpan.FromSeconds(state.Duration.TotalSeconds * clamped);
            await session.TryChangePlaybackPositionAsync(target.Ticks);
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Seek media playback", ex);
        }
    }

    private void PublishState(MediaState state, SKImage? oldArtToDispose = null)
    {
        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!_disposed)
                    {
                        CurrentState = state;
                        StateChanged?.Invoke(state);
                    }
                }
                finally
                {
                    oldArtToDispose?.Dispose();
                }
            });
        }
        catch (InvalidOperationException)
        {
            oldArtToDispose?.Dispose();
        }
    }

    private void DisposeAlbumArtOnUiThread()
    {
        _lastArtKey = string.Empty;
        SKImage? toDispose = _cachedAlbumArt;
        _cachedAlbumArt = null;
        if (toDispose is not null)
        {
            if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                toDispose.Dispose();
                return;
            }

            try
            {
                _dispatcher.BeginInvoke(toDispose.Dispose);
            }
            catch (InvalidOperationException)
            {
                toDispose.Dispose();
            }
        }
    }

    private static async Task<SKImage?> LoadThumbnailAsync(IRandomAccessStreamReference? thumbnailRef)
    {
        if (thumbnailRef is null)
        {
            return null;
        }

        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbnailRef.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 10 * 1024 * 1024)
            {
                return null;
            }

            uint length = (uint)stream.Size;
            byte[] bytes = new byte[length];
            using var reader = new DataReader(stream);
            await reader.LoadAsync(length);
            reader.ReadBytes(bytes);

            using var raw = SKBitmap.Decode(bytes);
            if (raw is null)
            {
                return null;
            }

            // Downscale large album artwork once to 128x128 so per-frame drawing stays fast and lean
            const int targetSize = 128;
            if (raw.Width <= targetSize && raw.Height <= targetSize)
            {
                return SKImage.FromBitmap(raw);
            }

            var scaledInfo = new SKImageInfo(targetSize, targetSize, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var scaled = new SKBitmap(scaledInfo);
            using var canvas = new SKCanvas(scaled);
            canvas.Clear(SKColors.Transparent);

            float scale = MathF.Max(targetSize / (float)raw.Width, targetSize / (float)raw.Height);
            float drawW = raw.Width * scale;
            float drawH = raw.Height * scale;
            float dx = (targetSize - drawW) / 2f;
            float dy = (targetSize - drawH) / 2f;

            using var rawImage = SKImage.FromBitmap(raw);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(
                rawImage,
                new SKRect(dx, dy, dx + drawW, dy + drawH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
                paint);
            return SKImage.FromBitmap(scaled);
        }
        catch
        {
            return null;
        }
    }

    private static string FormatSourceApp(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            return string.Empty;
        }

        string cleaned = appId;
        int bang = cleaned.IndexOf('!');
        if (bang > 0)
        {
            cleaned = cleaned[..bang];
        }

        int dot = cleaned.LastIndexOf('.');
        if (dot >= 0 && dot < cleaned.Length - 1)
        {
            string tail = cleaned[(dot + 1)..];
            if (!tail.Equals("exe", StringComparison.OrdinalIgnoreCase))
            {
                return tail;
            }
            cleaned = cleaned[..dot];
            int prevDot = cleaned.LastIndexOf('.');
            if (prevDot >= 0 && prevDot < cleaned.Length - 1)
            {
                return cleaned[(prevDot + 1)..];
            }
        }

        return cleaned;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_manager is not null)
        {
            _manager.CurrentSessionChanged -= OnCurrentSessionChanged;
        }

        AttachSession(null);
        _cachedAlbumArt?.Dispose();
        _cachedAlbumArt = null;
    }
}
