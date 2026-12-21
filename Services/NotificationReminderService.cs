using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Text.Json;
using System.Text.RegularExpressions;
using System.Windows.Threading;
using MyNotch.Models;
using SkiaSharp;
using Windows.Foundation;
using Windows.Storage.Streams;
using Windows.UI.Notifications;
using Windows.UI.Notifications.Management;

namespace MyNotch.Services;

/// <summary>
/// Extracts 4–8 digit verification / OTP codes from notification titles and bodies while avoiding
/// false positives on years, timestamps, prices, and phone numbers.
/// </summary>
public static partial class OtpCodeExtractor
{
    private static readonly Regex KeywordRegex = new(
        @"\b(otp|code|verify|verification|passcode|pin|2fa|two[- ]factor|one[- ]time|security|login|log[- ]in|sign[- ]?in|auth(?:entication)?|confirm(?:ation)?|token|secret)\b",
        RegexOptions.IgnoreCase | RegexOptions.Compiled);

    // Explicit prefixed codes such as "G-482910" or "A-123456"
    private static readonly Regex PrefixedCodeRegex = new(
        @"\b[A-Z]-(\d{4,8})\b",
        RegexOptions.Compiled);

    // Hyphenated or space-grouped 6-digit codes such as "482-910" or "482 910"
    private static readonly Regex GroupedSixRegex = new(
        @"(?<!\d)(\d{3})[-\s](\d{3})(?!\d)",
        RegexOptions.Compiled);

    // Standalone 4–8 digit code not attached to currency, colons (times), dots (decimals), or plus signs (phones)
    private static readonly Regex PlainDigitsRegex = new(
        @"(?<![\d\$€£₹\+\.:-])(\d{4,8})(?![\d\.:%-])",
        RegexOptions.Compiled);

    public static bool TryExtract(string? title, string? body, out string code)
    {
        code = string.Empty;
        string combined = $"{title} {body}".Trim();
        if (combined.Length < 4)
        {
            return false;
        }

        // 1. Explicit Google/Apple-style prefixed codes (e.g. G-482910)
        Match prefixed = PrefixedCodeRegex.Match(combined);
        if (prefixed.Success)
        {
            code = prefixed.Groups[1].Value;
            return true;
        }

        // Require at least one OTP/verification keyword before scanning bare numbers
        if (!KeywordRegex.IsMatch(combined))
        {
            return false;
        }

        // 2. Grouped 6-digit code like "482-910" or "482 910"
        Match grouped = GroupedSixRegex.Match(combined);
        if (grouped.Success)
        {
            code = grouped.Groups[1].Value + grouped.Groups[2].Value;
            return true;
        }

        // 3. Plain 4–8 digit token (prefer 6-digit codes, skip obvious calendar years like 2024–2035)
        string? fallback = null;
        foreach (Match m in PlainDigitsRegex.Matches(combined))
        {
            string candidate = m.Groups[1].Value;
            if (candidate.Length == 4 && int.TryParse(candidate, out int val) && val is >= 1990 and <= 2039)
            {
                continue;
            }

            if (candidate.Length == 6)
            {
                code = candidate;
                return true;
            }

            fallback ??= candidate;
        }

        if (!string.IsNullOrEmpty(fallback))
        {
            code = fallback;
            return true;
        }

        return false;
    }

    public static string FormatForDisplay(string code)
    {
        if (string.IsNullOrWhiteSpace(code)) return string.Empty;
        string clean = code.Trim();
        return clean.Length switch
        {
            6 => $"{clean[..3]} {clean[3..]}",
            8 => $"{clean[..4]} {clean[4..]}",
            _ => clean
        };
    }
}

