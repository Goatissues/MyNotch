using System.Net.Http;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text.Json;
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
    private const int MaxArtCacheEntries = 24;
    private const long RetiredArtGraceMs = 8000;
    private const int MaxRetiredArtCount = 10;
    private static readonly HttpClient ArtHttp = CreateArtHttpClient();

    private readonly Dispatcher _dispatcher;
    private readonly SemaphoreSlim _syncLock = new(1, 1);
    private readonly object _sessionLock = new();
    private readonly object _artCacheLock = new();
    private readonly object _retiredLock = new();
    private readonly Dictionary<string, (SKImage? Art, SKColor? Color)> _artLruMap = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _artLruOrder = new();
    private readonly Queue<(SKImage Image, long DisposeAfterTick)> _retiredArt = new();

    private GlobalSystemMediaTransportControlsSessionManager? _manager;
    private GlobalSystemMediaTransportControlsSession? _currentSession;

    private const byte VkMediaPlayPause = 0xB3;
    private const uint KeyEventFExtendedKey = 0x0001;
    private const uint KeyEventFKeyUp = 0x0002;

    private string _lastArtKey = string.Empty;
    private string _lastThumbSig = string.Empty;
    private int _artVersion;
    private int _toggleInFlight;
    private CancellationTokenSource? _artCts;
    private SKImage? _cachedAlbumArt;
    private SKColor? _cachedAmbientColor;
    private Func<string, bool> _isSourceAllowed = static _ => true;
    private bool _disposed;

    private static HttpClient CreateArtHttpClient()
    {
        var c = new HttpClient { Timeout = TimeSpan.FromSeconds(2.5) };
        c.DefaultRequestHeaders.UserAgent.ParseAdd("MyNotch/1.0");
        return c;
    }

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
            _manager.SessionsChanged += OnSessionsChanged;
            AttachSession(SelectBestAllowedSession(_manager));
            await RefreshStateAsync();
        }
        catch (Exception ex)
        {
            AppLog.Write("Initialize media service", ex);
        }
    }

    public void UpdateMusicFilter(MusicAppRuleMode mode, string filterList)
    {
        var snapshotCfg = new NotchConfig
        {
            MusicRuleMode = mode,
            MusicAppFilterList = filterList
        };
        _isSourceAllowed = source => snapshotCfg.IsMusicSourceAllowed(source);

        if (_manager is not null && !_disposed)
        {
            AttachSession(SelectBestAllowedSession(_manager));
            _ = RefreshStateAsync();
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

        AttachSession(SelectBestAllowedSession(sender));
        _ = RefreshStateAsync();
    }

    private void OnSessionsChanged(
        GlobalSystemMediaTransportControlsSessionManager sender,
        SessionsChangedEventArgs args)
    {
        if (_disposed)
        {
            return;
        }

        AttachSession(SelectBestAllowedSession(sender));
        _ = RefreshStateAsync();
    }

    private GlobalSystemMediaTransportControlsSession? SelectBestAllowedSession(
        GlobalSystemMediaTransportControlsSessionManager manager)
    {
        try
        {
            var current = manager.GetCurrentSession();
            if (current is not null && _isSourceAllowed(FormatSourceApp(current.SourceAppUserModelId)))
            {
                return current;
            }

            var sessions = manager.GetSessions();
            GlobalSystemMediaTransportControlsSession? pausedFallback = null;
            foreach (var session in sessions)
            {
                string src = FormatSourceApp(session.SourceAppUserModelId);
                if (!_isSourceAllowed(src))
                {
                    continue;
                }

                var status = session.GetPlaybackInfo().PlaybackStatus;
                if (status == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing)
                {
                    return session;
                }

                pausedFallback ??= session;
            }

            return pausedFallback;
        }
        catch
        {
            return null;
        }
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
                _currentSession.MediaPropertiesChanged -= OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged -= OnPlaybackOrTimelineChanged;
                _currentSession.TimelinePropertiesChanged -= OnPlaybackOrTimelineChanged;
            }

            _currentSession = session;

            if (_currentSession is not null)
            {
                _currentSession.MediaPropertiesChanged += OnMediaPropertiesChanged;
                _currentSession.PlaybackInfoChanged += OnPlaybackOrTimelineChanged;
                _currentSession.TimelinePropertiesChanged += OnPlaybackOrTimelineChanged;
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

    private void OnMediaPropertiesChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        if (!_disposed)
        {
            _ = RefreshStateAsync();
        }
    }

    private void OnPlaybackOrTimelineChanged(GlobalSystemMediaTransportControlsSession sender, object args)
    {
        if (_disposed || !ReferenceEquals(sender, GetCurrentSession()))
        {
            return;
        }

        if (!RefreshPlaybackAndTimelineFast(sender))
        {
            _ = RefreshStateAsync();
        }
    }

    /// <summary>Fast synchronous sync for Play/Pause and timeline updates without blocking on thumbnail stream I/O.</summary>
    private bool RefreshPlaybackAndTimelineFast(GlobalSystemMediaTransportControlsSession session)
    {
        if (_disposed || !ReferenceEquals(session, GetCurrentSession()))
        {
            return false;
        }

        MediaState prev = CurrentState;
        if (!prev.HasSession || string.IsNullOrEmpty(prev.Title))
        {
            return false;
        }

        try
        {            var playback = session.GetPlaybackInfo();
            var timeline = session.GetTimelineProperties();
            if (playback is null)
            {
                return false;
            }

            TimeSpan duration = timeline.EndTime > timeline.StartTime
                ? timeline.EndTime - timeline.StartTime
                : timeline.EndTime;
            if (duration <= TimeSpan.Zero)
            {
                duration = prev.Duration;
            }

            TimeSpan position = timeline.Position - timeline.StartTime;
            if (position < TimeSpan.Zero)
            {
                position = TimeSpan.Zero;
            }

            var controls = playback.Controls;
            bool isPlaying = playback.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            bool canPlayPause = controls is not null && (controls.IsPlayPauseToggleEnabled || controls.IsPauseEnabled || controls.IsPlayEnabled);
            bool canNext = controls?.IsNextEnabled ?? false;
            bool canPrevious = controls?.IsPreviousEnabled ?? false;
            bool canSeek = (controls?.IsPlaybackPositionEnabled ?? false) && duration > TimeSpan.Zero;
            DateTimeOffset updatedUtc = timeline.LastUpdatedTime == default ? DateTimeOffset.UtcNow : timeline.LastUpdatedTime;
            bool hasDuration = duration > TimeSpan.Zero;

            // Construct the derived MediaState on the UI thread against live CurrentState so
            // AlbumArt is never captured from a background thread and disposed mid-dispatch.
            _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || !ReferenceEquals(session, GetCurrentSession()))
                {
                    return;
                }

                DrainRetiredArt(disposeAll: false);
                MediaState live = CurrentState;
                if (!live.HasSession)
                {
                    return;
                }

                SKImage? liveArt = IsValidImage(_cachedAlbumArt)
                    ? _cachedAlbumArt
                    : (IsValidImage(live.AlbumArt) ? live.AlbumArt : null);
                SKColor? liveAmbient = liveArt is not null ? (_cachedAmbientColor ?? live.AmbientColor) : null;

                var updated = new MediaState
                {
                    HasSession = true,
                    IsPlaying = isPlaying,
                    Title = live.Title,
                    Artist = live.Artist,
                    AlbumTitle = live.AlbumTitle,
                    SourceApp = live.SourceApp,
                    Position = position,
                    Duration = hasDuration ? duration : live.Duration,
                    LastUpdatedUtc = updatedUtc,
                    CanPlayPause = canPlayPause,
                    CanNext = controls is not null ? canNext : live.CanNext,
                    CanPrevious = controls is not null ? canPrevious : live.CanPrevious,
                    CanSeek = canSeek,
                    AlbumArt = liveArt,
                    AmbientColor = liveAmbient
                };

                CurrentState = updated;
                StateChanged?.Invoke(updated);
            });
            return true;
        }
        catch
        {
            return false;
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
            byte[]? rawThumbBytes = await ReadThumbnailBytesAsync(props?.Thumbnail).ConfigureAwait(false);
            if (_disposed || !ReferenceEquals(session, GetCurrentSession()))
            {
                return;
            }

            string thumbSig = ComputeThumbnailSignature(rawThumbBytes);
            bool trackChanged = !string.Equals(artKey, _lastArtKey, StringComparison.Ordinal);
            bool thumbChanged = !string.Equals(thumbSig, _lastThumbSig, StringComparison.Ordinal);
            SKImage? artImage = _cachedAlbumArt;
            SKColor? ambientColor = _cachedAmbientColor;
            SKImage? oldArtToDispose = null;

            if (trackChanged || thumbChanged)
            {
                int myArtVer = Interlocked.Increment(ref _artVersion);
                CancellationTokenSource? prevCts = _artCts;
                var newCts = new CancellationTokenSource();
                _artCts = newCts;
                try { prevCts?.Cancel(); } catch { }
                prevCts?.Dispose();

                bool isBrowser = IsBrowserSource(source);
                (SKImage? decoded, SKColor? dominant, bool isRejectedBrowserIcon) = DecodeThumbnailBytes(rawThumbBytes, isBrowser);

                if (decoded is null && TryGetCachedArtwork(artKey, out SKImage? cachedImg, out SKColor? cachedCol))
                {
                    decoded = cachedImg;
                    dominant = cachedCol;
                }

                _lastArtKey = artKey;
                _lastThumbSig = thumbSig;
                oldArtToDispose = _cachedAlbumArt;
                _cachedAlbumArt = decoded;
                _cachedAmbientColor = dominant;
                artImage = decoded;
                ambientColor = dominant;

                // When a browser sends null or its own transparent app icon (e.g. Brave lion),
                // retry SMTC once after 600ms (for delayed ytimg.com load) and fall back to iTunes Search art.
                if (isBrowser && (decoded is null || isRejectedBrowserIcon))
                {
                    _ = ResolveBrowserArtworkAsync(myArtVer, artKey, source, title, artist, session, newCts.Token);
                }
            }

            // Re-read playback & timeline AFTER async thumbnail I/O so rapid Play/Pause flips are never overwritten by stale state.
            playback = session.GetPlaybackInfo();
            timeline = session.GetTimelineProperties();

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
                CanPlayPause = controls.IsPlayPauseToggleEnabled || controls.IsPauseEnabled || controls.IsPlayEnabled,
                CanNext = controls.IsNextEnabled,
                CanPrevious = controls.IsPreviousEnabled,
                CanSeek = controls.IsPlaybackPositionEnabled && duration > TimeSpan.Zero,
                AlbumArt = artImage,
                AmbientColor = ambientColor
            };

            PublishState(snapshot, oldArtToDispose, preserveLiveArt: !(trackChanged || thumbChanged));
        }
        finally
        {
            _syncLock.Release();
        }
    }

    public async Task TogglePlayPauseAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _toggleInFlight, 1, 0) != 0)
        {
            return;
        }

        try
        {
            var session = GetCurrentSession();
            if ((session is null || session.GetPlaybackInfo()?.PlaybackStatus == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Closed) && _manager is not null)
            {
                session = SelectBestAllowedSession(_manager);
                AttachSession(session);
            }

            if (session is null)
            {
                SendMediaKey(VkMediaPlayPause);
                return;
            }

            var playback = session.GetPlaybackInfo();
            if (playback is null)
            {
                SendMediaKey(VkMediaPlayPause);
                return;
            }

            var statusBefore = playback.PlaybackStatus;
            var controls = playback.Controls;
            bool isPlaying = statusBefore == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Playing;
            bool handled = false;
            bool timedOut = false;

            // 1. Try explicit WinRT SMTC Pause/Play first (with timeout guard so a stalled browser session never deadlocks _toggleInFlight).
            if (isPlaying)
            {
                if (controls?.IsPauseEnabled == true)
                {
                    (bool completed, bool ok) = await TrySmtcCommandAsync(async () => await session.TryPauseAsync(), 1000).ConfigureAwait(false);
                    timedOut |= !completed;
                    handled = ok;
                }
                if (!handled && !timedOut && (controls is null || controls.IsPlayPauseToggleEnabled))
                {
                    (bool completed, bool ok) = await TrySmtcCommandAsync(async () => await session.TryTogglePlayPauseAsync(), 1000).ConfigureAwait(false);
                    timedOut |= !completed;
                    handled = ok;
                }
            }
            else
            {
                if (controls?.IsPlayEnabled == true)
                {
                    (bool completed, bool ok) = await TrySmtcCommandAsync(async () => await session.TryPlayAsync(), 1000).ConfigureAwait(false);
                    timedOut |= !completed;
                    handled = ok;
                }
                if (!handled && !timedOut && (controls is null || controls.IsPlayPauseToggleEnabled))
                {
                    (bool completed, bool ok) = await TrySmtcCommandAsync(async () => await session.TryTogglePlayPauseAsync(), 1000).ConfigureAwait(false);
                    timedOut |= !completed;
                    handled = ok;
                }
            }

            if (_disposed)
            {
                return;
            }

            // 2. Poll for the actual SMTC PlaybackStatus flip instead of blindly firing VK_MEDIA_PLAY_PAUSE at 150ms
            //    (Chromium/YouTube under recording load can take 200-500ms to echo Paused/Playing; firing a keystroke early cancels the toggle).
            int waitBudgetMs = handled ? 650 : 220;
            bool flipped = !timedOut && await WaitForPlaybackStatusFlipAsync(session, statusBefore, waitBudgetMs).ConfigureAwait(false);
            if (_disposed)
            {
                return;
            }

            if (!flipped)
            {
                // 3. Hardware media key fallback (SendInput + scan code) only when SMTC genuinely did not flip state.
                SendMediaKey(VkMediaPlayPause);
                await WaitForPlaybackStatusFlipAsync(session, statusBefore, 350).ConfigureAwait(false);
            }

            if (!_disposed && ReferenceEquals(session, GetCurrentSession()))
            {
                RefreshPlaybackAndTimelineFast(session);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle media playback", ex);
            SendMediaKey(VkMediaPlayPause);
        }
        finally
        {
            Interlocked.Exchange(ref _toggleInFlight, 0);
        }
    }

    private static async Task<(bool Completed, bool Handled)> TrySmtcCommandAsync(Func<Task<bool>> action, int timeoutMs)
    {
        Task<bool> op = Task.Run(action);
        Task finished = await Task.WhenAny(op, Task.Delay(timeoutMs)).ConfigureAwait(false);
        if (!ReferenceEquals(finished, op))
        {
            _ = op.ContinueWith(static t => _ = t.Exception, TaskContinuationOptions.OnlyOnFaulted);
            return (false, false);
        }
        return (true, await op.ConfigureAwait(false));
    }

    private async Task<bool> WaitForPlaybackStatusFlipAsync(
        GlobalSystemMediaTransportControlsSession session,
        GlobalSystemMediaTransportControlsSessionPlaybackStatus statusBefore,
        int maxWaitMs)
    {
        const int stepMs = 50;
        for (int elapsed = 0; elapsed < maxWaitMs; elapsed += stepMs)
        {
            if (_disposed)
            {
                return true;
            }

            var currentStatus = session.GetPlaybackInfo()?.PlaybackStatus;
            if (currentStatus is not null &&
                (currentStatus.Value != statusBefore ||
                 currentStatus.Value == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing))
            {
                return true;
            }

            await Task.Delay(stepMs).ConfigureAwait(false);
        }

        var finalStatus = session.GetPlaybackInfo()?.PlaybackStatus;
        return finalStatus is not null &&
               (finalStatus.Value != statusBefore ||
                finalStatus.Value == GlobalSystemMediaTransportControlsSessionPlaybackStatus.Changing);
    }

    private static void SendMediaKey(byte vk)
    {
        ushort scan = (ushort)MapVirtualKey(vk, 0);
        var inputs = new NativeInput[2];
        inputs[0].type = 1; // INPUT_KEYBOARD
        inputs[0].u.ki = new NativeKeybdInput { wVk = vk, wScan = scan, dwFlags = KeyEventFExtendedKey };
        inputs[1].type = 1; // INPUT_KEYBOARD
        inputs[1].u.ki = new NativeKeybdInput { wVk = vk, wScan = scan, dwFlags = KeyEventFExtendedKey | KeyEventFKeyUp };

        uint sent = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<NativeInput>());
        if (sent == 0)
        {
            keybd_event(vk, (byte)scan, KeyEventFExtendedKey, 0);
            keybd_event(vk, (byte)scan, KeyEventFExtendedKey | KeyEventFKeyUp, 0);
        }
    }

    [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeInput
    {
        public uint type;
        public NativeInputUnion u;
    }

    [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Explicit)]
    private struct NativeInputUnion
    {
        [FieldOffset(0)] public NativeMouseInput mi;
        [FieldOffset(0)] public NativeKeybdInput ki;
    }

    [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeMouseInput
    {
        public int dx;
        public int dy;
        public uint mouseData;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [System.Reflection.Obfuscation(Exclude = true, ApplyToMembers = true)]
    [StructLayout(LayoutKind.Sequential)]
    private struct NativeKeybdInput
    {
        public ushort wVk;
        public ushort wScan;
        public uint dwFlags;
        public uint time;
        public nint dwExtraInfo;
    }

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, NativeInput[] pInputs, int cbSize);

    [DllImport("user32.dll")]
    private static extern uint MapVirtualKey(uint uCode, uint uMapType);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);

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

    private static bool IsValidImage(SKImage? image) => image is not null && image.Handle != 0;

    private void RetireAlbumArt(SKImage? image)
    {
        if (image is null)
        {
            return;
        }

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            if (image.Handle != 0) image.Dispose();
            return;
        }

        long nowTick = Environment.TickCount64;
        lock (_retiredLock)
        {
            if (image.Handle != 0 && !_retiredArt.Any(x => ReferenceEquals(x.Image, image)))
            {
                _retiredArt.Enqueue((image, nowTick + RetiredArtGraceMs));
            }
        }
        DrainRetiredArt(disposeAll: false);
    }

    private void DrainRetiredArt(bool disposeAll)
    {
        List<SKImage>? toDispose = null;
        long nowTick = Environment.TickCount64;
        lock (_retiredLock)
        {
            while (_retiredArt.Count > 0)
            {
                var head = _retiredArt.Peek();
                if (!disposeAll && _retiredArt.Count <= MaxRetiredArtCount && nowTick < head.DisposeAfterTick)
                {
                    break;
                }
                _retiredArt.Dequeue();
                (toDispose ??= new List<SKImage>()).Add(head.Image);
            }
        }

        if (toDispose is null)
        {
            return;
        }

        foreach (SKImage img in toDispose)
        {
            try
            {
                if (img.Handle != 0) img.Dispose();
            }
            catch
            {
            }
        }
    }

    private static MediaState WithArtwork(MediaState source, SKImage? albumArt, SKColor? ambientColor) => new()
    {
        HasSession = source.HasSession,
        IsPlaying = source.IsPlaying,
        Title = source.Title,
        Artist = source.Artist,
        AlbumTitle = source.AlbumTitle,
        SourceApp = source.SourceApp,
        Position = source.Position,
        Duration = source.Duration,
        LastUpdatedUtc = source.LastUpdatedUtc,
        CanPlayPause = source.CanPlayPause,
        CanNext = source.CanNext,
        CanPrevious = source.CanPrevious,
        CanSeek = source.CanSeek,
        AlbumArt = albumArt,
        AmbientColor = ambientColor
    };

    private void PublishState(MediaState state, SKImage? oldArtToDispose = null, bool preserveLiveArt = false)
    {
        try
        {
            _dispatcher.BeginInvoke(() =>
            {
                try
                {
                    if (!_disposed)
                    {
                        DrainRetiredArt(disposeAll: false);
                        MediaState published = state;
                        if (preserveLiveArt)
                        {
                            SKImage? liveArt = IsValidImage(_cachedAlbumArt) ? _cachedAlbumArt : null;
                            published = WithArtwork(published, liveArt, liveArt is not null ? _cachedAmbientColor : null);
                        }
                        else if (published.AlbumArt is not null && !IsValidImage(published.AlbumArt))
                        {
                            published = WithArtwork(published, null, null);
                        }

                        CurrentState = published;
                        StateChanged?.Invoke(published);
                    }
                }
                finally
                {
                    if (oldArtToDispose is not null && !ReferenceEquals(oldArtToDispose, CurrentState.AlbumArt))
                    {
                        RetireAlbumArt(oldArtToDispose);
                    }
                }
            });
        }
        catch (InvalidOperationException)
        {
            if (oldArtToDispose is not null && oldArtToDispose.Handle != 0)
            {
                oldArtToDispose.Dispose();
            }
        }
    }

    private void DisposeAlbumArtOnUiThread()
    {
        Interlocked.Increment(ref _artVersion);
        CancellationTokenSource? prevCts = _artCts;
        _artCts = null;
        try { prevCts?.Cancel(); } catch { }
        prevCts?.Dispose();

        _lastArtKey = string.Empty;
        _lastThumbSig = string.Empty;
        _cachedAmbientColor = null;
        SKImage? toDispose = _cachedAlbumArt;
        _cachedAlbumArt = null;
        if (toDispose is not null)
        {
            if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
            {
                if (toDispose.Handle != 0) toDispose.Dispose();
                return;
            }

            try
            {
                _dispatcher.BeginInvoke(() => RetireAlbumArt(toDispose));
            }
            catch (InvalidOperationException)
            {
                if (toDispose.Handle != 0) toDispose.Dispose();
            }
        }
    }

    private static bool IsBrowserSource(string sourceApp) =>
        sourceApp.Contains("Brave", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Chrome", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("msedge", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Edge", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Firefox", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Opera", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Vivaldi", StringComparison.OrdinalIgnoreCase) ||
        sourceApp.Contains("Arc", StringComparison.OrdinalIgnoreCase);

    private static bool IsLikelyBrowserAppIcon(SKBitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0) return true;
        if (w <= 64 && h <= 64) return true;
        if (Math.Abs(w - h) > 6) return false;

        // Browser app logos (Brave shield, Chrome disc, Edge swirl) have transparent outer corners;
        // real YouTube thumbnails & album covers are opaque edge-to-edge photos.
        int padX = Math.Max(1, w / 24);
        int padY = Math.Max(1, h / 24);
        int transparentCorners = 0;
        if (bmp.GetPixel(padX, padY).Alpha < 48) transparentCorners++;
        if (bmp.GetPixel(w - 1 - padX, padY).Alpha < 48) transparentCorners++;
        if (bmp.GetPixel(padX, h - 1 - padY).Alpha < 48) transparentCorners++;
        if (bmp.GetPixel(w - 1 - padX, h - 1 - padY).Alpha < 48) transparentCorners++;
        return transparentCorners >= 3;
    }

    private static SKBitmap? CropYouTubeLetterboxIfNeeded(SKBitmap raw)
    {
        // YouTube SMTC 4:3 hqdefault (480x360) carries 45px black letterbox bars top & bottom
        if (raw.Width != 480 || raw.Height != 360)
        {
            return null;
        }

        static bool IsDarkRow(SKBitmap b, int y)
        {
            for (int x = 24; x < b.Width - 24; x += 48)
            {
                SKColor c = b.GetPixel(x, y);
                if (c.Red > 22 || c.Green > 22 || c.Blue > 22) return false;
            }
            return true;
        }

        if (!IsDarkRow(raw, 12) || !IsDarkRow(raw, 348))
        {
            return null;
        }

        int side = 270;
        int x0 = (raw.Width - side) / 2;
        int y0 = 45;
        var cropped = new SKBitmap(side, side, raw.ColorType, raw.AlphaType);
        using var c = new SKCanvas(cropped);
        c.DrawBitmap(raw, new SKRect(x0, y0, x0 + side, y0 + side), new SKRect(0, 0, side, side));
        return cropped;
    }

    private static string ComputeThumbnailSignature(byte[]? bytes)
    {
        if (bytes is null || bytes.Length == 0) return string.Empty;
        Span<byte> hash = stackalloc byte[32];
        SHA256.HashData(bytes, hash);
        return Convert.ToHexString(hash[..8]);
    }

    private static async Task<byte[]?> ReadThumbnailBytesAsync(IRandomAccessStreamReference? thumbnailRef)
    {
        if (thumbnailRef is null) return null;
        try
        {
            using IRandomAccessStreamWithContentType stream = await thumbnailRef.OpenReadAsync();
            if (stream.Size == 0 || stream.Size > 10 * 1024 * 1024) return null;
            uint length = (uint)stream.Size;
            byte[] bytes = new byte[length];
            using var reader = new DataReader(stream);
            await reader.LoadAsync(length);
            reader.ReadBytes(bytes);
            return bytes;
        }
        catch
        {
            return null;
        }
    }

    private static (SKImage? Image, SKColor? AmbientColor, bool RejectedBrowserIcon) DecodeThumbnailBytes(byte[]? bytes, bool checkBrowserIcon)
    {
        if (bytes is null || bytes.Length == 0)
        {
            return (null, null, false);
        }

        try
        {
            using var raw = SKBitmap.Decode(bytes);
            if (raw is null) return (null, null, false);

            if (checkBrowserIcon && IsLikelyBrowserAppIcon(raw))
            {
                return (null, null, true);
            }

            using SKBitmap? ytCropped = CropYouTubeLetterboxIfNeeded(raw);
            SKBitmap sourceBmp = ytCropped ?? raw;

            const int targetSize = 128;
            if (sourceBmp.Width <= targetSize && sourceBmp.Height <= targetSize && sourceBmp.Width == sourceBmp.Height)
            {
                return (SKImage.FromBitmap(sourceBmp), ExtractAmbientColor(sourceBmp), false);
            }

            var scaledInfo = new SKImageInfo(targetSize, targetSize, SKColorType.Bgra8888, SKAlphaType.Premul);
            using var scaled = new SKBitmap(scaledInfo);
            using var canvas = new SKCanvas(scaled);
            canvas.Clear(SKColors.Transparent);

            float scale = MathF.Max(targetSize / (float)sourceBmp.Width, targetSize / (float)sourceBmp.Height);
            float drawW = sourceBmp.Width * scale;
            float drawH = sourceBmp.Height * scale;
            float dx = (targetSize - drawW) / 2f;
            float dy = (targetSize - drawH) / 2f;

            using var rawImage = SKImage.FromBitmap(sourceBmp);
            using var paint = new SKPaint { IsAntialias = true };
            canvas.DrawImage(
                rawImage,
                new SKRect(dx, dy, dx + drawW, dy + drawH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
                paint);

            return (SKImage.FromBitmap(scaled), ExtractAmbientColor(scaled), false);
        }
        catch
        {
            return (null, null, false);
        }
    }

    private async Task ResolveBrowserArtworkAsync(
        int artVersion,
        string artKey,
        string source,
        string title,
        string artist,
        GlobalSystemMediaTransportControlsSession session,
        CancellationToken ct)
    {
        try
        {
            // 1. Re-query SMTC after 600ms (Chromium often updates mediaSession.artwork shortly after title)
            await Task.Delay(600, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed || Volatile.Read(ref _artVersion) != artVersion) return;

            var refreshedProps = await session.TryGetMediaPropertiesAsync();
            byte[]? delayedBytes = await ReadThumbnailBytesAsync(refreshedProps?.Thumbnail).ConfigureAwait(false);
            string delayedSig = ComputeThumbnailSignature(delayedBytes);
            if (!string.IsNullOrEmpty(delayedSig) && !string.Equals(delayedSig, _lastThumbSig, StringComparison.Ordinal))
            {
                var (img, col, rejected) = DecodeThumbnailBytes(delayedBytes, checkBrowserIcon: true);
                if (img is not null && !rejected)
                {
                    ApplyResolvedArtwork(artVersion, artKey, delayedSig, img, col);
                    return;
                }
                img?.Dispose();
            }

            // 2. Clean non-blocking iTunes Search artwork lookup (2.5s timeout, cached in 24-entry LRU)
            if (string.IsNullOrWhiteSpace(title)) return;
            string query = string.IsNullOrWhiteSpace(artist) ? title : $"{artist} {title}";
            string apiUrl = $"https://itunes.apple.com/search?term={Uri.EscapeDataString(query)}&entity=song&limit=1";
            using HttpResponseMessage resp = await ArtHttp.GetAsync(apiUrl, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode || ct.IsCancellationRequested || Volatile.Read(ref _artVersion) != artVersion) return;

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);
            if (!doc.RootElement.TryGetProperty("results", out JsonElement results) || results.GetArrayLength() == 0)
            {
                StoreInArtCache(artKey, null, null);
                return;
            }

            string? artUrl = results[0].TryGetProperty("artworkUrl100", out JsonElement urlEl) ? urlEl.GetString() : null;
            if (string.IsNullOrWhiteSpace(artUrl))
            {
                StoreInArtCache(artKey, null, null);
                return;
            }

            string hiResUrl = artUrl.Replace("100x100bb", "300x300bb", StringComparison.OrdinalIgnoreCase);
            byte[] imgBytes = await ArtHttp.GetByteArrayAsync(hiResUrl, ct).ConfigureAwait(false);
            if (ct.IsCancellationRequested || _disposed || Volatile.Read(ref _artVersion) != artVersion) return;

            var (fetchedImg, fetchedCol, _) = DecodeThumbnailBytes(imgBytes, checkBrowserIcon: false);
            if (fetchedImg is null) return;

            StoreInArtCache(artKey, fetchedImg, fetchedCol);
            // Decode an independent handle for active state so LRU eviction never disposes active art
            var (stateImg, stateCol, _) = DecodeThumbnailBytes(imgBytes, checkBrowserIcon: false);
            if (stateImg is not null)
            {
                ApplyResolvedArtwork(artVersion, artKey, $"itunes:{hiResUrl}", stateImg, stateCol);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch
        {
        }
    }

    private void ApplyResolvedArtwork(int expectedVer, string expectedKey, string thumbSig, SKImage newImage, SKColor? ambient)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || Volatile.Read(ref _artVersion) != expectedVer || !string.Equals(_lastArtKey, expectedKey, StringComparison.Ordinal))
            {
                newImage.Dispose();
                return;
            }

            SKImage? old = _cachedAlbumArt;
            _cachedAlbumArt = newImage;
            _cachedAmbientColor = ambient;
            _lastThumbSig = thumbSig;
            MediaState prev = CurrentState;
            CurrentState = new MediaState
            {
                HasSession = prev.HasSession,
                IsPlaying = prev.IsPlaying,
                Title = prev.Title,
                Artist = prev.Artist,
                AlbumTitle = prev.AlbumTitle,
                SourceApp = prev.SourceApp,
                Position = prev.Position,
                Duration = prev.Duration,
                LastUpdatedUtc = prev.LastUpdatedUtc,
                CanPlayPause = prev.CanPlayPause,
                CanNext = prev.CanNext,
                CanPrevious = prev.CanPrevious,
                CanSeek = prev.CanSeek,
                AlbumArt = IsValidImage(newImage) ? newImage : null,
                AmbientColor = ambient
            };
            StateChanged?.Invoke(CurrentState);
            if (old is not null && !ReferenceEquals(old, CurrentState.AlbumArt))
            {
                RetireAlbumArt(old);
            }
            else
            {
                DrainRetiredArt(disposeAll: false);
            }
        });
    }

    private bool TryGetCachedArtwork(string key, out SKImage? image, out SKColor? color)
    {
        lock (_artCacheLock)
        {
            if (_artLruMap.TryGetValue(key, out var entry))
            {
                _artLruOrder.Remove(key);
                _artLruOrder.AddFirst(key);
                image = null;
                if (IsValidImage(entry.Art))
                {
                    using SKData? encoded = entry.Art!.Encode(SKEncodedImageFormat.Png, 90);
                    if (encoded is not null)
                    {
                        image = SKImage.FromEncodedData(encoded);
                    }
                }
                color = entry.Color;
                return image is not null;
            }
        }
        image = null;
        color = null;
        return false;
    }

    private void StoreInArtCache(string key, SKImage? image, SKColor? color)
    {
        lock (_artCacheLock)
        {
            if (_artLruMap.TryGetValue(key, out var existing))
            {
                existing.Art?.Dispose();
                _artLruOrder.Remove(key);
            }
            _artLruMap[key] = (image, color);
            _artLruOrder.AddFirst(key);

            while (_artLruOrder.Count > MaxArtCacheEntries)
            {
                string oldest = _artLruOrder.Last!.Value;
                _artLruOrder.RemoveLast();
                if (_artLruMap.TryGetValue(oldest, out var evicted))
                {
                    evicted.Art?.Dispose();
                    _artLruMap.Remove(oldest);
                }
            }
        }
    }

    private static SKColor? ExtractAmbientColor(SKBitmap bmp)
    {
        int w = bmp.Width;
        int h = bmp.Height;
        if (w <= 0 || h <= 0)
        {
            return null;
        }

        double rSum = 0;
        double gSum = 0;
        double bSum = 0;
        double weightSum = 0;

        int stepX = Math.Max(1, w / 16);
        int stepY = Math.Max(1, h / 16);

        for (int y = 0; y < h; y += stepY)
        {
            for (int x = 0; x < w; x += stepX)
            {
                SKColor c = bmp.GetPixel(x, y);
                if (c.Alpha < 128)
                {
                    continue;
                }

                byte max = Math.Max(c.Red, Math.Max(c.Green, c.Blue));
                byte min = Math.Min(c.Red, Math.Min(c.Green, c.Blue));
                float sat = max == 0 ? 0f : (max - min) / (float)max;
                double weight = 0.25 + sat * 2.5;

                rSum += c.Red * weight;
                gSum += c.Green * weight;
                bSum += c.Blue * weight;
                weightSum += weight;
            }
        }

        if (weightSum <= 0.001)
        {
            return null;
        }

        byte r = (byte)Math.Clamp(rSum / weightSum, 0, 255);
        byte g = (byte)Math.Clamp(gSum / weightSum, 0, 255);
        byte b = (byte)Math.Clamp(bSum / weightSum, 0, 255);
        return new SKColor(r, g, b, 255);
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
            _manager.SessionsChanged -= OnSessionsChanged;
        }

        AttachSession(null);
        try { _artCts?.Cancel(); } catch { }
        _artCts?.Dispose();
        if (_cachedAlbumArt is { Handle: not 0 }) _cachedAlbumArt.Dispose();
        _cachedAlbumArt = null;
        DrainRetiredArt(disposeAll: true);
        lock (_artCacheLock)
        {
            foreach (var entry in _artLruMap.Values)
            {
                entry.Art?.Dispose();
            }
            _artLruMap.Clear();
            _artLruOrder.Clear();
        }
    }
}
