using System.Buffers;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using Microsoft.Win32;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Local zero-cloud PC Deck subsystem (TcpListener HTTP + RFC 6455 WebSocket, 0% CPU when off).
/// Implements short-lived 6-char QR pairing (/p/code), explicit Allow/Deny PC approval, SHA-256 hashed
/// persistent 256-bit device tokens, lock-free immutable telemetry snapshots, and a fullscreen landscape
/// PWA with multi-touch trackpad + double-tap drag, Unicode keyboard, media scrub, launcher, modes, and power.
/// </summary>
public sealed class PcDeckService : IDisposable
{
    private const int DefaultPort = 47821;
    private const long ShelfMaxUploadBytes = 512L * 1024L * 1024L;
    private const int ShelfMaxTextBytes = 1024 * 1024;
    private static readonly string DefaultStorePath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "pc_deck_devices.json");

    private sealed record PairedDeviceRecord(string Id, string Name, string TokenHash, DateTime CreatedUtc, DateTime LastSeenUtc, bool IsSaved = true);
    private sealed record ApprovedTokenEntry(string Token, string PollSecret, DateTime ExpiresUtc);
    private sealed class PairRateEntry { public int Count; public DateTime WindowStartUtc; }

    private sealed class PendingPairEntry
    {
        public required string RequestId { get; init; }
        public required string PollSecret { get; init; }
        public required string DeviceName { get; init; }
        public required string RemoteIp { get; init; }
        public required DateTime ExpiresUtc { get; init; }
        public string Status { get; set; } = "pending"; // pending | approved | denied
        public string? IssuedRawToken { get; set; }
    }

    private sealed class DeckAppSnapshot
    {
        public required string Key { get; init; }
        public required string Name { get; init; }
        public required bool Running { get; init; }
        public required bool Active { get; init; }
        public required bool Pinned { get; init; }
    }

    private sealed class DeckSnapshot
    {
        public static readonly DeckSnapshot Empty = new();
        public MediaState Media { get; init; } = MediaState.Empty;
        public SystemStatus Status { get; init; } = SystemStatus.Empty;
        public QuickControlsState Controls { get; init; } = QuickControlsState.Empty;
        public CallsPrivacyState Calls { get; init; } = CallsPrivacyState.Empty;
        public LauncherState Launcher { get; init; } = LauncherState.Empty;
        public byte[]? AlbumArtPng { get; init; }
        public int AlbumArtVersion { get; init; }
        public IReadOnlyList<DeckAppSnapshot> Apps { get; init; } = Array.Empty<DeckAppSnapshot>();
        public IReadOnlyDictionary<string, byte[]> AppIcons { get; init; } = new Dictionary<string, byte[]>();
        public IReadOnlyList<ShelfFileItem> ShelfFiles { get; init; } = Array.Empty<ShelfFileItem>();
    }

    private sealed class WsClient : IDisposable
    {
        public string Id { get; } = Guid.NewGuid().ToString("N")[..8];
        public string DeviceId { get; }
        public string DeviceName { get; }
        public TcpClient Tcp { get; }
        public NetworkStream Stream { get; }
        public SemaphoreSlim WriteLock { get; } = new(1, 1);
        private int _closed;
        private int _disposed;
        private int _leftHeld;
        private long _lastActivityTicks = DateTime.UtcNow.Ticks;

        public bool IsClosed => Volatile.Read(ref _closed) != 0;
        public DateTime LastActivityUtc => new(Volatile.Read(ref _lastActivityTicks), DateTimeKind.Utc);
        public void TouchActivity() => Volatile.Write(ref _lastActivityTicks, DateTime.UtcNow.Ticks);
        public void SetLeftButtonHeld(bool held) => Interlocked.Exchange(ref _leftHeld, held ? 1 : 0);
        public bool ConsumeLeftButtonHeld() => Interlocked.Exchange(ref _leftHeld, 0) != 0;

        public WsClient(TcpClient tcp, NetworkStream stream, string deviceId, string deviceName)
        {
            Tcp = tcp;
            Stream = stream;
            DeviceId = deviceId;
            DeviceName = deviceName;
        }

        public void MarkClosed() => Interlocked.Exchange(ref _closed, 1);

        public void Dispose()
        {
            MarkClosed();
            if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
            try { Stream.Dispose(); } catch { }
            try { Tcp.Dispose(); } catch { }
            try { WriteLock.Dispose(); } catch { }
        }
    }

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _telemetryTimer;
    private readonly string _storePath;
    private readonly ConcurrentDictionary<string, WsClient> _clients = new();
    private readonly ConcurrentDictionary<string, PairRateEntry> _pairFailures = new(StringComparer.Ordinal);
    private readonly List<PairedDeviceRecord> _devices = new();
    private readonly object _storeLock = new();
    private readonly object _pairLock = new();

    private TcpListener? _listener;
    private CancellationTokenSource? _cts;
    private int _boundPort = DefaultPort;
    private string _localIp = "127.0.0.1";
    private string _pairCode = string.Empty;
    private DateTime _pairCodeExpiresUtc = DateTime.MinValue;
    private string _prevPairCode = string.Empty;
    private DateTime _prevPairCodeExpiresUtc = DateTime.MinValue;
    private PendingPairEntry? _pendingPair;

    private bool _showQr;
    private bool _showTutorial;
    private bool _firewallBlocking;
    private int _firewallUacAutoPrompted;
    private string _statusNote = "Off until you turn it on";
    private DateTime _lastPingSentUtc = DateTime.MinValue;
    private int _netRefreshPending;
    private bool _disposed;

    // Immutable snapshots built exclusively on UI thread; lock-free reads from network threads
    private volatile DeckSnapshot _snap = DeckSnapshot.Empty;
    private MediaState _lastMedia = MediaState.Empty;
    private SystemStatus _lastStatus = SystemStatus.Empty;
    private QuickControlsState _lastControls = QuickControlsState.Empty;
    private CallsPrivacyState _lastCalls = CallsPrivacyState.Empty;
    private LauncherState _lastLauncher = LauncherState.Empty;
    private TaskbarSnapshot _lastTaskbar = TaskbarSnapshot.Empty;
    private IReadOnlyList<ShelfFileItem> _lastShelfFiles = Array.Empty<ShelfFileItem>();
    private byte[]? _lastArtPng;
    private int _lastArtVersion;
    private string _lastArtKey = string.Empty;
    private byte[]? _pwaIconPng;
    private byte[]? _pwaIcon512Png;
    private byte[]? _appleTouchIconPng;
    private volatile string _cachedClipboard = string.Empty;
    private static readonly System.Reflection.PropertyInfo? ShelfItemsProp =
        typeof(FileShelfState).GetProperties()
            .FirstOrDefault(p => typeof(IEnumerable<ShelfFileItem>).IsAssignableFrom(p.PropertyType));
    private static readonly string ShelfInboxDir = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.UserProfile),
        "Downloads",
        "MyNotch Phone");

    public PcDeckState Current { get; private set; } = PcDeckState.Off;

    public event Action<PcDeckState>? StateChanged;
    public event Action<PcDeckPendingApproval>? PairingApprovalRequested;
    public event Action? MediaPlayPauseRequested;
    public event Action? MediaNextRequested;
    public event Action? MediaPreviousRequested;
    public event Action<float>? MediaSeekRequested;
    public event Action<float>? VolumeSetRequested;
    public event Action<int>? BrightnessSetRequested;
    public event Action? VolumeMuteToggleRequested;
    public event Action? MicMuteToggleRequested;
    public event Action? ScreenshotRequested;
    public event Action? RecordToggleRequested;
    public event Action<string>? LaunchTaskbarAppRequested;
    public event Action<int>? LaunchPinnedSlotRequested;
    public event Action<string>? ShelfFileUploaded;

    public PcDeckService(Dispatcher dispatcher, string? storePathOverride = null)
    {
        _dispatcher = dispatcher;
        _storePath = string.IsNullOrWhiteSpace(storePathOverride) ? DefaultStorePath : storePathOverride;
        LoadDevices();

        _telemetryTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(950)
        };
        _telemetryTimer.Tick += (_, _) =>
        {
            CheckPairingExpiry();
            PruneAndPingClients();
            if (!_clients.IsEmpty && _listener is not null && !_disposed)
            {
                BroadcastTelemetry();
            }
        };

        try
        {
            SystemEvents.PowerModeChanged += OnPowerModeChanged;
            NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        }
        catch { }

        PublishState();
    }

    private void OnPowerModeChanged(object sender, PowerModeChangedEventArgs e)
    {
        if (e.Mode == PowerModes.Resume && _listener is not null && !_disposed)
        {
            ScheduleLanIpRefresh();
        }
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e)
    {
        if (_listener is not null && !_disposed)
        {
            ScheduleLanIpRefresh();
        }
    }

    private void ScheduleLanIpRefresh()
    {
        if (Interlocked.Exchange(ref _netRefreshPending, 1) != 0) return;
        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(900).ConfigureAwait(false);
                if (_disposed) return;
                string? freshIp = ResolveLocalLanIpv4();
                bool fw = NetworkFirewallHelper.IsInboundBlockedForCurrentApp();
                _ = _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || _listener is null) return;
                    bool changed = false;
                    if (!string.IsNullOrWhiteSpace(freshIp) && !string.Equals(freshIp, _localIp, StringComparison.Ordinal))
                    {
                        _localIp = freshIp;
                        _statusNote = $"Listening on {_localIp}:{_boundPort}";
                        changed = true;
                    }
                    if (_firewallBlocking != fw)
                    {
                        _firewallBlocking = fw;
                        changed = true;
                    }
                    if (changed) PublishState();
                });
            }
            catch { }
            finally
            {
                Interlocked.Exchange(ref _netRefreshPending, 0);
            }
        });
    }

    public void UpdateMedia(MediaState media)
    {
        _lastMedia = media;
        bool hasValidArt = media.AlbumArt is { Handle: not 0 };
        string artKey = $"{media.Title}|{media.Artist}|{(hasValidArt ? 1 : 0)}";
        if (!string.Equals(artKey, _lastArtKey, StringComparison.Ordinal))
        {
            _lastArtKey = artKey;
            _lastArtPng = EncodeSkImagePng(media.AlbumArt, 240);
            _lastArtVersion++;
        }
        RebuildSnapshot(broadcast: true);
    }

    public void UpdateSystemStatus(SystemStatus status)
    {
        _lastStatus = status;
        RebuildSnapshot(broadcast: false);
    }

    public void UpdateControls(QuickControlsState controls)
    {
        _lastControls = controls;
        RebuildSnapshot(broadcast: true);
    }

    public void UpdateCalls(CallsPrivacyState calls)
    {
        bool changedMute = _lastCalls.IsMicMuted != calls.IsMicMuted;
        _lastCalls = calls;
        RebuildSnapshot(broadcast: changedMute);
    }

    public void UpdateLauncher(LauncherState launcher)
    {
        _lastLauncher = launcher;
        RebuildSnapshot(broadcast: true);
    }

    public void UpdateTaskbar(TaskbarSnapshot taskbar)
    {
        _lastTaskbar = taskbar;
        RebuildSnapshot(broadcast: true);
    }

    public void UpdateShelf(FileShelfState shelf)
    {
        var list = new List<ShelfFileItem>();
        if (ShelfItemsProp?.GetValue(shelf) is IEnumerable<ShelfFileItem> items)
        {
            foreach (ShelfFileItem item in items)
            {
                if (!item.IsDirectory) list.Add(item);
            }
        }
        _lastShelfFiles = list;
        RebuildSnapshot(broadcast: true);
    }

    public void RecheckFirewall()
    {
        if (_disposed || _listener is null) return;
        _ = Task.Run(() => NetworkFirewallHelper.IsInboundBlockedForCurrentApp())
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || _disposed || _listener is null) return;
                bool fw = t.Result;
                _ = _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || _listener is null) return;
                    if (_firewallBlocking != fw)
                    {
                        _firewallBlocking = fw;
                        PublishState();
                    }
                });
            }, CancellationToken.None);
    }

    public bool HasConnectedClients => _listener is not null && !_clients.IsEmpty;

    public (bool Sent, int FileCount, string DeviceName) PushShelfToConnectedPhone()
    {
        if (_disposed || _listener is null || _clients.IsEmpty)
        {
            return (false, 0, string.Empty);
        }

        IReadOnlyList<ShelfFileItem> files = _snap.ShelfFiles;
        string deviceName = _clients.Values.FirstOrDefault()?.DeviceName ?? "Phone";
        if (files.Count == 0)
        {
            return (false, 0, deviceName);
        }

        string json = BuildShelfPushJson(files);
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        foreach (WsClient client in _clients.Values)
        {
            _ = SendTextFrameAsync(client, json, ct);
        }

        _statusNote = $"Pushed {files.Count} {(files.Count == 1 ? "file" : "files")} to {deviceName}";
        PublishState();
        return (true, files.Count, deviceName);
    }

    public void TogglePower()
    {
        if (_listener is not null) Stop();
        else Start();
    }

    public void EnsureQrOpen()
    {
        if (_disposed) return;
        bool wasRunning = _listener is not null;
        if (!wasRunning)
        {
            Start();
            if (_listener is null) return;
        }
        _showQr = true;
        _showTutorial = false;
        string? freshIp = ResolveLocalLanIpv4();
        if (!string.IsNullOrWhiteSpace(freshIp)) _localIp = freshIp;
        RefreshPairingCode();
        if (wasRunning)
        {
            MaybeAutoFixFirewallOnce();
            ScheduleLanIpRefresh();
        }
        PublishState();
    }

    public void ToggleQr()
    {
        bool wasRunning = _listener is not null;
        if (!wasRunning)
        {
            Start();
            if (_listener is null) return;
        }
        _showQr = wasRunning ? !_showQr : true;
        if (_showQr)
        {
            _showTutorial = false;
            string? freshIp = ResolveLocalLanIpv4();
            if (!string.IsNullOrWhiteSpace(freshIp)) _localIp = freshIp;
            RefreshPairingCode();
            if (wasRunning)
            {
                MaybeAutoFixFirewallOnce();
            }
            ScheduleLanIpRefresh();
        }
        PublishState();
    }

    public void HideQr()
    {
        if (!_showQr) return;
        _showQr = false;
        PublishState();
    }

    public void ToggleTutorial()
    {
        _showTutorial = !_showTutorial;
        if (_showTutorial) _showQr = false;
        PublishState();
    }

    public void ApprovePendingPairing(bool saveDevice = true)
    {
        PendingPairEntry? pending;
        string rawToken;
        lock (_pairLock)
        {
            pending = _pendingPair;
            if (pending is null || pending.Status != "pending") return;

            byte[] rawBytes = RandomNumberGenerator.GetBytes(32);
            rawToken = ToBase64Url(rawBytes);
            string hash = ComputeSha256Hex(rawToken);
            var rec = new PairedDeviceRecord(
                Id: Guid.NewGuid().ToString("N")[..8],
                Name: pending.DeviceName,
                TokenHash: hash,
                CreatedUtc: DateTime.UtcNow,
                LastSeenUtc: DateTime.UtcNow,
                IsSaved: saveDevice);

            lock (_storeLock)
            {
                _devices.RemoveAll(d => string.Equals(d.Name, rec.Name, StringComparison.OrdinalIgnoreCase));
                _devices.Insert(0, rec);
                if (_devices.Count > 8) _devices.RemoveRange(8, _devices.Count - 8);
                SaveDevices();
            }

            pending.IssuedRawToken = rawToken;
            pending.Status = "approved";
            _recentApprovedTokens[pending.RequestId] = new ApprovedTokenEntry(
                rawToken,
                pending.PollSecret,
                DateTime.UtcNow.AddSeconds(90));
            _pendingPair = null;
            _showQr = false;
            _pairCode = string.Empty;
            _pairCodeExpiresUtc = DateTime.MinValue;
            _statusNote = saveDevice ? $"Saved {pending.DeviceName}" : $"Connected {pending.DeviceName}";
        }
        PublishState();
    }

    public void SaveDevice(string deviceId)
    {
        bool updated = false;
        lock (_storeLock)
        {
            int idx = _devices.FindIndex(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0 && !_devices[idx].IsSaved)
            {
                _devices[idx] = _devices[idx] with { IsSaved = true };
                SaveDevices();
                updated = true;
            }
        }
        if (updated)
        {
            _statusNote = "Device saved for quick reconnect";
            PublishState();
        }
    }

    public void DenyPendingPairing()
    {
        lock (_pairLock)
        {
            if (_pendingPair is null) return;
            _pendingPair.Status = "denied";
            _pendingPair = null;
            _statusNote = "Pairing request declined";
        }
        PublishState();
    }

    public void RevokeDevice(string deviceId)
    {
        lock (_storeLock)
        {
            _devices.RemoveAll(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            SaveDevices();
        }
        foreach (WsClient client in _clients.Values)
        {
            if (string.Equals(client.DeviceId, deviceId, StringComparison.OrdinalIgnoreCase))
            {
                CloseAndRemoveClient(client);
            }
        }
        PublishState();
    }

    public void ForgetAllDevices()
    {
        lock (_storeLock)
        {
            _devices.Clear();
            SaveDevices();
        }
        foreach (WsClient client in _clients.Values)
        {
            CloseAndRemoveClient(client);
        }

        lock (_storeLock)
        {
            _devices.RemoveAll(d => !d.IsSaved);
        }
        _statusNote = "Cleared paired devices";
        PublishState();
    }

    private static (TcpListener? Listener, int Port, Exception? Error) BindResilientListener()
    {
        static IEnumerable<int> CandidatePorts()
        {
            for (int port = DefaultPort; port < DefaultPort + 12; port++) yield return port;
            for (int port = 18421; port <= 18432; port++) yield return port;
            yield return 0; // OS-assigned ephemeral port if WinNAT reserved both fixed ranges
        }

        Exception? lastErr = null;
        foreach (int port in CandidatePorts())
        {
            TcpListener? candidate = null;
            try
            {
                candidate = new TcpListener(IPAddress.Any, port);
                candidate.Start(32);
                int boundPort = ((IPEndPoint)candidate.LocalEndpoint).Port;
                return (candidate, boundPort, null);
            }
            catch (Exception ex)
            {
                lastErr = ex;
                try { candidate?.Stop(); } catch { }
            }
        }
        return (null, 0, lastErr);
    }

    private void MaybeAutoFixFirewallOnce()
    {
        CancellationToken serverCt = _cts?.Token ?? CancellationToken.None;
        _ = Task.Run(() => NetworkFirewallHelper.IsInboundBlockedForCurrentApp(), serverCt)
            .ContinueWith(t =>
            {
                if (!t.IsCompletedSuccessfully || _disposed || serverCt.IsCancellationRequested || _listener is null) return;
                bool blocked = t.Result;
                _ = _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || _listener is null) return;
                    if (_firewallBlocking != blocked)
                    {
                        _firewallBlocking = blocked;
                        PublishState();
                    }
                });
                if (blocked && Interlocked.CompareExchange(ref _firewallUacAutoPrompted, 1, 0) == 0)
                {
                    NetworkFirewallHelper.AllowCurrentAppViaUacOrOpenSettings(RecheckFirewall);
                }
            }, CancellationToken.None);
    }

    public void Start()
    {
        if (_disposed || _listener is not null) return;

        string? ip = ResolveLocalLanIpv4();
        if (string.IsNullOrWhiteSpace(ip))
        {
            _statusNote = "Connect to Wi-Fi / LAN first";
            PublishState();
            return;
        }
        _localIp = ip;

        var (listener, boundPort, lastErr) = BindResilientListener();
        if (listener is null)
        {
            _statusNote = $"Could not bind port: {lastErr?.Message ?? "busy"}";
            AppLog.Write("PcDeck bind failed", lastErr ?? new InvalidOperationException("No free port"));
            PublishState();
            return;
        }

        _listener = listener;
        _boundPort = boundPort;
        AppLog.Write("PcDeck", $"Listening on {_localIp}:{_boundPort}");

        bool hasSavedDevices;
        lock (_storeLock)
        {
            hasSavedDevices = _devices.Any(d => d.IsSaved);
        }

        _cts = new CancellationTokenSource();
        RefreshPairingCode();
        _showQr = !hasSavedDevices;
        _showTutorial = false;
        _firewallBlocking = false;
        _lastPingSentUtc = DateTime.UtcNow;
        _statusNote = hasSavedDevices
            ? $"Saved ready · {_localIp}:{_boundPort}"
            : $"Listening on {_localIp}:{_boundPort}";
        _telemetryTimer.Start();
        CancellationToken serverCt = _cts.Token;
        _ = Task.Run(() => AcceptLoopAsync(_listener, serverCt));
        MaybeAutoFixFirewallOnce();
        PublishState();
    }

    public void Stop()
    {
        _telemetryTimer.Stop();
        _showQr = false;
        lock (_pairLock)
        {
            _pairCode = string.Empty;
            _pairCodeExpiresUtc = DateTime.MinValue;
            _prevPairCode = string.Empty;
            _prevPairCodeExpiresUtc = DateTime.MinValue;
            if (_pendingPair is not null) _pendingPair.Status = "denied";
            _pendingPair = null;
        }

        try { _cts?.Cancel(); } catch { }
        try { _listener?.Stop(); } catch { }
        _listener = null;
        _cts?.Dispose();
        _cts = null;

        foreach (WsClient client in _clients.Values)
        {
            CloseAndRemoveClient(client);
        }

        lock (_storeLock)
        {
            _devices.RemoveAll(d => !d.IsSaved);
        }

        _firewallBlocking = false;
        _statusNote = "Off until you turn it on";
        PublishState();
    }

    private void RefreshPairingCode()
    {
        // 6-digit numeric code so mobile cameras & numeric keypads match NotchPixel Deck
        int num = RandomNumberGenerator.GetInt32(100000, 1000000);
        lock (_pairLock)
        {
            if (_showQr && !string.IsNullOrEmpty(_pairCode))
            {
                _prevPairCode = _pairCode;
                _prevPairCodeExpiresUtc = DateTime.UtcNow.AddSeconds(60);
            }
            _pairCode = num.ToString("D6");
            _pairCodeExpiresUtc = DateTime.UtcNow.AddSeconds(120);
        }
    }

    private void CheckPairingExpiry()
    {
        bool dirty = false;
        DateTime now = DateTime.UtcNow;
        lock (_pairLock)
        {
            if (_pendingPair is not null && now > _pendingPair.ExpiresUtc)
            {
                _pendingPair.Status = "denied";
                _pendingPair = null;
                dirty = true;
            }
            if (_showQr && !string.IsNullOrEmpty(_pairCode) && now > _pairCodeExpiresUtc)
            {
                RefreshPairingCode();
                dirty = true;
            }
        }
        foreach (var kv in _recentApprovedTokens)
        {
            if (now > kv.Value.ExpiresUtc) _recentApprovedTokens.TryRemove(kv.Key, out _);
        }
        if (dirty) PublishState();
    }

    private void PruneAndPingClients()
    {
        if (_clients.IsEmpty || _listener is null || _disposed) return;
        DateTime now = DateTime.UtcNow;
        bool anyRemoved = false;
        bool sendPing = (now - _lastPingSentUtc).TotalSeconds >= 15.0;
        if (sendPing) _lastPingSentUtc = now;

        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        foreach (WsClient client in _clients.Values)
        {
            if ((now - client.LastActivityUtc).TotalSeconds > 35.0)
            {
                CloseAndRemoveClient(client);
                anyRemoved = true;
                continue;
            }
            if (sendPing)
            {
                _ = SendRawFrameAsync(client, 0x9, Array.Empty<byte>(), ct);
            }
        }
        if (anyRemoved) PublishState();
    }

    private async Task AcceptLoopAsync(TcpListener listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                TcpClient tcp = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
                if (!IsLanOrLoopbackClient(tcp))
                {
                    tcp.Dispose();
                    continue;
                }
                tcp.NoDelay = true;
                tcp.ReceiveTimeout = 10000;
                tcp.SendTimeout = 60000;
                _ = Task.Run(() => HandleConnectionAsync(tcp, ct), ct);
            }
            catch (OperationCanceledException) { break; }
            catch (ObjectDisposedException) { break; }
            catch (Exception ex)
            {
                AppLog.Write("PcDeck accept", ex);
                await Task.Delay(200, ct).ConfigureAwait(false);
            }
        }
    }

    private static bool IsLanOrLoopbackClient(TcpClient tcp)
    {
        try
        {
            if (tcp.Client.RemoteEndPoint is not IPEndPoint ep) return false;
            IPAddress addr = ep.Address.IsIPv4MappedToIPv6 ? ep.Address.MapToIPv4() : ep.Address;
            if (addr.AddressFamily != AddressFamily.InterNetwork) return IPAddress.IsLoopback(addr);
            byte[] b = addr.GetAddressBytes();
            return b[0] == 127 ||
                   b[0] == 10 ||
                   (b[0] == 172 && b[1] >= 16 && b[1] <= 31) ||
                   (b[0] == 192 && b[1] == 168) ||
                   (b[0] == 169 && b[1] == 254);
        }
        catch
        {
            return false;
        }
    }

    private async Task HandleConnectionAsync(TcpClient tcp, CancellationToken ct)
    {
        NetworkStream stream = tcp.GetStream();
        try
        {
            using var hdrCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            hdrCts.CancelAfter(5000);
            (string? headerText, byte[] bodyLeftover) = await ReadHttpHeaderWithLeftoverAsync(stream, hdrCts.Token).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(headerText)) { tcp.Dispose(); return; }

            string[] lines = headerText.Split("\r\n", StringSplitOptions.RemoveEmptyEntries);
            if (lines.Length == 0) { tcp.Dispose(); return; }

            string[] reqParts = lines[0].Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (reqParts.Length < 2) { tcp.Dispose(); return; }

            string method = reqParts[0].ToUpperInvariant();
            ParsePathAndQuery(reqParts[1], out string path, out Dictionary<string, string> query);

            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            for (int i = 1; i < lines.Length; i++)
            {
                int colon = lines[i].IndexOf(':');
                if (colon > 0) headers[lines[i][..colon].Trim()] = lines[i][(colon + 1)..].Trim();
            }

            if (_firewallBlocking)
            {
                _ = _dispatcher.BeginInvoke(() =>
                {
                    if (!_disposed && _firewallBlocking)
                    {
                        _firewallBlocking = false;
                        PublishState();
                    }
                });
            }

            if (path == "/favicon.ico")
            {
                await WriteHttpAsync(stream, "204 No Content", "image/x-icon", Array.Empty<byte>(), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path == "/pwa-icon.png")
            {
                _pwaIconPng ??= BuildPwaIconPng(192);
                await WriteHttpAsync(stream, "200 OK", "image/png", _pwaIconPng, ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path == "/pwa-icon-512.png")
            {
                _pwaIcon512Png ??= BuildPwaIconPng(512);
                await WriteHttpAsync(stream, "200 OK", "image/png", _pwaIcon512Png, ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path == "/apple-touch-icon.png")
            {
                _appleTouchIconPng ??= BuildPwaIconPng(180);
                await WriteHttpAsync(stream, "200 OK", "image/png", _appleTouchIconPng, ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path == "/manifest.json")
            {
                string startUrl = query.TryGetValue("t", out string? qt) && !string.IsNullOrWhiteSpace(qt)
                    ? $"/?t={Uri.EscapeDataString(qt)}"
                    : "/";
                string manifest = $$"""
                {
                  "id": "/",
                  "name": "MyNotch Deck",
                  "short_name": "MyNotch",
                  "description": "Control media, trackpad, apps, and transfer files directly with your PC.",
                  "start_url": "{{startUrl}}",
                  "scope": "/",
                  "display": "standalone",
                  "orientation": "any",
                  "background_color": "#0D0F14",
                  "theme_color": "#0D0F14",
                  "icons": [
                    { "src": "/pwa-icon.png", "sizes": "192x192", "type": "image/png", "purpose": "any maskable" },
                    { "src": "/pwa-icon-512.png", "sizes": "512x512", "type": "image/png", "purpose": "any maskable" }
                  ]
                }
                """;
                await WriteHttpAsync(stream, "200 OK", "application/manifest+json; charset=utf-8", Encoding.UTF8.GetBytes(manifest), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            // Unauthenticated Step-1 QR entry: /p/<CODE>
            string remoteIp = (tcp.Client.RemoteEndPoint as IPEndPoint)?.Address.ToString() ?? "Wi-Fi";

            // Reject cross-origin state-changing POST requests from untrusted browser origins.
            if (method == "POST" && !IsSameOriginOrNoOrigin(headers))
            {
                await WriteHttpAsync(stream, "403 Forbidden", "application/json", "{\"error\":\"forbidden_origin\"}"u8.ToArray(), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path == "/logout" && method == "POST")
            {
                await WriteHttpAsync(
                    stream,
                    "200 OK",
                    "application/json",
                    "{\"ok\":true}"u8.ToArray(),
                    ct,
                    "Set-Cookie: np_tok=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0\r\n").ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path.StartsWith("/p/", StringComparison.OrdinalIgnoreCase) && method == "GET")
            {
                if (IsPairRateLimited(remoteIp))
                {
                    await WriteHttpAsync(stream, "429 Too Many Requests", "text/html; charset=utf-8",
                        Encoding.UTF8.GetBytes("<html><body style='background:#000;color:#f4f4f5;font-family:sans-serif;display:grid;place-items:center;height:100vh'><div>Too many attempts. Wait a minute and generate a fresh QR code in MyNotch.</div></body></html>"), ct).ConfigureAwait(false);
                    tcp.Dispose();
                    return;
                }
                string code = path[3..].Trim('/');
                if (!IsValidPairCode(code))
                {
                    RecordPairFailure(remoteIp);
                    await WriteHttpAsync(stream, "403 Forbidden", "text/html; charset=utf-8",
                        Encoding.UTF8.GetBytes("<html><body style='background:#000;color:#f4f4f5;font-family:sans-serif;display:grid;place-items:center;height:100vh'><div>Pairing code expired or invalid. Click + Add phone in MyNotch.</div></body></html>"), ct).ConfigureAwait(false);
                }
                else
                {
                    ResetPairFailures(remoteIp);
                    byte[] pairHtml = Encoding.UTF8.GetBytes(BuildPairingHtml(code));
                    await WriteHttpAsync(stream, "200 OK", "text/html; charset=utf-8", pairHtml, ct).ConfigureAwait(false);
                }
                tcp.Dispose();
                return;
            }

            // Step-2 pairing initiation: POST /pair-request?code=...
            if (path == "/pair-request" && method == "POST")
            {
                if (IsPairRateLimited(remoteIp))
                {
                    await WriteHttpAsync(stream, "429 Too Many Requests", "application/json", "{\"error\":\"rate_limited\"}"u8.ToArray(), ct).ConfigureAwait(false);
                    tcp.Dispose();
                    return;
                }
                string code = query.GetValueOrDefault("code", string.Empty);
                if (!IsValidPairCode(code))
                {
                    RecordPairFailure(remoteIp);
                    await WriteHttpAsync(stream, "403 Forbidden", "application/json", "{\"error\":\"expired\"}"u8.ToArray(), ct).ConfigureAwait(false);
                    tcp.Dispose();
                    return;
                }
                ResetPairFailures(remoteIp);

                string devName = query.TryGetValue("device", out string? dn) && !string.IsNullOrWhiteSpace(dn)
                    ? dn.Trim()
                    : GuessDeviceName(headers.GetValueOrDefault("User-Agent", string.Empty));
                if (devName.Length > 28) devName = devName[..28];

                PendingPairEntry entry;
                bool reuseExisting = false;
                lock (_pairLock)
                {
                    if (_pendingPair is { Status: "pending" } existing &&
                        string.Equals(existing.RemoteIp, remoteIp, StringComparison.Ordinal) &&
                        DateTime.UtcNow <= existing.ExpiresUtc &&
                        (existing.ExpiresUtc - DateTime.UtcNow).TotalSeconds > 35)
                    {
                        entry = existing;
                        reuseExisting = true;
                    }
                    else
                    {
                        entry = new PendingPairEntry
                        {
                            RequestId = Guid.NewGuid().ToString("N")[..12],
                            PollSecret = ToBase64Url(RandomNumberGenerator.GetBytes(16)),
                            DeviceName = devName,
                            RemoteIp = remoteIp,
                            ExpiresUtc = DateTime.UtcNow.AddSeconds(60)
                        };
                        _pendingPair = entry;
                    }
                }

                if (!reuseExisting)
                {
                    var approvalInfo = new PcDeckPendingApproval(entry.RequestId, entry.DeviceName, entry.RemoteIp, entry.ExpiresUtc);
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        PublishState();
                        PairingApprovalRequested?.Invoke(approvalInfo);
                    });
                }

                byte[] jsonBytes = SerializeJsonBytes(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("requestId", entry.RequestId);
                    w.WriteString("pollSecret", entry.PollSecret);
                    w.WriteString("pcName", Environment.MachineName);
                    w.WriteEndObject();
                });
                await WriteHttpAsync(stream, "200 OK", "application/json", jsonBytes, ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            // Step-3 pairing status polling: GET /pair-status?id=...&s=...
            if (path == "/pair-status" && method == "GET")
            {
                string reqId = query.GetValueOrDefault("id", string.Empty);
                string pollSecret = query.GetValueOrDefault("s", string.Empty);
                string status = "denied";
                string? rawTok = null;
                lock (_pairLock)
                {
                    if (_pendingPair is not null &&
                        string.Equals(_pendingPair.RequestId, reqId, StringComparison.Ordinal) &&
                        ConstantTimeStringEquals(_pendingPair.PollSecret, pollSecret))
                    {
                        status = _pendingPair.Status;
                        if (DateTime.UtcNow > _pendingPair.ExpiresUtc && status == "pending")
                        {
                            status = "denied";
                            _pendingPair.Status = "denied";
                        }
                    }
                }
                if (status == "denied" &&
                    _recentApprovedTokens.TryGetValue(reqId, out ApprovedTokenEntry? approved) &&
                    DateTime.UtcNow <= approved.ExpiresUtc &&
                    ConstantTimeStringEquals(approved.PollSecret, pollSecret))
                {
                    status = "approved";
                    rawTok = approved.Token;
                }
                byte[] jsonBytes = SerializeJsonBytes(w =>
                {
                    w.WriteStartObject();
                    w.WriteString("status", status);
                    if (rawTok is not null) w.WriteString("token", rawTok);
                    else w.WriteNull("token");
                    w.WriteEndObject();
                });
                string? extraHdr = status == "approved" && !string.IsNullOrEmpty(rawTok)
                    ? $"Set-Cookie: np_tok={rawTok}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000\r\n"
                    : null;
                await WriteHttpAsync(stream, "200 OK", "application/json", jsonBytes, ct, extraHdr).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            // All remaining endpoints (/, /ws, /art, /icon) REQUIRE a valid paired 256-bit device token
            PairedDeviceRecord? authDevice = AuthenticateRequest(query, headers);

            if (path == "/ws" &&
                headers.TryGetValue("Upgrade", out string? upg) &&
                string.Equals(upg, "websocket", StringComparison.OrdinalIgnoreCase) &&
                headers.TryGetValue("Sec-WebSocket-Key", out string? wsKey))
            {
                if (authDevice is null || !IsSameOriginOrNoOrigin(headers))
                {
                    await WriteHttpAsync(stream, "403 Forbidden", "text/plain", "Unauthorized"u8.ToArray(), ct).ConfigureAwait(false);
                    tcp.Dispose();
                    return;
                }

                tcp.ReceiveTimeout = 0; // Long-lived WS connection relies on Ping/Pong & cancellation
                string acceptKey = ComputeWebSocketAccept(wsKey);
                string handshake =
                    "HTTP/1.1 101 Switching Protocols\r\n" +
                    "Upgrade: websocket\r\n" +
                    "Connection: Upgrade\r\n" +
                    $"Sec-WebSocket-Accept: {acceptKey}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct).ConfigureAwait(false);

                var wsClient = new WsClient(tcp, stream, authDevice.Id, authDevice.Name);
                _clients[wsClient.Id] = wsClient;
                TouchDeviceLastSeen(authDevice.Id);
                _ = _dispatcher.BeginInvoke(PublishState);

                await SendTextFrameAsync(wsClient, BuildTelemetryJson(_snap), ct).ConfigureAwait(false);
                await WebSocketReadLoopAsync(wsClient, ct).ConfigureAwait(false);
                return;
            }

            if (path == "/auth-check")
            {
                string status = authDevice is not null ? "200 OK" : "403 Forbidden";
                byte[] body = Encoding.UTF8.GetBytes(authDevice is not null ? "{\"ok\":true}" : "{\"ok\":false}");
                string? extraHdr = authDevice is null ? "Set-Cookie: np_tok=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0\r\n" : null;
                await WriteHttpAsync(stream, status, "application/json", body, ct, extraHdr).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (path.StartsWith("/shelf/", StringComparison.Ordinal) && authDevice is null)
            {
                await WriteHttpAsync(stream, "401 Unauthorized", "application/json", "{\"ok\":false,\"error\":\"unauthorized\"}"u8.ToArray(), ct).ConfigureAwait(false);
                tcp.Dispose();
                return;
            }

            if (authDevice is null)
            {
                if (path == "/")
                {
                    bool hadRejectedToken = !string.IsNullOrWhiteSpace(ExtractRawToken(query, headers));
                    byte[] loginHtml = Encoding.UTF8.GetBytes(BuildWaitingOrScanHtml(hadRejectedToken));
                    string? clearCookie = hadRejectedToken ? "Set-Cookie: np_tok=; Path=/; HttpOnly; SameSite=Strict; Max-Age=0\r\n" : null;
                    await WriteHttpAsync(stream, "200 OK", "text/html; charset=utf-8", loginHtml, ct, clearCookie).ConfigureAwait(false);
                }
                else
                {
                    await WriteHttpAsync(stream, "403 Forbidden", "text/plain", "Unauthorized"u8.ToArray(), ct).ConfigureAwait(false);
                }
                tcp.Dispose();
                return;
            }

            if (path == "/")
            {
                string queryTok = query.TryGetValue("t", out string? qt) && !string.IsNullOrWhiteSpace(qt) ? qt.Trim() : string.Empty;
                string rawTok = !string.IsNullOrEmpty(queryTok) ? queryTok : (ExtractRawToken(query, headers) ?? string.Empty);
                byte[] html = Encoding.UTF8.GetBytes(BuildPwaHtml(queryTok));
                string? cookieHdr = !string.IsNullOrEmpty(rawTok)
                    ? $"Set-Cookie: np_tok={rawTok}; Path=/; HttpOnly; SameSite=Strict; Max-Age=2592000\r\n"
                    : null;
                await WriteHttpAsync(stream, "200 OK", "text/html; charset=utf-8", html, ct, cookieHdr).ConfigureAwait(false);
            }
            else if (path == "/art")
            {
                byte[]? art = _snap.AlbumArtPng;
                if (art is { Length: > 0 })
                    await WriteHttpAsync(stream, "200 OK", "image/png", art, ct).ConfigureAwait(false);
                else
                    await WriteHttpAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct).ConfigureAwait(false);
            }
            else if (path == "/icon" && query.TryGetValue("key", out string? appKey))
            {
                if (_snap.AppIcons.TryGetValue(appKey, out byte[]? iconPng) && iconPng.Length > 0)
                    await WriteHttpAsync(stream, "200 OK", "image/png", iconPng, ct).ConfigureAwait(false);
                else
                    await WriteHttpAsync(stream, "404 Not Found", "text/plain", Array.Empty<byte>(), ct).ConfigureAwait(false);
            }
            else if (path == "/shelf/list" && method == "GET")
            {
                await HandleShelfListAsync(stream, ct).ConfigureAwait(false);
            }
            else if ((path == "/shelf/download" || path.StartsWith("/shelf/download/", StringComparison.Ordinal)) &&
                     (method == "GET" || method == "HEAD"))
            {
                await HandleShelfDownloadAsync(tcp, stream, method, path, query, ct).ConfigureAwait(false);
            }
            else if (path == "/shelf/upload" && method == "POST")
            {
                await HandleShelfUploadAsync(tcp, stream, query, headers, bodyLeftover, ct).ConfigureAwait(false);
            }
            else if (path == "/shelf/text" && method == "POST")
            {
                await HandleShelfTextAsync(stream, headers, bodyLeftover, ct).ConfigureAwait(false);
            }
            else
            {
                await WriteHttpAsync(stream, "404 Not Found", "text/plain", "Not found"u8.ToArray(), ct).ConfigureAwait(false);
            }

            tcp.Dispose();
        }
        catch
        {
            try { tcp.Dispose(); } catch { }
        }
    }

    private readonly ConcurrentDictionary<string, ApprovedTokenEntry> _recentApprovedTokens = new(StringComparer.Ordinal);

    private static bool IsSameOriginOrNoOrigin(Dictionary<string, string> headers)
    {
        if (!headers.TryGetValue("Origin", out string? origin) || string.IsNullOrWhiteSpace(origin))
        {
            return true;
        }

        if (!Uri.TryCreate(origin.Trim(), UriKind.Absolute, out Uri? originUri) ||
            (originUri.Scheme != Uri.UriSchemeHttp && originUri.Scheme != Uri.UriSchemeHttps))
        {
            return false;
        }

        if (!headers.TryGetValue("Host", out string? hostHeader) || string.IsNullOrWhiteSpace(hostHeader))
        {
            return false;
        }

        if (!Uri.TryCreate($"{originUri.Scheme}://{hostHeader.Trim()}", UriKind.Absolute, out Uri? hostUri))
        {
            return false;
        }

        return string.Equals(originUri.Host, hostUri.Host, StringComparison.OrdinalIgnoreCase) &&
               originUri.Port == hostUri.Port;
    }

    private bool IsValidPairCode(string code)
    {
        string normalized = new(code.Where(char.IsDigit).ToArray());
        DateTime now = DateTime.UtcNow;
        lock (_pairLock)
        {
            if (!string.IsNullOrEmpty(_pairCode) &&
                now <= _pairCodeExpiresUtc &&
                ConstantTimeStringEquals(normalized, _pairCode))
            {
                return true;
            }
            return !string.IsNullOrEmpty(_prevPairCode) &&
                   now <= _prevPairCodeExpiresUtc &&
                   ConstantTimeStringEquals(normalized, _prevPairCode);
        }
    }

    private PairedDeviceRecord? AuthenticateRequest(Dictionary<string, string> query, Dictionary<string, string> headers)
    {
        string? raw = ExtractRawToken(query, headers);
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string hash = ComputeSha256Hex(raw);
        lock (_storeLock)
        {
            return _devices.FirstOrDefault(d => CryptographicOperations.FixedTimeEquals(
                Encoding.ASCII.GetBytes(d.TokenHash),
                Encoding.ASCII.GetBytes(hash)));
        }
    }

    private static string? ExtractRawToken(Dictionary<string, string> query, Dictionary<string, string> headers)
    {
        if (query.TryGetValue("t", out string? qt) && !string.IsNullOrWhiteSpace(qt)) return qt.Trim();
        if (headers.TryGetValue("Authorization", out string? auth) &&
            auth.StartsWith("Bearer ", StringComparison.OrdinalIgnoreCase))
        {
            return auth[7..].Trim();
        }
        if (headers.TryGetValue("Cookie", out string? cookieHeader))
        {
            foreach (string part in cookieHeader.Split(';', StringSplitOptions.RemoveEmptyEntries))
            {
                int eq = part.IndexOf('=');
                if (eq > 0 && string.Equals(part[..eq].Trim(), "np_tok", StringComparison.Ordinal))
                {
                    string val = Uri.UnescapeDataString(part[(eq + 1)..].Trim());
                    if (!string.IsNullOrWhiteSpace(val)) return val;
                }
            }
        }
        return null;
    }

    private static bool ConstantTimeStringEquals(string? a, string? b)
    {
        if (string.IsNullOrEmpty(a) || string.IsNullOrEmpty(b)) return false;
        byte[] ba = Encoding.UTF8.GetBytes(a);
        byte[] bb = Encoding.UTF8.GetBytes(b);
        return ba.Length == bb.Length && CryptographicOperations.FixedTimeEquals(ba, bb);
    }

    private bool IsPairRateLimited(string remoteIp)
    {
        if (!_pairFailures.TryGetValue(remoteIp, out PairRateEntry? entry)) return false;
        lock (entry)
        {
            if ((DateTime.UtcNow - entry.WindowStartUtc).TotalSeconds > 60)
            {
                entry.Count = 0;
                entry.WindowStartUtc = DateTime.UtcNow;
                return false;
            }
            return entry.Count >= 15;
        }
    }

    private void RecordPairFailure(string remoteIp)
    {
        PairRateEntry entry = _pairFailures.GetOrAdd(remoteIp, _ => new PairRateEntry { WindowStartUtc = DateTime.UtcNow });
        lock (entry)
        {
            if ((DateTime.UtcNow - entry.WindowStartUtc).TotalSeconds > 60)
            {
                entry.Count = 1;
                entry.WindowStartUtc = DateTime.UtcNow;
            }
            else
            {
                entry.Count++;
            }
        }
    }

    private void ResetPairFailures(string remoteIp) => _pairFailures.TryRemove(remoteIp, out _);

    private static byte[] SerializeJsonBytes(Action<Utf8JsonWriter> writeAction)
    {
        using var ms = new MemoryStream();
        using (var writer = new Utf8JsonWriter(ms))
        {
            writeAction(writer);
        }
        return ms.ToArray();
    }

    private void TouchDeviceLastSeen(string deviceId)
    {
        lock (_storeLock)
        {
            int idx = _devices.FindIndex(d => string.Equals(d.Id, deviceId, StringComparison.OrdinalIgnoreCase));
            if (idx >= 0)
            {
                _devices[idx] = _devices[idx] with { LastSeenUtc = DateTime.UtcNow };
                SaveDevices();
            }
        }
    }

    private async Task WebSocketReadLoopAsync(WsClient client, CancellationToken ct)
    {
        try
        {
            byte[] header = new byte[2];
            using var fragStream = new MemoryStream();
            bool inTextMessage = false;

            while (!ct.IsCancellationRequested && !client.IsClosed)
            {
                if (!await ReadExactAsync(client.Stream, header, 2, ct).ConfigureAwait(false)) break;

                bool fin = (header[0] & 0x80) != 0;
                int opcode = header[0] & 0x0F;
                bool masked = (header[1] & 0x80) != 0;
                long len = header[1] & 0x7F;

                if (len == 126)
                {
                    byte[] ext = new byte[2];
                    if (!await ReadExactAsync(client.Stream, ext, 2, ct).ConfigureAwait(false)) break;
                    len = (ext[0] << 8) | ext[1];
                }
                else if (len == 127)
                {
                    byte[] ext = new byte[8];
                    if (!await ReadExactAsync(client.Stream, ext, 8, ct).ConfigureAwait(false)) break;
                    len = 0;
                    for (int i = 0; i < 8; i++) len = (len << 8) | ext[i];
                }

                if (len < 0 || len > 64 * 1024) break;

                byte[] maskKey = new byte[4];
                if (masked && !await ReadExactAsync(client.Stream, maskKey, 4, ct).ConfigureAwait(false)) break;

                byte[] payload = len > 0 ? new byte[len] : Array.Empty<byte>();
                if (len > 0 && !await ReadExactAsync(client.Stream, payload, (int)len, ct).ConfigureAwait(false)) break;

                if (masked)
                {
                    for (int i = 0; i < payload.Length; i++) payload[i] ^= maskKey[i & 3];
                }

                client.TouchActivity();

                if (opcode == 0x8) break; // Close
                if (opcode == 0x9) // Ping -> Pong
                {
                    await SendRawFrameAsync(client, 0xA, payload, ct).ConfigureAwait(false);
                    continue;
                }
                if (opcode == 0xA) continue; // Pong heartbeat

                if (opcode == 0x1)
                {
                    if (fin)
                    {
                        if (payload.Length > 0) HandleClientCommand(client, Encoding.UTF8.GetString(payload));
                        inTextMessage = false;
                        fragStream.SetLength(0);
                    }
                    else
                    {
                        fragStream.SetLength(0);
                        if (payload.Length > 0) fragStream.Write(payload, 0, payload.Length);
                        inTextMessage = true;
                    }
                }
                else if (opcode == 0x0 && inTextMessage)
                {
                    if (fragStream.Length + payload.Length > 64 * 1024) break;
                    if (payload.Length > 0) fragStream.Write(payload, 0, payload.Length);
                    if (fin)
                    {
                        if (fragStream.Length > 0)
                        {
                            HandleClientCommand(client, Encoding.UTF8.GetString(fragStream.GetBuffer(), 0, (int)fragStream.Length));
                        }
                        inTextMessage = false;
                        fragStream.SetLength(0);
                    }
                }
            }
        }
        catch { }
        finally
        {
            CloseAndRemoveClient(client);
            _ = _dispatcher.BeginInvoke(PublishState);
        }
    }

    private void CloseAndRemoveClient(WsClient client)
    {
        if (client.ConsumeLeftButtonHeld())
        {
            try { SendMouseFlag(MOUSEEVENTF_LEFTUP); } catch { }
        }
        _clients.TryRemove(client.Id, out _);
        client.Dispose();
    }

    private void HandleClientCommand(WsClient client, string json)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(json);
            JsonElement root = doc.RootElement;
            if (!root.TryGetProperty("type", out JsonElement typeEl)) return;
            string type = typeEl.GetString() ?? string.Empty;

            switch (type)
            {
                case "mouse_move":
                {
                    int dx = (int)MathF.Round((float)(root.TryGetProperty("dx", out var x) ? x.GetDouble() : 0));
                    int dy = (int)MathF.Round((float)(root.TryGetProperty("dy", out var y) ? y.GetDouble() : 0));
                    if (dx != 0 || dy != 0) SendMouseMove(dx, dy);
                    break;
                }
                case "mouse_click":
                {
                    string btn = root.TryGetProperty("button", out var b) ? b.GetString() ?? "left" : "left";
                    SendMouseClick(btn);
                    break;
                }
                case "mouse_down":
                    client.SetLeftButtonHeld(true);
                    SendMouseFlag(MOUSEEVENTF_LEFTDOWN);
                    break;
                case "mouse_up":
                    if (client.ConsumeLeftButtonHeld()) SendMouseFlag(MOUSEEVENTF_LEFTUP);
                    break;
                case "mouse_scroll":
                {
                    int dy = (int)MathF.Round((float)(root.TryGetProperty("dy", out var d) ? d.GetDouble() : 0));
                    if (dy != 0) SendMouseWheel(dy);
                    break;
                }
                case "type_text":
                {
                    string text = root.TryGetProperty("text", out var t) ? t.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrEmpty(text)) SendUnicodeText(text);
                    break;
                }
                case "key_tap":
                {
                    string key = root.TryGetProperty("key", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                    ExecuteNamedKey(key);
                    break;
                }
                case "media":
                {
                    string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? string.Empty : string.Empty;
                    float ratio = root.TryGetProperty("ratio", out var rv) ? (float)rv.GetDouble() : 0f;
                    _ = _dispatcher.BeginInvoke(() =>
                    {
                        if (action == "play_pause") MediaPlayPauseRequested?.Invoke();
                        else if (action == "next") MediaNextRequested?.Invoke();
                        else if (action == "prev") MediaPreviousRequested?.Invoke();
                        else if (action == "seek") MediaSeekRequested?.Invoke(Math.Clamp(ratio, 0f, 1f));
                    });
                    break;
                }
                case "volume":
                {
                    float pct = (float)(root.TryGetProperty("value", out var v) ? v.GetDouble() : 50);
                    _ = _dispatcher.BeginInvoke(() => VolumeSetRequested?.Invoke(Math.Clamp(pct, 0f, 100f)));
                    break;
                }
                case "mute":
                    _ = _dispatcher.BeginInvoke(() => VolumeMuteToggleRequested?.Invoke());
                    break;
                case "brightness":
                {
                    int briPct = (int)MathF.Round((float)(root.TryGetProperty("value", out var bv) ? bv.GetDouble() : 50));
                    _ = _dispatcher.BeginInvoke(() => BrightnessSetRequested?.Invoke(Math.Clamp(briPct, 0, 100)));
                    break;
                }
                case "launch_app":
                {
                    string key = root.TryGetProperty("key", out var k) ? k.GetString() ?? string.Empty : string.Empty;
                    if (key.StartsWith("slot:", StringComparison.OrdinalIgnoreCase) &&
                        int.TryParse(key.AsSpan(5), out int slotIdx))
                    {
                        _ = _dispatcher.BeginInvoke(() => LaunchPinnedSlotRequested?.Invoke(slotIdx));
                    }
                    else if (!string.IsNullOrWhiteSpace(key))
                    {
                        _ = _dispatcher.BeginInvoke(() => LaunchTaskbarAppRequested?.Invoke(key));
                    }
                    break;
                }
                case "browser_search":
                {
                    string query = root.TryGetProperty("query", out var q) ? q.GetString() ?? string.Empty : string.Empty;
                    string browserKey = root.TryGetProperty("browserKey", out var bk) ? bk.GetString() ?? string.Empty : string.Empty;
                    if (!string.IsNullOrWhiteSpace(query))
                    {
                        _ = _dispatcher.BeginInvoke(() => ExecuteBrowserSearch(query, browserKey));
                    }
                    break;
                }
                case "macro":
                {
                    string name = root.TryGetProperty("name", out var n) ? n.GetString() ?? string.Empty : string.Empty;
                    ExecuteMacro(name);
                    break;
                }
                case "power":
                {
                    string action = root.TryGetProperty("action", out var a) ? a.GetString() ?? string.Empty : string.Empty;
                    ExecutePowerAction(action);
                    break;
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("PcDeck command", ex);
        }
    }

    private void ExecuteMacro(string name)
    {
        switch (name)
        {
            case "mic_mute":
                _ = _dispatcher.BeginInvoke(() => MicMuteToggleRequested?.Invoke());
                return;
            case "screenshot":
                _ = _dispatcher.BeginInvoke(() => ScreenshotRequested?.Invoke());
                return;
            case "record":
                _ = _dispatcher.BeginInvoke(() => RecordToggleRequested?.Invoke());
                return;
            case "game_bar": SendKeyCombo(VK_LWIN, (ushort)'G'); break;
            case "save_clip": SendKeyCombo(VK_LWIN, VK_MENU, (ushort)'G'); break;
            case "switch_app": SendKeyCombo(VK_MENU, VK_TAB); break;
            case "slide_next": SendVirtualKey(VK_RIGHT); break;
            case "slide_prev": SendVirtualKey(VK_LEFT); break;
            case "slide_start": SendVirtualKey(VK_F5); break;
            case "slide_black": SendVirtualKey((ushort)'B'); break;
            case "slide_end": SendVirtualKey(VK_ESCAPE); break;
            case "movie_back": SendVirtualKey(VK_LEFT); break;
            case "movie_fwd": SendVirtualKey(VK_RIGHT); break;
            case "movie_full": SendVirtualKey((ushort)'F'); break;
            case "work_copy": SendKeyCombo(VK_CONTROL, (ushort)'C'); break;
            case "work_paste": SendKeyCombo(VK_CONTROL, (ushort)'V'); break;
            case "work_undo": SendKeyCombo(VK_CONTROL, (ushort)'Z'); break;
            case "work_desk_l": SendKeyCombo(VK_LWIN, VK_CONTROL, VK_LEFT); break;
            case "work_desk_r": SendKeyCombo(VK_LWIN, VK_CONTROL, VK_RIGHT); break;
            case "work_task_view": SendKeyCombo(VK_LWIN, VK_TAB); break;
        }
    }

    private static void ExecuteNamedKey(string key)
    {
        switch (key)
        {
            case "Enter": SendVirtualKey(VK_RETURN); break;
            case "Backspace": SendVirtualKey(VK_BACK); break;
            case "Escape": SendVirtualKey(VK_ESCAPE); break;
            case "Tab": SendVirtualKey(VK_TAB); break;
            case "Space": SendVirtualKey(VK_SPACE); break;
        }
    }

    private static readonly string[] KnownBrowserExeNames =
    [
        "chrome", "msedge", "brave", "firefox", "opera", "opera_gx",
        "vivaldi", "arc", "zen", "waterfox", "floorp", "chromium", "comet"
    ];

    private void ExecuteBrowserSearch(string rawQuery, string browserKey)
    {
        try
        {
            string? targetUrl = ResolveBrowserTargetUrl(rawQuery);
            if (string.IsNullOrWhiteSpace(targetUrl))
            {
                return;
            }

            TaskbarAppItem? matchedBrowser = null;
            if (!string.IsNullOrWhiteSpace(browserKey))
            {
                matchedBrowser = _lastTaskbar.Items.FirstOrDefault(i =>
                    string.Equals(i.Key, browserKey, StringComparison.OrdinalIgnoreCase));
            }

            if (matchedBrowser is not null &&
                !string.IsNullOrWhiteSpace(matchedBrowser.ExePath) &&
                File.Exists(matchedBrowser.ExePath) &&
                IsKnownBrowserExecutable(matchedBrowser.ExePath))
            {
                var psi = new ProcessStartInfo
                {
                    FileName = matchedBrowser.ExePath,
                    UseShellExecute = false
                };
                psi.ArgumentList.Add(targetUrl);
                Process.Start(psi);

                if (matchedBrowser.IsRunning)
                {
                    LaunchTaskbarAppRequested?.Invoke(matchedBrowser.Key);
                }
                return;
            }

            Process.Start(new ProcessStartInfo(targetUrl) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("PcDeck browser search", ex);
        }
    }

    private static bool IsKnownBrowserExecutable(string exePath)
    {
        string name = Path.GetFileNameWithoutExtension(exePath);
        if (string.IsNullOrWhiteSpace(name)) return false;
        foreach (string browser in KnownBrowserExeNames)
        {
            if (string.Equals(name, browser, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ResolveBrowserTargetUrl(string rawInput)
    {
        if (string.IsNullOrWhiteSpace(rawInput)) return null;
        string trimmed = rawInput.Trim();
        if (trimmed.Length > 2048) trimmed = trimmed[..2048];

        // Explicit http/https URL
        if (trimmed.StartsWith("http://", StringComparison.OrdinalIgnoreCase) ||
            trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            if (Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? absUri) &&
                (absUri.Scheme == Uri.UriSchemeHttp || absUri.Scheme == Uri.UriSchemeHttps))
            {
                return absUri.AbsoluteUri;
            }
            return null;
        }

        // Block unsafe non-web URI schemes (javascript:, file:, cmd:, etc.) and treat as plain search
        bool hasWhitespace = trimmed.Any(char.IsWhiteSpace);
        if (!hasWhitespace && !trimmed.Contains("://", StringComparison.Ordinal))
        {
            bool looksLikeLocalhost = trimmed.StartsWith("localhost", StringComparison.OrdinalIgnoreCase) &&
                (trimmed.Length == 9 || trimmed[9] is ':' or '/');
            int slashIdx = trimmed.IndexOf('/');
            string hostPart = slashIdx >= 0 ? trimmed[..slashIdx] : trimmed;
            bool looksLikeDomain = hostPart.Contains('.') &&
                !hostPart.StartsWith('.') &&
                !hostPart.EndsWith('.') &&
                !hostPart.Contains("..", StringComparison.Ordinal) &&
                hostPart.All(c => char.IsLetterOrDigit(c) || c is '.' or '-' or ':');

            if (looksLikeLocalhost || looksLikeDomain)
            {
                string candidate = (looksLikeLocalhost ? "http://" : "https://") + trimmed;
                if (Uri.TryCreate(candidate, UriKind.Absolute, out Uri? hostUri) &&
                    (hostUri.Scheme == Uri.UriSchemeHttp || hostUri.Scheme == Uri.UriSchemeHttps))
                {
                    return hostUri.AbsoluteUri;
                }
            }
        }

        return $"https://www.google.com/search?q={Uri.EscapeDataString(trimmed)}";
    }

    private static void ExecutePowerAction(string action)
    {
        try
        {
            switch (action)
            {
                case "lock":
                    LockWorkStation();
                    break;
                case "sleep":
                    SetSuspendState(false, false, false);
                    break;
                case "restart":
                    Process.Start(new ProcessStartInfo("shutdown", "/r /t 0") { CreateNoWindow = true, UseShellExecute = false });
                    break;
                case "shutdown":
                    Process.Start(new ProcessStartInfo("shutdown", "/s /t 0") { CreateNoWindow = true, UseShellExecute = false });
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"PcDeck power ({action})", ex);
        }
    }

    private void RebuildSnapshot(bool broadcast)
    {
        var apps = new List<DeckAppSnapshot>(24);
        var icons = new Dictionary<string, byte[]>(StringComparer.OrdinalIgnoreCase);

        for (int i = 0; i < _lastLauncher.Slots.Count; i++)
        {
            LauncherSlotConfig slot = _lastLauncher.Slots[i];
            if (string.IsNullOrWhiteSpace(slot.Label) || string.IsNullOrWhiteSpace(slot.TargetPath)) continue;
            string k = $"slot:{i}";
            apps.Add(new DeckAppSnapshot { Key = k, Name = slot.Label, Running = false, Active = false, Pinned = true });
        }

        foreach (TaskbarAppItem item in _lastTaskbar.Items.Take(20))
        {
            apps.Add(new DeckAppSnapshot
            {
                Key = item.Key,
                Name = item.DisplayName,
                Running = item.IsRunning,
                Active = item.IsActive,
                Pinned = item.IsPinned
            });
            if (item.Icon is not null && !icons.ContainsKey(item.Key))
            {
                byte[]? png = EncodeSkImagePng(item.Icon, 64);
                if (png is { Length: > 0 }) icons[item.Key] = png;
            }
        }

        _snap = new DeckSnapshot
        {
            Media = _lastMedia,
            Status = _lastStatus,
            Controls = _lastControls,
            Calls = _lastCalls,
            Launcher = _lastLauncher,
            AlbumArtPng = _lastArtPng,
            AlbumArtVersion = _lastArtVersion,
            Apps = apps,
            AppIcons = icons,
            ShelfFiles = _lastShelfFiles
        };

        if (broadcast && !_clients.IsEmpty)
        {
            BroadcastTelemetry();
        }
    }

    private void BroadcastTelemetry()
    {
        DeckSnapshot snap = _snap;
        string json = BuildTelemetryJson(snap);
        CancellationToken ct = _cts?.Token ?? CancellationToken.None;
        foreach (WsClient client in _clients.Values)
        {
            _ = SendTextFrameAsync(client, json, ct);
        }
    }

    private static string BuildTelemetryJson(DeckSnapshot snap)
    {
        using var ms = new MemoryStream(1024);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "telemetry");
            w.WriteString("pcName", Environment.MachineName);
            w.WriteNumber("cpu", (int)MathF.Round(snap.Status.CpuPercent));
            w.WriteNumber("ram", (int)MathF.Round(snap.Status.RamPercent));
            w.WriteNumber("battery", snap.Status.BatteryPercent ?? 100);
            w.WriteBoolean("charging", snap.Status.IsCharging);
            w.WriteNumber("netDownMbps", Math.Round(snap.Status.DownloadMbps, 1));
            w.WriteNumber("netUpMbps", Math.Round(snap.Status.UploadMbps, 1));
            w.WriteNumber("volume", (int)MathF.Round(snap.Controls.VolumePercent));
            w.WriteBoolean("muted", snap.Controls.IsMuted);
            w.WriteBoolean("micMuted", snap.Calls.IsMicMuted);
            w.WriteBoolean("isRecording", snap.Launcher.IsRecording);

            w.WriteStartObject("media");
            w.WriteBoolean("hasSession", snap.Media.HasSession);
            w.WriteString("title", string.IsNullOrWhiteSpace(snap.Media.Title) ? "Nothing Playing" : snap.Media.Title);
            w.WriteString("artist", snap.Media.Artist ?? string.Empty);
            w.WriteBoolean("isPlaying", snap.Media.IsPlaying);
            w.WriteNumber("positionSec", (int)Math.Max(0, snap.Media.Position.TotalSeconds));
            w.WriteNumber("durationSec", (int)Math.Max(0, snap.Media.Duration.TotalSeconds));
            w.WriteBoolean("canSeek", snap.Media.CanSeek);
            w.WriteNumber("artVer", snap.AlbumArtVersion);
            w.WriteBoolean("hasArt", snap.AlbumArtPng is { Length: > 0 });
            w.WriteEndObject();

            w.WriteStartArray("apps");
            foreach (DeckAppSnapshot a in snap.Apps)
            {
                w.WriteStartObject();
                w.WriteString("key", a.Key);
                w.WriteString("name", a.Name);
                w.WriteBoolean("running", a.Running);
                w.WriteBoolean("active", a.Active);
                w.WriteBoolean("pinned", a.Pinned);
                w.WriteBoolean("hasIcon", snap.AppIcons.ContainsKey(a.Key));
                w.WriteEndObject();
            }
            w.WriteEndArray();

            w.WriteStartArray("shelfFiles");
            foreach (ShelfFileItem f in snap.ShelfFiles)
            {
                w.WriteStartObject();
                w.WriteString("id", f.Id.ToString());
                w.WriteString("name", f.FileName);
                w.WriteString("ext", string.IsNullOrWhiteSpace(f.ExtensionBadge) ? "FILE" : f.ExtensionBadge);
                w.WriteNumber("sizeBytes", f.SizeBytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private static string BuildShelfPushJson(IReadOnlyList<ShelfFileItem> files)
    {
        using var ms = new MemoryStream(512);
        using (var w = new Utf8JsonWriter(ms))
        {
            w.WriteStartObject();
            w.WriteString("type", "shelf_push");
            w.WriteStartArray("files");
            foreach (ShelfFileItem f in files)
            {
                w.WriteStartObject();
                w.WriteString("id", f.Id.ToString());
                w.WriteString("name", f.FileName);
                w.WriteString("ext", string.IsNullOrWhiteSpace(f.ExtensionBadge) ? "FILE" : f.ExtensionBadge);
                w.WriteNumber("sizeBytes", f.SizeBytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        }
        return Encoding.UTF8.GetString(ms.ToArray());
    }

    private void PublishState()
    {
        bool running = _listener is not null;
        string serverUrl = running ? $"http://{_localIp}:{_boundPort}" : string.Empty;
        string code;
        PcDeckPendingApproval? pendingApproval = null;
        lock (_pairLock)
        {
            code = _pairCode;
            if (_pendingPair is { Status: "pending" })
            {
                pendingApproval = new PcDeckPendingApproval(_pendingPair.RequestId, _pendingPair.DeviceName, _pendingPair.RemoteIp, _pendingPair.ExpiresUtc);
            }
        }
        string pairingUrl = (running && !string.IsNullOrEmpty(code)) ? $"{serverUrl}/p/{code}" : string.Empty;

        int connected = _clients.Count;
        string connectedName = _clients.Values.FirstOrDefault()?.DeviceName ?? string.Empty;

        List<PcDeckDeviceInfo> devices;
        lock (_storeLock)
        {
            devices = _devices.Select(d => new PcDeckDeviceInfo(d.Id, d.Name, d.TokenHash, d.CreatedUtc, d.LastSeenUtc, d.IsSaved)).ToList();
        }

        Current = new PcDeckState(
            IsRunning: running,
            ServerUrl: serverUrl,
            PairingUrl: pairingUrl,
            PairingCode: code,
            ShowQr: _showQr && running,
            ShowTutorial: _showTutorial,
            ConnectedCount: connected,
            ConnectedDeviceName: connectedName,
            PairedDevices: devices,
            PendingApproval: pendingApproval,
            StatusNote: string.IsNullOrWhiteSpace(_statusNote)
                ? (running ? $"Ready on {_localIp}:{_boundPort}" : "Off until you turn it on")
                : _statusNote,
            IsFirewallBlocking: _firewallBlocking);

        StateChanged?.Invoke(Current);
    }

    private async Task SendTextFrameAsync(WsClient client, string text, CancellationToken ct)
    {
        await SendRawFrameAsync(client, 0x1, Encoding.UTF8.GetBytes(text), ct).ConfigureAwait(false);
    }

    private async Task SendRawFrameAsync(WsClient client, byte opcode, byte[] payload, CancellationToken ct)
    {
        if (client.IsClosed) return;
        bool locked = false;
        try
        {
            await client.WriteLock.WaitAsync(ct).ConfigureAwait(false);
            locked = true;
            if (client.IsClosed) return;

            using var ms = new MemoryStream(payload.Length + 10);
            ms.WriteByte((byte)(0x80 | opcode));
            if (payload.Length < 126)
            {
                ms.WriteByte((byte)payload.Length);
            }
            else if (payload.Length <= ushort.MaxValue)
            {
                ms.WriteByte(126);
                ms.WriteByte((byte)(payload.Length >> 8));
                ms.WriteByte((byte)(payload.Length & 0xFF));
            }
            else
            {
                ms.WriteByte(127);
                long l = payload.Length;
                for (int i = 7; i >= 0; i--) ms.WriteByte((byte)((l >> (i * 8)) & 0xFF));
            }
            if (payload.Length > 0) ms.Write(payload, 0, payload.Length);
            byte[] frame = ms.ToArray();
            await client.Stream.WriteAsync(frame, ct).ConfigureAwait(false);
        }
        catch (ObjectDisposedException) { }
        catch
        {
            CloseAndRemoveClient(client);
            _ = _dispatcher.BeginInvoke(PublishState);
        }
        finally
        {
            if (locked)
            {
                try { client.WriteLock.Release(); } catch (ObjectDisposedException) { }
            }
        }
    }

    private static async Task<(string? HeaderText, byte[] Leftover)> ReadHttpHeaderWithLeftoverAsync(NetworkStream stream, CancellationToken ct)
    {
        byte[] buf = ArrayPool<byte>.Shared.Rent(4096);
        try
        {
            using var ms = new MemoryStream(4096);
            while (ms.Length < 16384)
            {
                int n = await stream.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false);
                if (n <= 0) return (null, Array.Empty<byte>());
                ms.Write(buf, 0, n);
                byte[] cur = ms.GetBuffer();
                int len = (int)ms.Length;
                for (int i = Math.Max(0, len - n - 3); i <= len - 4; i++)
                {
                    if (cur[i] == '\r' && cur[i + 1] == '\n' && cur[i + 2] == '\r' && cur[i + 3] == '\n')
                    {
                        string header = Encoding.ASCII.GetString(cur, 0, i);
                        int bodyStart = i + 4;
                        int leftoverLen = len - bodyStart;
                        byte[] leftover = leftoverLen > 0 ? cur.AsSpan(bodyStart, leftoverLen).ToArray() : Array.Empty<byte>();
                        return (header, leftover);
                    }
                }
            }
            return (null, Array.Empty<byte>());
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task HandleShelfListAsync(NetworkStream stream, CancellationToken ct)
    {
        Task refresh = _dispatcher.InvokeAsync(ReadPcClipboardIntoCache).Task;
        await Task.WhenAny(refresh, Task.Delay(1500, ct)).ConfigureAwait(false);

        DeckSnapshot snap = _snap;
        byte[] json = SerializeJsonBytes(w =>
        {
            w.WriteStartObject();
            w.WriteString("pcName", Environment.MachineName);
            w.WriteString("clipboard", _cachedClipboard);
            w.WriteStartArray("files");
            foreach (ShelfFileItem f in snap.ShelfFiles)
            {
                w.WriteStartObject();
                w.WriteString("id", f.Id.ToString());
                w.WriteString("name", f.FileName);
                w.WriteString("ext", string.IsNullOrWhiteSpace(f.ExtensionBadge) ? "FILE" : f.ExtensionBadge);
                w.WriteNumber("sizeBytes", f.SizeBytes);
                w.WriteEndObject();
            }
            w.WriteEndArray();
            w.WriteEndObject();
        });
        await WriteHttpAsync(stream, "200 OK", "application/json; charset=utf-8", json, ct).ConfigureAwait(false);
    }

    private void ReadPcClipboardIntoCache()
    {
        if (_disposed) return;
        try
        {
            string txt = System.Windows.Clipboard.ContainsText() ? (System.Windows.Clipboard.GetText() ?? string.Empty) : string.Empty;
            _cachedClipboard = txt.Length > 2000 ? txt[..2000] : txt;
        }
        catch
        {
        }
    }

    private async Task HandleShelfTextAsync(NetworkStream stream, Dictionary<string, string> headers, byte[] bodyLeftover, CancellationToken ct)
    {
        if (!headers.TryGetValue("Content-Length", out string? clStr) ||
            !long.TryParse(clStr, out long contentLength) ||
            contentLength <= 0 ||
            contentLength > ShelfMaxTextBytes)
        {
            await WriteHttpAsync(stream, "400 Bad Request", "application/json", "{\"ok\":false,\"error\":\"Invalid text size\"}"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        var body = new byte[(int)contentLength];
        int filled = Math.Min(bodyLeftover.Length, body.Length);
        Array.Copy(bodyLeftover, body, filled);
        while (filled < body.Length)
        {
            int n = await stream.ReadAsync(body.AsMemory(filled, body.Length - filled), ct).ConfigureAwait(false);
            if (n <= 0) break;
            filled += n;
        }

        string text = Encoding.UTF8.GetString(body, 0, filled).Trim();
        if (text.Length == 0)
        {
            await WriteHttpAsync(stream, "400 Bad Request", "application/json", "{\"ok\":false,\"error\":\"Empty text\"}"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        _ = _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            try { System.Windows.Clipboard.SetText(text); } catch { }
            _cachedClipboard = text.Length > 2000 ? text[..2000] : text;
        });

        await WriteHttpAsync(stream, "200 OK", "application/json", "{\"ok\":true}"u8.ToArray(), ct).ConfigureAwait(false);
    }

    private async Task HandleShelfDownloadAsync(TcpClient tcp, NetworkStream stream, string method, string path, Dictionary<string, string> query, CancellationToken ct)
    {
        string? rawId = path.StartsWith("/shelf/download/", StringComparison.Ordinal)
            ? path["/shelf/download/".Length..].Trim('/')
            : (query.TryGetValue("id", out string? idQuery) ? idQuery : null);
        ShelfFileItem? file = null;
        if (Guid.TryParse(rawId, out Guid id))
        {
            file = _snap.ShelfFiles.FirstOrDefault(f => f.Id == id && !f.IsDirectory && File.Exists(f.FullPath));
        }

        if (file is null)
        {
            await WriteHttpAsync(stream, "404 Not Found", "text/plain", "File not found"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        tcp.SendTimeout = 240000;
        long fileSize = new FileInfo(file.FullPath).Length;
        string safeAscii = file.FileName.Replace("\"", "'").Replace("\\", "_");
        string encodedName = Uri.EscapeDataString(file.FileName);
        string respHeader =
            $"HTTP/1.1 200 OK\r\n" +
            $"Content-Type: application/octet-stream\r\n" +
            $"Content-Disposition: attachment; filename=\"{safeAscii}\"; filename*=UTF-8''{encodedName}\r\n" +
            $"Content-Length: {fileSize}\r\n" +
            $"Cache-Control: no-store\r\n" +
            $"Connection: close\r\n\r\n";
        byte[] headerBytes = Encoding.UTF8.GetBytes(respHeader);
        await stream.WriteAsync(headerBytes, ct).ConfigureAwait(false);
        if (method == "HEAD")
        {
            await stream.FlushAsync(ct).ConfigureAwait(false);
            return;
        }

        byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            await using var fs = new FileStream(file.FullPath, FileMode.Open, FileAccess.Read, FileShare.ReadWrite, 65536, useAsync: true);
            int read;
            while ((read = await fs.ReadAsync(buf.AsMemory(0, buf.Length), ct).ConfigureAwait(false)) > 0)
            {
                await stream.WriteAsync(buf.AsMemory(0, read), ct).ConfigureAwait(false);
            }
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }
    }

    private async Task HandleShelfUploadAsync(
        TcpClient tcp,
        NetworkStream stream,
        Dictionary<string, string> query,
        Dictionary<string, string> headers,
        byte[] bodyLeftover,
        CancellationToken ct)
    {
        if (!headers.TryGetValue("Content-Length", out string? clStr) ||
            !long.TryParse(clStr, out long contentLength) ||
            contentLength <= 0 ||
            contentLength > ShelfMaxUploadBytes)
        {
            await WriteHttpAsync(stream, "400 Bad Request", "application/json", "{\"ok\":false,\"error\":\"Invalid file size\"}"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }

        string rawName = query.TryGetValue("name", out string? qn) && !string.IsNullOrWhiteSpace(qn)
            ? qn
            : $"phone_file_{DateTime.Now:HHmmss}.bin";
        string safeName = SanitizeShelfFileName(rawName);

        Directory.CreateDirectory(ShelfInboxDir);
        string destPath = GetUniqueDestPath(ShelfInboxDir, safeName);

        tcp.ReceiveTimeout = 180000;
        long remaining = contentLength;
        byte[] buf = ArrayPool<byte>.Shared.Rent(65536);
        try
        {
            await using (var fs = new FileStream(destPath, FileMode.CreateNew, FileAccess.Write, FileShare.None, 65536, useAsync: true))
            {
                if (bodyLeftover.Length > 0)
                {
                    int take = (int)Math.Min(remaining, bodyLeftover.Length);
                    await fs.WriteAsync(bodyLeftover.AsMemory(0, take), ct).ConfigureAwait(false);
                    remaining -= take;
                }

                while (remaining > 0)
                {
                    int toRead = (int)Math.Min(buf.Length, remaining);
                    int n = await stream.ReadAsync(buf.AsMemory(0, toRead), ct).ConfigureAwait(false);
                    if (n <= 0) throw new EndOfStreamException("Upload interrupted.");
                    await fs.WriteAsync(buf.AsMemory(0, n), ct).ConfigureAwait(false);
                    remaining -= n;
                }
                await fs.FlushAsync(ct).ConfigureAwait(false);
            }
        }
        catch
        {
            try { if (File.Exists(destPath)) File.Delete(destPath); } catch { }
            await WriteHttpAsync(stream, "500 Internal Server Error", "application/json", "{\"ok\":false,\"error\":\"Upload failed\"}"u8.ToArray(), ct).ConfigureAwait(false);
            return;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buf);
        }

        string savedFileName = Path.GetFileName(destPath);
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (!_disposed) ShelfFileUploaded?.Invoke(destPath);
        });

        string respJson = JsonSerializer.Serialize(new { ok = true, name = savedFileName });
        await WriteHttpAsync(stream, "200 OK", "application/json", Encoding.UTF8.GetBytes(respJson), ct).ConfigureAwait(false);
    }

    private static readonly HashSet<string> ReservedShelfNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL",
        "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9"
    };

    private static string SanitizeShelfFileName(string name)
    {
        string fallback = $"phone_file_{DateTime.Now:HHmmss}.bin";
        string leaf = Path.GetFileName(name.Replace('\\', '/').Trim());
        char[] invalid = Path.GetInvalidFileNameChars();
        var sb = new StringBuilder(leaf.Length);
        foreach (char ch in leaf)
        {
            bool bad = ch < 32 || Array.IndexOf(invalid, ch) >= 0;
            sb.Append(bad ? '_' : ch);
        }

        string cleaned = sb.ToString().Trim().TrimEnd('.', ' ');
        if (cleaned.Length == 0) return fallback;

        if (cleaned.Length > 160)
        {
            string ext = Path.GetExtension(cleaned);
            if (ext.Length > 16) ext = string.Empty;
            cleaned = cleaned[..(160 - ext.Length)] + ext;
        }

        if (ReservedShelfNames.Contains(Path.GetFileNameWithoutExtension(cleaned)))
        {
            cleaned = "_" + cleaned;
        }

        return cleaned;
    }

    private static string GetUniqueDestPath(string dir, string fileName)
    {
        string candidate = Path.Combine(dir, fileName);
        if (!File.Exists(candidate)) return candidate;
        string stem = Path.GetFileNameWithoutExtension(fileName);
        string ext = Path.GetExtension(fileName);
        for (int i = 1; i < 10000; i++)
        {
            string next = Path.Combine(dir, $"{stem} ({i}){ext}");
            if (!File.Exists(next)) return next;
        }
        return Path.Combine(dir, $"{stem}_{Guid.NewGuid():N}{ext}");
    }

    private static async Task<bool> ReadExactAsync(NetworkStream stream, byte[] buffer, int count, CancellationToken ct)
    {
        int read = 0;
        while (read < count)
        {
            int n = await stream.ReadAsync(buffer.AsMemory(read, count - read), ct).ConfigureAwait(false);
            if (n <= 0) return false;
            read += n;
        }
        return true;
    }

    private static async Task WriteHttpAsync(NetworkStream stream, string status, string contentType, byte[] body, CancellationToken ct, string? extraHeaders = null)
    {
        string hdr =
            $"HTTP/1.1 {status}\r\n" +
            $"Content-Type: {contentType}\r\n" +
            $"Content-Length: {body.Length}\r\n" +
            "Cache-Control: no-store\r\n" +
            "X-Content-Type-Options: nosniff\r\n" +
            "X-Frame-Options: DENY\r\n" +
            "Referrer-Policy: no-referrer\r\n" +
            (extraHeaders ?? string.Empty) +
            "Connection: close\r\n\r\n";
        await stream.WriteAsync(Encoding.ASCII.GetBytes(hdr), ct).ConfigureAwait(false);
        if (body.Length > 0) await stream.WriteAsync(body, ct).ConfigureAwait(false);
        await stream.FlushAsync(ct).ConfigureAwait(false);
    }

    private static string ComputeWebSocketAccept(string key)
    {
        byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(key.Trim() + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
        return Convert.ToBase64String(hash);
    }

    private static void ParsePathAndQuery(string rawPath, out string path, out Dictionary<string, string> query)
    {
        query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        int qIdx = rawPath.IndexOf('?');
        if (qIdx < 0) { path = rawPath; return; }
        path = rawPath[..qIdx];
        foreach (string part in rawPath[(qIdx + 1)..].Split('&', StringSplitOptions.RemoveEmptyEntries))
        {
            int eq = part.IndexOf('=');
            if (eq > 0)
            {
                query[Uri.UnescapeDataString(part[..eq].Replace('+', ' '))] = Uri.UnescapeDataString(part[(eq + 1)..].Replace('+', ' '));
            }
        }
    }

    private static string GuessDeviceName(string ua)
    {
        if (ua.Contains("iPhone", StringComparison.OrdinalIgnoreCase)) return "iPhone";
        if (ua.Contains("iPad", StringComparison.OrdinalIgnoreCase)) return "iPad";
        if (ua.Contains("Pixel", StringComparison.OrdinalIgnoreCase)) return "Pixel";
        if (ua.Contains("Samsung", StringComparison.OrdinalIgnoreCase) || ua.Contains("SM-", StringComparison.OrdinalIgnoreCase)) return "Galaxy Phone";
        if (ua.Contains("Android", StringComparison.OrdinalIgnoreCase)) return "Android Phone";
        return "Phone";
    }

    private static string? ResolveLocalLanIpv4()
    {
        try
        {
            var candidates = new List<(int Score, string Ip)>();
            foreach (NetworkInterface ni in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (ni.OperationalStatus != OperationalStatus.Up ||
                    ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                string desc = $"{ni.Name} {ni.Description}".ToLowerInvariant();
                if (desc.Contains("virtual") || desc.Contains("hyper-v") || desc.Contains("vmware") ||
                    desc.Contains("wsl") || desc.Contains("docker") || desc.Contains("virtualbox") ||
                    desc.Contains("vethernet") || desc.Contains("bluetooth") ||
                    desc.Contains("wireguard") || desc.Contains("wintun") || desc.Contains("tap-") ||
                    desc.Contains("tailscale") || desc.Contains("zerotier"))
                {
                    continue;
                }

                IPInterfaceProperties props = ni.GetIPProperties();
                bool hasGw = props.GatewayAddresses.Any(g =>
                    g.Address.AddressFamily == AddressFamily.InterNetwork &&
                    !IPAddress.Any.Equals(g.Address) &&
                    !IPAddress.IsLoopback(g.Address));
                foreach (UnicastIPAddressInformation addr in props.UnicastAddresses)
                {
                    if (addr.Address.AddressFamily != AddressFamily.InterNetwork || IPAddress.IsLoopback(addr.Address)) continue;
                    string ip = addr.Address.ToString();
                    if (ip.StartsWith("169.254.", StringComparison.Ordinal)) continue;

                    int score = (ni.NetworkInterfaceType == NetworkInterfaceType.Wireless80211 ? 50 :
                                 ni.NetworkInterfaceType == NetworkInterfaceType.Ethernet ? 30 : 10)
                              + (hasGw ? 100 : 0)
                              + (ip.StartsWith("192.168.", StringComparison.Ordinal) || ip.StartsWith("10.", StringComparison.Ordinal) ? 10 : 0);
                    candidates.Add((score, ip));
                }
            }
            if (candidates.Count > 0) return candidates.OrderByDescending(c => c.Score).First().Ip;

            using var s = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            s.Connect("1.1.1.1", 53);
            if (s.LocalEndPoint is IPEndPoint ep) return ep.Address.ToString();
        }
        catch { }
        return null;
    }

    private static byte[]? EncodeSkImagePng(SKImage? image, int maxSide)
    {
        if (image is null || image.Handle == 0 || image.Width <= 0 || image.Height <= 0) return null;
        try
        {
            float scale = MathF.Min(1f, (float)maxSide / Math.Max(image.Width, image.Height));
            int w = Math.Max(16, (int)MathF.Round(image.Width * scale));
            int h = Math.Max(16, (int)MathF.Round(image.Height * scale));
            using var surf = SKSurface.Create(new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (surf is null) return null;
            surf.Canvas.Clear(SKColors.Transparent);
            surf.Canvas.DrawImage(image, new SKRect(0, 0, w, h), new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));
            using SKImage snap = surf.Snapshot();
            using SKData data = snap.Encode(SKEncodedImageFormat.Png, 86);
            return data.ToArray();
        }
        catch { return null; }
    }

    private static byte[] BuildPwaIconPng(int size = 192)
    {
        using var surf = SKSurface.Create(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        SKCanvas c = surf!.Canvas;
        float s = size / 192f;
        c.Clear(new SKColor(13, 15, 20));
        using var bgGrad = SKShader.CreateLinearGradient(
            new SKPoint(0, 0),
            new SKPoint(size, size),
            new[] { new SKColor(28, 31, 40), new SKColor(13, 15, 20) },
            SKShaderTileMode.Clamp);
        using var bp = new SKPaint { IsAntialias = true, Shader = bgGrad };
        c.DrawRect(new SKRect(0, 0, size, size), bp);

        // Minimalist Pixel-M glyph
        using var mPath = new SKPath();
        mPath.MoveTo(48 * s, 138 * s);
        mPath.LineTo(48 * s, 58 * s);
        mPath.LineTo(96 * s, 104 * s);
        mPath.LineTo(144 * s, 58 * s);
        mPath.LineTo(144 * s, 138 * s);
        using var mp = new SKPaint
        {
            IsAntialias = true,
            Style = SKPaintStyle.Stroke,
            StrokeWidth = 14f * s,
            StrokeCap = SKStrokeCap.Round,
            StrokeJoin = SKStrokeJoin.Round,
            Color = new SKColor(244, 244, 245)
        };
        c.DrawPath(mPath, mp);
        using var dp = new SKPaint { IsAntialias = true, Color = new SKColor(215, 25, 33) };
        c.DrawCircle(96 * s, 134 * s, 8.5f * s, dp);

        using SKImage img = surf.Snapshot();
        using SKData data = img.Encode(SKEncodedImageFormat.Png, 95);
        return data.ToArray();
    }

    private static string ComputeSha256Hex(string input) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(input))).ToLowerInvariant();

    private static string ToBase64Url(byte[] bytes) =>
        Convert.ToBase64String(bytes).TrimEnd('=').Replace('+', '-').Replace('/', '_');

    private void LoadDevices()
    {
        try
        {
            if (!File.Exists(_storePath)) return;
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(_storePath));
            if (!doc.RootElement.TryGetProperty("devices", out JsonElement devArr) &&
                !doc.RootElement.TryGetProperty("Devices", out devArr))
            {
                return;
            }
            if (devArr.ValueKind != JsonValueKind.Array) return;

            foreach (JsonElement el in devArr.EnumerateArray())
            {
                if (el.ValueKind != JsonValueKind.Object) continue;
                string? id = el.TryGetProperty("id", out JsonElement idEl) ? idEl.GetString() :
                             (el.TryGetProperty("Id", out idEl) ? idEl.GetString() : null);
                string? name = el.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() :
                               (el.TryGetProperty("Name", out nEl) ? nEl.GetString() : null);
                string? hash = el.TryGetProperty("tokenHash", out JsonElement hEl) ? hEl.GetString() :
                               (el.TryGetProperty("TokenHash", out hEl) ? hEl.GetString() : null);
                if (string.IsNullOrWhiteSpace(id) || string.IsNullOrWhiteSpace(hash)) continue;

                DateTime createdUtc = el.TryGetProperty("createdUtc", out JsonElement cEl) && cEl.TryGetDateTime(out DateTime cDt) ? cDt :
                                      (el.TryGetProperty("CreatedUtc", out cEl) && cEl.TryGetDateTime(out cDt) ? cDt : DateTime.UtcNow);
                DateTime lastSeenUtc = el.TryGetProperty("lastSeenUtc", out JsonElement lEl) && lEl.TryGetDateTime(out DateTime lDt) ? lDt :
                                       (el.TryGetProperty("LastSeenUtc", out lEl) && lEl.TryGetDateTime(out lDt) ? lDt : DateTime.UtcNow);
                bool isSaved = !el.TryGetProperty("isSaved", out JsonElement sEl) || sEl.ValueKind != JsonValueKind.False;
                if (el.TryGetProperty("IsSaved", out JsonElement sEl2) && sEl2.ValueKind == JsonValueKind.False) isSaved = false;

                _devices.Add(new PairedDeviceRecord(id, name ?? "Phone", hash, createdUtc, lastSeenUtc, isSaved));
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("PcDeck LoadDevices", ex);
        }
    }

    private void SaveDevices()
    {
        try
        {
            string? dir = Path.GetDirectoryName(_storePath);
            if (!string.IsNullOrWhiteSpace(dir)) Directory.CreateDirectory(dir);
            var savedOnly = _devices.Where(d => d.IsSaved).ToList();
            byte[] json = SerializeJsonBytes(w =>
            {
                w.WriteStartObject();
                w.WriteStartArray("devices");
                foreach (PairedDeviceRecord d in savedOnly)
                {
                    w.WriteStartObject();
                    w.WriteString("id", d.Id);
                    w.WriteString("name", d.Name);
                    w.WriteString("tokenHash", d.TokenHash);
                    w.WriteString("createdUtc", d.CreatedUtc);
                    w.WriteString("lastSeenUtc", d.LastSeenUtc);
                    w.WriteBoolean("isSaved", d.IsSaved);
                    w.WriteEndObject();
                }
                w.WriteEndArray();
                w.WriteEndObject();
            });
            string tmpPath = _storePath + ".tmp";
            File.WriteAllBytes(tmpPath, json);
            File.Move(tmpPath, _storePath, overwrite: true);
        }
        catch (Exception ex)
        {
            AppLog.Write("PcDeck SaveDevices", ex);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            SystemEvents.PowerModeChanged -= OnPowerModeChanged;
            NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        }
        catch { }
        Stop();
    }

    private static string BuildWaitingOrScanHtml(bool clearSavedToken = false) => $$"""
    <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
    <meta name="theme-color" content="#000000">
    <title>MyNotch Deck</title>
    <style>
      *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
      :root{--bg:#000;--surf:#121214;--surf2:#1a1a1d;--bdr:rgba(255,255,255,.12);--txt:#f4f4f5;--mut:#8b8b92;--red:#d71921;--mono:ui-monospace,'SF Mono','JetBrains Mono',Menlo,Consolas,monospace}
      body{background:radial-gradient(rgba(255,255,255,.065) 1px,transparent 1px) 0 0/14px 14px,var(--bg);color:var(--txt);font-family:-apple-system,BlinkMacSystemFont,'Inter','Segoe UI',Roboto,sans-serif;margin:0;display:flex;align-items:center;justify-content:center;min-height:100dvh;padding:22px}
      .shell{width:100%;max-width:372px;background:var(--surf);border:1px solid var(--bdr);border-radius:28px;padding:26px 22px;display:flex;flex-direction:column;gap:18px}
      .top{display:flex;align-items:center;justify-content:space-between}
      .brand{display:inline-flex;align-items:center;gap:8px;font-family:var(--mono);font-size:11px;letter-spacing:.14em;text-transform:uppercase;color:var(--mut)}
      .ndot{width:7px;height:7px;border-radius:50%;background:var(--red)}
      .link-diagram{display:flex;align-items:center;justify-content:space-between;gap:10px;background:#0a0a0c;border:1px solid rgba(255,255,255,.09);border-radius:18px;padding:12px 14px}
      .node{display:flex;align-items:center;gap:8px;font-family:var(--mono);font-size:10.5px;letter-spacing:.08em;color:var(--txt)}
      .node-ic{width:32px;height:32px;border-radius:10px;background:var(--surf2);border:1px solid var(--bdr);display:grid;place-items:center}
      .node-ic svg{width:16px;height:16px;stroke:var(--txt);fill:none;stroke-width:1.75;stroke-linecap:round;stroke-linejoin:round}
      .bridge{flex:1;display:flex;align-items:center;justify-content:center;gap:5px}
      .bridge span{width:4px;height:4px;border-radius:50%;background:rgba(255,255,255,.2)}
      .bridge span.hot{background:var(--red);width:5px;height:5px}
      h2{margin:0;font-size:23px;font-weight:700;letter-spacing:-.025em;line-height:1.15}
      p{margin:0;color:var(--mut);font-size:13.5px;line-height:1.5}
      .pill{width:100%;border:0;border-radius:999px;padding:14px 18px;font-size:14.5px;font-weight:600;cursor:pointer;letter-spacing:-.01em;display:inline-flex;align-items:center;justify-content:center;gap:8px;transition:transform .12s ease,opacity .12s ease}
      .pill:active{transform:scale(.98)}
      .pill.primary{background:var(--txt);color:#000}
      .pill.ghost{background:var(--surf2);color:var(--txt);border:1px solid var(--bdr)}
      .pill svg{width:16px;height:16px;stroke:currentColor;fill:none;stroke-width:2;stroke-linecap:round;stroke-linejoin:round}
      .form{width:100%;display:none;flex-direction:column;gap:12px;padding-top:16px;border-top:1px dashed rgba(255,255,255,.12)}
      .form.open{display:flex}
      .fld-lbl{font-family:var(--mono);font-size:10px;letter-spacing:.12em;text-transform:uppercase;color:var(--mut);margin-bottom:6px;display:flex;justify-content:space-between}
      .pin-wrap{position:relative;cursor:text}
      .pin-grid{display:grid;grid-template-columns:repeat(3,1fr) 10px repeat(3,1fr);gap:6px;align-items:center}
      .pin-cell{height:48px;border-radius:13px;background:#09090b;border:1px solid var(--bdr);display:grid;place-items:center;font-family:var(--mono);font-size:21px;font-weight:700;color:var(--txt);transition:border-color .14s ease,background .14s ease}
      .pin-cell.filled{background:#151518;border-color:rgba(255,255,255,.26)}
      .pin-cell.cur{border-color:var(--red)}
      .pin-sep{height:4px;width:4px;border-radius:50%;background:rgba(255,255,255,.28);margin:0 auto}
      #codeInp{position:absolute;inset:0;width:100%;height:100%;opacity:0;border:0;background:transparent;color:transparent;caret-color:transparent;font-size:16px}
      input#nameInp{width:100%;background:#09090b;border:1px solid var(--bdr);border-radius:14px;padding:12px 14px;color:var(--txt);font-size:14.5px;outline:none;text-align:left}
      input#nameInp:focus{border-color:rgba(255,255,255,.32)}
      .err-line{display:none;align-items:center;gap:7px;font-family:var(--mono);font-size:11px;color:#f87171;letter-spacing:.03em}
      .err-line.show{display:flex}
      .notice{display:{{(clearSavedToken ? "block" : "none")}};font-family:var(--mono);font-size:11px;color:#f87171;background:rgba(215,25,33,.12);border:1px solid rgba(215,25,33,.35);border-radius:12px;padding:9px 12px}
      .foot{font-family:var(--mono);font-size:10px;letter-spacing:.08em;text-transform:uppercase;color:#626269;text-align:center}
    </style></head><body>
    <div class="shell">
      <div class="top">
        <span class="brand"><span class="ndot"></span>MYNOTCH // DECK</span>
        <span class="brand" style="color:#626269">WI-FI LINK</span>
      </div>
      <div class="link-diagram">
        <div class="node"><div class="node-ic"><svg viewBox="0 0 24 24"><rect x="6" y="2" width="12" height="20" rx="2.5"/><path d="M10 18h4"/></svg></div><span>PHONE</span></div>
        <div class="bridge"><span></span><span></span><span class="hot"></span><span></span><span></span></div>
        <div class="node"><span>PC NOTCH</span><div class="node-ic"><svg viewBox="0 0 24 24"><rect x="2" y="4" width="20" height="14" rx="2"/><path d="M8 21h8M12 18v3"/></svg></div></div>
      </div>
      <div>
        <h2>Pair with your PC</h2>
        <p id="msg" style="margin-top:8px">Open the island's Deck tab and select <b>+ Add phone</b>. Scan the QR code or enter the 6-digit PIN.</p>
      </div>
      <div class="notice">Device was removed on PC — pair again with a new code.</div>
      <button class="pill ghost" id="openCodeBtn" onclick="toggleManual()"><svg viewBox="0 0 24 24"><rect x="3" y="11" width="18" height="10" rx="2"/><path d="M7 11V7a5 5 0 0 1 10 0v4"/></svg><span>Type code instead</span></button>
      <div class="form" id="manualForm">
        <div>
          <div class="fld-lbl"><span>6-DIGIT PIN</span><span id="pinStat">0 / 6</span></div>
          <div class="pin-wrap" onclick="focusPin()">
            <div class="pin-grid" id="pinCells">
              <div class="pin-cell cur"></div><div class="pin-cell"></div><div class="pin-cell"></div>
              <div class="pin-sep"></div>
              <div class="pin-cell"></div><div class="pin-cell"></div><div class="pin-cell"></div>
            </div>
            <input id="codeInp" type="text" inputmode="numeric" maxlength="7" autocomplete="one-time-code" aria-label="6-digit pairing PIN" />
          </div>
        </div>
        <div>
          <div class="fld-lbl"><span>DEVICE LABEL</span><span>OPTIONAL</span></div>
          <input id="nameInp" type="text" maxlength="24" placeholder="e.g. Nothing Phone / Pixel" />
        </div>
        <div class="err-line" id="errLine"><span class="ndot" style="width:5px;height:5px"></span><span id="errTxt">Enter all 6 digits from your PC notch.</span></div>
        <button class="pill primary" onclick="submitCode()"><span>Connect device</span><svg viewBox="0 0 24 24"><line x1="5" y1="12" x2="19" y2="12"/><polyline points="12 5 19 12 12 19"/></svg></button>
      </div>
      <div class="foot">Encrypted Local Session · PC Approval Required</div>
    </div>
    <script>
      if({{(clearSavedToken ? "true" : "false")}}){
        localStorage.removeItem('np_deck_tok');
        try{ history.replaceState(null,'','/'); }catch{}
      } else {
        const saved=localStorage.getItem('np_deck_tok');
        if(saved){location.replace('/?t='+encodeURIComponent(saved));}
      }
      const codeInp=document.getElementById('codeInp');
      const cells=[...document.querySelectorAll('#pinCells .pin-cell')];
      function focusPin(){ codeInp.focus(); renderPin(); }
      function renderPin(){
        const digits=codeInp.value.replace(/\D+/g,'').slice(0,6);
        if(codeInp.value!==digits) codeInp.value=digits;
        document.getElementById('pinStat').textContent=digits.length+' / 6';
        document.getElementById('errLine').classList.remove('show');
        const focused=document.activeElement===codeInp;
        cells.forEach((c,i)=>{
          const ch=digits[i]||'';
          c.textContent=ch;
          c.classList.toggle('filled', !!ch);
          c.classList.toggle('cur', focused && i===Math.min(digits.length,5));
        });
      }
      codeInp.addEventListener('input', renderPin);
      codeInp.addEventListener('focus', renderPin);
      codeInp.addEventListener('blur', renderPin);
      codeInp.addEventListener('keydown', (e)=>{ if(e.key==='Enter') submitCode(); });
      document.getElementById('nameInp').addEventListener('keydown', (e)=>{ if(e.key==='Enter') submitCode(); });
      function toggleManual(){
        const f=document.getElementById('manualForm');
        const open=f.classList.toggle('open');
        const btn=document.getElementById('openCodeBtn');
        if(btn) btn.querySelector('span').textContent=open?'Hide manual entry':'Type code instead';
        if(open) setTimeout(focusPin, 40);
      }
      function submitCode(){
        const c=codeInp.value.replace(/\D+/g,'');
        const n=document.getElementById('nameInp').value.trim();
        if(c.length!==6){
          document.getElementById('errLine').classList.add('show');
          focusPin();
          return;
        }
        let u='/p/'+encodeURIComponent(c);
        if(n)u+='?device='+encodeURIComponent(n);
        location.href=u;
      }
    </script></body></html>
    """;

    private static string BuildPairingHtml(string code) => $$"""
    <!doctype html><html><head><meta charset="utf-8"><meta name="viewport" content="width=device-width,initial-scale=1,viewport-fit=cover">
    <meta name="theme-color" content="#000000">
    <title>Pair with {{System.Net.WebUtility.HtmlEncode(Environment.MachineName)}}</title>
    <style>
      *{box-sizing:border-box;-webkit-tap-highlight-color:transparent}
      body{background:radial-gradient(rgba(255,255,255,.065) 1px,transparent 1px) 0 0/14px 14px,#000;color:#f4f4f5;font-family:-apple-system,BlinkMacSystemFont,'Inter','Segoe UI',Roboto,sans-serif;margin:0;display:grid;place-items:center;min-height:100dvh;padding:24px}
      .card{background:#121214;border:1px solid rgba(255,255,255,.12);border-radius:28px;padding:26px 24px;max-width:360px;width:100%;display:flex;flex-direction:column;gap:16px}
      .top-row{display:flex;align-items:center;justify-content:space-between;gap:10px}
      .eyebrow{display:inline-flex;align-items:center;gap:8px;font-family:ui-monospace,'SF Mono',Menlo,monospace;font-size:10.5px;letter-spacing:.14em;text-transform:uppercase;color:#8b8b92}
      .dot{width:7px;height:7px;border-radius:50%;background:#d71921;animation:pulse 1.3s ease-in-out infinite}
      @keyframes pulse{0%,100%{opacity:1;transform:scale(1) }50%{opacity:.35;transform:scale(.82) } }
      .pin-pill{font-family:ui-monospace,'SF Mono',Menlo,monospace;font-size:11.5px;letter-spacing:.14em;color:#f4f4f5;background:#1a1a1d;border:1px solid rgba(255,255,255,.1);border-radius:999px;padding:5px 11px}
      .bridge-box{display:flex;align-items:center;justify-content:space-between;gap:10px;background:#0a0a0c;border:1px solid rgba(255,255,255,.09);border-radius:18px;padding:14px}
      .dev-ic{width:38px;height:38px;border-radius:12px;background:#1a1a1d;border:1px solid rgba(255,255,255,.12);display:grid;place-items:center;flex-shrink:0}
      .dev-ic svg{width:18px;height:18px;stroke:#f4f4f5;fill:none;stroke-width:1.75;stroke-linecap:round;stroke-linejoin:round}
      .matrix{display:grid;grid-template-columns:repeat(6,5px);gap:6px;padding:2px 0}
      .matrix span{width:5px;height:5px;border-radius:50%;background:rgba(255,255,255,.16);animation:scan 1.4s infinite}
      .matrix span:nth-child(2n){animation-delay:.15s}.matrix span:nth-child(3n){animation-delay:.3s}.matrix span:nth-child(5n){animation-delay:.45s}
      @keyframes scan{0%,100%{background:rgba(255,255,255,.14) }45%{background:#f4f4f5}60%{background:#d71921 } }
      h2{margin:0;font-size:21px;font-weight:700;letter-spacing:-.02em}
      p{color:#8b8b92;font-size:13.5px;line-height:1.5;margin:0}
      .back-btn{display:none;width:100%;border:1px solid rgba(255,255,255,.14);background:#1a1a1d;color:#f4f4f5;border-radius:999px;padding:13px 16px;font-size:14px;font-weight:600;cursor:pointer;text-align:center;text-decoration:none}
    </style></head><body>
    <div class="card">
      <div class="top-row">
        <div class="eyebrow"><span class="dot" id="pDot"></span><span id="eyebrowTxt">AWAITING APPROVAL</span></div>
        <div class="pin-pill">{{(code.Length == 6 ? $"{code[..3]} {code[3..]}" : code)}}</div>
      </div>
      <div class="bridge-box">
        <div class="dev-ic"><svg viewBox="0 0 24 24"><rect x="6" y="2" width="12" height="20" rx="2.5"/><path d="M10 18h4"/></svg></div>
        <div class="matrix" id="sp"><span></span><span></span><span></span><span></span><span></span><span></span><span></span><span></span><span></span><span></span><span></span><span></span></div>
        <div class="dev-ic"><svg viewBox="0 0 24 24"><rect x="2" y="4" width="20" height="14" rx="2"/><path d="M8 21h8M12 18v3"/></svg></div>
      </div>
      <h2 id="title">Connecting to {{System.Net.WebUtility.HtmlEncode(Environment.MachineName)}}</h2>
      <p id="msg">Click <b>Allow</b> on the notch at the top of your PC screen to finish pairing this phone.</p>
      <a class="back-btn" id="retryBtn" href="/">Try another code</a>
    </div>
    <script>
    const CODE='{{code}}';
    const DEV=new URLSearchParams(location.search).get('device')||'';
    function showFailed(title, msg){
      document.getElementById('sp').style.opacity='0.22';
      document.getElementById('eyebrowTxt').textContent='DECLINED';
      document.getElementById('pDot').style.animation='none';
      document.getElementById('title').textContent=title;
      document.getElementById('msg').textContent=msg;
      document.getElementById('retryBtn').style.display='block';
    }
    async function start(){
      let url='/pair-request?code='+encodeURIComponent(CODE);
      if(DEV)url+='&device='+encodeURIComponent(DEV);
      const r=await fetch(url,{method:'POST'});
      if(!r.ok){showFailed('Code expired','Generate a fresh QR code in MyNotch Deck and try again.');return;}
      const d=await r.json();
      let inFlight=false;
      const poll=setInterval(async()=>{
        if(inFlight)return;
        inFlight=true;
        try{
          const sr=await fetch('/pair-status?id='+encodeURIComponent(d.requestId)+'&s='+encodeURIComponent(d.pollSecret||''));
          if(!sr.ok)return;
          const sd=await sr.json();
          if(sd.status==='approved'&&sd.token){
            clearInterval(poll);
            localStorage.setItem('np_deck_tok', sd.token);
            location.replace('/?t='+encodeURIComponent(sd.token));
          }else if(sd.status==='denied'){
            clearInterval(poll);
            showFailed('Connection declined','The pairing request was denied or timed out.');
          }
        }finally{inFlight=false;}
      }, 650);
    }
    start();
    </script></body></html>
    """;

    private static string BuildPwaHtml(string token) => $$"""
    <!DOCTYPE html>
    <html lang="en">
    <head>
    <meta charset="utf-8" />
    <meta name="viewport" content="width=device-width,initial-scale=1,maximum-scale=1,user-scalable=no,viewport-fit=cover" />
    <meta name="mobile-web-app-capable" content="yes" />
    <meta name="apple-mobile-web-app-capable" content="yes" />
    <meta name="apple-mobile-web-app-title" content="MyNotch" />
    <meta name="apple-mobile-web-app-status-bar-style" content="black-translucent" />
    <meta name="theme-color" content="#090A0D" />
    <link rel="icon" type="image/png" sizes="192x192" href="/pwa-icon.png" />
    <link rel="apple-touch-icon" sizes="180x180" href="/apple-touch-icon.png" />
    <link rel="manifest" href="/manifest.json?t={{Uri.EscapeDataString(token)}}" />
    <title>MyNotch Deck</title>
    <style>
      :root{
        --bg:#090A0D;--card:#13151B;--card2:#1A1D25;--border:rgba(255,255,255,.08);--border2:rgba(255,255,255,.16);
        --txt:#F4F5F7;--mut:#9BA3B0;--dim:#5C6370;--live:#22C55E;--warn:#F59E0B;--danger:#EF4444;
        --dangerBg:rgba(239,68,68,.12);--dangerBr:rgba(239,68,68,.34);--inv:#F4F5F7;--invFg:#090A0D;
        --nav:rgba(19,21,27,.84);--ease:cubic-bezier(0.22,1,0.36,1);
        --sans:-apple-system,BlinkMacSystemFont,"SF Pro Text","Segoe UI",system-ui,sans-serif;
        --mono:ui-monospace,"SF Mono",Menlo,Consolas,monospace;
      }
      body.theme-light{
        --bg:#F5F6F8;--card:#FFFFFF;--card2:#EDEFF3;--border:rgba(0,0,0,.08);--border2:rgba(0,0,0,.16);
        --txt:#0B0D12;--mut:#5C6573;--dim:#9AA1AD;--inv:#0B0D12;--invFg:#FFFFFF;--nav:rgba(255,255,255,.88);
      }
      *{box-sizing:border-box;-webkit-tap-highlight-color:transparent;user-select:none;-webkit-user-select:none}
      [hidden],.hidden{display:none !important}
      html,body{margin:0;padding:0;height:100%;background:var(--bg);color:var(--txt);font-family:var(--sans);overflow:hidden;overflow-x:hidden;-webkit-font-smoothing:antialiased;color-scheme:dark}
      body.theme-light{color-scheme:light}
      button{font:inherit;color:inherit;background:none;border:0;padding:0;cursor:pointer}
      input,textarea{font:inherit}
      svg{stroke:currentColor;fill:none;stroke-width:1.5;stroke-linecap:round;stroke-linejoin:round;flex-shrink:0}
    
      .app{display:flex;flex-direction:column;height:100dvh;max-width:560px;margin:0 auto;padding:calc(env(safe-area-inset-top) + 12px) max(16px,env(safe-area-inset-right)) 0 max(16px,env(safe-area-inset-left));gap:12px;min-width:0;overflow-x:hidden}
    
      .hdr{display:flex;align-items:center;justify-content:space-between;gap:10px;min-height:32px;flex-shrink:0}
      .brand{display:flex;align-items:center;gap:9px;min-width:0}
      .conn{width:8px;height:8px;border-radius:50%;background:var(--warn);flex-shrink:0;transition:background-color 160ms var(--ease)}
      .conn.live{background:var(--live)}
      .conn.off{background:var(--dim)}
      .wordmark{font-size:17px;font-weight:700;letter-spacing:-.02em}
      .hdr-r{display:flex;align-items:center;gap:8px;min-width:0}
      .pill{display:inline-flex;align-items:center;gap:8px;height:28px;padding:0 11px;border-radius:999px;background:var(--card);border:1px solid var(--border);font-size:12px;font-weight:600;color:var(--mut);font-variant-numeric:tabular-nums;white-space:nowrap}
      .pill b{color:var(--txt);font-weight:600}
      .pill .sep{width:1px;height:12px;background:var(--border2)}
      .pill.rec{color:var(--danger);border-color:var(--dangerBr);background:var(--dangerBg)}
      .rdot{width:6px;height:6px;border-radius:50%;background:var(--danger);animation:blink 1.2s ease-in-out infinite}
      @keyframes blink{50%{opacity:.25} }
    
      .offline{display:none;flex:1;min-height:0;align-items:center;justify-content:center}
      body.is-disconnected .offline{display:flex}
      body.is-disconnected .views,body.is-disconnected .dock{display:none}
      .off-card{width:100%;max-width:360px;background:var(--card);border:1px solid var(--border);border-radius:22px;padding:24px 20px;display:flex;flex-direction:column;gap:16px}
      .off-title{margin:0;font-size:21px;font-weight:700;letter-spacing:-.02em}
      .off-msg{margin:6px 0 0;color:var(--mut);font-size:13.5px;line-height:1.5}
      .off-meta{font-size:12px;color:var(--dim);text-align:center;font-variant-numeric:tabular-nums}
    
      .views{flex:1;min-height:0;display:flex;flex-direction:column;position:relative;overflow-x:hidden}
      .view{display:none;flex:1;min-height:0;flex-direction:column;gap:14px;overflow-y:auto;overflow-x:hidden;-webkit-overflow-scrolling:touch;padding:2px 2px 18px;scrollbar-width:none;min-width:0}
      .view::-webkit-scrollbar{display:none}
      .view.active{display:flex;animation:viewIn 160ms var(--ease)}
      @keyframes viewIn{from{opacity:0;transform:translateY(6px)}to{opacity:1;transform:none} }
    
      .sec{display:flex;align-items:baseline;justify-content:space-between;gap:10px;min-width:0}
      .sec h1{margin:0;font-size:22px;font-weight:700;letter-spacing:-.02em;min-width:0;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      .sec .meta{font-size:12px;color:var(--mut);font-variant-numeric:tabular-nums;white-space:nowrap}
      .lbl{font-size:11.5px;font-weight:600;letter-spacing:.06em;text-transform:uppercase;color:var(--mut);margin:6px 2px -4px}
      .card{background:var(--card);border:1px solid var(--border);border-radius:18px;padding:14px;min-width:0;display:flex;flex-direction:column;gap:12px}
    
      .btn{width:100%;height:48px;border-radius:14px;display:flex;align-items:center;justify-content:center;gap:8px;padding:0 14px;font-size:14.5px;font-weight:600;background:var(--card2);border:1px solid var(--border);color:var(--txt);transition:transform 160ms var(--ease),background-color 160ms var(--ease);min-width:0}
      .btn svg{width:18px;height:18px}
      .btn.pri{background:var(--inv);color:var(--invFg);border-color:transparent}
      .btn.sm{width:auto;height:40px;padding:0 14px;border-radius:999px;font-size:13px}
      .btn.ghost{color:var(--danger);background:var(--dangerBg);border-color:var(--dangerBr)}
      .btn:disabled{opacity:.5}
      .btn:active,.tile:active,.pwr:active,.mcard:active,.pill-btn:active,.app-tile:active,.drop:active,.dl:active,.dnav:active,.kkey:active,.kbd-send:active,.bsearch-go:active{transform:scale(.97)}
      .btn:active,.tile:active,.mcard:active,.app-tile:active,.pwr:active,.kkey:active,.drop:active{background:var(--card2)}
    
      .pad{position:relative;height:clamp(230px,44vh,360px);flex-shrink:0;border-radius:22px;background:var(--card);border:1px solid var(--border);overflow:hidden;touch-action:none;display:flex;align-items:center;justify-content:center;text-align:center}
      #padDots{position:absolute;inset:0;width:100%;height:100%;pointer-events:none}
      #padHint{position:relative;font-size:14px;font-weight:600;color:var(--mut);line-height:1.4;pointer-events:none;transition:opacity 160ms var(--ease);padding:0 24px}
      #padHint small{display:block;font-size:12px;font-weight:500;color:var(--dim);margin-top:6px;line-height:1.5}
      .row3{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr) 56px;gap:8px}
      .row3 .btn.icon{width:56px;padding:0}
      .kbd-drawer{display:none;flex-direction:column;gap:8px}
      .kbd-drawer.open{display:flex}
      .kbd-row{display:flex;gap:8px}
      .kbd-row input{flex:1;min-width:0;height:44px;background:var(--card);border:1px solid var(--border);border-radius:14px;padding:0 13px;color:var(--txt);font-size:15px;outline:none;user-select:text;-webkit-user-select:text}
      .kbd-row input:focus{border-color:var(--border2)}
      .kbd-send{height:44px;padding:0 16px;border-radius:14px;background:var(--inv);color:var(--invFg);font-weight:600;font-size:14px;flex-shrink:0}
      .kbd-keys{display:flex;gap:6px;overflow-x:auto;scrollbar-width:none}
      .kkey{flex-shrink:0;height:36px;padding:0 13px;border-radius:999px;background:var(--card);border:1px solid var(--border);font-size:13px;font-weight:600;white-space:nowrap;transition:transform 160ms var(--ease),background-color 160ms var(--ease)}
    
      .tiles{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:10px}
      .tile{min-height:96px;border-radius:18px;background:var(--card);border:1px solid var(--border);display:flex;flex-direction:column;align-items:flex-start;justify-content:space-between;gap:10px;padding:14px;text-align:left;transition:transform 160ms var(--ease),background-color 160ms var(--ease);min-width:0}
      .tile svg{width:22px;height:22px}
      .tile span{font-size:14px;font-weight:600}
      .tile-bri{min-height:96px;border-radius:18px;background:var(--card);border:1px solid var(--border);display:flex;flex-direction:column;justify-content:space-between;gap:10px;padding:14px;min-width:0}
      .tile-top{display:flex;align-items:center;gap:8px;min-width:0}
      .tile-top svg{width:22px;height:22px}
      .tile-top span{font-size:14px;font-weight:600;flex:1;min-width:0;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
      .tile-top b{font-size:13px;font-weight:600;color:var(--mut);font-variant-numeric:tabular-nums}
    
      .stats3{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:8px}
      .stat{background:var(--card);border:1px solid var(--border);border-radius:16px;padding:12px 10px;display:flex;flex-direction:column;gap:6px;min-width:0}
      .stat-k{font-size:11px;font-weight:600;letter-spacing:.04em;text-transform:uppercase;color:var(--mut);display:flex;align-items:center;gap:6px;min-width:0}
      .stat-v{font-size:22px;font-weight:700;letter-spacing:-.02em;font-variant-numeric:tabular-nums}
      .bars{display:grid;grid-template-columns:repeat(10,minmax(0,1fr));gap:3px;margin-top:2px}
      .bars span{height:4px;border-radius:2px;background:var(--card2);transition:background-color 160ms var(--ease)}
      .bars span.on{background:var(--txt)}
      .bars.hot span.on{background:var(--danger)}
      .bars.chg span.on{background:var(--live)}
      .chg-dot{display:none;width:6px;height:6px;border-radius:50%;background:var(--live)}
      .net{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:8px}
      .net div{background:var(--card);border:1px solid var(--border);border-radius:14px;padding:11px 12px;display:flex;justify-content:space-between;align-items:center;font-size:12.5px;color:var(--mut);min-width:0}
      .net b{color:var(--txt);font-weight:600;font-variant-numeric:tabular-nums}
    
      .seg{display:flex;background:var(--card);border:1px solid var(--border);border-radius:14px;padding:3px;gap:3px;flex-shrink:0}
      .seg button{flex:1;min-width:0;height:38px;border-radius:11px;color:var(--mut);font-size:13px;font-weight:600;transition:background-color 160ms var(--ease),color 160ms var(--ease)}
      .seg button.active{background:var(--inv);color:var(--invFg)}
      .mode-grid{display:grid;grid-template-columns:repeat(3,minmax(0,1fr));gap:8px}
      .mcard{min-height:84px;border-radius:16px;background:var(--card);border:1px solid var(--border);color:var(--txt);display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;font-size:12.5px;font-weight:600;padding:8px 6px;position:relative;transition:transform 160ms var(--ease),background-color 160ms var(--ease);min-width:0}
      .mcard svg{width:22px;height:22px}
      .mcard.rec{color:var(--danger);border-color:var(--dangerBr);background:var(--dangerBg)}
      .mcard.rec::after{content:'';position:absolute;top:10px;right:10px;width:6px;height:6px;border-radius:50%;background:var(--danger)}
      .present-wrap{display:flex;flex-direction:column;gap:8px}
      .present-timer{text-align:center;font-size:32px;font-weight:700;font-variant-numeric:tabular-nums;padding:6px 0}
      .present-big{min-height:96px;border-radius:18px;background:var(--inv);color:var(--invFg);display:flex;align-items:center;justify-content:center;gap:10px;font-size:15px;font-weight:600;transition:transform 160ms var(--ease)}
      .present-row{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px}
      .present-row .mcard{min-height:64px}
      .pwr2{display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1fr);gap:8px}
      .pwr{height:52px;border-radius:14px;background:var(--card);border:1px solid var(--border);display:flex;align-items:center;justify-content:center;gap:8px;font-size:14px;font-weight:600;transition:transform 160ms var(--ease),background-color 160ms var(--ease),border-color 160ms var(--ease);min-width:0}
      .pwr svg{width:18px;height:18px}
      .pwr.danger{color:var(--danger)}
      .pwr.armed{background:var(--danger);border-color:var(--danger);color:#FFFFFF}
      .inst{display:flex;align-items:center;justify-content:space-between;gap:12px;background:var(--card);border:1px solid var(--border);border-radius:16px;padding:13px 14px;min-width:0}
      .inst-t{font-size:14px;font-weight:600}
      .inst-s{font-size:12px;color:var(--mut);margin-top:2px}
    
      .media{display:flex;flex-direction:column;align-items:center;gap:16px;padding-top:4px}
      .art{position:relative;width:min(64vw,248px);aspect-ratio:1/1;border-radius:20px;overflow:hidden;background:var(--card);border:1px solid var(--border);display:flex;align-items:center;justify-content:center;flex-shrink:0}
      .art img{position:absolute;inset:0;width:100%;height:100%;object-fit:cover;display:none}
      .art-empty{display:flex;flex-direction:column;align-items:center;gap:6px;color:var(--mut);text-align:center;padding:16px}
      .art-empty svg{width:40px;height:40px;margin-bottom:4px}
      .art-empty b{color:var(--txt);font-size:15px;font-weight:600}
      .art-empty span{font-size:12.5px}
      .art-badge{position:absolute;top:10px;left:10px;z-index:2;display:none;align-items:center;gap:6px;height:24px;padding:0 10px;border-radius:999px;background:rgba(9,10,13,.72);color:#F4F5F7;font-size:11px;font-weight:600;letter-spacing:.04em}
      .art-badge.live{display:inline-flex}
      .live-dot{width:6px;height:6px;border-radius:50%;background:var(--live)}
      .np{width:100%;text-align:center;min-width:0}
      .track-title{font-size:20px;font-weight:700;letter-spacing:-.02em;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
      .track-artist{font-size:14px;color:var(--mut);margin-top:3px;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
      .scrub{width:100%;display:flex;align-items:center;gap:10px;font-size:12px;color:var(--mut);font-variant-numeric:tabular-nums}
      .scrub span{min-width:36px}
      .scrub span:last-child{text-align:right}
      .transport{width:100%;display:grid;grid-template-columns:minmax(0,1fr) minmax(0,1.4fr) minmax(0,1fr);gap:10px}
      .pill-btn{height:60px;border-radius:999px;background:var(--card2);border:1px solid var(--border);color:var(--txt);display:flex;align-items:center;justify-content:center;transition:transform 160ms var(--ease),background-color 160ms var(--ease);min-width:0}
      .pill-btn svg{width:22px;height:22px}
      .pill-btn.play{background:var(--inv);color:var(--invFg);border-color:transparent}
      .pill-btn.play svg{width:24px;height:24px;fill:currentColor;stroke:none}
      .pill-btn.sm{height:44px;flex:0 0 48px;border-radius:14px}
      .pill-btn.sm svg{width:20px;height:20px}
      .vol{width:100%;display:flex;align-items:center;gap:10px}
      .vol-val{width:34px;text-align:right;font-size:13px;color:var(--mut);font-variant-numeric:tabular-nums}
    
      .rng{position:relative;flex:1;min-width:0;height:28px;display:flex;align-items:center}
      .rng::before{content:'';position:absolute;left:0;right:0;top:12px;height:4px;border-radius:4px;background:var(--border2)}
      .rng::after{content:'';position:absolute;left:0;top:12px;width:var(--pct,0%);height:4px;border-radius:4px;background:var(--txt);pointer-events:none}
      .rng input{position:relative;z-index:1;width:100%;height:28px;margin:0;-webkit-appearance:none;appearance:none;background:transparent;outline:none;cursor:pointer}
      .rng input::-webkit-slider-runnable-track{height:28px;background:transparent}
      .rng input::-webkit-slider-thumb{-webkit-appearance:none;appearance:none;width:20px;height:20px;margin-top:4px;border-radius:50%;background:var(--txt);border:0;box-shadow:0 0 0 3px var(--bg);transition:transform 160ms var(--ease)}
      .rng input:active::-webkit-slider-thumb{transform:scale(1.12)}
      .rng input::-moz-range-track{height:28px;background:transparent;border:0}
      .rng input::-moz-range-thumb{width:20px;height:20px;border:0;border-radius:50%;background:var(--txt)}
      .rng input:disabled{opacity:.4}
    
      .bsearch{display:flex;align-items:center;gap:8px;height:44px;background:var(--card);border:1px solid var(--border);border-radius:14px;padding:0 6px 0 13px;flex-shrink:0;transition:border-color 160ms var(--ease);min-width:0}
      .bsearch:focus-within{border-color:var(--border2)}
      .bsearch-ico{width:16px;height:16px;color:var(--mut)}
      .bsearch input{flex:1;min-width:0;height:100%;background:transparent;border:0;color:var(--txt);font-size:15px;outline:none;user-select:text;-webkit-user-select:text}
      .bsearch input::placeholder{color:var(--dim)}
      .bsearch-go{width:34px;height:34px;border-radius:10px;display:grid;place-items:center;color:var(--mut);flex-shrink:0;transition:transform 160ms var(--ease),background-color 160ms var(--ease),color 160ms var(--ease)}
      .bsearch-go svg{width:17px;height:17px}
      .bsearch:focus-within .bsearch-go{color:var(--txt)}
      .apps-grid{display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:8px}
      .app-tile{aspect-ratio:1/1;border-radius:16px;background:var(--card);border:1px solid var(--border);color:var(--txt);display:flex;flex-direction:column;align-items:center;justify-content:center;gap:7px;padding:8px 6px;position:relative;min-width:0;transition:transform 160ms var(--ease),background-color 160ms var(--ease),border-color 160ms var(--ease)}
      .app-tile img,.app-fb{width:34px;height:34px;border-radius:10px;object-fit:contain}
      .app-fb{background:var(--card2);display:grid;place-items:center;font-weight:700;font-size:15px}
      .app-tile span{font-size:11.5px;font-weight:500;max-width:100%;overflow:hidden;text-overflow:ellipsis;white-space:nowrap}
      .app-tile.selected{border-color:var(--border2);background:var(--card2)}
      .pin-tag{position:absolute;top:8px;right:8px;width:5px;height:5px;border-radius:50%;background:var(--mut)}
    
      .send{transition:border-color 160ms var(--ease),background-color 160ms var(--ease)}
      .send.over{border-color:var(--border2);background:var(--card2)}
      .card-hd{display:flex;align-items:center;justify-content:space-between;gap:10px;min-width:0}
      .ttl{font-size:15px;font-weight:600}
      .sub{font-size:12px;color:var(--mut);margin-top:2px;line-height:1.4}
      .drop{width:100%;min-height:104px;border-radius:16px;border:1px dashed var(--border2);background:var(--card2);color:var(--mut);display:flex;flex-direction:column;align-items:center;justify-content:center;gap:8px;font-size:13.5px;font-weight:500;text-align:center;padding:12px;transition:transform 160ms var(--ease),background-color 160ms var(--ease)}
      .drop svg{width:24px;height:24px;color:var(--txt)}
      .drop:disabled{opacity:.6}
      .prog{display:none;flex-direction:column;gap:7px}
      .prog.show{display:flex}
      .bar-bg{height:4px;border-radius:4px;background:var(--border2);overflow:hidden}
      .bar{height:100%;width:0%;background:var(--txt);border-radius:4px;transition:width 120ms linear}
      .prog-st{display:flex;justify-content:space-between;gap:8px;font-size:12.5px;color:var(--mut);font-variant-numeric:tabular-nums;min-width:0}
      .prog-st span:first-child{overflow:hidden;text-overflow:ellipsis;white-space:nowrap;min-width:0}
      .prog.ok #upName{color:var(--live)}
      .prog.err #upName{color:var(--danger)}
      .txt{width:100%;min-height:76px;resize:none;background:var(--card2);border:1px solid var(--border);border-radius:14px;padding:12px 13px;color:var(--txt);font-size:15px;line-height:1.4;outline:none;user-select:text;-webkit-user-select:text}
      .txt:focus{border-color:var(--border2)}
      .clip{font-family:var(--mono);font-size:12.5px;line-height:1.5;white-space:pre-wrap;word-break:break-word;max-height:120px;overflow:auto;color:var(--txt);user-select:text;-webkit-user-select:text}
      .flist{display:flex;flex-direction:column;gap:8px}
      .frow{display:flex;align-items:center;gap:12px;background:var(--card);border:1px solid var(--border);border-radius:16px;padding:10px 12px;min-width:0;transition:border-color 220ms var(--ease)}
      .frow.pushed{border-color:var(--live)}
      .fext{width:44px;height:44px;border-radius:12px;background:var(--card2);border:1px solid var(--border);display:grid;place-items:center;font-family:var(--mono);font-size:10.5px;font-weight:700;letter-spacing:.02em;text-transform:uppercase;flex-shrink:0;color:var(--txt);overflow:hidden}
      .fmeta{flex:1;min-width:0}
      .fname{font-size:14px;font-weight:600;white-space:nowrap;overflow:hidden;text-overflow:ellipsis}
      .fsize{font-size:12px;color:var(--mut);margin-top:2px;font-variant-numeric:tabular-nums}
      .dl{height:36px;padding:0 13px;border-radius:999px;background:var(--inv);color:var(--invFg);font-size:13px;font-weight:600;display:inline-flex;align-items:center;gap:6px;flex-shrink:0;text-decoration:none;transition:transform 160ms var(--ease)}
      .dl svg{width:15px;height:15px}
      .empty{background:var(--card);border:1px solid var(--border);border-radius:16px;padding:22px 16px;text-align:center;color:var(--mut);font-size:13px;line-height:1.5}
    
      .dock{flex-shrink:0;display:grid;grid-template-columns:repeat(4,minmax(0,1fr));gap:4px;padding:5px;margin:0 0 calc(env(safe-area-inset-bottom) + 10px);border-radius:22px;background:var(--nav);border:1px solid var(--border);backdrop-filter:blur(16px);-webkit-backdrop-filter:blur(16px)}
      .dnav{min-height:52px;border-radius:17px;display:flex;flex-direction:column;align-items:center;justify-content:center;gap:4px;font-size:11px;font-weight:600;color:var(--mut);transition:transform 160ms var(--ease),background-color 160ms var(--ease),color 160ms var(--ease);min-width:0}
      .dnav svg{width:22px;height:22px;stroke-width:1.5}
      .dnav.active{background:var(--card2);color:var(--txt)}
    
      .sheet-bg{position:fixed;inset:0;z-index:40;background:rgba(0,0,0,.6);display:none;align-items:flex-end;justify-content:center;padding:12px}
      .sheet-bg.open{display:flex}
      .sheet{width:100%;max-width:420px;background:var(--card);border:1px solid var(--border2);border-radius:22px;padding:20px 18px;display:flex;flex-direction:column;gap:14px}
      .sheet h3{margin:0;font-size:17px;font-weight:700}
      .sheet p{margin:0;font-size:13.5px;color:var(--mut);line-height:1.5}
      .sheet-steps{display:flex;flex-direction:column;gap:8px;background:var(--card2);border:1px solid var(--border);border-radius:14px;padding:12px 13px;font-size:13px;line-height:1.5}
    
      @media (max-width:359px){
        .apps-grid{grid-template-columns:repeat(3,minmax(0,1fr))}
        .stat-v{font-size:18px}
        .mode-grid{grid-template-columns:repeat(2,minmax(0,1fr))}
      }
      @media (orientation:landscape) and (max-height:540px){
        .media{flex-direction:row;justify-content:center;gap:22px}
        .art{width:min(36vw,200px)}
        .apps-grid{grid-template-columns:repeat(6,minmax(0,1fr))}
      }
      @media (prefers-reduced-motion:reduce){
        *{animation:none !important;transition:none !important}
      }
    </style>
    </head>
    <body>
    <div class="app">
      <header class="hdr">
        <div class="brand"><span class="conn" id="connDot"></span><span class="wordmark">MyNotch</span></div>
        <div class="hdr-r">
          <span class="pill rec" id="recPill" hidden><i class="rdot"></i><span id="recTxt">REC 0:00</span></span>
          <span class="pill"><span id="batTxt">--%</span><i class="sep"></i><span id="pingTxt">-- ms</span></span>
        </div>
      </header>
    
      <div class="offline" id="offlinePanel">
        <div class="off-card">
          <div>
            <h2 class="off-title" id="offTitle">PC Deck is off</h2>
            <p class="off-msg">Turn PC Deck back on inside the notch on your PC, then tap Reconnect.</p>
          </div>
          <button class="btn pri" id="reconnectBtn" onclick="reconnectNow()">Reconnect now</button>
          <button class="btn" onclick="forgetLocalToken()">Forget this PC</button>
          <div class="off-meta" id="offStat">Waiting for PC Deck on Wi-Fi…</div>
        </div>
      </div>
    
      <main class="views">
        <section class="view active" id="v-remote">
          <div class="sec"><h1 id="pcHdr">Desk PC</h1><span class="meta">Remote</span></div>
          <div class="pad" id="touchPad">
            <canvas id="padDots"></canvas>
            <div id="padHint">Trackpad<small>Drag to move · tap to click<br/>two fingers to scroll or right-click</small></div>
          </div>
          <div class="row3">
            <button class="btn" onclick="send({type:'mouse_click',button:'left'})">Left click</button>
            <button class="btn" onclick="send({type:'mouse_click',button:'right'})">Right click</button>
            <button class="btn icon" id="kbdToggleBtn" aria-label="Keyboard" onclick="toggleKbd()"><svg viewBox="0 0 24 24" width="20" height="20"><rect x="2" y="5" width="20" height="14" rx="2"/><line x1="6" y1="9" x2="6" y2="9"/><line x1="10" y1="9" x2="10" y2="9"/><line x1="14" y1="9" x2="14" y2="9"/><line x1="18" y1="9" x2="18" y2="9"/><line x1="7" y1="15" x2="17" y2="15"/></svg></button>
          </div>
          <div class="kbd-drawer" id="kbdDrawer">
            <div class="kbd-row">
              <input id="kbdInput" type="text" placeholder="Type text for your PC…" autocomplete="off" />
              <button class="kbd-send" onclick="sendTyped()">Send</button>
            </div>
            <div class="kbd-keys">
              <button class="kkey" onclick="send({type:'key_tap',key:'Enter'})">Enter</button>
              <button class="kkey" onclick="send({type:'key_tap',key:'Backspace'})">Bksp</button>
              <button class="kkey" onclick="send({type:'key_tap',key:'Escape'})">Esc</button>
              <button class="kkey" onclick="send({type:'macro',name:'work_copy'})">Copy</button>
              <button class="kkey" onclick="send({type:'macro',name:'work_paste'})">Paste</button>
              <button class="kkey" onclick="send({type:'macro',name:'work_undo'})">Undo</button>
            </div>
          </div>
    
          <div class="lbl">Quick actions</div>
          <div class="tiles">
            <button class="tile" onclick="send({type:'power',action:'lock'})"><svg viewBox="0 0 24 24"><rect x="4" y="11" width="16" height="10" rx="2"/><path d="M8 11V7a4 4 0 0 1 8 0v4"/></svg><span>Lock</span></button>
            <button class="tile" onclick="send({type:'power',action:'sleep'})"><svg viewBox="0 0 24 24"><path d="M21 12.8A9 9 0 1 1 11.2 3a7 7 0 0 0 9.8 9.8z"/></svg><span>Sleep</span></button>
            <button class="tile" onclick="send({type:'macro',name:'screenshot'})"><svg viewBox="0 0 24 24"><path d="M23 19a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4l2-3h6l2 3h4a2 2 0 0 1 2 2z"/><circle cx="12" cy="13" r="4"/></svg><span>Screenshot</span></button>
            <div class="tile-bri">
              <div class="tile-top"><svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="4"/><path d="M12 2v2M12 20v2M4.9 4.9l1.4 1.4M17.7 17.7l1.4 1.4M2 12h2M20 12h2M4.9 19.1l1.4-1.4M17.7 6.3l1.4-1.4"/></svg><span>Brightness</span><b id="briVal">50%</b></div>
              <div class="rng"><input type="range" id="briSlider" min="0" max="100" value="50" aria-label="PC brightness" /></div>
            </div>
          </div>
    
          <div class="lbl">System</div>
          <div class="stats3">
            <div class="stat"><div class="stat-k">CPU</div><div class="stat-v" id="pCpu">0%</div><div class="bars" id="pCpuDots"></div></div>
            <div class="stat"><div class="stat-k">RAM</div><div class="stat-v" id="pRam">0%</div><div class="bars" id="pRamDots"></div></div>
            <div class="stat"><div class="stat-k">Power<i class="chg-dot" id="pBatChg"></i></div><div class="stat-v" id="pBat">100%</div><div class="bars" id="pBatDots"></div></div>
          </div>
          <div class="net">
            <div><span>Down</span><b id="pNetDown">0.0 Mbps</b></div>
            <div><span>Up</span><b id="pNetUp">0.0 Mbps</b></div>
          </div>
    
          <div class="lbl">Modes</div>
          <div class="seg" id="modeSeg">
            <button class="active" data-m="game">Game</button>
            <button data-m="present">Present</button>
            <button data-m="movie">Movie</button>
            <button data-m="work">Work</button>
          </div>
          <div id="modeBody"></div>
    
          <div class="lbl">Power</div>
          <div class="pwr2">
            <button class="pwr danger" onclick="armPower(this,'restart')"><svg viewBox="0 0 24 24"><path d="M23 4v6h-6"/><path d="M20.5 15a9 9 0 1 1-2.1-9.4L23 10"/></svg><span class="pwr-lbl">Restart</span></button>
            <button class="pwr danger" onclick="armPower(this,'shutdown')"><svg viewBox="0 0 24 24"><path d="M18.4 6.6a9 9 0 1 1-12.8 0"/><line x1="12" y1="2" x2="12" y2="12"/></svg><span class="pwr-lbl">Shut down</span></button>
          </div>
    
          <div class="lbl">Appearance</div>
          <div class="seg" id="lookSeg">
            <button data-l="dark">Dark</button>
            <button data-l="auto">Auto</button>
            <button data-l="light">Light</button>
          </div>
          <div class="inst" id="installPcCard">
            <div><div class="inst-t">Install as phone app</div><div class="inst-s">Opens full-screen from your Home Screen</div></div>
            <button class="btn sm" onclick="triggerInstall()">Install</button>
          </div>
          <button class="btn ghost" onclick="forgetLocalToken()">Unpair this phone</button>
        </section>
    
        <section class="view" id="v-media">
          <div class="media">
            <div class="art">
              <div class="art-badge" id="artBadge"><i class="live-dot"></i><span>Playing</span></div>
              <img id="artImg" alt="" />
              <div class="art-empty" id="artEmpty">
                <svg viewBox="0 0 24 24"><circle cx="12" cy="12" r="9" stroke-dasharray="1.5 2.5"/><circle cx="12" cy="12" r="5" stroke-dasharray="1.2 2.2"/><circle cx="12" cy="12" r="1.5" fill="currentColor" stroke="none"/></svg>
                <b>Nothing playing</b>
                <span>Start media on your PC</span>
              </div>
            </div>
            <div class="np">
              <div class="track-title" id="tTitle">Nothing playing</div>
              <div class="track-artist" id="tArtist">Start media on your PC</div>
            </div>
            <div class="scrub">
              <span id="posTxt">0:00</span>
              <div class="rng"><input type="range" id="seekSlider" min="0" max="1000" value="0" aria-label="Seek" /></div>
              <span id="durTxt">0:00</span>
            </div>
            <div class="transport">
              <button class="pill-btn" aria-label="Previous" onclick="send({type:'media',action:'prev'})"><svg viewBox="0 0 24 24"><path d="M19 20L9 12l10-8v16z"/><line x1="5" y1="19" x2="5" y2="5"/></svg></button>
              <button class="pill-btn play" id="playBtn" aria-label="Play or pause" onclick="send({type:'media',action:'play_pause'})"><svg viewBox="0 0 24 24"><polygon points="7,4 20,12 7,20"/></svg></button>
              <button class="pill-btn" aria-label="Next" onclick="send({type:'media',action:'next'})"><svg viewBox="0 0 24 24"><path d="M5 4l10 8-10 8V4z"/><line x1="19" y1="5" x2="19" y2="19"/></svg></button>
            </div>
            <div class="vol">
              <button class="pill-btn sm" id="muteBtn" aria-label="Mute" onclick="send({type:'mute'})"><svg viewBox="0 0 24 24"><polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><path d="M15.5 8.5a5 5 0 0 1 0 7"/></svg></button>
              <div class="rng"><input type="range" id="volSlider" min="0" max="100" value="50" aria-label="Volume" /></div>
              <span class="vol-val" id="volVal">50</span>
            </div>
          </div>
        </section>
    
        <section class="view" id="v-apps">
          <div class="sec"><h1>Apps</h1><span class="meta" id="appsStatus">Pinned · Launch</span></div>
          <form class="bsearch" id="browserSearchForm" autocomplete="off">
            <svg class="bsearch-ico" viewBox="0 0 24 24" aria-hidden="true"><circle cx="11" cy="11" r="7"/><line x1="16.65" y1="16.65" x2="21" y2="21"/></svg>
            <input id="browserSearchInput" type="search" enterkeyhint="search" placeholder="Search or URL…" />
            <button class="bsearch-go" type="submit" aria-label="Open on PC"><svg viewBox="0 0 24 24"><line x1="5" y1="12" x2="19" y2="12"/><polyline points="13 6 19 12 13 18"/></svg></button>
          </form>
          <div class="apps-grid" id="appsGrid"></div>
        </section>
    
        <section class="view" id="v-files">
          <div class="sec"><h1>Files</h1><span class="meta" id="shelfCountTag">0 files</span></div>
          <div class="card send" id="sendCard">
            <div class="card-hd">
              <div><div class="ttl">Send to PC</div><div class="sub">Lands in the Notch Shelf and Downloads\MyNotch Phone</div></div>
            </div>
            <input type="file" id="shelfFileIn" multiple hidden />
            <button class="drop" id="shelfUploadBtn" onclick="document.getElementById('shelfFileIn').click()">
              <svg viewBox="0 0 24 24"><path d="M21 15v4a2 2 0 0 1-2 2H5a2 2 0 0 1-2-2v-4"/><polyline points="17 8 12 3 7 8"/><line x1="12" y1="3" x2="12" y2="15"/></svg>
              <span id="dropTxt">Tap to choose files, or drop them here</span>
            </button>
            <div class="prog" id="upProg">
              <div class="bar-bg"><div class="bar" id="upBar"></div></div>
              <div class="prog-st"><span id="upName">Sending…</span><span id="upPct">0%</span></div>
            </div>
          </div>
          <div class="card">
            <div class="card-hd"><div><div class="ttl">Text to PC clipboard</div><div class="sub">Copies onto your PC clipboard</div></div></div>
            <textarea class="txt" id="shelfTxt" placeholder="Paste a link or note…"></textarea>
            <button class="btn" id="shelfTxtBtn" onclick="sendShelfText()">Send text to PC</button>
          </div>
          <div class="card" id="clipCard" style="display:none">
            <div class="card-hd">
              <div><div class="ttl">PC clipboard</div><div class="sub">Copy it onto this phone</div></div>
              <button class="btn sm" id="clipCopyBtn" onclick="copyShelfClip()">Copy to phone</button>
            </div>
            <div class="clip" id="clipTxt"></div>
          </div>
    
          <div class="card-hd" style="margin:6px 0 0"><div class="lbl" style="margin:0">On your PC Shelf</div><button class="btn sm" id="shelfDlAllBtn" style="display:none" onclick="downloadAllShelf()">Save all</button></div>
          <div class="flist" id="shelfList">
            <div class="empty">Drop any file onto the Notch Shelf on your PC and it will appear here instantly for 1-tap download.</div>
          </div>
        </section>
      </main>
    
      <nav class="dock">
        <button class="dnav active" data-v="remote"><svg viewBox="0 0 24 24"><rect x="2" y="6" width="20" height="12" rx="4"/><line x1="7" y1="12" x2="7" y2="12"/><line x1="11" y1="12" x2="11" y2="12"/><line x1="15" y1="12" x2="15" y2="12"/></svg>Remote</button>
        <button class="dnav" data-v="media"><svg viewBox="0 0 24 24"><path d="M9 18V5l12-2v13"/><circle cx="6" cy="18" r="3"/><circle cx="18" cy="16" r="3"/></svg>Media</button>
        <button class="dnav" data-v="apps"><svg viewBox="0 0 24 24"><rect x="3" y="3" width="7" height="7" rx="1.5"/><rect x="14" y="3" width="7" height="7" rx="1.5"/><rect x="3" y="14" width="7" height="7" rx="1.5"/><rect x="14" y="14" width="7" height="7" rx="1.5"/></svg>Apps</button>
        <button class="dnav" data-v="files"><svg viewBox="0 0 24 24"><path d="M13 2H6a2 2 0 0 0-2 2v16a2 2 0 0 0 2 2h12a2 2 0 0 0 2-2V9z"/><polyline points="13 2 13 9 20 9"/></svg>Files</button>
      </nav>
    </div>
    
    <div class="sheet-bg" id="installSheet" onclick="if(event.target===this)closeInstallSheet()">
      <div class="sheet">
        <h3>Install MyNotch on your phone</h3>
        <p>Add PC Deck to your Home Screen so it launches full-screen with its own icon and no browser address bar.</p>
        <div class="sheet-steps" id="installSteps"></div>
        <button class="btn pri" onclick="closeInstallSheet()">Got it</button>
      </div>
    </div>
    
    <script>
    const TOKEN = "{{token}}";
    const TQ = TOKEN ? ('?t=' + encodeURIComponent(TOKEN)) : '';
    if (TOKEN) {
      localStorage.setItem('np_deck_tok', TOKEN);
      try { if (location.search.includes('t=')) history.replaceState(null, '', '/'); } catch {}
    }
    let ws, retryTimer = null, lastArtVer = -1, activeMode = 'game', slideSec = 0, slideTimer = null, recSec = 0, recTimer = null;
    let micMutedState = false, recState = false, pcNameStr = 'Desk PC', lastAppsSig = '', lastShelfSig = '', lastModeKey = '', deferredInstallPrompt = null;
    let volCooldownUntil = 0, seekCooldownUntil = 0, briSendAt = 0, uploading = false;
    
    const SVG_PLAY = '<svg viewBox="0 0 24 24"><polygon points="7,4 20,12 7,20"/></svg>';
    const SVG_PAUSE = '<svg viewBox="0 0 24 24"><rect x="6" y="4" width="4" height="16" rx="1"/><rect x="14" y="4" width="4" height="16" rx="1"/></svg>';
    const SVG_VOL = '<svg viewBox="0 0 24 24"><polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><path d="M15.5 8.5a5 5 0 0 1 0 7"/></svg>';
    const SVG_MUTE = '<svg viewBox="0 0 24 24"><polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><line x1="22" y1="9" x2="16" y2="15"/><line x1="16" y1="9" x2="22" y2="15"/></svg>';
    function ico(d){ return `<svg viewBox="0 0 24 24">${d}</svg>`; }
    
    function fmtTime(s){ s=Number(s); if(!Number.isFinite(s)||s<0)s=0; s=Math.floor(s); const h=Math.floor(s/3600); const m=Math.floor((s%3600)/60); const sec=s%60; return h>0 ? h+':'+String(m).padStart(2,'0')+':'+String(sec).padStart(2,'0') : m+':'+String(sec).padStart(2,'0'); }
    function setRangeFill(el, pct){
      const wrap = el.closest('.rng') || el;
      wrap.style.setProperty('--pct', Math.max(0, Math.min(100, pct)).toFixed(1) + '%');
    }
    function renderDotGauge(id, pct, hot){
      const el = document.getElementById(id);
      if(!el) return;
      if(!el.childElementCount) el.innerHTML = '<span></span>'.repeat(10);
      const lit = Math.round(Math.max(0, Math.min(100, pct)) / 10);
      el.classList.toggle('hot', !!hot);
      [...el.children].forEach((c, idx) => c.classList.toggle('on', idx < lit));
    }
    renderDotGauge('pCpuDots', 0, false); renderDotGauge('pRamDots', 0, false); renderDotGauge('pBatDots', 100, false);
    
    function applyLook(mode){
      localStorage.setItem('np_deck_look', mode);
      const sysLight = window.matchMedia && window.matchMedia('(prefers-color-scheme: light)').matches;
      document.body.classList.toggle('theme-light', mode === 'light' || (mode === 'auto' && sysLight));
      document.querySelectorAll('#lookSeg button').forEach(b => b.classList.toggle('active', b.dataset.l === mode));
    }
    document.querySelectorAll('#lookSeg button').forEach(b => b.onclick = () => applyLook(b.dataset.l));
    {
      const savedLook = localStorage.getItem('np_deck_look');
      applyLook(savedLook === 'auto' || savedLook === 'light' ? savedLook : 'dark');
      if (window.matchMedia) {
        const lightQuery = window.matchMedia('(prefers-color-scheme: light)');
        if (lightQuery.addEventListener) lightQuery.addEventListener('change', () => { if (localStorage.getItem('np_deck_look') === 'auto') applyLook('auto'); });
      }
    }
    
    function setConn(state){
      const d = document.getElementById('connDot');
      d.classList.toggle('live', state === 'live');
      d.classList.toggle('off', state === 'off');
    }
    function showDisconnectedState(){
      document.body.classList.add('is-disconnected');
      setConn('off');
      const ot = document.getElementById('offTitle');
      if(ot) ot.textContent = pcNameStr && pcNameStr !== 'Desk PC' ? (pcNameStr + ' is off') : 'PC Deck is off';
      const st = document.getElementById('offStat');
      if(st) st.textContent = 'Auto-checking Wi-Fi · Saved token kept';
    }
    function reconnectNow(){
      const st = document.getElementById('offStat');
      if(st) st.textContent = 'Checking PC Deck…';
      connect(true);
    }
    function connect(manual){
      if(retryTimer){ clearTimeout(retryTimer); retryTimer = null; }
      if(ws){
        try{ if(ws.readyState === 0 || ws.readyState === 1){ if(!manual) return; ws.onclose = null; ws.close(); } }catch{}
      }
      const proto = location.protocol === 'https:' ? 'wss' : 'ws';
      ws = new WebSocket(`${proto}://${location.host}/ws${TQ}`);
      ws.onopen = () => {
        document.body.classList.remove('is-disconnected');
        setConn('live');
        updateTopPill();
      };
      ws.onclose = () => {
        setConn('wait');
        fetch('/auth-check' + TQ).then(r => {
          if (r.status === 403) {
            localStorage.removeItem('np_deck_tok');
            fetch('/logout', { method: 'POST' }).finally(() => location.replace('/'));
            return;
          }
          showDisconnectedState();
          retryTimer = setTimeout(() => connect(false), 1800);
        }).catch(() => {
          showDisconnectedState();
          retryTimer = setTimeout(() => connect(false), 1800);
        });
      };
      ws.onmessage = (e) => {
        try {
          const d = JSON.parse(e.data);
          if (d.type === 'shelf_push') { handleShelfPush(d); return; }
          applyTelemetry(d);
        } catch {}
      };
    }
    function send(obj){ if(ws && ws.readyState===1) ws.send(JSON.stringify(obj)); }
    
    let pingTimer = null;
    async function pingPc(){
      const t0 = performance.now();
      try{
        await fetch('/auth-check' + TQ, { cache: 'no-store' });
        document.getElementById('pingTxt').textContent = Math.round(performance.now() - t0) + ' ms';
      }catch{
        document.getElementById('pingTxt').textContent = '-- ms';
      }
    }
    pingTimer = setInterval(() => { if(!document.hidden && ws && ws.readyState === 1) pingPc(); }, 4000);
    
    function updateTopPill(){
      const rp = document.getElementById('recPill');
      rp.hidden = !recState;
      document.getElementById('recTxt').textContent = 'REC ' + fmtTime(recSec);
    }
    
    function applyTelemetry(d){
      if(d.type!=='telemetry') return;
      pcNameStr = d.pcName || 'Desk PC';
      document.getElementById('pcHdr').textContent = pcNameStr;
      document.getElementById('batTxt').textContent = d.battery + '%' + (d.charging ? ' CHG' : '');
    
      document.getElementById('pCpu').textContent = d.cpu + '%';
      renderDotGauge('pCpuDots', d.cpu, d.cpu >= 75);
      document.getElementById('pRam').textContent = d.ram + '%';
      renderDotGauge('pRamDots', d.ram, d.ram >= 85);
      document.getElementById('pBat').textContent = d.battery + '%';
      renderDotGauge('pBatDots', d.battery, !d.charging && d.battery <= 20);
      document.getElementById('pBatDots').classList.toggle('chg', !!d.charging);
      document.getElementById('pBatChg').style.display = d.charging ? 'inline-block' : 'none';
      const nd = document.getElementById('pNetDown'), nu = document.getElementById('pNetUp');
      if(nd && typeof d.netDownMbps === 'number') nd.textContent = d.netDownMbps.toFixed(1) + ' Mbps';
      if(nu && typeof d.netUpMbps === 'number') nu.textContent = d.netUpMbps.toFixed(1) + ' Mbps';
    
      const now = performance.now();
      const vs = document.getElementById('volSlider');
      if(!vs.dataset.dragging && now > volCooldownUntil){
        vs.value = d.volume;
        setRangeFill(vs, d.volume);
        document.getElementById('volVal').textContent = d.volume;
      }
      document.getElementById('muteBtn').innerHTML = d.muted ? SVG_MUTE : SVG_VOL;
    
      const prevMic = micMutedState, prevRec = recState;
      micMutedState = !!d.micMuted;
      recState = !!d.isRecording;
      if(recState && !prevRec){
        recSec = 0; clearInterval(recTimer);
        recTimer = setInterval(()=>{ recSec++; updateTopPill(); if(activeMode==='game') updateDynamicGameLabels(); }, 1000);
      } else if(!recState && prevRec){
        clearInterval(recTimer); recTimer = null; recSec = 0;
      }
      updateTopPill();
      if(activeMode==='game' && (prevMic!==micMutedState || prevRec!==recState)) renderMode(true);
    
      if(d.media){
        document.getElementById('tTitle').textContent = d.media.title || 'Nothing playing';
        document.getElementById('tArtist').textContent = d.media.artist || 'Start media on your PC';
        document.getElementById('playBtn').innerHTML = d.media.isPlaying ? SVG_PAUSE : SVG_PLAY;
        const badge = document.getElementById('artBadge');
        if(badge) badge.classList.toggle('live', !!d.media.isPlaying);
        document.getElementById('posTxt').textContent = fmtTime(d.media.positionSec);
        document.getElementById('durTxt').textContent = fmtTime(d.media.durationSec);
        const ss = document.getElementById('seekSlider');
        ss.disabled = !d.media.canSeek || !d.media.durationSec;
        if(d.media.durationSec > 0 && !ss.dataset.dragging && now > seekCooldownUntil){
          const sv = Math.round((d.media.positionSec / d.media.durationSec) * 1000);
          ss.value = sv;
          setRangeFill(ss, sv / 10);
        } else if(!d.media.durationSec){
          ss.value = 0; setRangeFill(ss, 0);
        }
        const img = document.getElementById('artImg');
        const empty = document.getElementById('artEmpty');
        if(d.media.hasArt){
          if(d.media.artVer !== lastArtVer){
            lastArtVer = d.media.artVer;
            img.src = TOKEN ? `/art?t=${encodeURIComponent(TOKEN)}&v=${lastArtVer}` : `/art?v=${lastArtVer}`;
          }
          img.style.display = 'block';
          empty.style.display = 'none';
        } else {
          img.style.display = 'none';
          empty.style.display = 'flex';
        }
      }
      if(Array.isArray(d.apps)) renderApps(d.apps);
      if(Array.isArray(d.shelfFiles)) renderShelfFiles(d.shelfFiles);
    }
    
    function fmtBytes(b){
      if(!b || b < 1024) return (b||0) + ' B';
      if(b < 1024*1024) return Math.max(1, Math.round(b/1024)) + ' KB';
      if(b < 1024*1024*1024) return (b/(1024*1024)).toFixed(1) + ' MB';
      return (b/(1024*1024*1024)).toFixed(2) + ' GB';
    }
    
    let lastShelfFiles = [];
    function triggerShelfDownload(f){
      if(!f || !f.id) return;
      const a = document.createElement('a');
      a.href = shelfUrl('/shelf/download/' + encodeURIComponent(f.id));
      a.setAttribute('download', f.name || 'file');
      a.style.display = 'none';
      document.body.appendChild(a);
      a.click();
      setTimeout(() => a.remove(), 1200);
    }
    function downloadAllShelf(){
      if(!Array.isArray(lastShelfFiles) || !lastShelfFiles.length) return;
      lastShelfFiles.forEach((f, idx) => setTimeout(() => triggerShelfDownload(f), idx * 350));
    }
    function handleShelfPush(d){
      const files = Array.isArray(d.files) ? d.files : [];
      lastShelfSig = '';
      renderShelfFiles(files, true);
      const filesTabBtn = document.querySelector('.dnav[data-v="files"]');
      if(filesTabBtn) filesTabBtn.click();
      const tag = document.getElementById('shelfCountTag');
      if(tag) tag.textContent = files.length ? `Received ${files.length} from PC` : '0 files';
      const list = document.getElementById('shelfList');
      if(list) list.scrollIntoView({ behavior: 'smooth', block: 'nearest' });
      navigator.vibrate?.([14, 40, 14]);
      if(files.length > 0){
        files.forEach((f, idx) => setTimeout(() => triggerShelfDownload(f), idx * 350));
      }
    }
    function renderShelfFiles(files, highlight){
      lastShelfFiles = Array.isArray(files) ? files : [];
      const sig = files.map(f=>`${f.id}|${f.name}|${f.sizeBytes}`).join(';');
      if(!highlight && sig === lastShelfSig) return;
      lastShelfSig = sig;
      const dlAll = document.getElementById('shelfDlAllBtn');
      if(dlAll) dlAll.style.display = files.length > 1 ? 'inline-flex' : 'none';
      const tag = document.getElementById('shelfCountTag');
      if(tag && !highlight) tag.textContent = files.length === 1 ? '1 file' : `${files.length} files`;
      const list = document.getElementById('shelfList');
      if(!list) return;
      if(!files.length){
        list.innerHTML = '<div class="empty">Drop any file onto the Notch Shelf on your PC and it will appear here instantly for 1-tap download.</div>';
        return;
      }
      const frag = document.createDocumentFragment();
      for(const f of files){
        const row = document.createElement('div');
        row.className = highlight ? 'frow pushed' : 'frow';
        const ext = document.createElement('div');
        ext.className = 'fext';
        ext.textContent = (f.ext || 'FILE').slice(0,4);
        const meta = document.createElement('div');
        meta.className = 'fmeta';
        const nm = document.createElement('div');
        nm.className = 'fname';
        nm.textContent = f.name || 'File';
        const sz = document.createElement('div');
        sz.className = 'fsize';
        sz.textContent = fmtBytes(f.sizeBytes);
        meta.appendChild(nm);
        meta.appendChild(sz);
        const dl = document.createElement('a');
        dl.className = 'dl';
        dl.href = shelfUrl('/shelf/download/' + encodeURIComponent(f.id));
        dl.setAttribute('download', f.name || 'file');
        dl.innerHTML = '<svg viewBox="0 0 24 24"><path d="M12 3v12"/><path d="M7 10l5 5 5-5"/><path d="M5 20h14"/></svg><span>Get</span>';
        row.appendChild(ext);
        row.appendChild(meta);
        row.appendChild(dl);
        frag.appendChild(row);
      }
      list.replaceChildren(frag);
    }
    
    function setUploadStatus(state, nameText, pctText){
      const prog = document.getElementById('upProg');
      prog.classList.add('show');
      prog.classList.toggle('ok', state === 'ok');
      prog.classList.toggle('err', state === 'err');
      document.getElementById('upName').textContent = nameText;
      document.getElementById('upPct').textContent = pctText;
    }
    async function uploadShelfFiles(fileList){
      const files = Array.from(fileList || []);
      if(!files.length || uploading) return;
      uploading = true;
      const bar = document.getElementById('upBar');
      const btn = document.getElementById('shelfUploadBtn');
      const dropTxt = document.getElementById('dropTxt');
      btn.disabled = true;
      dropTxt.textContent = 'Sending…';
      let sent = 0;
      for(let i = 0; i < files.length; i++){
        const file = files[i];
        const label = files.length > 1 ? `(${i+1}/${files.length}) ${file.name}` : file.name;
        bar.style.width = '0%';
        setUploadStatus('', 'Sending ' + label, '0%');
        const ok = await new Promise(resolve => {
          const xhr = new XMLHttpRequest();
          const url = `/shelf/upload?name=${encodeURIComponent(file.name)}` + (TOKEN ? `&t=${encodeURIComponent(TOKEN)}` : '');
          xhr.open('POST', url, true);
          xhr.upload.onprogress = ev => {
            if(ev.lengthComputable){
              const pct = Math.min(100, Math.round((ev.loaded / ev.total) * 100));
              bar.style.width = pct + '%';
              document.getElementById('upPct').textContent = pct + '%';
            }
          };
          xhr.onload = () => resolve(xhr.status >= 200 && xhr.status < 300);
          xhr.onerror = () => resolve(false);
          xhr.send(file);
        });
        if(ok) sent++;
      }
      bar.style.width = '100%';
      const allOk = sent === files.length;
      setUploadStatus(
        allOk ? 'ok' : 'err',
        sent > 0 ? `Sent ${sent} file${sent === 1 ? '' : 's'} to PC Shelf` : 'Upload failed — check Wi-Fi',
        allOk ? 'Done' : `${sent}/${files.length}`);
      uploading = false;
      btn.disabled = false;
      dropTxt.textContent = 'Tap to choose files, or drop them here';
      document.getElementById('shelfFileIn').value = '';
      setTimeout(() => { if(!uploading) document.getElementById('upProg').classList.remove('show', 'ok', 'err'); }, 4000);
    }
    document.getElementById('shelfFileIn').addEventListener('change', e => uploadShelfFiles(e.target.files));
    
    const sendCard = document.getElementById('sendCard');
    sendCard.addEventListener('dragenter', e => { e.preventDefault(); sendCard.classList.add('over'); });
    sendCard.addEventListener('dragover', e => { e.preventDefault(); });
    sendCard.addEventListener('dragleave', e => { if(!sendCard.contains(e.relatedTarget)) sendCard.classList.remove('over'); });
    sendCard.addEventListener('drop', e => { e.preventDefault(); sendCard.classList.remove('over'); uploadShelfFiles(e.dataTransfer ? e.dataTransfer.files : null); });
    window.addEventListener('dragover', e => e.preventDefault());
    window.addEventListener('drop', e => e.preventDefault());
    
    function shelfUrl(p){ return TOKEN ? p + (p.indexOf('?') >= 0 ? '&' : '?') + 't=' + encodeURIComponent(TOKEN) : p; }
    function copyText(txt){
      if(navigator.clipboard && window.isSecureContext) return navigator.clipboard.writeText(txt);
      const ta = document.createElement('textarea');
      ta.value = txt; ta.setAttribute('readonly', ''); ta.style.position = 'fixed'; ta.style.opacity = '0';
      document.body.appendChild(ta); ta.select();
      let ok = false;
      try { ok = document.execCommand('copy'); } catch {}
      ta.remove();
      return ok ? Promise.resolve() : Promise.reject(new Error('copy'));
    }
    async function refreshShelfClipboard(){
      try{
        const r = await fetch(shelfUrl('/shelf/list'), { cache: 'no-store' });
        if(!r.ok) return;
        const d = await r.json();
        const clip = d.clipboard || '';
        document.getElementById('clipTxt').textContent = clip;
        document.getElementById('clipCard').style.display = clip.trim() ? 'flex' : 'none';
      }catch{}
    }
    async function copyShelfClip(){
      const btn = document.getElementById('clipCopyBtn');
      try{ await copyText(document.getElementById('clipTxt').textContent); btn.textContent = 'Copied ✓'; }
      catch{ btn.textContent = 'Copy failed'; }
      setTimeout(() => { btn.textContent = 'Copy to phone'; }, 1600);
    }
    async function sendShelfText(){
      const tx = document.getElementById('shelfTxt'), btn = document.getElementById('shelfTxtBtn');
      const v = tx.value.trim();
      if(!v) return;
      btn.disabled = true;
      let ok = false;
      try{
        const r = await fetch(shelfUrl('/shelf/text'), { method: 'POST', headers: { 'Content-Type': 'text/plain; charset=utf-8' }, body: v });
        ok = r.ok;
      }catch{}
      btn.disabled = false;
      if(ok){
        tx.value = '';
        btn.textContent = 'Copied to PC ✓';
        refreshShelfClipboard();
      } else {
        btn.textContent = 'Send failed — check Wi-Fi';
      }
      setTimeout(() => { btn.textContent = 'Send text to PC'; }, 1800);
    }
    
    function isStandalonePwa(){
      return window.matchMedia('(display-mode: standalone)').matches ||
             window.matchMedia('(display-mode: fullscreen)').matches ||
             window.navigator.standalone === true;
    }
    function updateInstallUi(){
      const card = document.getElementById('installPcCard');
      if(card) card.classList.toggle('hidden', isStandalonePwa());
    }
    window.addEventListener('beforeinstallprompt', e => {
      e.preventDefault();
      deferredInstallPrompt = e;
      updateInstallUi();
    });
    window.addEventListener('appinstalled', () => {
      deferredInstallPrompt = null;
      updateInstallUi();
    });
    async function triggerInstall(){
      if(deferredInstallPrompt){
        deferredInstallPrompt.prompt();
        try { await deferredInstallPrompt.userChoice; } catch {}
        deferredInstallPrompt = null;
        updateInstallUi();
        return;
      }
      const isIos = /iphone|ipad|ipod/i.test(navigator.userAgent);
      const steps = document.getElementById('installSteps');
      if(isIos){
        steps.innerHTML = '<div><b>1.</b> Tap the <b>Share</b> button at the bottom of Safari.</div><div><b>2.</b> Scroll down and tap <b>Add to Home Screen</b>, then tap <b>Add</b>.</div>';
      } else {
        steps.innerHTML = '<div><b>1.</b> Tap the browser menu (<b>⋮</b>) in the top-right corner of Chrome or Edge.</div><div><b>2.</b> Tap <b>Add to Home screen</b> (or <b>Install app</b>) → <b>Add</b>.</div>';
      }
      document.getElementById('installSheet').classList.add('open');
    }
    function closeInstallSheet(){ document.getElementById('installSheet').classList.remove('open'); }
    updateInstallUi();
    
    function renderApps(apps){
      const sig = apps.map(a=>`${a.key}|${a.name}|${a.hasIcon?1:0}|${a.pinned?1:0}`).join(';');
      const g = document.getElementById('appsGrid');
      if(!g) return;
      if(sig === lastAppsSig && g.childElementCount > 0) return;
      lastAppsSig = sig;
      if(apps.length === 0){
        const empty = document.createElement('div');
        empty.className = 'empty';
        empty.style.gridColumn = '1 / -1';
        empty.textContent = 'No pinned or running apps yet — pin apps in Launcher or open an app on your PC';
        g.replaceChildren(empty);
        return;
      }
      const frag = document.createDocumentFragment();
      for(const a of apps){
        const btn = document.createElement('button');
        btn.className = 'app-tile';
        btn.dataset.key = a.key;
        if(a.pinned){
          const tag = document.createElement('span');
          tag.className = 'pin-tag';
          btn.appendChild(tag);
        }
        if(a.hasIcon){
          const im = document.createElement('img');
          im.src = TOKEN ? `/icon?t=${encodeURIComponent(TOKEN)}&key=${encodeURIComponent(a.key)}` : `/icon?key=${encodeURIComponent(a.key)}`;
          im.onerror = () => {
            const fb = document.createElement('div');
            fb.className = 'app-fb';
            fb.textContent = (a.name || 'A').charAt(0).toUpperCase();
            im.replaceWith(fb);
          };
          btn.appendChild(im);
        } else {
          const fb = document.createElement('div');
          fb.className = 'app-fb';
          fb.textContent = (a.name || 'A').charAt(0).toUpperCase();
          btn.appendChild(fb);
        }
        const lbl = document.createElement('span');
        lbl.textContent = a.name || 'App';
        btn.appendChild(lbl);
        frag.appendChild(btn);
      }
      g.replaceChildren(frag);
      if(!selectedBrowserKey){
        const firstBrowser = apps.find(a => isBrowserApp(a.name, a.key));
        if(firstBrowser) setBrowserTarget(firstBrowser.key, firstBrowser.name);
      } else {
        const stillThere = apps.find(a => a.key === selectedBrowserKey);
        if(stillThere) setBrowserTarget(stillThere.key, stillThere.name);
      }
    }
    const BROWSER_RE = /\b(chrome|edge|msedge|brave|firefox|opera|vivaldi|arc|zen|waterfox|floorp|chromium|comet)\b/i;
    let selectedBrowserKey = '';
    let selectedBrowserName = '';
    let appsStatusTimer = 0;
    
    function isBrowserApp(name, key){
      return BROWSER_RE.test(String(name || '')) || BROWSER_RE.test(String(key || ''));
    }
    function setBrowserTarget(key, name){
      selectedBrowserKey = key || '';
      selectedBrowserName = name || '';
      const inp = document.getElementById('browserSearchInput');
      if(inp) inp.placeholder = selectedBrowserName ? ('Search in ' + selectedBrowserName + '…') : 'Search or URL…';
      document.querySelectorAll('#appsGrid .app-tile').forEach(t => {
        t.classList.toggle('selected', !!selectedBrowserKey && t.dataset.key === selectedBrowserKey);
      });
    }
    function flashAppsStatus(msg){
      const el = document.getElementById('appsStatus');
      if(!el) return;
      el.textContent = msg;
      clearTimeout(appsStatusTimer);
      appsStatusTimer = setTimeout(() => { el.textContent = 'Pinned · Launch'; }, 1600);
    }
    
    document.getElementById('appsGrid').addEventListener('click', (e)=>{
      const tile = e.target.closest('.app-tile');
      if(!tile || !tile.dataset.key) return;
      const appKey = tile.dataset.key;
      const appName = tile.querySelector('span:last-child')?.textContent || 'App';
      send({type:'launch_app', key: appKey});
      if(isBrowserApp(appName, appKey)){
        setBrowserTarget(appKey, appName);
        flashAppsStatus(appName + ' ready');
      }
    });
    
    document.getElementById('browserSearchForm').addEventListener('submit', (e)=>{
      e.preventDefault();
      const inp = document.getElementById('browserSearchInput');
      const q = (inp?.value || '').trim();
      if(!q) return;
      send({type:'browser_search', query: q, browserKey: selectedBrowserKey});
      inp.value = '';
      inp.blur();
      flashAppsStatus((selectedBrowserName || 'Web') + ' · sent');
    });
    
    document.querySelectorAll('.dnav').forEach(b=>b.onclick=()=>{
      document.querySelectorAll('.dnav').forEach(x=>x.classList.remove('active'));
      document.querySelectorAll('.view').forEach(x=>x.classList.remove('active'));
      b.classList.add('active');
      document.getElementById('v-'+b.dataset.v).classList.add('active');
      if(b.dataset.v==='remote') resizePadDots();
      if(b.dataset.v==='files') refreshShelfClipboard();
    });
    
    document.addEventListener('click', (e)=>{
      if(e.target.closest && e.target.closest('button, .tile')) navigator.vibrate?.(8);
    }, true);
    
    const seekEl = document.getElementById('seekSlider');
    seekEl.oninput = () => { seekEl.dataset.dragging = '1'; setRangeFill(seekEl, Number(seekEl.value) / 10); };
    seekEl.onchange = () => {
      delete seekEl.dataset.dragging;
      seekCooldownUntil = performance.now() + 350;
      send({type:'media', action:'seek', ratio: Number(seekEl.value)/1000});
    };
    
    const volEl = document.getElementById('volSlider');
    volEl.oninput = () => {
      volEl.dataset.dragging = '1';
      const v = Number(volEl.value);
      setRangeFill(volEl, v);
      document.getElementById('volVal').textContent = v;
      send({type:'volume', value: v});
    };
    volEl.onchange = () => { delete volEl.dataset.dragging; volCooldownUntil = performance.now() + 350; };
    
    const briEl = document.getElementById('briSlider');
    briEl.oninput = () => {
      const v = Number(briEl.value);
      setRangeFill(briEl, v);
      document.getElementById('briVal').textContent = v + '%';
      const now = performance.now();
      if(now - briSendAt > 120){ briSendAt = now; send({type:'brightness', value: v}); }
    };
    briEl.onchange = () => { send({type:'brightness', value: Number(briEl.value)}); };
    
    function toggleKbd(){
      const d = document.getElementById('kbdDrawer');
      d.classList.toggle('open');
      if(d.classList.contains('open')) document.getElementById('kbdInput').focus();
    }
    function sendTyped(){
      const inp = document.getElementById('kbdInput');
      if(!inp.value) return;
      send({type:'type_text', text: inp.value});
      inp.value = '';
    }
    document.getElementById('kbdInput').addEventListener('keydown', (e)=>{ if(e.key==='Enter') sendTyped(); });
    
    const pad = document.getElementById('touchPad');
    const dotCanvas = document.getElementById('padDots');
    const dotCtx = dotCanvas.getContext('2d');
    let rippleX = -999, rippleY = -999, rippleAlpha = 0;
    function resizePadDots(){
      const r = pad.getBoundingClientRect();
      if(r.width > 0 && r.height > 0){ dotCanvas.width = r.width; dotCanvas.height = r.height; }
    }
    function drawDotRipple(){
      if(rippleAlpha <= 0.02){ dotCtx.clearRect(0,0,dotCanvas.width,dotCanvas.height); return; }
      dotCtx.clearRect(0,0,dotCanvas.width,dotCanvas.height);
      const step = 12, maxD = 76;
      const isLight = document.body.classList.contains('theme-light');
      for(let x = Math.max(8, Math.floor((rippleX-maxD)/step)*step); x < Math.min(dotCanvas.width, rippleX+maxD); x+=step){
        for(let y = Math.max(8, Math.floor((rippleY-maxD)/step)*step); y < Math.min(dotCanvas.height, rippleY+maxD); y+=step){
          const d = Math.hypot(x-rippleX, y-rippleY);
          if(d < maxD){
            const a = (1 - d/maxD) * rippleAlpha;
            dotCtx.fillStyle = d < 20 ? `rgba(239,68,68,${a.toFixed(2)})` : (isLight ? `rgba(11,13,18,${a.toFixed(2)})` : `rgba(244,245,247,${a.toFixed(2)})`);
            dotCtx.beginPath();
            dotCtx.arc(x, y, 1.3 + (1-d/maxD)*1.8, 0, Math.PI*2);
            dotCtx.fill();
          }
        }
      }
      rippleAlpha *= 0.86;
      requestAnimationFrame(drawDotRipple);
    }
    function triggerRipple(clientX, clientY){
      const r = pad.getBoundingClientRect();
      rippleX = clientX - r.left; rippleY = clientY - r.top;
      if(rippleAlpha <= 0.05){ rippleAlpha = 0.92; requestAnimationFrame(drawDotRipple); }
      else rippleAlpha = 0.92;
    }
    
    let lastX = 0, lastY = 0, totalTravel = 0, maxFingers = 0, downTime = 0, lastTapEnd = 0, dragging = false;
    function releaseDrag(){
      if(dragging){ dragging = false; send({type:'mouse_up'}); }
      maxFingers = 0;
    }
    pad.addEventListener('touchstart', (e)=>{
      e.preventDefault();
      document.getElementById('padHint').style.opacity = '0.18';
      triggerRipple(e.touches[0].clientX, e.touches[0].clientY);
      if(e.touches.length===1 && maxFingers===0){
        const now = performance.now();
        downTime = now; totalTravel = 0;
        if(now - lastTapEnd < 260){ dragging = true; send({type:'mouse_down'}); }
      }
      maxFingers = Math.max(maxFingers, e.touches.length);
      lastX = e.touches[0].clientX; lastY = e.touches[0].clientY;
    }, {passive:false});
    pad.addEventListener('touchmove', (e)=>{
      e.preventDefault();
      const t = e.touches[0];
      triggerRipple(t.clientX, t.clientY);
      const dx = t.clientX - lastX, dy = t.clientY - lastY;
      const dist = Math.hypot(dx, dy);
      totalTravel += dist;
      if(e.touches.length >= 2){
        send({type:'mouse_scroll', dy: Math.round(-dy * 5.2)});
      } else {
        const gain = 1.15 + Math.min(2.4, dist * 0.085);
        send({type:'mouse_move', dx: Math.round(dx * gain), dy: Math.round(dy * gain)});
      }
      lastX = t.clientX; lastY = t.clientY;
    }, {passive:false});
    pad.addEventListener('touchend', (e)=>{
      e.preventDefault();
      if(e.touches.length===0){
        if(dragging){ releaseDrag(); }
        else if(totalTravel < 10 && (performance.now() - downTime) < 280){
          if(maxFingers >= 2) send({type:'mouse_click', button:'right'});
          else { send({type:'mouse_click', button:'left'}); lastTapEnd = performance.now(); }
        }
        maxFingers = 0;
      } else {
        lastX = e.touches[0].clientX; lastY = e.touches[0].clientY;
      }
    }, {passive:false});
    pad.addEventListener('touchcancel', releaseDrag);
    document.addEventListener('visibilitychange', ()=>{ if(document.hidden) releaseDrag(); });
    
    function updateDynamicGameLabels(){
      const recLbl = document.getElementById('recBtnLbl');
      if(recLbl && recState) recLbl.textContent = 'Stop ' + fmtTime(recSec);
      const pt = document.getElementById('presentTimerTxt');
      if(pt) pt.textContent = fmtTime(slideSec);
    }
    
    function renderMode(force){
      const key = `${activeMode}|${recState?1:0}|${micMutedState?1:0}`;
      if(!force && key === lastModeKey) return;
      lastModeKey = key;
      const body = document.getElementById('modeBody');
      if(activeMode === 'present'){
        body.innerHTML = `
          <div class="present-wrap">
            <div class="present-timer" id="presentTimerTxt">${fmtTime(slideSec)}</div>
            <button class="present-big" onclick="runMacro('slide_next')">${ico('<polyline points="9 18 15 12 9 6"/>')}<span>Next slide</span></button>
            <div class="present-row">
              <button class="mcard" onclick="runMacro('slide_start')">${ico('<polygon points="6 4 20 12 6 20 6 4"/>')}<span>Start</span></button>
              <button class="mcard" onclick="runMacro('slide_prev')">${ico('<polyline points="15 18 9 12 15 6"/>')}<span>Back</span></button>
              <button class="mcard" onclick="runMacro('slide_black')">${ico('<rect x="4" y="4" width="16" height="16" rx="2"/>')}<span>Black</span></button>
              <button class="mcard rec" onclick="runMacro('slide_end')">${ico('<rect x="6" y="6" width="12" height="12" rx="1"/>')}<span>End</span></button>
            </div>
          </div>`;
        return;
      }
      const maps = {
        game: [
          ['<rect x="2" y="6" width="20" height="12" rx="4"/><line x1="6" y1="12" x2="10" y2="12"/><line x1="8" y1="10" x2="8" y2="14"/><circle cx="15.5" cy="11" r="1"/><circle cx="17.5" cy="13" r="1"/>','Game Bar','game_bar',false,null],
          ['<path d="M23 19a2 2 0 0 1-2 2H3a2 2 0 0 1-2-2V8a2 2 0 0 1 2-2h4l2-3h6l2 3h4a2 2 0 0 1 2 2z"/><circle cx="12" cy="13" r="4"/>','Screenshot','screenshot',false,null],
          ['<rect x="2" y="5" width="20" height="14" rx="2"/><line x1="7" y1="5" x2="10" y2="9"/><line x1="14" y1="5" x2="17" y2="9"/><line x1="2" y1="9" x2="22" y2="9"/>','Save clip','save_clip',false,null],
          ['<circle cx="12" cy="12" r="8"/><circle cx="12" cy="12" r="3" fill="currentColor" stroke="none"/>', recState ? ('Stop ' + fmtTime(recSec)) : 'Record', 'record', recState, 'recBtnLbl'],
          ['<polyline points="17 1 21 5 17 9"/><path d="M3 11V9a4 4 0 0 1 4-4h14"/><polyline points="7 23 3 19 7 15"/><path d="M21 13v2a4 4 0 0 1-4 4H3"/>','Switch','switch_app',false,null],
          [micMutedState ? '<line x1="1" y1="1" x2="23" y2="23"/><path d="M9 9v3a3 3 0 0 0 5.1 2.1M15 9.3V5a3 3 0 0 0-5.9-.7"/><path d="M17 16.9A7 7 0 0 1 5 12v-2"/><line x1="12" y1="19" x2="12" y2="23"/>' : '<path d="M12 1a3 3 0 0 0-3 3v8a3 3 0 0 0 6 0V4a3 3 0 0 0-3-3z"/><path d="M19 10v2a7 7 0 0 1-14 0v-2"/><line x1="12" y1="19" x2="12" y2="23"/>', micMutedState?'Mic muted':'Mic', 'mic_mute', micMutedState, null]
        ],
        movie: [
          ['<polygon points="19 20 9 12 19 4 19 20"/><polygon points="11 20 1 12 11 4 11 20"/>','-5 sec','movie_back',false,null],
          ['<polygon points="5 4 14 12 5 20 5 4"/><line x1="17" y1="5" x2="17" y2="19"/><line x1="20" y1="5" x2="20" y2="19"/>','Play / Pause','__play',false,null],
          ['<polygon points="5 4 15 12 5 20 5 4"/><polygon points="13 4 23 12 13 20 13 4"/>','+5 sec','movie_fwd',false,null],
          ['<polyline points="15 3 21 3 21 9"/><polyline points="9 21 3 21 3 15"/><line x1="21" y1="3" x2="14" y2="10"/><line x1="3" y1="21" x2="10" y2="14"/>','Fullscreen','movie_full',false,null],
          ['<polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><line x1="22" y1="9" x2="16" y2="15"/><line x1="16" y1="9" x2="22" y2="15"/>','Mute','__mute',false,null],
          ['<polygon points="11 5 6 9 2 9 2 15 6 15 11 19 11 5"/><path d="M15.5 8.5a5 5 0 0 1 0 7"/><path d="M19 5a10 10 0 0 1 0 14"/>','Vol 75%','__vol75',false,null]
        ],
        work: [
          ['<rect x="9" y="9" width="13" height="13" rx="2"/><path d="M5 15H4a2 2 0 0 1-2-2V4a2 2 0 0 1 2-2h9a2 2 0 0 1 2 2v1"/>','Copy','work_copy',false,null],
          ['<path d="M16 4h2a2 2 0 0 1 2 2v14a2 2 0 0 1-2 2H6a2 2 0 0 1-2-2V6a2 2 0 0 1 2-2h2"/><rect x="8" y="2" width="8" height="4" rx="1"/>','Paste','work_paste',false,null],
          ['<path d="M3 7v6h6"/><path d="M21 17a9 9 0 0 0-9-9 9 9 0 0 0-6 2.3L3 13"/>','Undo','work_undo',false,null],
          ['<polyline points="15 18 9 12 15 6"/>','Prev Space','work_desk_l',false,null],
          ['<polyline points="9 18 15 12 9 6"/>','Next Space','work_desk_r',false,null],
          ['<rect x="3" y="3" width="7" height="7" rx="1"/><rect x="14" y="3" width="7" height="7" rx="1"/><rect x="3" y="14" width="7" height="7" rx="1"/><rect x="14" y="14" width="7" height="7" rx="1"/>','Windows','work_task_view',false,null]
        ]
      };
      const items = maps[activeMode];
      body.innerHTML = `<div class="mode-grid">` + items.map(m =>
        `<button class="mcard${m[3]?' rec':''}" onclick="runMacro('${m[2]}')">${ico(m[0])}<span${m[4]?` id="${m[4]}"`:''}>${m[1]}</span></button>`
      ).join('') + `</div>`;
    }
    
    function runMacro(cmd){
      if(cmd === 'slide_start'){
        if(!slideTimer){ slideSec = 0; slideTimer = setInterval(()=>{ slideSec++; updateDynamicGameLabels(); }, 1000); }
        send({type:'macro', name:cmd});
        updateDynamicGameLabels();
      } else if(cmd === 'slide_end'){
        if(slideTimer){ clearInterval(slideTimer); slideTimer = null; slideSec = 0; updateDynamicGameLabels(); }
        send({type:'macro', name:cmd});
      } else if(cmd === '__play') send({type:'media', action:'play_pause'});
      else if(cmd === '__mute') send({type:'mute'});
      else if(cmd === '__vol75') send({type:'volume', value:75});
      else send({type:'macro', name:cmd});
    }
    document.querySelectorAll('#modeSeg button').forEach(b=>b.onclick=()=>{
      document.querySelectorAll('#modeSeg button').forEach(x=>x.classList.remove('active'));
      b.classList.add('active');
      activeMode = b.dataset.m;
      renderMode(true);
    });
    
    function armPower(btn, action){
      if(btn.classList.contains('armed')){
        btn.classList.remove('armed');
        send({type:'power', action});
        return;
      }
      btn.classList.add('armed');
      const lbl = btn.querySelector('.pwr-lbl'), orig = lbl.textContent;
      lbl.textContent = 'Tap again';
      setTimeout(()=>{ btn.classList.remove('armed'); lbl.textContent = orig; }, 3000);
    }
    
    function forgetLocalToken(){
      localStorage.removeItem('np_deck_tok');
      fetch('/logout', { method: 'POST' }).finally(() => location.replace('/'));
    }
    
    setRangeFill(volEl, 50);
    setRangeFill(briEl, 50);
    setRangeFill(seekEl, 0);
    renderMode(true);
    resizePadDots();
    window.addEventListener('resize', resizePadDots);
    connect();
    </script>
    </body>
    </html>
    """;

    // ─── Win32 SendInput & Power Interop ───
    private static void SendMouseMove(int dx, int dy)
    {
        var input = new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dx = dx, dy = dy, dwFlags = MOUSEEVENTF_MOVE } } };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseFlag(uint flag)
    {
        var input = new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = flag } } };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseClick(string button)
    {
        bool right = string.Equals(button, "right", StringComparison.OrdinalIgnoreCase);
        uint down = right ? MOUSEEVENTF_RIGHTDOWN : MOUSEEVENTF_LEFTDOWN;
        uint up = right ? MOUSEEVENTF_RIGHTUP : MOUSEEVENTF_LEFTUP;
        var inputs = new[]
        {
            new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = down } } },
            new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { dwFlags = up } } }
        };
        SendInput(2, inputs, Marshal.SizeOf<INPUT>());
    }

    private static void SendMouseWheel(int delta)
    {
        var input = new INPUT { type = INPUT_MOUSE, u = new InputUnion { mi = new MOUSEINPUT { mouseData = unchecked((uint)delta), dwFlags = MOUSEEVENTF_WHEEL } } };
        SendInput(1, new[] { input }, Marshal.SizeOf<INPUT>());
    }

    private static void SendUnicodeText(string text)
    {
        var inputs = new List<INPUT>(text.Length * 2);
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n') i++;
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_RETURN } } });
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_RETURN, dwFlags = KEYEVENTF_KEYUP } } });
                continue;
            }
            if (ch == '\n')
            {
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_RETURN } } });
                inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = VK_RETURN, dwFlags = KEYEVENTF_KEYUP } } });
                continue;
            }
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE } } });
            inputs.Add(new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wScan = ch, dwFlags = KEYEVENTF_UNICODE | KEYEVENTF_KEYUP } } });
        }
        if (inputs.Count > 0) SendInput((uint)inputs.Count, inputs.ToArray(), Marshal.SizeOf<INPUT>());
    }

    private static void SendVirtualKey(ushort vk) => SendKeyCombo(vk);

    private static void SendKeyCombo(params ushort[] vks)
    {
        var inputs = new INPUT[vks.Length * 2];
        for (int i = 0; i < vks.Length; i++)
        {
            inputs[i] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vks[i] } } };
            inputs[vks.Length * 2 - 1 - i] = new INPUT { type = INPUT_KEYBOARD, u = new InputUnion { ki = new KEYBDINPUT { wVk = vks[i], dwFlags = KEYEVENTF_KEYUP } } };
        }
        SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<INPUT>());
    }

    private const uint INPUT_MOUSE = 0;
    private const uint INPUT_KEYBOARD = 1;
    private const uint MOUSEEVENTF_MOVE = 0x0001;
    private const uint MOUSEEVENTF_LEFTDOWN = 0x0002;
    private const uint MOUSEEVENTF_LEFTUP = 0x0004;
    private const uint MOUSEEVENTF_RIGHTDOWN = 0x0008;
    private const uint MOUSEEVENTF_RIGHTUP = 0x0010;
    private const uint MOUSEEVENTF_WHEEL = 0x0800;
    private const uint KEYEVENTF_KEYUP = 0x0002;
    private const uint KEYEVENTF_UNICODE = 0x0004;

    private const ushort VK_BACK = 0x08;
    private const ushort VK_TAB = 0x09;
    private const ushort VK_RETURN = 0x0D;
    private const ushort VK_CONTROL = 0x11;
    private const ushort VK_MENU = 0x12;
    private const ushort VK_ESCAPE = 0x1B;
    private const ushort VK_SPACE = 0x20;
    private const ushort VK_LEFT = 0x25;
    private const ushort VK_RIGHT = 0x27;
    private const ushort VK_SNAPSHOT = 0x2C;
    private const ushort VK_LWIN = 0x5B;
    private const ushort VK_F5 = 0x74;

    [StructLayout(LayoutKind.Sequential)] private struct INPUT { public uint type; public InputUnion u; }
    [StructLayout(LayoutKind.Explicit)] private struct InputUnion { [FieldOffset(0)] public MOUSEINPUT mi; [FieldOffset(0)] public KEYBDINPUT ki; }
    [StructLayout(LayoutKind.Sequential)] private struct MOUSEINPUT { public int dx, dy; public uint mouseData, dwFlags, time; public nint dwExtraInfo; }
    [StructLayout(LayoutKind.Sequential)] private struct KEYBDINPUT { public ushort wVk, wScan; public uint dwFlags, time; public nint dwExtraInfo; }

    [DllImport("user32.dll", SetLastError = true)] private static extern uint SendInput(uint nInputs, INPUT[] pInputs, int cbSize);
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll")] private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
}