/// <summary>
/// Mirrors Windows desktop notifications via UserNotificationListener (with fast unpackaged fallback),
/// queues slide-down banners with hover-pause and deduplication, auto-detects and copies OTP codes,
/// and runs persistent local Reminders with zero-idle-CPU timer scheduling.
/// </summary>
public sealed class NotificationReminderService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string RemindersPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "reminders.json");

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _nextReminderTimer;
    private readonly DispatcherTimer _bannerTimeoutTimer;
    private readonly DispatcherTimer _toastPollTimer;
    private readonly List<MirroredNotification> _notifications = new();
    private readonly List<ReminderItem> _reminders = new();
    private readonly Dictionary<string, SKImage> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<uint, (string Title, string Body, long TimestampTicks)> _seenNotificationSnapshots = new();
    private readonly Queue<MirroredNotification> _bannerQueue = new();
    private readonly Dictionary<string, DateTimeOffset> _recentBannerFingerprints = new(StringComparer.Ordinal);

    private UserNotificationListener? _listener;
    private bool _mirrorEnabled = true;
    private bool _bannerEnabled = true;
    private bool _doNotDisturb;
    private bool _listenerConnected;
    private bool _hasToastEventSubscription;
    private bool _isSyncing;
    private bool _pendingResync;
    private bool _pendingBannerTrigger;
    private bool _bannerHovered;
    private string _listenerStatus = "Connecting...";
    private uint _nextLocalId = 1_000_000;
    private MirroredNotification? _activeBanner;
    private ReminderItem? _dueReminderBanner;
    private bool _disposed;

    public NotificationFeedState Current { get; private set; } = NotificationFeedState.Empty;

    public event Action<NotificationFeedState>? FeedChanged;
    public event Action<NotificationFeedState>? BannerTriggered;
    public event Action<string>? OtpAutoCopied;

    public NotificationReminderService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _nextReminderTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher);
        _nextReminderTimer.Tick += (_, _) => CheckDueReminders();

        _bannerTimeoutTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(5.5)
        };
        _bannerTimeoutTimer.Tick += (_, _) => AdvanceOrDismissBanner();

        // Fast 1.0s poll for unpackaged Win32 mode so toasts and OTPs feel instant
        _toastPollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1.0)
        };
        _toastPollTimer.Tick += (_, _) => _ = SyncWindowsNotificationsAsync(triggerBannerOnNew: true);

        LoadReminders();
        RescheduleReminderTimer();
    }

    public async Task InitializeAsync()
    {
        if (_disposed || !_mirrorEnabled)
        {
            _listenerStatus = _mirrorEnabled ? "Offline" : "Disabled in settings";
            PublishFeed();
            return;
        }

        try
        {
            _listener = UserNotificationListener.Current;
            UserNotificationListenerAccessStatus access = await _listener.RequestAccessAsync();
            if (access == UserNotificationListenerAccessStatus.Allowed)
            {
                _listenerConnected = true;
                try
                {
                    _listener.NotificationChanged += OnWindowsNotificationChanged;
                    _hasToastEventSubscription = true;
                    _listenerStatus = "Connected (Windows Notifications)";
                }
                catch
                {
                    // Unpackaged Win32 apps allow GetNotificationsAsync polling cleanly even when NotificationChanged throws 0x80070490
                    _hasToastEventSubscription = false;
                    _listenerStatus = "Connected (Windows Notifications · Live Sync)";
                }

                // Keep lightweight 1.0s backup polling active even when event subscription succeeds,
                // because Windows unpackaged NotificationChanged events can miss in-place updates.
                _toastPollTimer.Start();

                await SyncWindowsNotificationsAsync(triggerBannerOnNew: false);
            }
            else
            {
                _listenerConnected = false;
                _listenerStatus = $"Windows Toast access: {access} (Reminders active)";
                await _dispatcher.InvokeAsync(() => PublishFeed());
            }
        }
        catch (Exception ex)
        {
            _listenerConnected = false;
            _listenerStatus = "Reminders active (Windows Toast listener unavailable)";
            AppLog.Write("UserNotificationListener init", ex);
            await _dispatcher.InvokeAsync(() => PublishFeed());
        }
    }

    public void UpdateConfig(NotchConfig config, bool doNotDisturb)
    {
        bool wasMirror = _mirrorEnabled;
        _mirrorEnabled = config.EnableNotificationMirror;
        _bannerEnabled = config.NotificationPopupBanner;
        _doNotDisturb = doNotDisturb;

        if (!wasMirror && _mirrorEnabled && !_listenerConnected)
        {
            _ = InitializeAsync();
        }
        else if (!_mirrorEnabled && _listener is not null && _listenerConnected)
        {
            _toastPollTimer.Stop();
            if (_hasToastEventSubscription)
            {
                try { _listener.NotificationChanged -= OnWindowsNotificationChanged; } catch { }
                _hasToastEventSubscription = false;
            }
            _listenerConnected = false;
            _listenerStatus = "Mirror paused (Reminders active)";
            PublishFeed();
        }
    }

    /// <summary>
    /// Pauses auto-dismiss while the cursor is hovering over an active slide-down banner,
    /// then grants a short grace period when the cursor leaves so clicks never miss.
    /// </summary>
    public void SetBannerHovered(bool hovered)
    {
        if (_disposed || _bannerHovered == hovered)
        {
            return;
        }

        _bannerHovered = hovered;
        if (_activeBanner is null && _dueReminderBanner is null)
        {
            return;
        }

        if (hovered)
        {
            _bannerTimeoutTimer.Stop();
        }
        else
        {
            _bannerTimeoutTimer.Interval = TimeSpan.FromSeconds(2.5);
            _bannerTimeoutTimer.Start();
        }
    }

    public void RefreshNow()
    {
        if (_listenerConnected && _mirrorEnabled)
        {
            _ = SyncWindowsNotificationsAsync(triggerBannerOnNew: false);
        }
        CheckDueReminders();
    }

    public void AddReminder(string title, int delayMinutes)
    {
        string cleanTitle = string.IsNullOrWhiteSpace(title) ? "Reminder" : title.Trim();
        int mins = Math.Clamp(delayMinutes, 1, 1440);
        var item = new ReminderItem(
            Guid.NewGuid(),
            cleanTitle,
            DateTimeOffset.Now.AddMinutes(mins),
            IsTriggered: false,
            IsDone: false);

        _reminders.Add(item);
        SaveReminders();
        RescheduleReminderTimer();
        PublishFeed();
    }

    public void SnoozeReminder(Guid id, int minutes = 5)
    {
        int idx = _reminders.FindIndex(r => r.Id == id);
        if (idx < 0) return;

        ReminderItem existing = _reminders[idx];
        _reminders[idx] = existing with
        {
            DueAt = DateTimeOffset.Now.AddMinutes(Math.Clamp(minutes, 1, 120)),
            IsTriggered = false,
            IsDone = false
        };

        if (_dueReminderBanner?.Id == id)
        {
            _dueReminderBanner = null;
            _bannerTimeoutTimer.Stop();
            if (TryDequeueNextBanner())
            {
                SaveReminders();
                RescheduleReminderTimer();
                return;
            }
        }

        SaveReminders();
        RescheduleReminderTimer();
        PublishFeed();
    }

    public void CompleteReminder(Guid id)
    {
        int idx = _reminders.FindIndex(r => r.Id == id);
        if (idx < 0) return;

        _reminders[idx] = _reminders[idx] with { IsDone = true, IsTriggered = true };
        if (_dueReminderBanner?.Id == id)
        {
            _dueReminderBanner = null;
            _bannerTimeoutTimer.Stop();
            if (TryDequeueNextBanner())
            {
                SaveReminders();
                RescheduleReminderTimer();
                return;
            }
        }

        SaveReminders();
        RescheduleReminderTimer();
        PublishFeed();
    }

    public void DeleteReminder(Guid id)
    {
        _reminders.RemoveAll(r => r.Id == id);
        if (_dueReminderBanner?.Id == id)
        {
            _dueReminderBanner = null;
            _bannerTimeoutTimer.Stop();
            if (TryDequeueNextBanner())
            {
                SaveReminders();
                RescheduleReminderTimer();
                return;
            }
        }

        SaveReminders();
        RescheduleReminderTimer();
        PublishFeed();
    }

    public void DismissNotification(uint id)
    {
        MirroredNotification? target = _notifications.FirstOrDefault(n => n.Id == id);
        _notifications.RemoveAll(n => n.Id == id);

        if (target is not null && !target.IsLocalAlert && _listener is not null && _listenerConnected)
        {
            try { _listener.RemoveNotification(id); } catch { }
        }

        if (_activeBanner?.Id == id)
        {
            _activeBanner = null;
            _bannerTimeoutTimer.Stop();
            if (TryDequeueNextBanner())
            {
                return;
            }
        }

        PublishFeed();
    }

    public void OpenNotificationApp(uint id)
    {
        MirroredNotification? target = _notifications.FirstOrDefault(n => n.Id == id && !n.IsLocalAlert)
            ?? (_activeBanner?.Id == id && !_activeBanner.IsLocalAlert ? _activeBanner : null);
        if (target is null || string.IsNullOrWhiteSpace(target.AppUserModelId)) return;

        try
        {
            var startInfo = new ProcessStartInfo("explorer.exe") { UseShellExecute = true };
            startInfo.ArgumentList.Add($"shell:AppsFolder\\{target.AppUserModelId}");
            Process.Start(startInfo);
            DismissNotification(id);
        }
        catch (Exception ex)
        {
            AppLog.Write("Open notification app", ex);
        }
    }

    public void ClearAllNotifications()
    {
        if (_listener is not null && _listenerConnected)
        {
            foreach (MirroredNotification n in _notifications.Where(n => !n.IsLocalAlert).ToList())
            {
                try { _listener.RemoveNotification(n.Id); } catch { }
            }
        }

        _notifications.Clear();
        _bannerQueue.Clear();
        _activeBanner = null;
        _bannerTimeoutTimer.Stop();
        PublishFeed();
    }

    public void DismissActiveBanner()
    {
        _bannerTimeoutTimer.Stop();
        if (_activeBanner is null && _dueReminderBanner is null) return;
        _activeBanner = null;
        _dueReminderBanner = null;

        if (!TryDequeueNextBanner())
        {
            PublishFeed();
        }
    }

    public void PushTestNotification(string appName, string title, string body)
    {
        var item = new MirroredNotification(
            _nextLocalId++,
            string.IsNullOrWhiteSpace(appName) ? "MyNotch" : appName.Trim(),
            string.IsNullOrWhiteSpace(title) ? "Test Notification" : title.Trim(),
            string.IsNullOrWhiteSpace(body) ? "Mirrored inside the crystal notch banner." : body.Trim(),
            DateTimeOffset.Now,
            IsLocalAlert: true)
        {
            AppIcon = TryResolveCachedOrShellIcon(appName, null)
        };

        _notifications.Insert(0, item);
        if (_notifications.Count > 20) _notifications.RemoveRange(20, _notifications.Count - 20);

        if (_bannerEnabled && !_doNotDisturb)
        {
            EnqueueOrShowBanner(item);
        }
        else
        {
            PublishFeed();
        }
    }

    public void PushTestOtpNotification()
    {
        PushTestNotification(
            "Security",
            "Verification Code",
            "Your one-time login code is 482910. Valid for 5 minutes.");
    }

    private void OnWindowsNotificationChanged(UserNotificationListener sender, UserNotificationChangedEventArgs args)
    {
        if (_disposed || !_mirrorEnabled) return;
        _ = _dispatcher.InvokeAsync(() => _ = SyncWindowsNotificationsAsync(triggerBannerOnNew: args.ChangeKind == UserNotificationChangedKind.Added));
    }

    private async Task SyncWindowsNotificationsAsync(bool triggerBannerOnNew)
    {
        if (_disposed || _listener is null || !_listenerConnected || !_mirrorEnabled) return;
        if (_isSyncing)
        {
            _pendingResync = true;
            _pendingBannerTrigger |= triggerBannerOnNew;
            return;
        }
        _isSyncing = true;

        try
        {
            IReadOnlyList<UserNotification> native = await _listener.GetNotificationsAsync(NotificationKinds.Toast);
            var rebuilt = new List<MirroredNotification>();
            var newlyAdded = new List<MirroredNotification>();
            var liveNativeIds = new HashSet<uint>();

            // Keep active local test notifications first
            rebuilt.AddRange(_notifications.Where(n => n.IsLocalAlert));

            foreach (UserNotification u in native.OrderByDescending(x => x.CreationTime).ThenByDescending(x => x.Id).Take(16))
            {
                liveNativeIds.Add(u.Id);

                string appName = "Windows";
                try
                {
                    appName = u.AppInfo?.DisplayInfo?.DisplayName ?? "Windows";
                }
                catch { }

                var (title, body) = ExtractToastText(u.Notification);
                if (string.IsNullOrWhiteSpace(title) && string.IsNullOrWhiteSpace(body))
                {
                    title = appName;
                }

                string? aumid = null;
                try { aumid = u.AppInfo?.AppUserModelId; } catch { }

                SKImage? icon = await TryGetAppLogoAsync(u, appName);
                var item = new MirroredNotification(u.Id, appName, title, body, u.CreationTime, IsLocalAlert: false)
                {
                    AppIcon = icon,
                    AppUserModelId = aumid
                };
                rebuilt.Add(item);

                long tsTicks = u.CreationTime.UtcTicks;
                bool isNewOrUpdated = !_seenNotificationSnapshots.TryGetValue(u.Id, out var prevSnapshot) ||
                    !string.Equals(prevSnapshot.Title, title, StringComparison.Ordinal) ||
                    !string.Equals(prevSnapshot.Body, body, StringComparison.Ordinal);

                if (triggerBannerOnNew && isNewOrUpdated)
                {
                    newlyAdded.Add(item);
                }
                _seenNotificationSnapshots[u.Id] = (title, body, tsTicks);
            }

            // Prune dismissed Windows toast IDs so memory stays tiny
            if (_seenNotificationSnapshots.Count > 64)
            {
                foreach (uint staleId in _seenNotificationSnapshots.Keys.Where(id => !liveNativeIds.Contains(id)).ToList())
                {
                    _seenNotificationSnapshots.Remove(staleId);
                }
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed) return;

                bool feedChanged = HasFeedChanged(rebuilt);
                _notifications.Clear();
                _notifications.AddRange(rebuilt.Take(20));

                // Refresh active banner in-place if Windows updated the same toast ID's text
                if (_activeBanner is not null && !_activeBanner.IsLocalAlert)
                {
                    MirroredNotification? refreshedActive = _notifications.FirstOrDefault(n => n.Id == _activeBanner.Id);
                    if (refreshedActive is not null &&
                        (!string.Equals(refreshedActive.Title, _activeBanner.Title, StringComparison.Ordinal) ||
                         !string.Equals(refreshedActive.Body, _activeBanner.Body, StringComparison.Ordinal)))
                    {
                        _activeBanner = refreshedActive;
                        feedChanged = true;
                    }
                }

                if (newlyAdded.Count > 0 && _bannerEnabled && !_doNotDisturb)
                {
                    // Queue oldest-to-newest so rapid arrivals play in natural order
                    for (int i = newlyAdded.Count - 1; i >= 0; i--)
                    {
                        EnqueueOrShowBanner(newlyAdded[i]);
                    }
                }
                else if (feedChanged)
                {
                    PublishFeed();
                }
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Sync Windows notifications", ex);
        }
        finally
        {
            _isSyncing = false;
            if (_pendingResync && !_disposed && _listenerConnected && _mirrorEnabled)
            {
                bool trigger = _pendingBannerTrigger;
                _pendingResync = false;
                _pendingBannerTrigger = false;
                _ = SyncWindowsNotificationsAsync(triggerBannerOnNew: trigger);
            }
        }
    }

    private bool HasFeedChanged(List<MirroredNotification> next)
    {
        int nextCount = Math.Min(20, next.Count);
        if (nextCount != _notifications.Count) return true;
        for (int i = 0; i < nextCount; i++)
        {
            if (_notifications[i].Id != next[i].Id ||
                !string.Equals(_notifications[i].AppName, next[i].AppName, StringComparison.Ordinal) ||
                !string.Equals(_notifications[i].Title, next[i].Title, StringComparison.Ordinal) ||
                !string.Equals(_notifications[i].Body, next[i].Body, StringComparison.Ordinal) ||
                _notifications[i].Timestamp != next[i].Timestamp ||
                (_notifications[i].AppIcon is null) != (next[i].AppIcon is null))
            {
                return true;
            }
        }
        return false;
    }

    private void EnqueueOrShowBanner(MirroredNotification item)
    {
        // Deduplicate rapid repeats of the exact same notification within 4 seconds
        DateTimeOffset now = DateTimeOffset.Now;
        string fingerprint = $"{item.AppName}|{item.Title}|{item.Body}";
        if (_recentBannerFingerprints.TryGetValue(fingerprint, out DateTimeOffset lastShown) &&
            (now - lastShown).TotalSeconds < 4.0)
        {
            PublishFeed();
            return;
        }
        _recentBannerFingerprints[fingerprint] = now;

        // Clean stale fingerprints occasionally
        if (_recentBannerFingerprints.Count > 32)
        {
            foreach (string key in _recentBannerFingerprints
                .Where(kv => (now - kv.Value).TotalSeconds > 15.0)
                .Select(kv => kv.Key)
                .ToList())
            {
                _recentBannerFingerprints.Remove(key);
            }
        }

        // OTP notifications preempt standard banners so verification codes appear immediately
        bool isOtp = OtpCodeExtractor.TryExtract(item.Title, item.Body, out string otpCode);
        if (isOtp)
        {
            TryCopyOtpToClipboard(otpCode);
            ShowBanner(item, null, isOtp: true);
            return;
        }

        if (_activeBanner is not null || _dueReminderBanner is not null)
        {
            if (_bannerQueue.Count < 4)
            {
                _bannerQueue.Enqueue(item);
            }
            PublishFeed();
            return;
        }

        ShowBanner(item, null, isOtp: false);
    }

    private void AdvanceOrDismissBanner()
    {
        if (_bannerHovered)
        {
            _bannerTimeoutTimer.Stop();
            return;
        }

        DismissActiveBanner();
    }

    private bool TryDequeueNextBanner()
    {
        if (_bannerQueue.Count == 0)
        {
            return false;
        }

        MirroredNotification next = _bannerQueue.Dequeue();
        bool isOtp = OtpCodeExtractor.TryExtract(next.Title, next.Body, out _);
        ShowBanner(next, null, isOtp);
        return true;
    }

    private void TryCopyOtpToClipboard(string otpCode)
    {
        if (string.IsNullOrWhiteSpace(otpCode)) return;
        try
        {
            System.Windows.Clipboard.SetText(otpCode);
            OtpAutoCopied?.Invoke(otpCode);
        }
        catch (Exception ex)
        {
            AppLog.Write("Auto-copy OTP to clipboard", ex);
        }
    }

    private static (string Title, string Body) ExtractToastText(Notification notification)
    {
        try
        {
            NotificationBinding? binding =
                notification.Visual?.GetBinding(KnownNotificationBindings.ToastGeneric)
                ?? notification.Visual?.Bindings?.FirstOrDefault();
            if (binding is null) return (string.Empty, string.Empty);

            IReadOnlyList<AdaptiveNotificationText> rawElements = binding.GetTextElements();
            var lines = new List<string>(rawElements.Count);
            foreach (AdaptiveNotificationText el in rawElements)
            {
                string clean = NormalizeNotificationLine(el.Text);
                if (!string.IsNullOrEmpty(clean))
                {
                    lines.Add(clean);
                }
            }

            string title = lines.Count > 0 ? lines[0] : string.Empty;
            string body = lines.Count > 1
                ? string.Join(" · ", lines.Skip(1))
                : string.Empty;
            return (title, body);
        }
        catch
        {
            return (string.Empty, string.Empty);
        }
    }

    private static string NormalizeNotificationLine(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return string.Empty;

        string[] parts = raw.Split(new[] { "\r\n", "\n", "\r" }, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0) return string.Empty;

        var sb = new System.Text.StringBuilder(raw.Length);
        for (int p = 0; p < parts.Length; p++)
        {
            if (p > 0 && sb.Length > 0)
            {
                sb.Append(" · ");
            }
            string part = parts[p];
            bool lastWasSpace = false;
            foreach (char c in part)
            {
                if (c < ' ')
                {
                    if (c == '\t' && !lastWasSpace && sb.Length > 0)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                    continue;
                }
                if (c == ' ')
                {
                    if (!lastWasSpace)
                    {
                        sb.Append(' ');
                        lastWasSpace = true;
                    }
                }
                else
                {
                    sb.Append(c);
                    lastWasSpace = false;
                }
            }
        }
        return sb.ToString().Trim();
    }

    private async Task<SKImage?> TryGetAppLogoAsync(UserNotification u, string appName)
    {
        string? aumid = null;
        try { aumid = u.AppInfo?.AppUserModelId; } catch { }

        string cacheKey = !string.IsNullOrWhiteSpace(aumid) ? aumid : appName;
        if (_iconCache.TryGetValue(cacheKey, out SKImage? cached))
        {
            return cached;
        }

        SKImage? builtin = TryRenderBuiltinBrandIcon(appName);
        if (builtin is not null)
        {
            _iconCache[cacheKey] = builtin;
            return builtin;
        }

        // 1. Official Windows Toast AppInfo DisplayInfo logo (works for UWP / Store apps like WhatsApp)
        try
        {
            RandomAccessStreamReference? logoRef = u.AppInfo?.DisplayInfo?.GetLogo(new Size(96, 96));
            if (logoRef is not null)
            {
                using IRandomAccessStreamWithContentType stream = await logoRef.OpenReadAsync();
                using var reader = new DataReader(stream);
                uint len = (uint)Math.Min(stream.Size, 524_288);
                if (len > 0)
                {
                    await reader.LoadAsync(len);
                    byte[] bytes = new byte[len];
                    reader.ReadBytes(bytes);

                    using var rawBmp = SKBitmap.Decode(bytes);
                    SKImage? normalized = rawBmp is not null ? NormalizeExtractedIconBitmap(rawBmp) : null;
                    if (normalized is not null)
                    {
                        _iconCache[cacheKey] = normalized;
                        return normalized;
                    }
                }
            }
        }
        catch { }

        // 2. Shell AppsFolder (works for Store/MSIX/PWA/StartMenu AUMID) + 3. Running Process EXE icon fallback
        SKImage? fallback = TryResolveCachedOrShellIcon(appName, aumid);
        if (fallback is not null)
        {
            _iconCache[cacheKey] = fallback;
        }
        return fallback;
    }

    private readonly Dictionary<string, long> _iconNegCache = new(StringComparer.OrdinalIgnoreCase);

    private SKImage? TryResolveCachedOrShellIcon(string appName, string? aumid)
    {
        string cacheKey = !string.IsNullOrWhiteSpace(aumid) ? aumid : appName;
        if (_iconCache.TryGetValue(cacheKey, out SKImage? cached))
        {
            return cached;
        }

        long now = Environment.TickCount64;
        if (_iconNegCache.TryGetValue(cacheKey, out long expiry) && now < expiry)
        {
            return null;
        }

        SKImage? extracted = TryRenderBuiltinBrandIcon(appName);
        if (extracted is null && !string.IsNullOrWhiteSpace(aumid))
        {
            extracted = TryExtractShellAppsFolderIcon(aumid, 96);
        }

        extracted ??= TryExtractRunningProcessIcon(appName, aumid, 64);

        if (extracted is not null)
        {
            _iconNegCache.Remove(cacheKey);
            _iconCache[cacheKey] = extracted;
        }
        else if (!string.IsNullOrWhiteSpace(cacheKey))
        {
            if (_iconNegCache.Count >= 64)
            {
                _iconNegCache.Clear();
            }
            _iconNegCache[cacheKey] = now + 300_000L;
        }
        return extracted;
    }

    private static SKImage? TryRenderBuiltinBrandIcon(string appName)
    {
        if (string.IsNullOrWhiteSpace(appName)) return null;
        if (appName.Contains("Codex", StringComparison.OrdinalIgnoreCase) ||
            appName.Contains("OpenAI", StringComparison.OrdinalIgnoreCase))
        {
            try
            {
                using var surface = SKSurface.Create(new SKImageInfo(64, 64, SKColorType.Bgra8888, SKAlphaType.Premul));
                if (surface is null) return null;
                surface.Canvas.Clear(SKColors.Transparent);
                MyNotch.Rendering.NotchRenderer.DrawCodexCloudIcon(surface.Canvas, new SKRect(3f, 3f, 61f, 61f), 255);
                return surface.Snapshot();
            }
            catch { }
        }
        return null;
    }

    private static unsafe SKImage? TryExtractShellAppsFolderIcon(string aumid, int size)
    {
        nint factoryPtr = 0;
        nint hBitmap = 0;
        try
        {
            Guid iid = new("bcc18b79-ba16-442f-80c4-8a59c30c463b"); // IShellItemImageFactory
            int hr = SHCreateItemFromParsingName($@"shell:AppsFolder\{aumid}", 0, ref iid, out factoryPtr);
            if (hr != 0 || factoryPtr == 0)
            {
                return null;
            }

            var vtbl = *(nint**)factoryPtr;
            var getImage = (delegate* unmanaged[Stdcall]<nint, SIZE, int, out nint, int>)vtbl[3];
            const int SIIGBF_BIGGERSIZEOK = 0x01;
            const int SIIGBF_ICONONLY = 0x04;
            hr = getImage(factoryPtr, new SIZE { cx = size, cy = size }, SIIGBF_ICONONLY | SIIGBF_BIGGERSIZEOK, out hBitmap);
            if (hr != 0 || hBitmap == 0)
            {
                return null;
            }

            return ConvertHBitmapToSkImage(hBitmap);
        }
        catch
        {
            return null;
        }
        finally
        {
            if (hBitmap != 0) DeleteObject(hBitmap);
            if (factoryPtr != 0) Marshal.Release(factoryPtr);
        }
    }

    private static SKImage? TryExtractRunningProcessIcon(string appName, string? aumid, int size)
    {
        if (string.IsNullOrWhiteSpace(appName) && string.IsNullOrWhiteSpace(aumid))
        {
            return null;
        }

        string needle = NormalizeAppToken(appName);
        string aumidNeedle = NormalizeAppToken(aumid ?? string.Empty);

        try
        {
            foreach (Process p in Process.GetProcesses())
            {
                try
                {
                    string procToken = NormalizeAppToken(p.ProcessName);
                    if (procToken.Length < 2) continue;

                    bool match = (!string.IsNullOrEmpty(needle) &&
                                  (procToken.Contains(needle, StringComparison.Ordinal) ||
                                   needle.Contains(procToken, StringComparison.Ordinal))) ||
                                 (!string.IsNullOrEmpty(aumidNeedle) && aumidNeedle.Contains(procToken, StringComparison.Ordinal));
                    if (!match) continue;

                    string? exePath = p.MainModule?.FileName;
                    if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
                    {
                        SKImage? img = TryExtractExeIcon(exePath, size);
                        if (img is not null) return img;
                    }
                }
                catch { }
                finally
                {
                    p.Dispose();
                }
            }
        }
        catch { }

        return null;
    }

    private static string NormalizeAppToken(string value)
    {
        if (string.IsNullOrWhiteSpace(value)) return string.Empty;
        Span<char> buf = stackalloc char[Math.Min(value.Length, 64)];
        int len = 0;
        foreach (char ch in value)
        {
            if (char.IsLetterOrDigit(ch))
            {
                buf[len++] = char.ToLowerInvariant(ch);
                if (len == buf.Length) break;
            }
        }
        return new string(buf[..len]);
    }

    private static unsafe SKImage? TryExtractExeIcon(string exePath, int size)
    {
        nint hIcon = 0;
        try
        {
            if (PrivateExtractIcons(exePath, 0, size, size, out nint extractedIcon, out _, 1, 0) > 0 && extractedIcon != 0)
            {
                hIcon = extractedIcon;
            }
        }
        catch { }

        if (hIcon == 0)
        {
            var shfi = new SHFILEINFO();
            const uint SHGFI_ICON = 0x000000100;
            const uint SHGFI_LARGEICON = 0x000000000;
            if (SHGetFileInfo(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON) == 0 || shfi.hIcon == 0)
            {
                return null;
            }
            hIcon = shfi.hIcon;
        }

        try
        {
            var bmpInfo = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = size,
                    biHeight = -size,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            nint screenDc = GetDC(0);
            nint memDc = CreateCompatibleDC(screenDc);
            nint hDib = CreateDIBSection(memDc, ref bmpInfo, 0, out nint bitsPtr, 0, 0);
            if (screenDc != 0) ReleaseDC(0, screenDc);

            if (memDc == 0 || hDib == 0 || bitsPtr == 0)
            {
                if (hDib != 0) DeleteObject(hDib);
                if (memDc != 0) DeleteDC(memDc);
                return null;
            }

            nint oldBmp = SelectObject(memDc, hDib);
            try
            {
                int byteLen = size * size * 4;
                new Span<byte>((void*)bitsPtr, byteLen).Clear();
                DrawIconEx(memDc, 0, 0, hIcon, size, size, 0, 0, 0x0003);

                using var skBmp = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Unpremul));
                System.Buffer.MemoryCopy((void*)bitsPtr, (void*)skBmp.GetPixels(), byteLen, byteLen);
                EnsureNonZeroAlphaIfDrawn(skBmp);
                return NormalizeExtractedIconBitmap(skBmp);
            }
            finally
            {
                SelectObject(memDc, oldBmp);
                DeleteObject(hDib);
                DeleteDC(memDc);
            }
        }
        finally
        {
            DestroyIcon(hIcon);
        }
    }

    private static unsafe SKImage? ConvertHBitmapToSkImage(nint hBitmap)
    {
        if (GetObject(hBitmap, Marshal.SizeOf<BITMAP>(), out BITMAP bm) == 0 || bm.bmWidth <= 0 || bm.bmHeight <= 0)
        {
            return null;
        }

        int w = bm.bmWidth;
        int h = bm.bmHeight;
        using var skBmp = new SKBitmap(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));

        var bi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = w,
                biHeight = -h,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };

        nint hdc = GetDC(0);
        try
        {
            int scanlines = GetDIBits(hdc, hBitmap, 0, (uint)h, skBmp.GetPixels(), ref bi, 0);
            if (scanlines == 0)
            {
                return null;
            }
            EnsureNonZeroAlphaIfDrawn(skBmp);
            return NormalizeExtractedIconBitmap(skBmp);
        }
        finally
        {
            if (hdc != 0) ReleaseDC(0, hdc);
        }
    }

    private static unsafe SKImage? NormalizeExtractedIconBitmap(SKBitmap raw)
    {
        if (raw.Width <= 0 || raw.Height <= 0) return null;
        SKBitmap? ownedBgra = null;
        SKBitmap src = raw;
        if (raw.ColorType != SKColorType.Bgra8888)
        {
            ownedBgra = raw.Copy(SKColorType.Bgra8888);
            if (ownedBgra is null) return SKImage.FromBitmap(raw);
            src = ownedBgra;
        }

        try
        {
            int w = src.Width;
            int h = src.Height;
            byte* ptr = (byte*)src.GetPixels();
            if (ptr == null) return null;

            int opaqueCount = 0;
            double lumSum = 0;
            double chromaSum = 0;
            int minX = w, minY = h, maxX = -1, maxY = -1;
            for (int y = 0; y < h; y++)
            {
                byte* row = ptr + y * w * 4;
                for (int x = 0; x < w; x++)
                {
                    byte a = row[x * 4 + 3];
                    if (a > 14)
                    {
                        if (x < minX) minX = x;
                        if (x > maxX) maxX = x;
                        if (y < minY) minY = y;
                        if (y > maxY) maxY = y;
                        if (a > 40)
                        {
                            byte b = row[x * 4 + 0];
                            byte g = row[x * 4 + 1];
                            byte r = row[x * 4 + 2];
                            double invA = 255.0 / a;
                            double nr = Math.Min(255.0, r * invA);
                            double ng = Math.Min(255.0, g * invA);
                            double nb = Math.Min(255.0, b * invA);
                            lumSum += (0.2126 * nr + 0.7152 * ng + 0.0722 * nb) / 255.0;
                            chromaSum += (Math.Max(nr, Math.Max(ng, nb)) - Math.Min(nr, Math.Min(ng, nb))) / 255.0;
                            opaqueCount++;
                        }
                    }
                }
            }

            int cropW = maxX - minX + 1;
            int cropH = maxY - minY + 1;
            if (cropW <= 0 || cropH <= 0 || Math.Max(cropW, cropH) < 8)
            {
                return null;
            }

            bool liftDarkMonochrome = opaqueCount > 0 &&
                                      (lumSum / opaqueCount) < 0.22 &&
                                      (chromaSum / opaqueCount) < 0.14;

            // Detect whether corners inside the cropped icon are already opaque (full-bleed squircle) or transparent silhouette
            int ox = Math.Min(minX + Math.Max(1, cropW / 12), maxX);
            int rx = Math.Max(minX, maxX - Math.Max(1, cropW / 12));
            int oy = Math.Min(minY + Math.Max(1, cropH / 12), maxY);
            int by = Math.Max(minY, maxY - Math.Max(1, cropH / 12));
            int opaqueCorners = 0;
            if (ptr[(oy * w + ox) * 4 + 3] >= 180) opaqueCorners++;
            if (ptr[(oy * w + rx) * 4 + 3] >= 180) opaqueCorners++;
            if (ptr[(by * w + ox) * 4 + 3] >= 180) opaqueCorners++;
            if (ptr[(by * w + rx) * 4 + 3] >= 180) opaqueCorners++;
            bool fullBleed = opaqueCorners >= 3;

            const int outSize = 64;
            float inner = fullBleed ? 64f : 52f;
            float scale = MathF.Min(inner / cropW, inner / cropH);
            float drawW = cropW * scale;
            float drawH = cropH * scale;
            float dstX = (outSize - drawW) * 0.5f;
            float dstY = (outSize - drawH) * 0.5f;

            using var srcImg = SKImage.FromBitmap(src);
            using var surface = SKSurface.Create(new SKImageInfo(outSize, outSize, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surface is null) return SKImage.FromBitmap(src);

            surface.Canvas.Clear(SKColors.Transparent);
            using var paint = new SKPaint { IsAntialias = true };
            if (liftDarkMonochrome && !fullBleed)
            {
                paint.ColorFilter = SKColorFilter.CreateBlendMode(new SKColor(244, 244, 245), SKBlendMode.SrcIn);
            }
            surface.Canvas.DrawImage(
                srcImg,
                new SKRect(minX, minY, maxX + 1, maxY + 1),
                new SKRect(dstX, dstY, dstX + drawW, dstY + drawH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear),
                paint);
            return surface.Snapshot();
        }
        finally
        {
            ownedBgra?.Dispose();
        }
    }

    private static unsafe void EnsureNonZeroAlphaIfDrawn(SKBitmap bmp)
    {
        byte* ptr = (byte*)bmp.GetPixels();
        int totalPixels = bmp.Width * bmp.Height;
        bool hasAnyAlpha = false;
        bool hasAnyRgb = false;
        for (int i = 0; i < totalPixels; i++)
        {
            byte* px = ptr + i * 4;
            if (px[3] != 0) { hasAnyAlpha = true; break; }
            if ((px[0] | px[1] | px[2]) != 0) hasAnyRgb = true;
        }

        if (!hasAnyAlpha && hasAnyRgb)
        {
            for (int i = 0; i < totalPixels; i++)
            {
                ptr[i * 4 + 3] = 255;
            }
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SIZE { public int cx, cy; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAP
    {
        public int bmType, bmWidth, bmHeight, bmWidthBytes;
        public ushort bmPlanes, bmBitsPixel;
        public nint bmBits;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFO
    {
        public BITMAPINFOHEADER bmiHeader;
        public uint bmiColors;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct SHFILEINFO
    {
        public nint hIcon;
        public int iIcon;
        public uint dwAttributes;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)] public string szDisplayName;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 80)] public string szTypeName;
    }

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern int SHCreateItemFromParsingName(string pszPath, nint pbc, ref Guid riid, out nint ppv);

    [DllImport("shell32.dll", CharSet = CharSet.Unicode)]
    private static extern nint SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint PrivateExtractIcons(string lpszFile, int nIconIndex, int cxIcon, int cyIcon, out nint phicon, out uint piconid, uint nIcons, uint flags);

    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern int GetObject(nint h, int c, out BITMAP pv);
    [DllImport("gdi32.dll")] private static extern int GetDIBits(nint hdc, nint hbm, uint start, uint cLines, nint lpvBits, ref BITMAPINFO lpbmi, uint usage);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    private void CheckDueReminders()
    {
        if (_disposed) return;

        DateTimeOffset now = DateTimeOffset.Now;
        ReminderItem? newlyDue = null;
        bool changed = false;

        for (int i = 0; i < _reminders.Count; i++)
        {
            ReminderItem r = _reminders[i];
            if (!r.IsDone && !r.IsTriggered && r.DueAt <= now)
            {
                _reminders[i] = r with { IsTriggered = true };
                newlyDue ??= _reminders[i];
                changed = true;
            }
        }

        RescheduleReminderTimer();

        if (newlyDue is not null)
        {
            SaveReminders();
            ShowBanner(null, newlyDue, isOtp: false);
        }
        else if (changed)
        {
            SaveReminders();
            PublishFeed();
        }
    }

    private void RescheduleReminderTimer()
    {
        _nextReminderTimer.Stop();
        DateTimeOffset? nextDue = _reminders
            .Where(r => !r.IsDone && !r.IsTriggered)
            .OrderBy(r => r.DueAt)
            .Select(r => (DateTimeOffset?)r.DueAt)
            .FirstOrDefault();

        if (nextDue is null) return;

        TimeSpan delta = nextDue.Value - DateTimeOffset.Now;
        if (delta <= TimeSpan.Zero)
        {
            _nextReminderTimer.Interval = TimeSpan.FromMilliseconds(50);
        }
        else if (delta > TimeSpan.FromDays(1))
        {
            _nextReminderTimer.Interval = TimeSpan.FromHours(1);
        }
        else
        {
            _nextReminderTimer.Interval = delta;
        }
        _nextReminderTimer.Start();
    }

    private void ShowBanner(MirroredNotification? notif, ReminderItem? reminder, bool isOtp)
    {
        _activeBanner = notif;
        _dueReminderBanner = reminder;
        _bannerTimeoutTimer.Stop();

        if (!_bannerHovered)
        {
            double seconds = reminder is not null
                ? 8.5
                : isOtp
                    ? 10.0
                    : 5.5;
            _bannerTimeoutTimer.Interval = TimeSpan.FromSeconds(seconds);
            _bannerTimeoutTimer.Start();
        }

        PublishFeed(bannerTriggered: true);
    }

    private void PublishFeed(bool bannerTriggered = false)
    {
        Current = new NotificationFeedState(
            _listenerConnected,
            _listenerStatus,
            _notifications.ToArray(),
            _reminders.Where(r => !r.IsDone).OrderBy(r => r.DueAt).ToArray(),
            _activeBanner,
            _dueReminderBanner);

        FeedChanged?.Invoke(Current);
        if (bannerTriggered)
        {
            BannerTriggered?.Invoke(Current);
        }
    }

    private void LoadReminders()
    {
        try
        {
            if (!File.Exists(RemindersPath)) return;
            string json = File.ReadAllText(RemindersPath);
            List<ReminderItem>? loaded = JsonSerializer.Deserialize<List<ReminderItem>>(json, JsonOptions);
            if (loaded is not null)
            {
                _reminders.Clear();
                _reminders.AddRange(loaded.Where(r => !r.IsDone));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Load reminders", ex);
        }
    }

    private readonly object _remindersSaveLock = new();

    private void SaveReminders()
    {
        List<ReminderItem> snapshot = _reminders.Where(r => !r.IsDone).ToList();
        _ = Task.Run(() =>
        {
            lock (_remindersSaveLock)
            {
                try
                {
                    string? dir = Path.GetDirectoryName(RemindersPath);
                    if (!string.IsNullOrEmpty(dir)) Directory.CreateDirectory(dir);
                    string json = JsonSerializer.Serialize(snapshot, JsonOptions);
                    string tmpPath = RemindersPath + ".tmp";
                    File.WriteAllText(tmpPath, json);
                    File.Move(tmpPath, RemindersPath, overwrite: true);
                }
                catch (Exception ex)
                {
                    AppLog.Write("Save reminders", ex);
                }
            }
        });
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _nextReminderTimer.Stop();
        _bannerTimeoutTimer.Stop();
        _toastPollTimer.Stop();
        _bannerQueue.Clear();
        if (_listener is not null && _listenerConnected && _hasToastEventSubscription)
        {
            try { _listener.NotificationChanged -= OnWindowsNotificationChanged; } catch { }
        }
        foreach (SKImage img in _iconCache.Values)
        {
            img.Dispose();
        }
        _iconCache.Clear();
    }
}
