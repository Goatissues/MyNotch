using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;

namespace MyNotch.Services;

public readonly record struct LyricLine(TimeSpan Time, string Text);

public sealed class LyricsSnapshot
{
    public static LyricsSnapshot Empty { get; } = new();

    public string TrackKey { get; init; } = string.Empty;
    public bool IsLoading { get; init; }
    public bool HasSyncedLyrics => Lines.Count > 0;
    public IReadOnlyList<LyricLine> Lines { get; init; } = Array.Empty<LyricLine>();
    public string StatusMessage { get; init; } = string.Empty;

    public int FindActiveIndex(TimeSpan position)
    {
        if (Lines.Count == 0)
        {
            return -1;
        }

        int lo = 0;
        int hi = Lines.Count - 1;
        int result = -1;
        while (lo <= hi)
        {
            int mid = (lo + hi) / 2;
            if (Lines[mid].Time <= position)
            {
                result = mid;
                lo = mid + 1;
            }
            else
            {
                hi = mid - 1;
            }
        }

        return result;
    }
}

/// <summary>
/// Fetches and caches time-synced LRC lyrics from LRCLIB on demand when the Lyrics view is active.
/// </summary>
public sealed partial class LyricsService : IDisposable
{
    private static readonly HttpClient Http = new()
    {
        Timeout = TimeSpan.FromSeconds(6)
    };

    static LyricsService()
    {
        Http.DefaultRequestHeaders.UserAgent.ParseAdd("MyNotch/1.0 (https://github.com/mynotch)");
    }

    private readonly Dispatcher _dispatcher;
    private readonly Dictionary<string, LyricsSnapshot> _cache = new(StringComparer.OrdinalIgnoreCase);
    private CancellationTokenSource? _inflightCts;
    private string _activeKey = string.Empty;
    private bool _disposed;

    public LyricsSnapshot Current { get; private set; } = LyricsSnapshot.Empty;

    public event Action<LyricsSnapshot>? LyricsUpdated;

    public LyricsService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
    }

    public void EnsureForTrack(string title, string artist, string album, TimeSpan duration, bool enabled)
    {
        if (_disposed)
        {
            return;
        }

        if (!enabled || string.IsNullOrWhiteSpace(title))
        {
            _activeKey = string.Empty;
            Publish(LyricsSnapshot.Empty);
            return;
        }

        string key = $"{title.Trim()}|{artist.Trim()}";
        if (string.Equals(key, _activeKey, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _activeKey = key;

        if (_cache.TryGetValue(key, out LyricsSnapshot? cached))
        {
            Publish(cached);
            return;
        }

        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
        _inflightCts = new CancellationTokenSource();
        CancellationToken ct = _inflightCts.Token;

        Publish(new LyricsSnapshot
        {
            TrackKey = key,
            IsLoading = true,
            StatusMessage = "Looking up synced lyrics..."
        });

        _ = FetchAsync(key, title.Trim(), artist.Trim(), album.Trim(), duration, ct);
    }

    private async Task FetchAsync(
        string key,
        string title,
        string artist,
        string album,
        TimeSpan duration,
        CancellationToken ct)
    {
        try
        {
            var queryParts = new List<string>
            {
                $"track_name={Uri.EscapeDataString(title)}"
            };
            if (!string.IsNullOrWhiteSpace(artist))
            {
                queryParts.Add($"artist_name={Uri.EscapeDataString(artist)}");
            }
            if (!string.IsNullOrWhiteSpace(album))
            {
                queryParts.Add($"album_name={Uri.EscapeDataString(album)}");
            }
            if (duration.TotalSeconds >= 5)
            {
                queryParts.Add($"duration={(int)Math.Round(duration.TotalSeconds)}");
            }

            string url = $"https://lrclib.net/api/get?{string.Join("&", queryParts)}";
            using HttpResponseMessage resp = await Http.GetAsync(url, ct).ConfigureAwait(false);
            if (!resp.IsSuccessStatusCode)
            {
                LyricsSnapshot notFound = new()
                {
                    TrackKey = key,
                    StatusMessage = "No synced lyrics found"
                };
                CacheAndPublish(key, notFound, ct);
                return;
            }

            string json = await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(json);

            string? synced = doc.RootElement.TryGetProperty("syncedLyrics", out JsonElement syncedEl)
                ? syncedEl.GetString()
                : null;

            List<LyricLine> lines = ParseLrc(synced);
            LyricsSnapshot snapshot = lines.Count > 0
                ? new LyricsSnapshot { TrackKey = key, Lines = lines }
                : new LyricsSnapshot { TrackKey = key, StatusMessage = "No synced lyrics available" };

            CacheAndPublish(key, snapshot, ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("Fetch lyrics", ex);
            CacheAndPublish(key, new LyricsSnapshot
            {
                TrackKey = key,
                StatusMessage = "Lyrics unavailable offline"
            }, ct);
        }
    }

    private void CacheAndPublish(string key, LyricsSnapshot snapshot, CancellationToken ct)
    {
        if (ct.IsCancellationRequested || _disposed)
        {
            return;
        }

        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed || ct.IsCancellationRequested)
            {
                return;
            }

            if (_cache.Count > 32)
            {
                _cache.Clear();
            }

            _cache[key] = snapshot;
            if (string.Equals(_activeKey, key, StringComparison.OrdinalIgnoreCase))
            {
                Current = snapshot;
                LyricsUpdated?.Invoke(snapshot);
            }
        });
    }

    private void Publish(LyricsSnapshot snapshot)
    {
        Current = snapshot;
        LyricsUpdated?.Invoke(snapshot);
    }

    private static List<LyricLine> ParseLrc(string? lrc)
    {
        var result = new List<LyricLine>();
        if (string.IsNullOrWhiteSpace(lrc))
        {
            return result;
        }

        foreach (string rawLine in lrc.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0)
            {
                continue;
            }

            MatchCollection matches = LrcTimestampRegex().Matches(line);
            if (matches.Count == 0)
            {
                continue;
            }

            string text = LrcTimestampRegex().Replace(line, string.Empty).Trim();
            if (string.IsNullOrEmpty(text))
            {
                text = "♪";
            }

            foreach (Match m in matches)
            {
                if (int.TryParse(m.Groups[1].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int min) &&
                    int.TryParse(m.Groups[2].Value, NumberStyles.Integer, CultureInfo.InvariantCulture, out int sec))
                {
                    int ms = 0;
                    string frac = m.Groups[3].Value;
                    if (!string.IsNullOrEmpty(frac) &&
                        int.TryParse(frac, NumberStyles.Integer, CultureInfo.InvariantCulture, out int fracVal))
                    {
                        ms = frac.Length == 2 ? fracVal * 10 : frac.Length == 1 ? fracVal * 100 : fracVal;
                    }

                    result.Add(new LyricLine(new TimeSpan(0, 0, 0, min * 60 + sec, ms), text));
                }
            }
        }

        result.Sort((a, b) => a.Time.CompareTo(b.Time));
        return result;
    }

    [GeneratedRegex(@"\[(\d{1,3}):(\d{2})(?:\.(\d{1,3}))?\]")]
    private static partial Regex LrcTimestampRegex();

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _inflightCts?.Cancel();
        _inflightCts?.Dispose();
    }
}
