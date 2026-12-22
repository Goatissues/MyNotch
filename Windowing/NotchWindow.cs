using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using MyNotch.Models;
using MyNotch.Rendering;
using MyNotch.Services;
using SkiaSharp;

namespace MyNotch.Windowing;

/// <summary>
/// Borderless topmost Win32 window that hosts the DirectComposition notch surface,
/// handles region-based click-through (including concave fillets), interactive tabs/controls,
/// configurable open/collapse hover delays, multi-monitor placement, and DWM-synced animations.
/// </summary>
public sealed class NotchWindow : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TRANSPARENT = 0x00000020;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;
    private const int GWL_EXSTYLE = -20;

    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;

    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;
    private const uint GW_HWNDPREV = 3;
    private const uint DWMWA_CLOAKED = 14;
    private static readonly nint HWND_TOPMOST = -1;
    private static readonly uint CurrentProcessId = (uint)Environment.ProcessId;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const ulong MK_LBUTTON = 0x0001;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_DROPFILES = 0x0233;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_COPYGLOBALDATA = 0x0049;
    private const uint WM_WTSSESSION_CHANGE = 0x02B1;
    private const uint WTS_SESSION_LOCK = 0x7;
    private const uint WTS_SESSION_UNLOCK = 0x8;
    private const uint MSGFLT_ALLOW = 1;

    private const nint HTTRANSPARENT = -1;
    private const nint HTCLIENT = 1;
    private static readonly nint IDC_HAND = 32649;

    private const nuint TIMER_OPEN = 1;
    private const nuint TIMER_COLLAPSE = 2;
    private const nuint TIMER_PROGRESS = 3;
    private const nuint TIMER_OPTICAL_BACKDROP = 4;
    private const nuint TIMER_SCREENSHOT_RESTORE = 5;
    private const nuint TIMER_IDLE_TRIM = 6;
    private const nuint TIMER_REC_PULSE = 7;

    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const float TopEdgeHandleWidth = 92f;
    private const float TopEdgeHandleHeight = 5f;
    private const float ShelfDragThresholdPx = 6f;

    private readonly WndProcDelegate _wndProc;
    private readonly nint _hwnd;
    private readonly NotchRenderer _renderer;
    private readonly long _startTimestamp = Stopwatch.GetTimestamp();

    private NotchConfig _config;
    private MediaState _mediaState = MediaState.Empty;
    private SystemStatus _systemStatus = SystemStatus.Empty;
    private LyricsSnapshot _lyrics = LyricsSnapshot.Empty;
    private QuickControlsState _controlsState = QuickControlsState.Empty;
    private NotificationFeedState _notificationsState = NotificationFeedState.Empty;
    private HudPopupState _hudPopupState = HudPopupState.Empty;
    private ClipboardState _clipboardState = ClipboardState.Empty;
    private FileShelfState _shelfState = FileShelfState.Empty;
    private CallsPrivacyState _callsState = CallsPrivacyState.Empty;
    private DateTime _callsStateReceivedUtc = DateTime.UtcNow;
    private bool _sessionLocked;
    private AgentsState _agentsState = AgentsState.Empty;
    private LauncherState _launcherState = LauncherState.Empty;
    private FocusTimerState _focusTimerState = FocusTimerState.Default;
    private PcDeckState _pcDeckState = PcDeckState.Off;
    private IReadOnlyDictionary<string, SKImage>? _webIcons;
    private IReadOnlySet<string>? _openWebHosts;
    private string? _copiedClipTitle;
    private long _copiedClipExpiresUtcTicks;
    private string _monitorLabel = "Primary";

    private NotchTab _activeTab = NotchTab.Music;
    private bool _showLyrics;
    private int _notificationScrollOffset;
    private AgentRunStatus? _agentStatusFilter;
    private int _agentScrollOffset;
    private long _copiedAgentHookExpiresUtcTicks;
    private NotchHitLayout _hitLayout;
    private NotchControlId _hoveredControl = NotchControlId.None;
    private NotchDynamicHit? _hoveredDynamicHit;
    private NotchControlId _pressedControl = NotchControlId.None;
    private NotchDynamicHit? _pressedDynamicHit;
    private Guid _pendingShelfDragItemId;
    private float _pendingShelfDragLx;
    private float _pendingShelfDragLy;
    private bool _isDraggingShelfFile;
    private string? _copiedOtpCode;
    private long _copiedOtpExpiresUtcTicks;
    private uint _seenLatestNotificationId;
    private bool _unreadBadgeCleared;
    private bool _bannerHoverNotified;
    private float? _scrubPreviewRatio;

    private float _dpiScale;
    private int _winX;
    private int _winY;
    private int _winW;
    private int _winH;
    private int _cachedMonitorW = 1920;
    private int _cachedMonitorH = 1080;
    private const double TodoDoneAnimSeconds = 0.62;
    private readonly List<(ReminderItem Item, long StartTicks)> _completingReminders = new();
    private float _currentW;
    private float _currentH;
    private float _currentR;
    private float _currentExpandProgress;
    private float _currentTopMargin;
    private float _currentFilletRadius;
    private float _velW;
    private float _velH;
    private float _velR;
    private float _velExpandProgress;
    private float _velTopMargin;
    private float _velFilletRadius;
    private bool _isExpanded;
    private bool _pinnedExpanded;
    private bool _isAnimating;
    private long _lastCollapseTimestamp;
    private bool _startupTrimDone;
    private const double TabTransitionSeconds = 0.22;
    private NotchTab _previousTab = NotchTab.Music;
    private long _tabTransitionStartTicks;
    private bool _tabTransitionActive;
    private bool _animEnvelopeValid;
    private float _animEnvL;
    private float _animEnvT;
    private float _animEnvR;
    private float _animEnvB;
    private float _animTargetW;
    private float _animTargetH;
    private float _animTargetTop;
    private bool _trackingMouse;
    private bool _isHoveringCollapsedStopRecord;
    private bool _openDelayPending;
    private bool _progressTimerRunning;
    private bool _tempScreenshotVisible;
    private long _tempScreenshotUntilTicks;
    private long _tempScreenshotClickThroughGraceTicks;

    public event Action<bool>? TemporaryCaptureVisibilityChanged;
    private uint _progressTimerIntervalMs;
    private bool _opticalTimerRunning;
    private uint _opticalTimerIntervalMs;
    private bool _opticalDeferredCapturePending;
    private bool _affinityInitialized;
    private int _consecutiveSlowOpticalCaptures;
    private long _opticalFallbackUntilTicks;
    private bool _captureExcluded;
    private bool _clickThroughExActive;
    private bool _isFullscreen;
    private bool _isOverlapped;
    private bool _manualHidden;
    private bool _windowHidden;
    private bool _inMonitorMove;
    private bool _disposed;
    private long _lastTickTimestamp;
    private long _lastRenderTimestamp;
    private long _transientAnimUntilTicks;
    private (int Left, int Top, int Right, int Bottom, int Radius, int Fillet, bool IsNotch, bool HiddenPeek, bool BridgeTop, bool Recording, int StopLeft, int StopTop, int StopRight, int StopBottom)? _inputRegionKey;

    public event Action? SettingsRequested;
    public event Action? PaletteToggleRequested;
    public event Action? ModeToggleRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action<float>? SeekRequested;
    public event Action? LyricsVisibilityChanged;
    public event Action? ExpandedStateChanged;
    public event Action<float>? VolumeSetRequested;
    public event Action? VolumeMuteToggleRequested;
    public event Action<int>? BrightnessSetRequested;
    public event Action? OutputDeviceCycleRequested;
    public event Action? WifiToggleRequested;
    public event Action? BluetoothToggleRequested;
    public event Action? DndToggleRequested;
    public event Action? NightLightToggleRequested;
    public event Action? PowerModeCycleRequested;
    public event Action<PowerProfileKind>? PowerModeSetRequested;
    public event Action<string, int>? QuickReminderAddRequested;
    public event Action<Guid>? ReminderCompleteRequested;
    public event Action<Guid>? ReminderSnoozeRequested;
    public event Action<uint>? NotificationDismissRequested;
    public event Action<uint>? NotificationAppLaunchRequested;
    public event Action? ClearAllNotificationsRequested;
    public event Action? DismissBannerRequested;
    public event Action<bool>? BannerHoverChanged;
    public event Action<string[]>? FilesDroppedOnNotch;
    public event Action<string>? WebSiteOpenRequested;
    public event Action? WebSiteAddRequested;
    public event Action<int>? WebSiteRemoveRequested;
    public event Action? AgentsClearRequested;
    public event Action<string>? AgentFocusRequested;
    public event Action<string>? AgentDismissRequested;
    public event Action? AgentHookCopyRequested;
    public event Action? ShelfAddFilesRequested;
    public event Action? ShelfClearAllRequested;
    public event Action? ShelfSendToPhoneRequested;
    public event Action<Guid>? ShelfOpenFileRequested;
    public event Action<Guid>? ShelfRemoveFileRequested;
    public event Action<Guid>? ShelfRevealFileRequested;
    public event Action<ClipboardCategoryFilter>? ClipboardFilterRequested;
    public event Action? ClipboardClearRequested;
    public event Action<Guid>? ClipboardCopyRequested;
    public event Action<Guid>? ClipboardPinRequested;
    public event Action<Guid>? ClipboardDeleteRequested;
    public event Action? FocusToggleStartPauseRequested;
    public event Action<int>? FocusAdjustMinutesRequested;
    public event Action? FocusResetRequested;
    public event Action? FocusCyclePresetRequested;
    public event Action? WidgetClockCycleRequested;
    public event Action? WidgetWeatherRefreshRequested;
    public event Action? LaunchScreenshotRequested;
    public event Action? LaunchSnipRequested;
    public event Action? LaunchRecordRequested;
    public event Action? StopRecordingRequested;
    public event Action? LaunchColorPickerRequested;
    public event Action<int>? LaunchSlotRequested;
    public event Action<int>? LaunchSlotClearRequested;
    public event Action? CallsToggleMicMuteRequested;
    public event Action? CallsTestAudioRequested;
    public event Action? CallsTestMicRequested;
    public event Action? CallsToggleCameraPreviewRequested;
    public event Action? InputDeviceCycleRequested;
    public event Action? PcDeckTogglePowerRequested;
    public event Action? PcDeckToggleQrRequested;
    public event Action? PcDeckToggleTutorialRequested;
    public event Action? PcDeckApprovePairingRequested;
    public event Action? PcDeckApproveOnceRequested;
    public event Action? PcDeckDenyPairingRequested;
    public event Action<string>? PcDeckSaveDeviceRequested;
    public event Action<string>? PcDeckRemoveDeviceRequested;
    public event Action? PcDeckForgetDevicesRequested;
    public event Action? PcDeckOpenFirewallRequested;

    public nint Handle => _hwnd;
    public bool IsExpanded => _isExpanded;
    public bool IsManualHidden => _manualHidden;
    public bool IsWindowHidden => _windowHidden;
    public event Action? TopmostAsserted;
    public bool IsGameStripActive => _isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.GameStrip && !_isExpanded;
    public bool IsGameBarAlertActive =>
        IsGameStripActive &&
        !_manualHidden &&
        (_notificationsState.DueReminderBanner is not null || _notificationsState.ActiveBanner is not null);
    public bool IsFullscreenPillActive => _isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.FloatingPill;
    private bool IsOverlapHandleActive => !_isFullscreen && _isOverlapped && !HoldExpandedForPhoneQr;
    public bool IsTopEdgeHandleActive => (_isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.TopEdgeHandle) || IsOverlapHandleActive;
    public bool IsAlertBannerActive =>
        !_isExpanded &&
        !IsGameStripActive &&
        !_manualHidden &&
        !(_isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.Hide) &&
        (_notificationsState.DueReminderBanner is not null || _notificationsState.ActiveBanner is not null);
    public bool IsHudPopupActive =>
        _hudPopupState.IsActive &&
        !IsAlertBannerActive &&
        !_isExpanded &&
        !IsGameStripActive &&
        !_manualHidden &&
        !(_isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.Hide);
    public NotchTab ActiveTab => _activeTab;
    public bool ShowLyrics => _showLyrics;
    public bool HoldExpandedForPhoneQr =>
        (_isExpanded && _activeTab == NotchTab.Shelf && _shelfState.IsPhoneTransferActive) ||
        (_isExpanded && _activeTab == NotchTab.Deck && (_pcDeckState.ShowQr || _pcDeckState.PendingApproval is not null));

    public (int RightX, int BottomY, float DpiScale) GetShelfSendToPhoneScreenAnchor()
    {
        if (_hitLayout.DynamicHits is not null)
        {
            foreach (NotchDynamicHit hit in _hitLayout.DynamicHits)
            {
                if (hit.Kind == NotchControlId.ShelfSendToPhone)
                {
                    return (
                        _winX + (int)MathF.Round((hit.Bounds.Right + 10f) * _dpiScale),
                        _winY + (int)MathF.Round((hit.Bounds.Bottom + 6f) * _dpiScale),
                        _dpiScale);
                }
            }
        }
        return (
            _winX + (int)MathF.Round(_winW * 0.5f + 134f * _dpiScale),
            _winY + (int)MathF.Round(66f * _dpiScale),
            _dpiScale);
    }

    private bool EffectiveHiddenUntilHover =>
        (_config.HiddenUntilHover || IsTopEdgeHandleActive) && !IsHudPopupActive && !IsAlertBannerActive;

    private IslandMode EffectiveMode =>
        IsFullscreenPillActive
            ? IslandMode.Island
            : IsGameStripActive
                ? (_config.Mode == IslandMode.Notch && _config.EffectiveTopMargin <= 0.5f ? IslandMode.Notch : IslandMode.Island)
                : (_config.EffectiveTopMargin > 0.5f ? IslandMode.Island : _config.Mode);

    private float TargetTopMargin =>
        IsFullscreenPillActive
            ? _config.FullscreenPillTopMargin
            : IsGameStripActive
                ? (EffectiveMode == IslandMode.Notch ? 0f : _config.FullscreenPillTopMargin)
                : (EffectiveHiddenUntilHover && !_isExpanded ? 0f : _config.EffectiveTopMargin);

    private float TargetFilletRadius =>
        EffectiveMode == IslandMode.Notch
            ? (IsGameBarAlertActive
                ? MathF.Min(10f, MathF.Max(8f, _config.EffectiveFilletRadius))
                : IsGameStripActive
                    ? MathF.Min(6f, _config.EffectiveFilletRadius)
                    : _config.EffectiveFilletRadius)
            : 0f;

    public NotchWindow(NotchConfig config)
    {
        _config = config.Clone();
        _config.Normalize();
        _currentW = _config.EffectiveCollapsedWidth;
        _currentH = _config.EffectiveCollapsedHeight;
        _currentR = _config.EffectiveCollapsedRadius;
        _currentTopMargin = _config.EffectiveTopMargin;
        _currentFilletRadius = _config.EffectiveFilletRadius;
        _wndProc = WndProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "MyNotchWindowClass"
        };
        RegisterClassEx(ref wc);

        _dpiScale = GetSystemDpiScale();
        var (winX, winY, winW, winH, monLabel) = ComputeWindowBounds(_config, _dpiScale);
        _monitorLabel = monLabel;

        _hwnd = CreateWindowEx(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP,
            wc.lpszClassName,
            "MyNotch",
            WS_POPUP,
            winX, winY, winW, winH,
            0, 0, wc.hInstance, 0);

        _dpiScale = GetWindowDpiScale(_hwnd);
        var adjusted = ComputeWindowBounds(_config, _dpiScale);
        _monitorLabel = adjusted.MonitorLabel;
        if (adjusted.Width != winW || adjusted.Height != winH || adjusted.X != winX || adjusted.Y != winY)
        {
            SetWindowPos(_hwnd, 0, adjusted.X, adjusted.Y, adjusted.Width, adjusted.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            winX = adjusted.X;
            winY = adjusted.Y;
            winW = adjusted.Width;
            winH = adjusted.Height;
        }

        _winX = winX;
        _winY = winY;
        _winW = winW;
        _winH = winH;

        _renderer = new NotchRenderer(_hwnd, winW, winH);
        WTSRegisterSessionNotification(_hwnd, 0);
        DragAcceptFiles(_hwnd, true);
        TryAllowDropMessages(_hwnd);
        UpdateInputRegion();
        RenderCurrentFrame();
        ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        SyncCaptureAffinity();
        SyncOpticalBackdropState(forceCapture: true);
        RenderCurrentFrame();
        SetAnimationGcLatency(false);
        SetTimer(_hwnd, TIMER_IDLE_TRIM, 20000u, 0);
    }

    private static void TryAllowDropMessages(nint hwnd)
    {
        try
        {
            var cfs = new CHANGEFILTERSTRUCT { cbSize = (uint)Marshal.SizeOf<CHANGEFILTERSTRUCT>() };
            ChangeWindowMessageFilterEx(hwnd, WM_DROPFILES, MSGFLT_ALLOW, ref cfs);
            ChangeWindowMessageFilterEx(hwnd, WM_COPYGLOBALDATA, MSGFLT_ALLOW, ref cfs);
        }
        catch { }
    }

    public void UpdateConfig(NotchConfig newConfig)
    {
        _config = newConfig.Clone();
        _config.Normalize();
        if (!_config.EnableSyncedLyrics)
        {
            _showLyrics = false;
        }
        if (!GetEnabledTabs().Contains(_activeTab))
        {
            _activeTab = NotchTab.Music;
        }

        RepositionAndResize();

        if (!_isAnimating)
        {
            _currentW = _isExpanded ? GetTargetExpandedWidth() : GetTargetCollapsedWidth();
            _currentH = _isExpanded ? GetTargetExpandedHeight() : GetTargetCollapsedHeight();
            _currentR = _isExpanded ? _config.EffectiveExpandedRadius : GetTargetCollapsedRadius();
            _currentExpandProgress = _isExpanded ? 1f : 0f;
            _currentTopMargin = TargetTopMargin;
            _currentFilletRadius = TargetFilletRadius;
            ResetSpringVelocities();
        }

        ApplyVisibilityState();
        _consecutiveSlowOpticalCaptures = 0;
        _opticalFallbackUntilTicks = 0;
        SyncCaptureAffinity();
        SyncOpticalBackdropState(forceCapture: true);
        UpdateProgressTimerState();
        RenderCurrentFrame();
    }

    public void SetFullscreenActive(bool isFullscreen)
    {
        if (_isFullscreen == isFullscreen)
        {
            return;
        }

        _isFullscreen = isFullscreen;
        if (_isFullscreen && _config.FullscreenBehavior != FullscreenBehavior.ShowNormal && _isExpanded && !_pinnedExpanded)
        {
            SetExpanded(false);
        }
        else if (_isFullscreen && _config.FullscreenBehavior != FullscreenBehavior.ShowNormal && _isExpanded)
        {
            _pinnedExpanded = false;
            SetExpanded(false);
        }

        ApplyVisibilityState();
        SyncCaptureAffinity();
        SyncOpticalBackdropState(forceCapture: !_isFullscreen);

        if (!_windowHidden)
        {
            if (_isFullscreen && _config.FullscreenBehavior != FullscreenBehavior.Hide &&
                !_tempScreenshotVisible && !FullscreenMonitorService.IsScreenshotOverlayForeground())
            {
                EnsureTopmost();
            }

            StartGeometryAnimation();
            SyncCaptureAffinity();
        }
        else if (!_isAnimating)
        {
            _currentW = _isExpanded ? GetTargetExpandedWidth() : GetTargetCollapsedWidth();
            _currentH = _isExpanded ? GetTargetExpandedHeight() : GetTargetCollapsedHeight();
            _currentR = _isExpanded ? _config.EffectiveExpandedRadius : GetTargetCollapsedRadius();
            _currentExpandProgress = _isExpanded ? 1f : 0f;
            _currentTopMargin = TargetTopMargin;
            _currentFilletRadius = TargetFilletRadius;
        }

        UpdateProgressTimerState();
        if (!_windowHidden)
        {
            RenderCurrentFrame();
        }
    }

    public void SetOverlapActive(bool isOverlapped)
    {
        if (_isOverlapped == isOverlapped)
        {
            return;
        }

        _isOverlapped = isOverlapped;
        if (_isOverlapped && _isExpanded && !_pinnedExpanded && !_trackingMouse && !HoldExpandedForPhoneQr)
        {
            SetExpanded(false);
        }

        ApplyVisibilityState();

        if (!_windowHidden)
        {
            SyncCaptureAffinity();
            SyncOpticalBackdropState(forceCapture: !_isOverlapped);
            StartGeometryAnimation();
        }
        else if (!_isAnimating)
        {
            _currentW = _isExpanded ? GetTargetExpandedWidth() : GetTargetCollapsedWidth();
            _currentH = _isExpanded ? GetTargetExpandedHeight() : GetTargetCollapsedHeight();
            _currentR = _isExpanded ? _config.EffectiveExpandedRadius : GetTargetCollapsedRadius();
            _currentExpandProgress = _isExpanded ? 1f : 0f;
            _currentTopMargin = TargetTopMargin;
            _currentFilletRadius = TargetFilletRadius;
        }

        UpdateProgressTimerState();
        if (!_windowHidden)
        {
            RenderCurrentFrame();
        }
    }

    private void EnsureTopmost()
    {
        if (_hwnd != 0)
        {
            SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
            TopmostAsserted?.Invoke();
        }
    }

    public void EnsureTopmostIfBuried()
    {
        if (_disposed || _hwnd == 0 || _windowHidden || !_isFullscreen ||
            _config.FullscreenBehavior == FullscreenBehavior.Hide ||
            _tempScreenshotVisible ||
            FullscreenMonitorService.IsScreenshotOverlayForeground())
        {
            return;
        }

        nint prev = GetWindow(_hwnd, GW_HWNDPREV);
        int checkedCount = 0;
        while (prev != 0 && checkedCount < 16)
        {
            checkedCount++;
            _ = GetWindowThreadProcessId(prev, out uint prevPid);
            if (prevPid != CurrentProcessId &&
                IsWindowVisible(prev) &&
                !IsWindowCloaked(prev) &&
                GetWindowRect(prev, out RECT rect) &&
                (rect.Right - rect.Left) >= 200 &&
                (rect.Bottom - rect.Top) >= 140 &&
                rect.Right > _winX &&
                rect.Left < _winX + _winW &&
                rect.Bottom > _winY &&
                rect.Top < _winY + _winH)
            {
                EnsureTopmost();
                return;
            }

            prev = GetWindow(prev, GW_HWNDPREV);
        }
    }

    private static bool IsWindowCloaked(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    public void ToggleManualHidden()
    {
        _manualHidden = !_manualHidden;
        if (_manualHidden && _isExpanded)
        {
            SetExpanded(false);
        }
        ApplyVisibilityState();
        if (!_windowHidden)
        {
            RenderCurrentFrame();
        }
    }

    public void ToggleExpanded()
    {
        if (_manualHidden)
        {
            _manualHidden = false;
            ApplyVisibilityState();
        }

        KillTimer(_hwnd, TIMER_COLLAPSE);
        CancelPendingOpen();
        SetExpanded(!_isExpanded);
    }

    private void ApplyVisibilityState()
    {
        bool shouldHide = _manualHidden || (_isFullscreen && _config.FullscreenBehavior == FullscreenBehavior.Hide && !_pinnedExpanded);
        if (shouldHide == _windowHidden)
        {
            return;
        }

        _windowHidden = shouldHide;
        if (shouldHide)
        {
            ShowWindow(_hwnd, SW_HIDE);
            UpdateProgressTimerState();
            SyncCaptureAffinity();
            SyncOpticalBackdropState(forceCapture: false);
        }
        else
        {
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            SyncCaptureAffinity();
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            SyncOpticalBackdropState(forceCapture: true);
            UpdateProgressTimerState();
            RenderCurrentFrame();
        }
    }

    public void UpdateMediaState(MediaState mediaState)
    {
        bool hadSession = _mediaState.HasSession;
        bool trackOrArtChanged =
            !string.Equals(_mediaState.Title, mediaState.Title, StringComparison.Ordinal) ||
            !ReferenceEquals(_mediaState.AlbumArt, mediaState.AlbumArt);

        _mediaState = mediaState;
        if (hadSession != _mediaState.HasSession && _showLyrics)
        {
            TriggerHeightAnimation();
        }
        else if (trackOrArtChanged && _mediaState.HasSession)
        {
            BumpTransientAnimation(0.40);
        }

        UpdateProgressTimerState();
        if (!_isAnimating)
        {
            RenderCurrentFrame();
        }
    }

    public void UpdateSystemStatus(SystemStatus status)
    {
        SystemStatus previous = _systemStatus;
        _systemStatus = status;
        if (IsGameStripActive && !_isAnimating && MathF.Abs(_currentW - GetTargetCollapsedWidth()) > 1f)
        {
            EnsureAnimationTicking();
            return;
        }
        if (_isAnimating || (!_isExpanded && IsSameCollapsedReadout(previous, status)))
        {
            return;
        }
        RenderCurrentFrame();
    }

    private static bool IsSameCollapsedReadout(SystemStatus a, SystemStatus b) =>
        MathF.Round(a.CpuPercent) == MathF.Round(b.CpuPercent) &&
        MathF.Round(a.RamPercent) == MathF.Round(b.RamPercent) &&
        a.BatteryPercent == b.BatteryPercent &&
        a.IsCharging == b.IsCharging &&
        a.OnAcPower == b.OnAcPower &&
        MathF.Round(a.DownloadMbps, 1) == MathF.Round(b.DownloadMbps, 1) &&
        MathF.Round(a.UploadMbps, 1) == MathF.Round(b.UploadMbps, 1) &&
        a.LocalNow.Date == b.LocalNow.Date &&
        a.LocalNow.Hour == b.LocalNow.Hour &&
        a.LocalNow.Minute == b.LocalNow.Minute &&
        (int)MathF.Round(a.GpuPercent ?? -1f) == (int)MathF.Round(b.GpuPercent ?? -1f) &&
        a.GpuTempC == b.GpuTempC &&
        MathF.Round(a.VramUsedGb ?? -1f, 1) == MathF.Round(b.VramUsedGb ?? -1f, 1) &&
        a.Fps == b.Fps &&
        a.OnePercentLowFps == b.OnePercentLowFps &&
        MathF.Round(a.FrameTimeMs ?? -1f, 1) == MathF.Round(b.FrameTimeMs ?? -1f, 1) &&
        a.FpsPermissionDenied == b.FpsPermissionDenied &&
        a.TemperatureC == b.TemperatureC &&
        a.WeatherCode == b.WeatherCode &&
        a.LocalArea == b.LocalArea &&
        a.LocationStatus == b.LocationStatus;

    public void UpdateLyrics(LyricsSnapshot lyrics)
    {
        _lyrics = lyrics;
        if (!_isAnimating && _isExpanded && _activeTab == NotchTab.Music && _showLyrics)
        {
            RenderCurrentFrame();
        }
    }

    public void UpdateControlsState(QuickControlsState state)
    {
        _controlsState = state;
        if (_isExpanded && _activeTab == NotchTab.Controls && !_isAnimating)
        {
            RenderCurrentFrame();
        }
    }

    public void UpdateNotificationsState(NotificationFeedState state)
    {
        bool hadBanner = IsAlertBannerActive;
        bool hadGameAlert = IsGameBarAlertActive;
        uint prevBannerId = _notificationsState.ActiveBanner?.Id ?? 0;
        Guid prevRemId = _notificationsState.DueReminderBanner?.Id ?? default;
        _notificationsState = state;

        uint newestId = _notificationsState.Notifications.Count > 0 ? _notificationsState.Notifications[0].Id : 0;
        if (newestId != 0 && newestId != _seenLatestNotificationId)
        {
            if (_isExpanded && _activeTab == NotchTab.Notifications)
            {
                _seenLatestNotificationId = newestId;
                _unreadBadgeCleared = true;
            }
            else
            {
                _unreadBadgeCleared = false;
            }
        }
        else if (_notificationsState.PendingCount == 0)
        {
            _unreadBadgeCleared = true;
        }

        if (_notificationsState.ActiveBanner is MirroredNotification activeBanner &&
            activeBanner.Id != prevBannerId &&
            OtpCodeExtractor.TryExtract(activeBanner.Title, activeBanner.Body, out string autoOtp))
        {
            _copiedOtpCode = autoOtp;
            _copiedOtpExpiresUtcTicks = DateTime.UtcNow.AddSeconds(2.8).Ticks;
            BumpTransientAnimation(2.9);
            UpdateProgressTimerState();
        }

        int totalFeed = _notificationsState.Notifications.Count + _notificationsState.Reminders.Count;
        int maxScroll = Math.Max(0, totalFeed - GetNotificationsVisibleCount());
        if (_notificationScrollOffset > maxScroll)
        {
            _notificationScrollOffset = maxScroll;
        }
        bool hasBanner = IsAlertBannerActive;
        bool hasGameAlert = IsGameBarAlertActive;
        if (hadBanner != hasBanner)
        {
            if (!hasBanner && _bannerHoverNotified)
            {
                _bannerHoverNotified = false;
                BannerHoverChanged?.Invoke(false);
            }
            if (hasBanner && !_windowHidden) EnsureTopmost();
            SyncCaptureAffinity();
            SyncOpticalBackdropState(forceCapture: hasBanner);
            StartGeometryAnimation();
        }
        else if (hadGameAlert != hasGameAlert)
        {
            if (hasGameAlert && !_windowHidden) EnsureTopmost();
            StartGeometryAnimation();
        }
        else if (hasGameAlert &&
                 (prevBannerId != (_notificationsState.ActiveBanner?.Id ?? 0) ||
                  prevRemId != (_notificationsState.DueReminderBanner?.Id ?? default)))
        {
            if (!_windowHidden) EnsureTopmost();
            if (!_isAnimating) RenderCurrentFrame();
            return;
        }

        if (!_isAnimating && !_windowHidden)
        {
            RenderCurrentFrame();
        }
    }

    public void UpdateHudPopup(HudPopupState hud)
    {
        bool wasActive = IsHudPopupActive;
        _hudPopupState = hud;
        bool nowActive = IsHudPopupActive;

        if (wasActive != nowActive)
        {
            if (nowActive && !_windowHidden) EnsureTopmost();
            SyncCaptureAffinity();
            SyncOpticalBackdropState(forceCapture: nowActive);
            StartGeometryAnimation();
        }

        if (!_isAnimating && !_windowHidden)
        {
            RenderCurrentFrame();
        }
    }

    public void UpdateClipboardState(ClipboardState state)
    {
        _clipboardState = state;
        if (_isExpanded && _activeTab == NotchTab.Clipboard && !_isAnimating && !_windowHidden) RenderCurrentFrame();
    }

    public void UpdateShelfState(FileShelfState state)
    {
        bool wasPhoneActive = _shelfState.IsPhoneTransferActive;
        _shelfState = state;
        if (_isExpanded && _activeTab == NotchTab.Shelf && !_isAnimating && !_windowHidden) RenderCurrentFrame();
        if (wasPhoneActive && !state.IsPhoneTransferActive && !_trackingMouse && !_pinnedExpanded && _hwnd != 0 &&
            !_tempScreenshotVisible && !FullscreenMonitorService.IsScreenshotOverlayForeground())
        {
            SetTimer(_hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
        }
    }

    public void UpdateCallsState(CallsPrivacyState state)
    {
        bool changedSensor = _callsState.MicInUse != state.MicInUse || _callsState.CameraInUse != state.CameraInUse || _callsState.IsMicMuted != state.IsMicMuted;
        _callsState = state;
        _callsStateReceivedUtc = DateTime.UtcNow;
        UpdateProgressTimerState();
        if (IsGameStripActive && !_isAnimating && !_windowHidden && MathF.Abs(_currentW - GetTargetCollapsedWidth()) > 1f)
        {
            EnsureAnimationTicking();
            return;
        }
        if (!_isAnimating && !_windowHidden &&
            (changedSensor || (_isExpanded && _activeTab == NotchTab.Calls)))
        {
            RenderCurrentFrame();
        }
    }

    private CallsPrivacyState GetLiveCallsState()
    {
        if (!_callsState.MicInUse) return _callsState;
        return _callsState with { CallElapsed = _callsState.CallElapsed + (DateTime.UtcNow - _callsStateReceivedUtc) };
    }

    public void UpdateAgentsState(AgentsState state)
    {
        _agentsState = state;
        int filteredCount = _agentStatusFilter is AgentRunStatus f
            ? state.Agents.Count(a => a.Status == f)
            : state.Agents.Count;
        int maxScroll = Math.Max(0, filteredCount - 3);
        if (_agentScrollOffset > maxScroll)
        {
            _agentScrollOffset = maxScroll;
        }
        UpdateProgressTimerState();
        if (_isExpanded && _activeTab == NotchTab.Agents && !_isAnimating && !_windowHidden) RenderCurrentFrame();
    }

    public void UpdateLauncherState(LauncherState state)
    {
        bool recChanged = _launcherState.IsRecording != state.IsRecording;
        _launcherState = state;
        if (recChanged && _hwnd != 0)
        {
            if (state.IsRecording && !IsGameStripActive)
            {
                SetTimer(_hwnd, TIMER_REC_PULSE, 60u, 0);
            }
            else
            {
                KillTimer(_hwnd, TIMER_REC_PULSE);
                _isHoveringCollapsedStopRecord = false;
            }
        }
        UpdateProgressTimerState();
        if (IsGameStripActive && recChanged && !_isAnimating && !_windowHidden && MathF.Abs(_currentW - GetTargetCollapsedWidth()) > 1f)
        {
            EnsureAnimationTicking();
            return;
        }
        if (!_isAnimating && !_windowHidden && (recChanged || (state.IsRecording && !IsGameStripActive) || (_isExpanded && _activeTab == NotchTab.Launcher))) RenderCurrentFrame();
    }

    public void UpdateFocusTimerState(FocusTimerState state)
    {
        bool runChanged = _focusTimerState.IsRunning != state.IsRunning;
        _focusTimerState = state;
        if (!_isAnimating && !_windowHidden && (runChanged || state.IsRunning || (_isExpanded && _activeTab == NotchTab.Widgets))) RenderCurrentFrame();
    }

    public void UpdatePcDeckState(PcDeckState state)
    {
        bool wasHold = _pcDeckState.ShowQr || _pcDeckState.PendingApproval is not null;
        _pcDeckState = state;
        if (_isExpanded && _activeTab == NotchTab.Deck && !_isAnimating && !_windowHidden) RenderCurrentFrame();
        bool isHold = state.ShowQr || state.PendingApproval is not null;
        if (wasHold && !isHold && !_trackingMouse && !_pinnedExpanded && _hwnd != 0 &&
            !_tempScreenshotVisible && !FullscreenMonitorService.IsScreenshotOverlayForeground() &&
            !HoldExpandedForPhoneQr)
        {
            SetTimer(_hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
        }
    }

    public void UpdateWebIcons(IReadOnlyDictionary<string, SKImage>? icons)
    {
        _webIcons = icons;
        if (!_isAnimating && !_windowHidden && _isExpanded && _activeTab == NotchTab.Web) RenderCurrentFrame();
    }

    public void UpdateOpenWebHosts(IReadOnlySet<string>? hosts)
    {
        _openWebHosts = hosts;
        if (!_isAnimating && !_windowHidden && _isExpanded && _activeTab == NotchTab.Web) RenderCurrentFrame();
    }

    public void SwitchToTab(NotchTab tab)
    {
        NotchTab previousTab = _activeTab;
        bool wasExpanded = _isExpanded;
        _activeTab = tab;
        if (!_isExpanded) SetExpanded(true);
        ExpandedStateChanged?.Invoke();
        UpdateProgressTimerState();
        if (wasExpanded && previousTab != _activeTab) BeginTabTransition(previousTab);
        TriggerHeightAnimation();
        if (!_isAnimating)
        {
            RenderCurrentFrame();
        }
    }

    public void SetPinnedExpanded(bool pinned)
    {
        _pinnedExpanded = pinned;
        if (pinned)
        {
            CancelPendingOpen();
            KillTimer(_hwnd, TIMER_COLLAPSE);
            SetExpanded(true);
        }
        else if (!_trackingMouse && _pressedControl == NotchControlId.None)
        {
            SetExpanded(false);
        }
    }

    private void RepositionAndResize()
    {
        DisplayMonitorInfo targetMonitor = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        _cachedMonitorW = Math.Max(340, targetMonitor.Width);
        _cachedMonitorH = Math.Max(200, targetMonitor.Height);
        _dpiScale = targetMonitor.DpiScale > 0f ? targetMonitor.DpiScale : GetWindowDpiScale(_hwnd);
        var (winX, winY, winW, winH, monLabel) = ComputeWindowBounds(_config, _dpiScale);

        _inMonitorMove = true;
        try
        {
            SetWindowPos(_hwnd, 0, winX, winY, winW, winH, SWP_NOZORDER | SWP_NOACTIVATE);
            float actualDpi = GetWindowDpiScale(_hwnd);
            if (actualDpi > 0f && MathF.Abs(actualDpi - _dpiScale) > 0.01f)
            {
                _dpiScale = actualDpi;
                (winX, winY, winW, winH, monLabel) = ComputeWindowBounds(_config, _dpiScale);
                SetWindowPos(_hwnd, 0, winX, winY, winW, winH, SWP_NOZORDER | SWP_NOACTIVATE);
            }
        }
        finally
        {
            _inMonitorMove = false;
        }

        _monitorLabel = monLabel;
        _winX = winX;
        _winY = winY;
        _winW = winW;
        _winH = winH;
        _renderer.Resize(_winW, _winH);
        _renderer.ClearOpticalBackdrop();
        _inputRegionKey = null;
    }

    private static (int X, int Y, int Width, int Height, string MonitorLabel) ComputeWindowBounds(NotchConfig config, float dpiScale)
    {
        DisplayMonitorInfo monitor = MonitorService.GetTargetMonitor(config.MonitorDeviceName);
        int winW = Math.Max(1, (int)MathF.Ceiling(config.MaxLogicalWidth * dpiScale));
        int winH = Math.Max(1, (int)MathF.Ceiling(config.MaxLogicalHeight * dpiScale));
        int offsetX = (int)MathF.Round(config.HorizontalOffset * dpiScale);
        int edgeMargin = (int)MathF.Round(12f * dpiScale);

        int baseX = config.Placement switch
        {
            NotchPlacement.Left => monitor.Left + edgeMargin,
            NotchPlacement.Right => monitor.Right - winW - edgeMargin,
            _ => monitor.Left + ((monitor.Width - winW) / 2)
        };

        int startX = Math.Clamp(baseX + offsetX, monitor.Left - winW + 40, monitor.Right - 40);
        return (startX, monitor.Top, winW, winH, monitor.FriendlyName);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            return WndProcCore(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            AppLog.Write("Notch window procedure", ex);
            return 0;
        }
    }

    private nint WndProcCore(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_NCHITTEST:
                if (IsGameStripActive || IsScreenshotClickThroughActive())
                {
                    return HTTRANSPARENT;
                }
                return HTCLIENT;

            case WM_SETCURSOR:
                if (!IsGameStripActive && (nint)(short)(lParam.ToInt64() & 0xFFFF) == HTCLIENT)
                {
                    var cursorPoint = new POINT();
                    if (GetCursorPos(ref cursorPoint) && ScreenToClient(hwnd, ref cursorPoint))
                    {
                        float cursorX = cursorPoint.X / _dpiScale;
                        float cursorY = cursorPoint.Y / _dpiScale;
                        NotchControlId cursorHit = HitTestControl(cursorX, cursorY, out _);
                        if (cursorHit != NotchControlId.None || IsPointOnCollapsedStopRecord(cursorX, cursorY))
                        {
                            SetCursor(LoadCursor(0, IDC_HAND));
                            return 1;
                        }
                    }
                }
                break;

            case WM_MOUSEMOVE:
            {
                var (stopX, stopY) = ExtractLogicalPoint(lParam);
                bool overStop = IsPointOnCollapsedStopRecord(stopX, stopY);
                bool inCollapsedTarget = !_isExpanded && IsPointInCollapsedHoverTarget(stopX, stopY);
                if (_isExpanded || inCollapsedTarget || overStop)
                {
                    KillTimer(hwnd, TIMER_COLLAPSE);
                }
                if (overStop != _isHoveringCollapsedStopRecord)
                {
                    _isHoveringCollapsedStopRecord = overStop;
                    RenderCurrentFrame();
                }

                if (!_trackingMouse)
                {
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = 0x00000002, // TME_LEAVE
                        hwndTrack = hwnd
                    };
                    TrackMouseEvent(ref tme);
                    _trackingMouse = true;
                }

                if (IsAlertBannerActive && !_bannerHoverNotified)
                {
                    _bannerHoverNotified = true;
                    BannerHoverChanged?.Invoke(true);
                }

                if (!_isExpanded && !IsGameStripActive && !IsAlertBannerActive && !IsScreenshotClickThroughActive())
                {
                    bool collapseCooldownActive = _isAnimating &&
                        Stopwatch.GetElapsedTime(_lastCollapseTimestamp).TotalMilliseconds < 180.0;
                    if (!overStop && inCollapsedTarget && !collapseCooldownActive)
                    {
                        if (_config.OpenDelayMs <= 0 || _pinnedExpanded)
                        {
                            CancelPendingOpen();
                            SetExpanded(true);
                        }
                        else if (!_openDelayPending)
                        {
                            _openDelayPending = true;
                            SetTimer(hwnd, TIMER_OPEN, (uint)_config.OpenDelayMs, 0);
                        }
                    }
                    else if (_openDelayPending)
                    {
                        CancelPendingOpen();
                    }
                }

                var (lx, ly) = ExtractLogicalPoint(lParam);
                if (_pendingShelfDragItemId != Guid.Empty && (wParam.ToUInt64() & MK_LBUTTON) != 0)
                {
                    float dx = lx - _pendingShelfDragLx;
                    float dy = ly - _pendingShelfDragLy;
                    if (dx * dx + dy * dy >= ShelfDragThresholdPx * ShelfDragThresholdPx)
                    {
                        StartShelfFileDrag(hwnd);
                        return 0;
                    }
                }

                if (_pressedControl == NotchControlId.Progress)
                {
                    _scrubPreviewRatio = ComputeScrubRatio(lx);
                    RenderCurrentFrame();
                }
                else if (_pressedControl == NotchControlId.InlineVolumeSlider)
                {
                    VolumeSetRequested?.Invoke(ComputeTrackRatio(_hitLayout.InlineVolumeTrack, lx) * 100f);
                }
                else if (_pressedControl == NotchControlId.VolumeSlider)
                {
                    VolumeSetRequested?.Invoke(ComputeVerticalTrackRatio(_hitLayout.VolumeTrack, ly) * 100f);
                }
                else if (_pressedControl == NotchControlId.BrightnessSlider)
                {
                    BrightnessSetRequested?.Invoke((int)MathF.Round(ComputeVerticalTrackRatio(_hitLayout.BrightnessTrack, ly) * 100f));
                }
                else
                {
                    NotchControlId hovered = HitTestControl(lx, ly, out NotchDynamicHit? hoverDyn);
                    if (hovered != _hoveredControl ||
                        hoverDyn?.NotificationId != _hoveredDynamicHit?.NotificationId ||
                        hoverDyn?.ReminderId != _hoveredDynamicHit?.ReminderId ||
                        hoverDyn?.ItemId != _hoveredDynamicHit?.ItemId ||
                        hoverDyn?.Index != _hoveredDynamicHit?.Index)
                    {
                        _hoveredControl = hovered;
                        _hoveredDynamicHit = hoverDyn;
                        RenderCurrentFrame();
                    }
                }
                return 0;
            }

            case WM_LBUTTONDOWN:
            {
                var (lx, ly) = ExtractLogicalPoint(lParam);
                if (IsPointOnCollapsedStopRecord(lx, ly))
                {
                    StopRecordingRequested?.Invoke();
                    return 0;
                }

                NotchControlId hit = HitTestControl(lx, ly, out NotchDynamicHit? dynHit);
                if (hit != NotchControlId.None)
                {
                    _pressedControl = hit;
                    _pressedDynamicHit = dynHit;
                    SetCapture(hwnd);
                    if (hit == NotchControlId.ShelfOpenFile && dynHit?.ItemId is Guid dragFId && dragFId != Guid.Empty)
                    {
                        _pendingShelfDragItemId = dragFId;
                        _pendingShelfDragLx = lx;
                        _pendingShelfDragLy = ly;
                    }
                    else if (hit == NotchControlId.Progress)
                    {
                        _scrubPreviewRatio = ComputeScrubRatio(lx);
                    }
                    else if (hit == NotchControlId.InlineVolumeSlider)
                    {
                        VolumeSetRequested?.Invoke(ComputeTrackRatio(_hitLayout.InlineVolumeTrack, lx) * 100f);
                    }
                    else if (hit == NotchControlId.VolumeSlider)
                    {
                        VolumeSetRequested?.Invoke(ComputeVerticalTrackRatio(_hitLayout.VolumeTrack, ly) * 100f);
                    }
                    else if (hit == NotchControlId.BrightnessSlider)
                    {
                        BrightnessSetRequested?.Invoke((int)MathF.Round(ComputeVerticalTrackRatio(_hitLayout.BrightnessTrack, ly) * 100f));
                    }
                    RenderCurrentFrame();
                }
                return 0;
            }

            case WM_LBUTTONUP:
            {
                _pendingShelfDragItemId = default;
                if (_pressedControl != NotchControlId.None)
                {
                    var (lx, ly) = ExtractLogicalPoint(lParam);
                    NotchControlId pressed = _pressedControl;
                    NotchDynamicHit? pressedDyn = _pressedDynamicHit;
                    float? scrubRatio = _scrubPreviewRatio;

                    _pressedControl = NotchControlId.None;
                    _pressedDynamicHit = null;
                    _scrubPreviewRatio = null;
                    ReleaseCapture();

                    if (pressed == NotchControlId.Progress)
                    {
                        float target = scrubRatio ?? ComputeScrubRatio(lx);
                        SeekRequested?.Invoke(target);
                    }
                    else if (pressed is NotchControlId.VolumeSlider or NotchControlId.BrightnessSlider or NotchControlId.InlineVolumeSlider)
                    {
                        // Value already updated live while dragging
                    }
                    else if (HitTestControl(lx, ly, out NotchDynamicHit? upDyn) == pressed)
                    {
                        DispatchControlAction(pressed, upDyn ?? pressedDyn);
                    }

                    _hoveredControl = HitTestControl(lx, ly, out _);
                    RenderCurrentFrame();
                }
                return 0;
            }

            case WM_CAPTURECHANGED:
                _pendingShelfDragItemId = default;
                if (_pressedControl != NotchControlId.None)
                {
                    _pressedControl = NotchControlId.None;
                    _pressedDynamicHit = null;
                    _scrubPreviewRatio = null;
                    RenderCurrentFrame();
                }
                return 0;

            case WM_MOUSELEAVE:
                _trackingMouse = false;
                if (_isDraggingShelfFile)
                {
                    return 0;
                }
                if (_isHoveringCollapsedStopRecord)
                {
                    _isHoveringCollapsedStopRecord = false;
                    RenderCurrentFrame();
                }
                CancelPendingOpen();
                if (_bannerHoverNotified)
                {
                    _bannerHoverNotified = false;
                    BannerHoverChanged?.Invoke(false);
                }
                if (_hoveredControl != NotchControlId.None || _hoveredDynamicHit is not null)
                {
                    _hoveredControl = NotchControlId.None;
                    _hoveredDynamicHit = null;
                    RenderCurrentFrame();
                }
                if (!_pinnedExpanded && _pressedControl == NotchControlId.None &&
                    !_tempScreenshotVisible && !FullscreenMonitorService.IsScreenshotOverlayForeground() &&
                    !HoldExpandedForPhoneQr)
                {
                    SetTimer(hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
                }
                return 0;

            case WM_MOUSEWHEEL:
                if (_isExpanded)
                {
                    short delta = (short)((wParam.ToUInt64() >> 16) & 0xFFFF);
                    if (delta != 0)
                    {
                        bool next = delta < 0;
                        if (_config.ReverseMouseWheel)
                        {
                            next = !next;
                        }

                        int totalFeed = _notificationsState.Notifications.Count + _notificationsState.Reminders.Count;
                        int maxScroll = Math.Max(0, totalFeed - GetNotificationsVisibleCount());
                        if (_activeTab == NotchTab.Notifications && maxScroll > 0)
                        {
                            if (next && _notificationScrollOffset < maxScroll)
                            {
                                _notificationScrollOffset++;
                                RenderCurrentFrame();
                                return 0;
                            }
                            if (!next && _notificationScrollOffset > 0)
                            {
                                _notificationScrollOffset--;
                                RenderCurrentFrame();
                                return 0;
                            }
                        }

                        if (_activeTab == NotchTab.Agents)
                        {
                            int agentCount = _agentStatusFilter is AgentRunStatus af
                                ? _agentsState.Agents.Count(a => a.Status == af)
                                : _agentsState.Agents.Count;
                            int agentMaxScroll = Math.Max(0, agentCount - 3);
                            if (agentMaxScroll > 0)
                            {
                                if (next && _agentScrollOffset < agentMaxScroll)
                                {
                                    _agentScrollOffset++;
                                    RenderCurrentFrame();
                                    return 0;
                                }
                                if (!next && _agentScrollOffset > 0)
                                {
                                    _agentScrollOffset--;
                                    RenderCurrentFrame();
                                    return 0;
                                }
                            }
                        }

                        var enabledTabs = GetEnabledTabs();
                        int curPos = enabledTabs.IndexOf(_activeTab);
                        if (curPos < 0) curPos = 0;
                        int nextPos = ((curPos + (next ? 1 : -1)) % enabledTabs.Count + enabledTabs.Count) % enabledTabs.Count;
                        NotchTab previousTab = _activeTab;
                        _activeTab = enabledTabs[nextPos];
                        ExpandedStateChanged?.Invoke();
                        UpdateProgressTimerState();
                        if (previousTab != _activeTab) BeginTabTransition(previousTab);
                        TriggerHeightAnimation();
                        RenderCurrentFrame();
                    }
                }
                return 0;

            case WM_DROPFILES:
            {
                nint hDrop = (nint)wParam.ToUInt64();
                try
                {
                    uint count = DragQueryFile(hDrop, 0xFFFFFFFF, null, 0);
                    if (count > 0)
                    {
                        var dropped = new List<string>((int)count);
                        var sb = new System.Text.StringBuilder(512);
                        for (uint i = 0; i < count; i++)
                        {
                            sb.Clear();
                            uint len = DragQueryFile(hDrop, i, sb, (uint)sb.Capacity);
                            if (len > 0) dropped.Add(sb.ToString());
                        }
                        if (dropped.Count > 0)
                        {
                            FilesDroppedOnNotch?.Invoke(dropped.ToArray());
                            SwitchToTab(NotchTab.Shelf);
                        }
                    }
                }
                finally
                {
                    DragFinish(hDrop);
                }
                return 0;
            }

            case WM_RBUTTONUP:
            {
                var (lx, ly) = ExtractLogicalPoint(lParam);
                NotchControlId rightHit = HitTestControl(lx, ly, out NotchDynamicHit? rDyn);
                if (rightHit == NotchControlId.LaunchSlot && rDyn?.Index is int sIdx && sIdx >= 0)
                {
                    LaunchSlotClearRequested?.Invoke(sIdx);
                    return 0;
                }
                if (rightHit == NotchControlId.OpenWebSite && rDyn?.Index is int wIdx && wIdx >= 0)
                {
                    WebSiteRemoveRequested?.Invoke(wIdx);
                    return 0;
                }
                if (rightHit is NotchControlId.ShelfOpenFile or NotchControlId.ShelfRemoveFile &&
                    rDyn?.ItemId is Guid revealFId && revealFId != Guid.Empty)
                {
                    ShelfRevealFileRequested?.Invoke(revealFId);
                    return 0;
                }
                SettingsRequested?.Invoke();
                return 0;
            }

            case WM_TIMER:
                if (wParam == TIMER_OPEN)
                {
                    CancelPendingOpen();
                    if (_trackingMouse && !_isHoveringCollapsedStopRecord && IsCursorInCollapsedHoverTarget())
                    {
                        SetExpanded(true);
                    }
                }
                else if (wParam == TIMER_COLLAPSE)
                {
                    KillTimer(hwnd, TIMER_COLLAPSE);
                    if (!_isDraggingShelfFile)
                    {
                        SetExpanded(false);
                    }
                }
                else if (wParam == TIMER_PROGRESS)
                {
                    if (ShouldRunProgressTimer(out _))
                    {
                        // The animation tick already repaints every frame; a second paint here only adds work.
                        if (!_isAnimating)
                        {
                            RenderCurrentFrame();
                        }
                    }
                    else
                    {
                        UpdateProgressTimerState();
                    }
                }
                else if (wParam == TIMER_OPTICAL_BACKDROP)
                {
                    if (WantsOpticalRefraction())
                    {
                        if (!_isAnimating || _opticalDeferredCapturePending)
                        {
                            bool forced = _opticalDeferredCapturePending;
                            if (forced)
                            {
                                _opticalDeferredCapturePending = false;
                                SyncOpticalBackdropState(forceCapture: false);
                            }
                            long t0 = Stopwatch.GetTimestamp();
                            bool updated = _renderer.RefreshOpticalBackdrop(_winX, _winY, _winW, _winH, forceCapture: forced);
                            double elapsedMs = (Stopwatch.GetTimestamp() - t0) * 1000.0 / Stopwatch.Frequency;
                            if (elapsedMs > 14.0)
                            {
                                _consecutiveSlowOpticalCaptures++;
                                if (_consecutiveSlowOpticalCaptures >= 3)
                                {
                                    // GPU or another capture app (e.g. Discord/OBS) is contending with DXGI:
                                    // fall back cleanly to zero-lag GPU Glass for 60s.
                                    _consecutiveSlowOpticalCaptures = 0;
                                    _opticalFallbackUntilTicks = Stopwatch.GetTimestamp() + (long)(60.0 * Stopwatch.Frequency);
                                    SyncCaptureAffinity();
                                    SyncOpticalBackdropState(forceCapture: false);
                                    RenderCurrentFrame();
                                }
                            }
                            else
                            {
                                _consecutiveSlowOpticalCaptures = 0;
                                if (updated)
                                {
                                    RenderCurrentFrame();
                                }
                            }
                        }
                    }
                    else
                    {
                        SyncOpticalBackdropState(forceCapture: false);
                    }
                }
                else if (wParam == TIMER_SCREENSHOT_RESTORE)
                {
                    TickTemporaryScreenshotVisibility();
                }
                else if (wParam == TIMER_REC_PULSE)
                {
                    if (_launcherState.IsRecording && !_isExpanded && !_isAnimating && !_windowHidden && !_sessionLocked)
                    {
                        RenderCurrentFrame();
                    }
                }
                else if (wParam == TIMER_IDLE_TRIM)
                {
                    KillTimer(hwnd, TIMER_IDLE_TRIM);
                    if (_isAnimating)
                    {
                        // Defer rather than drop: no trim or GC lands inside an expand/collapse/tab frame.
                        SetTimer(hwnd, TIMER_IDLE_TRIM, 1500u, 0);
                    }
                    else if (!_isExpanded)
                    {
                        TrimIdleMemory();
                    }
                }
                return 0;

            case WM_DPICHANGED:
                ApplyDpiChange(wParam, lParam);
                RenderCurrentFrame();
                return 0;

            case WM_DISPLAYCHANGE:
                MonitorService.InvalidateCache();
                RepositionAndResize();
                RenderCurrentFrame();
                return 0;

            case WM_WTSSESSION_CHANGE:
                if (wParam == (nuint)WTS_SESSION_LOCK)
                {
                    _sessionLocked = true;
                    UpdateProgressTimerState();
                    SyncOpticalBackdropState(forceCapture: false);
                }
                else if (wParam == (nuint)WTS_SESSION_UNLOCK)
                {
                    _sessionLocked = false;
                    _lastTickTimestamp = Stopwatch.GetTimestamp();
                    SyncOpticalBackdropState(forceCapture: true);
                    UpdateProgressTimerState();
                    RenderCurrentFrame();
                }
                return 0;

            case WM_DESTROY:
                return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void CancelPendingOpen()
    {
        if (_openDelayPending)
        {
            _openDelayPending = false;
            KillTimer(_hwnd, TIMER_OPEN);
        }
    }

    private void StartShelfFileDrag(nint hwnd)
    {
        Guid id = _pendingShelfDragItemId;
        ShelfFileItem? item = _shelfState.Files.FirstOrDefault(f => f.Id == id);
        if (item is null || !System.IO.File.Exists(item.FullPath))
        {
            _pendingShelfDragItemId = default;
            return;
        }

        _pendingShelfDragItemId = default;
        _isDraggingShelfFile = true;
        KillTimer(hwnd, TIMER_COLLAPSE);
        ReleaseCapture();
        _pressedControl = NotchControlId.None;
        _pressedDynamicHit = null;
        _scrubPreviewRatio = null;
        _hoveredControl = NotchControlId.None;
        _hoveredDynamicHit = null;

        try
        {
            var data = new System.Windows.DataObject(System.Windows.DataFormats.FileDrop, new[] { item.FullPath });
            System.Windows.DragDrop.DoDragDrop(
                new System.Windows.Controls.Border(),
                data,
                System.Windows.DragDropEffects.Copy);
        }
        catch (Exception ex)
        {
            AppLog.Write("Shelf file drag-out", ex);
        }
        finally
        {
            _isDraggingShelfFile = false;
            _pendingShelfDragItemId = default;
        }

        _trackingMouse = false;
        if (!_pinnedExpanded && !HoldExpandedForPhoneQr && !_tempScreenshotVisible)
        {
            var cursor = new POINT();
            bool inside = GetCursorPos(ref cursor) && ScreenToClient(hwnd, ref cursor) &&
                          cursor.X >= 0 && cursor.Y >= 0 && cursor.X < _winW && cursor.Y < _winH;
            if (!inside)
            {
                SetTimer(hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
            }
        }
        RenderCurrentFrame();
    }

    private (float X, float Y) ExtractLogicalPoint(nint lParam)
    {
        int px = (short)(lParam.ToInt64() & 0xFFFF);
        int py = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return (px / _dpiScale, py / _dpiScale);
    }

    private NotchControlId HitTestControl(float lx, float ly, out NotchDynamicHit? dynamicHit)
    {
        dynamicHit = null;
        if (!_hitLayout.IsInteractive)
        {
            return NotchControlId.None;
        }

        if (_hitLayout.DynamicHits is { Count: > 0 } dynList)
        {
            foreach (NotchDynamicHit item in dynList)
            {
                if (item.Bounds.Contains(lx, ly))
                {
                    dynamicHit = item;
                    return item.Kind;
                }
            }
        }

        if (_hitLayout.TabMusic.Contains(lx, ly)) return NotchControlId.TabMusic;
        if (_hitLayout.TabControls.Contains(lx, ly)) return NotchControlId.TabControls;
        if (_hitLayout.TabNotifications.Contains(lx, ly)) return NotchControlId.TabNotifications;
        if (_hitLayout.TabStatus.Contains(lx, ly)) return NotchControlId.TabStatus;
        if (_hitLayout.PaletteToggle.Contains(lx, ly)) return NotchControlId.PaletteToggle;
        if (_hitLayout.OpenSettings.Contains(lx, ly)) return NotchControlId.OpenSettings;
        if (_hitLayout.LyricsToggle.Contains(lx, ly)) return NotchControlId.LyricsToggle;
        if (_hitLayout.QuickToggleMode.Contains(lx, ly)) return NotchControlId.QuickToggleMode;

        if (_hitLayout.VolumeMuteButton.Contains(lx, ly)) return NotchControlId.VolumeMute;
        if (_hitLayout.VolumeHitBox.Contains(lx, ly)) return NotchControlId.VolumeSlider;
        if (_hitLayout.BrightnessHitBox.Contains(lx, ly)) return NotchControlId.BrightnessSlider;
        if (_hitLayout.OutputDeviceButton.Contains(lx, ly)) return NotchControlId.OutputDeviceCycle;
        if (_hitLayout.WifiButton.Contains(lx, ly)) return NotchControlId.ToggleWifi;
        if (_hitLayout.BluetoothButton.Contains(lx, ly)) return NotchControlId.ToggleBluetooth;
        if (_hitLayout.NightLightButton.Contains(lx, ly)) return NotchControlId.ToggleNightLight;
        if (_hitLayout.DndButton.Contains(lx, ly)) return NotchControlId.ToggleDnd;
        if (_hitLayout.PowerBatteryButton.Contains(lx, ly)) return NotchControlId.PowerBatteryMode;
        if (_hitLayout.PowerBalancedButton.Contains(lx, ly)) return NotchControlId.PowerBalancedMode;
        if (_hitLayout.PowerPerfButton.Contains(lx, ly)) return NotchControlId.PowerPerfMode;
        if (_hitLayout.PowerModeButton.Contains(lx, ly)) return NotchControlId.CyclePowerMode;

        if (_hitLayout.QuickRemind5mButton.Contains(lx, ly)) return NotchControlId.QuickRemind5m;
        if (_hitLayout.QuickRemind15mButton.Contains(lx, ly)) return NotchControlId.QuickRemind15m;
        if (_hitLayout.QuickRemind30mButton.Contains(lx, ly)) return NotchControlId.QuickRemind30m;
        if (_hitLayout.ClearAllButton.Contains(lx, ly)) return NotchControlId.ClearAllNotifications;

        if (_mediaState.HasSession)
        {
            if (_hitLayout.PlayPauseButton.Contains(lx, ly)) return NotchControlId.PlayPause;
            if (_hitLayout.PreviousButton.Contains(lx, ly) && _mediaState.CanPrevious) return NotchControlId.Previous;
            if (_hitLayout.NextButton.Contains(lx, ly) && _mediaState.CanNext) return NotchControlId.Next;
            if (_hitLayout.ProgressHitBox.Contains(lx, ly) && _mediaState.CanSeek) return NotchControlId.Progress;
            if (_hitLayout.InlineVolumeHitBox.Contains(lx, ly)) return NotchControlId.InlineVolumeSlider;
        }

        return NotchControlId.None;
    }

    private List<NotchTab> GetEnabledTabs()
    {
        var list = new List<NotchTab>(10) { NotchTab.Music };
        if (_config.EnableWebModule) list.Add(NotchTab.Web);
        list.Add(NotchTab.Notifications);
        if (_config.EnableAgentsModule) list.Add(NotchTab.Agents);
        if (_config.EnableShelfModule) list.Add(NotchTab.Shelf);
        if (_config.EnableClipboardModule) list.Add(NotchTab.Clipboard);
        if (_config.EnableWidgetsModule) list.Add(NotchTab.Widgets);
        if (_config.EnableControlsModule) list.Add(NotchTab.Controls);
        if (_config.EnableLauncherModule) list.Add(NotchTab.Launcher);
        if (_config.EnableCallsModule) list.Add(NotchTab.Calls);
        if (_config.EnableDeckModule) list.Add(NotchTab.Deck);
        return list;
    }

    private static float ComputeTrackRatio(SKRect track, float lx) =>
        track.Width <= 1f ? 0f : Math.Clamp((lx - track.Left) / track.Width, 0f, 1f);

    private static float ComputeVerticalTrackRatio(SKRect track, float ly) =>
        track.Height <= 1f ? 0f : Math.Clamp((track.Bottom - ly) / track.Height, 0f, 1f);

    private float ComputeScrubRatio(float lx) => ComputeTrackRatio(_hitLayout.ProgressTrack, lx);

    private void DispatchControlAction(NotchControlId control, NotchDynamicHit? dynHit)
    {
        switch (control)
        {
            case NotchControlId.TabMusic:
                SwitchToTab(NotchTab.Music);
                break;

            case NotchControlId.TabWeb:
                SwitchToTab(NotchTab.Web);
                break;

            case NotchControlId.TabAgents:
                SwitchToTab(NotchTab.Agents);
                break;

            case NotchControlId.TabShelf:
                SwitchToTab(NotchTab.Shelf);
                break;

            case NotchControlId.TabClipboard:
                SwitchToTab(NotchTab.Clipboard);
                break;

            case NotchControlId.TabControls:
                SwitchToTab(NotchTab.Controls);
                break;

            case NotchControlId.TabNotifications:
                _unreadBadgeCleared = true;
                if (_notificationsState.Notifications.Count > 0)
                {
                    _seenLatestNotificationId = _notificationsState.Notifications[0].Id;
                }
                SwitchToTab(NotchTab.Notifications);
                break;

            case NotchControlId.TabWidgets:
                SwitchToTab(NotchTab.Widgets);
                break;

            case NotchControlId.LyricsToggle:
                _showLyrics = !_showLyrics;
                LyricsVisibilityChanged?.Invoke();
                UpdateProgressTimerState();
                TriggerHeightAnimation();
                break;

            case NotchControlId.PaletteToggle:
                PaletteToggleRequested?.Invoke();
                break;

            case NotchControlId.OpenSettings:
                SettingsRequested?.Invoke();
                break;

            case NotchControlId.QuickToggleMode:
                ModeToggleRequested?.Invoke();
                break;

            case NotchControlId.PlayPause:
                PlayPauseRequested?.Invoke();
                break;

            case NotchControlId.Next:
                NextRequested?.Invoke();
                break;

            case NotchControlId.Previous:
                PreviousRequested?.Invoke();
                break;

            case NotchControlId.VolumeMute:
                VolumeMuteToggleRequested?.Invoke();
                break;

            case NotchControlId.OutputDeviceCycle:
                OutputDeviceCycleRequested?.Invoke();
                break;

            case NotchControlId.ToggleWifi:
                WifiToggleRequested?.Invoke();
                break;

            case NotchControlId.ToggleBluetooth:
                BluetoothToggleRequested?.Invoke();
                break;

            case NotchControlId.ToggleDnd:
                DndToggleRequested?.Invoke();
                break;

            case NotchControlId.ToggleNightLight:
                NightLightToggleRequested?.Invoke();
                break;

            case NotchControlId.PowerBatteryMode:
                PowerModeSetRequested?.Invoke(PowerProfileKind.PowerSaver);
                break;

            case NotchControlId.PowerBalancedMode:
                PowerModeSetRequested?.Invoke(PowerProfileKind.Balanced);
                break;

            case NotchControlId.PowerPerfMode:
                PowerModeSetRequested?.Invoke(PowerProfileKind.HighPerformance);
                break;

            case NotchControlId.CyclePowerMode:
                PowerModeCycleRequested?.Invoke();
                break;

            case NotchControlId.QuickRemind5m:
                QuickReminderAddRequested?.Invoke("Quick 5m Reminder", 5);
                break;

            case NotchControlId.QuickRemind15m:
                QuickReminderAddRequested?.Invoke("Quick 15m Reminder", 15);
                break;

            case NotchControlId.QuickRemind30m:
                QuickReminderAddRequested?.Invoke("Quick 30m Reminder", 30);
                break;

            case NotchControlId.ClearAllNotifications:
                ClearAllNotificationsRequested?.Invoke();
                break;

            case NotchControlId.CompleteReminder:
                if (dynHit?.ReminderId is Guid compId && compId != Guid.Empty)
                {
                    StartTodoCompletionAnimation(compId);
                    ReminderCompleteRequested?.Invoke(compId);
                }
                break;

            case NotchControlId.SnoozeReminder:
                if (dynHit?.ReminderId is Guid snzId && snzId != Guid.Empty)
                    ReminderSnoozeRequested?.Invoke(snzId);
                break;

            case NotchControlId.DismissNotification:
                if (dynHit is not null)
                    NotificationDismissRequested?.Invoke(dynHit.Value.NotificationId);
                break;

            case NotchControlId.OpenNotificationApp:
                if (dynHit is not null)
                {
                    NotificationAppLaunchRequested?.Invoke(dynHit.Value.NotificationId);
                    if (IsAlertBannerActive)
                    {
                        DismissBannerRequested?.Invoke();
                    }
                }
                break;

            case NotchControlId.CopyOtp:
                if (!string.IsNullOrWhiteSpace(dynHit?.OtpCode))
                {
                    try { System.Windows.Clipboard.SetText(dynHit.Value.OtpCode); } catch { }
                    _copiedOtpCode = dynHit.Value.OtpCode;
                    _copiedOtpExpiresUtcTicks = DateTime.UtcNow.AddSeconds(2.2).Ticks;
                    BumpTransientAnimation(2.3);
                    UpdateProgressTimerState();
                    RenderCurrentFrame();
                }
                break;

            case NotchControlId.TabLauncher:
                SwitchToTab(NotchTab.Launcher);
                break;

            case NotchControlId.TabCalls:
                SwitchToTab(NotchTab.Calls);
                break;

            case NotchControlId.TabDeck:
                SwitchToTab(NotchTab.Deck);
                break;

            case NotchControlId.DeckTogglePower:
                PcDeckTogglePowerRequested?.Invoke();
                break;

            case NotchControlId.DeckToggleQr:
                PcDeckToggleQrRequested?.Invoke();
                break;

            case NotchControlId.DeckToggleTutorial:
                PcDeckToggleTutorialRequested?.Invoke();
                break;

            case NotchControlId.DeckApprovePairing:
                PcDeckApprovePairingRequested?.Invoke();
                break;

            case NotchControlId.DeckApproveOnce:
                PcDeckApproveOnceRequested?.Invoke();
                break;

            case NotchControlId.DeckDenyPairing:
                PcDeckDenyPairingRequested?.Invoke();
                break;

            case NotchControlId.DeckSaveDevice:
                if (!string.IsNullOrEmpty(dynHit?.Url)) PcDeckSaveDeviceRequested?.Invoke(dynHit.Value.Url);
                break;

            case NotchControlId.DeckRemoveDevice:
                if (!string.IsNullOrEmpty(dynHit?.Url)) PcDeckRemoveDeviceRequested?.Invoke(dynHit.Value.Url);
                break;

            case NotchControlId.DeckForgetDevices:
                PcDeckForgetDevicesRequested?.Invoke();
                break;

            case NotchControlId.DeckOpenFirewall:
                PcDeckOpenFirewallRequested?.Invoke();
                break;

            case NotchControlId.OpenWebSite:
                if (!string.IsNullOrWhiteSpace(dynHit?.Url)) WebSiteOpenRequested?.Invoke(dynHit.Value.Url);
                break;

            case NotchControlId.AddWebSite:
                WebSiteAddRequested?.Invoke();
                break;

            case NotchControlId.ClearAgents:
                AgentsClearRequested?.Invoke();
                break;

            case NotchControlId.AgentFilterNeedsYou:
                _agentStatusFilter = _agentStatusFilter == AgentRunStatus.NeedsYou ? null : AgentRunStatus.NeedsYou;
                _agentScrollOffset = 0;
                RenderCurrentFrame();
                break;

            case NotchControlId.AgentFilterWorking:
                _agentStatusFilter = _agentStatusFilter == AgentRunStatus.Working ? null : AgentRunStatus.Working;
                _agentScrollOffset = 0;
                RenderCurrentFrame();
                break;

            case NotchControlId.AgentFilterDone:
                _agentStatusFilter = _agentStatusFilter == AgentRunStatus.Done ? null : AgentRunStatus.Done;
                _agentScrollOffset = 0;
                RenderCurrentFrame();
                break;

            case NotchControlId.FocusAgent:
                if (!string.IsNullOrWhiteSpace(dynHit?.Url)) AgentFocusRequested?.Invoke(dynHit.Value.Url);
                break;

            case NotchControlId.DismissAgent:
                if (!string.IsNullOrWhiteSpace(dynHit?.Url)) AgentDismissRequested?.Invoke(dynHit.Value.Url);
                break;

            case NotchControlId.CopyAgentHook:
                AgentHookCopyRequested?.Invoke();
                _copiedAgentHookExpiresUtcTicks = DateTime.UtcNow.AddSeconds(2.0).Ticks;
                BumpTransientAnimation(2.1);
                UpdateProgressTimerState();
                RenderCurrentFrame();
                break;

            case NotchControlId.ShelfAddFiles:
                ShelfAddFilesRequested?.Invoke();
                break;

            case NotchControlId.ShelfClearAll:
                ShelfClearAllRequested?.Invoke();
                break;

            case NotchControlId.ShelfSendToPhone:
                ShelfSendToPhoneRequested?.Invoke();
                break;

            case NotchControlId.ShelfOpenFile:
                if (dynHit?.ItemId is Guid openFId && openFId != Guid.Empty) ShelfOpenFileRequested?.Invoke(openFId);
                break;

            case NotchControlId.ShelfRemoveFile:
                if (dynHit?.ItemId is Guid rmFId && rmFId != Guid.Empty) ShelfRemoveFileRequested?.Invoke(rmFId);
                break;

            case NotchControlId.ClipFilterAll:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.All);
                break;
            case NotchControlId.ClipFilterText:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.Text);
                break;
            case NotchControlId.ClipFilterLinks:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.Links);
                break;
            case NotchControlId.ClipFilterImages:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.Images);
                break;
            case NotchControlId.ClipFilterFiles:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.Files);
                break;
            case NotchControlId.ClipFilterSnippets:
                ClipboardFilterRequested?.Invoke(ClipboardCategoryFilter.Snippets);
                break;
            case NotchControlId.ClipClearAll:
                ClipboardClearRequested?.Invoke();
                break;

            case NotchControlId.ClipCopyEntry:
                if (dynHit?.ItemId is Guid cpId && cpId != Guid.Empty)
                {
                    ClipboardCopyRequested?.Invoke(cpId);
                    ClipboardEntryItem? entry = _clipboardState.Items.FirstOrDefault(x => x.Id == cpId);
                    if (entry is not null)
                    {
                        _copiedClipTitle = entry.Title;
                        _copiedClipExpiresUtcTicks = DateTime.UtcNow.AddSeconds(1.8).Ticks;
                        BumpTransientAnimation(1.9);
                        UpdateProgressTimerState();
                    }
                }
                break;

            case NotchControlId.ClipPinEntry:
                if (dynHit?.ItemId is Guid pinId && pinId != Guid.Empty) ClipboardPinRequested?.Invoke(pinId);
                break;

            case NotchControlId.ClipDeleteEntry:
                if (dynHit?.ItemId is Guid delId && delId != Guid.Empty) ClipboardDeleteRequested?.Invoke(delId);
                break;

            case NotchControlId.FocusToggleStartPause:
                FocusToggleStartPauseRequested?.Invoke();
                break;

            case NotchControlId.FocusAdd5m:
                FocusAdjustMinutesRequested?.Invoke(5);
                break;

            case NotchControlId.FocusSub5m:
                FocusAdjustMinutesRequested?.Invoke(-5);
                break;

            case NotchControlId.FocusReset:
                FocusResetRequested?.Invoke();
                break;

            case NotchControlId.WidgetFocusCyclePreset:
                FocusCyclePresetRequested?.Invoke();
                break;

            case NotchControlId.WidgetClockCycle:
                WidgetClockCycleRequested?.Invoke();
                break;

            case NotchControlId.WidgetWeatherEnableOrRefresh:
                WidgetWeatherRefreshRequested?.Invoke();
                break;

            case NotchControlId.LaunchScreenshot:
                LaunchScreenshotRequested?.Invoke();
                break;

            case NotchControlId.LaunchSnip:
                LaunchSnipRequested?.Invoke();
                break;

            case NotchControlId.LaunchRecord:
                LaunchRecordRequested?.Invoke();
                break;

            case NotchControlId.LaunchColorPicker:
                LaunchColorPickerRequested?.Invoke();
                break;

            case NotchControlId.LaunchSlot:
                if (dynHit?.Index is int slotIdx && slotIdx >= 0) LaunchSlotRequested?.Invoke(slotIdx);
                break;

            case NotchControlId.CallsToggleMicMute:
                CallsToggleMicMuteRequested?.Invoke();
                break;

            case NotchControlId.CallsTestAudio:
                CallsTestAudioRequested?.Invoke();
                break;

            case NotchControlId.CallsTestMic:
                CallsTestMicRequested?.Invoke();
                break;

            case NotchControlId.CallsToggleCameraPreview:
                CallsToggleCameraPreviewRequested?.Invoke();
                break;

            case NotchControlId.InputDeviceCycle:
                InputDeviceCycleRequested?.Invoke();
                break;

            case NotchControlId.DismissBanner:
                DismissBannerRequested?.Invoke();
                break;
        }
    }

    private bool IsOtpBannerActive =>
        _notificationsState.ActiveBanner is MirroredNotification b &&
        OtpCodeExtractor.TryExtract(b.Title, b.Body, out _);

    private float GetTargetGameStripWidth()
    {
        bool showFps = _config.GameStripShowFps && !(_systemStatus.FpsPermissionDenied && _systemStatus.Fps is null);
        bool showMicMuted = _callsState.MicInUse && _callsState.IsMicMuted;
        float desired = NotchRenderer.MeasureGameStripWidth(
            showFps,
            _config.GameStripShowGpu,
            _systemStatus.GpuPercent.HasValue,
            _systemStatus.GpuTempC.HasValue,
            _systemStatus.VramUsedGb.HasValue,
            _config.GameStripShowUsageBars,
            _config.GameStripShowNetwork,
            _config.GameStripShowClock,
            showMicMuted,
            _launcherState.IsRecording);
        float hwndSafeW = MathF.Max(220f, _config.MaxLogicalWidth - (_config.EffectiveFilletRadius * 2f + 16f));
        if (IsGameBarAlertActive)
        {
            float baseAlertW = EffectiveMode == IslandMode.Notch
                ? (IsOtpBannerActive ? 364f : 348f)
                : (IsOtpBannerActive ? 360f : 344f);
            return MathF.Min(baseAlertW, hwndSafeW);
        }
        return MathF.Min(desired, hwndSafeW);
    }

    private float GetTargetCollapsedWidth() => IsAlertBannerActive
        ? MathF.Max(_config.EffectiveCollapsedWidth, MathF.Min(IsOtpBannerActive ? 404f : 368f, _config.EffectiveExpandedWidth))
        : IsGameStripActive
            ? GetTargetGameStripWidth()
            : IsHudPopupActive
                ? MathF.Max(_config.EffectiveCollapsedWidth, 252f)
                : IsTopEdgeHandleActive
                    ? MathF.Min(TopEdgeHandleWidth, _config.EffectiveCollapsedWidth)
                    : _config.EffectiveCollapsedWidth;

    private float GetTargetCollapsedHeight() => IsAlertBannerActive
        ? (IsOtpBannerActive ? 86f : 82f)
        : IsGameStripActive
            ? (IsGameBarAlertActive ? (EffectiveMode == IslandMode.Notch ? 62f : 60f) : 27f)
            : IsHudPopupActive
                ? MathF.Max(_config.EffectiveCollapsedHeight, 33f)
                : IsTopEdgeHandleActive
                    ? TopEdgeHandleHeight
                    : _config.EffectiveCollapsedHeight;

    private float GetTargetCollapsedRadius() => IsAlertBannerActive
        ? MathF.Min(24f, _config.EffectiveExpandedRadius)
        : IsGameStripActive
            ? (EffectiveMode == IslandMode.Notch
                ? (IsGameBarAlertActive ? 18f : 11f)
                : (IsGameBarAlertActive ? 20f : 13.5f))
            : IsHudPopupActive
                ? MathF.Max(_config.EffectiveCollapsedRadius, 16.5f)
                : IsTopEdgeHandleActive
                    ? TopEdgeHandleHeight / 2f
                    : _config.EffectiveCollapsedRadius;

    private float GetTargetExpandedWidth()
    {
        float monitorSafeW = MathF.Max(340f, (_cachedMonitorW / MathF.Max(1f, _dpiScale)) - _config.WindowSafeMarginX);
        float hwndSafeW = MathF.Max(300f, _config.MaxLogicalWidth - (_config.EffectiveFilletRadius * 2f + 16f));
        float tabMinW = _activeTab == NotchTab.Music
            ? _config.EffectiveExpandedWidth
            : MathF.Max(_config.EffectiveExpandedWidth, 424f * (_config.OpenSizePercent / 100f));
        return MathF.Min(MathF.Min(monitorSafeW, hwndSafeW), tabMinW);
    }

    private float GetTargetExpandedHeight()
    {
        float monitorSafeH = MathF.Max(140f, (_cachedMonitorH / MathF.Max(1f, _dpiScale)) - TargetTopMargin - 40f);
        float hwndSafeH = MathF.Max(120f, _config.MaxLogicalHeight - TargetTopMargin - 16f);
        float hScale = _config.EffectiveExpandedHeight / 152f;
        float lyricsExtra = (_activeTab == NotchTab.Music && _isExpanded && _showLyrics && _config.EnableSyncedLyrics && _mediaState.HasSession) ? 68f : 0f;
        float tabTargetH = _activeTab switch
        {
            NotchTab.Web => MathF.Max(_config.EffectiveExpandedHeight, 232f * hScale),
            NotchTab.Notifications => MathF.Max(_config.EffectiveExpandedHeight, 232f * hScale),
            NotchTab.Controls => MathF.Max(_config.EffectiveExpandedHeight, 206f * hScale),
            NotchTab.Clipboard => MathF.Max(_config.EffectiveExpandedHeight, 198f * hScale),
            NotchTab.Widgets => MathF.Max(_config.EffectiveExpandedHeight, 196f * hScale),
            NotchTab.Agents => MathF.Max(_config.EffectiveExpandedHeight, 204f * hScale),
            NotchTab.Deck => MathF.Max(_config.EffectiveExpandedHeight, 226f * hScale),
            NotchTab.Calls => MathF.Max(_config.EffectiveExpandedHeight, 178f * hScale),
            NotchTab.Launcher => MathF.Max(_config.EffectiveExpandedHeight, 166f * hScale),
            NotchTab.Shelf => MathF.Max(_config.EffectiveExpandedHeight, 162f * hScale),
            _ => _config.EffectiveExpandedHeight + lyricsExtra
        };
        return MathF.Min(MathF.Min(monitorSafeH, hwndSafeH), tabTargetH);
    }

    private void TriggerHeightAnimation() => StartGeometryAnimation(onlyWhenExpanded: true);

    private void BeginTabTransition(NotchTab previousTab)
    {
        _previousTab = previousTab;
        _tabTransitionStartTicks = Stopwatch.GetTimestamp();
        _tabTransitionActive = true;
        EnsureAnimationTicking();
    }

    private void StartGeometryAnimation(bool onlyWhenExpanded = false)
    {
        if (onlyWhenExpanded && !_isExpanded)
        {
            return;
        }

        EnsureAnimationTicking();
    }

    private void EnsureAnimationTicking()
    {
        if (_isAnimating)
        {
            return;
        }

        _isAnimating = true;
        _animEnvelopeValid = false;
        SetAnimationGcLatency(true);
        _lastTickTimestamp = Stopwatch.GetTimestamp();
        CompositionTarget.Rendering += OnCompositionRendering;
    }

    private static void SetAnimationGcLatency(bool animating)
    {
        // Best-effort: SustainedLowLatency keeps blocking Gen2 collections out of an expand/collapse/tab frame.
        try
        {
            System.Runtime.GCSettings.LatencyMode = animating
                ? System.Runtime.GCLatencyMode.SustainedLowLatency
                : System.Runtime.GCLatencyMode.Interactive;
        }
        catch (Exception)
        {
        }
    }

    private void SetExpanded(bool expand)
    {
        bool targetExpanded = expand || _pinnedExpanded;
        if (_isExpanded == targetExpanded)
        {
            return;
        }

        _isExpanded = targetExpanded;
        if (_isExpanded)
        {
            KillTimer(_hwnd, TIMER_IDLE_TRIM);
            _activeTab = _config.DefaultTab switch
            {
                DefaultTabMode.Music => NotchTab.Music,
                DefaultTabMode.Web => NotchTab.Web,
                DefaultTabMode.Notifications => NotchTab.Notifications,
                DefaultTabMode.Agents => NotchTab.Agents,
                DefaultTabMode.Shelf => NotchTab.Shelf,
                DefaultTabMode.Clipboard => NotchTab.Clipboard,
                DefaultTabMode.Widgets => NotchTab.Widgets,
                DefaultTabMode.Controls => NotchTab.Controls,
                DefaultTabMode.Launcher => NotchTab.Launcher,
                DefaultTabMode.Calls => NotchTab.Calls,
                DefaultTabMode.Deck => NotchTab.Deck,
                _ => _activeTab
            };
        }
        else
        {
            _lastCollapseTimestamp = Stopwatch.GetTimestamp();
            _hoveredControl = NotchControlId.None;
            SetTimer(_hwnd, TIMER_IDLE_TRIM, 20000u, 0);
        }

        UpdateProgressTimerState();
        SyncCaptureAffinity();
        SyncOpticalBackdropState(forceCapture: _isExpanded, deferCapture: _isExpanded);
        ExpandedStateChanged?.Invoke();

        EnsureAnimationTicking();
    }

    private void StartTodoCompletionAnimation(Guid reminderId)
    {
        for (int i = 0; i < _completingReminders.Count; i++)
        {
            if (_completingReminders[i].Item.Id == reminderId)
            {
                return;
            }
        }

        ReminderItem? target = _notificationsState.DueReminderBanner is { Id: var bId } banner && bId == reminderId
            ? banner
            : _notificationsState.Reminders.FirstOrDefault(r => r.Id == reminderId && !r.IsDone);
        if (target is null)
        {
            return;
        }

        _completingReminders.Add((target, Stopwatch.GetTimestamp()));
        BumpTransientAnimation(TodoDoneAnimSeconds + 0.08);
        EnsureAnimationTicking();
    }

    private int GetNotificationsVisibleCount() =>
        (GetTargetExpandedHeight() - 64f) < 140f ? 2 : 3;

    private void BumpTransientAnimation(double seconds)
    {
        long target = Stopwatch.GetTimestamp() + (long)(seconds * Stopwatch.Frequency);
        if (target > _transientAnimUntilTicks)
        {
            _transientAnimUntilTicks = target;
        }
    }

    private bool ShouldRunProgressTimer(out uint intervalMs)
    {
        if (_disposed || _windowHidden || _sessionLocked)
        {
            intervalMs = 0u;
            return false;
        }

        uint vizMs = _config.MotionMode switch
        {
            MotionMode.BatterySaver => 100u,
            MotionMode.Balanced => 50u,
            _ => 33u
        };

        if (IsGameStripActive)
        {
            intervalMs = _launcherState.IsRecording ? 1000u : 0u;
            return _launcherState.IsRecording;
        }

        if (!_disposed && _isExpanded && _activeTab == NotchTab.Music && _showLyrics &&
            _config.EnableSyncedLyrics && _mediaState.HasSession && _mediaState.IsPlaying)
        {
            intervalMs = 16u;
            return true;
        }

        if (!_disposed && !EffectiveHiddenUntilHover && NotchThemes.HasAmbience(_config.ThemePreset))
        {
            intervalMs = vizMs;
            return true;
        }

        if (!_disposed && Stopwatch.GetTimestamp() < _transientAnimUntilTicks)
        {
            intervalMs = vizMs;
            return true;
        }

        if (!_disposed && _callsState.MicInUse && !EffectiveHiddenUntilHover)
        {
            intervalMs = 1000u;
            return true;
        }

        if (_copiedOtpCode is not null && DateTime.UtcNow.Ticks >= _copiedOtpExpiresUtcTicks)
        {
            _copiedOtpCode = null;
        }
        if (_copiedClipTitle is not null && DateTime.UtcNow.Ticks >= _copiedClipExpiresUtcTicks)
        {
            _copiedClipTitle = null;
        }

        if (_isExpanded && _activeTab == NotchTab.Agents && _agentsState.WorkingCount > 0)
        {
            intervalMs = vizMs;
            return true;
        }

        intervalMs = 250;
        if (_disposed || !_mediaState.HasSession || !_mediaState.IsPlaying)
        {
            return false;
        }

        if (_isExpanded)
        {
            bool needsSmooth = _activeTab == NotchTab.Music &&
                               (_showLyrics ||
                                _config.AmbientAlbumArtBackground ||
                                _config.ProgressBarStyle is ProgressBarStyle.Wave or ProgressBarStyle.Pixels or ProgressBarStyle.Comet);
            intervalMs = needsSmooth ? vizMs : 250u;
            return true;
        }

        if (!EffectiveHiddenUntilHover && _config.VisualizerStyle != VisualizerStyle.Off)
        {
            intervalMs = vizMs;
            return true;
        }

        return false;
    }

    private void UpdateProgressTimerState()
    {
        if (ShouldRunProgressTimer(out uint desiredInterval))
        {
            if (!_progressTimerRunning || _progressTimerIntervalMs != desiredInterval)
            {
                _progressTimerRunning = true;
                _progressTimerIntervalMs = desiredInterval;
                SetTimer(_hwnd, TIMER_PROGRESS, desiredInterval, 0);
            }
        }
        else if (_progressTimerRunning)
        {
            _progressTimerRunning = false;
            _progressTimerIntervalMs = 0;
            KillTimer(_hwnd, TIMER_PROGRESS);
        }
    }

    private void OnCompositionRendering(object? sender, EventArgs e)
    {
        if (_disposed || !_isAnimating)
        {
            CompositionTarget.Rendering -= OnCompositionRendering;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        float dt = (float)((now - _lastTickTimestamp) / (double)Stopwatch.Frequency);
        if (_config.MotionMode == MotionMode.BatterySaver && (now - _lastRenderTimestamp) / (double)Stopwatch.Frequency < (1.0 / 32.0))
        {
            return;
        }
        // Tolerate ~16.67ms VSync jitter so 60Hz panels never beat down to 30fps.
        if (_config.MotionMode == MotionMode.Balanced && (now - _lastRenderTimestamp) / (double)Stopwatch.Frequency < (1.0 / 64.0))
        {
            return;
        }

        _lastTickTimestamp = now;
        _lastRenderTimestamp = now;
        dt = Math.Clamp(dt, 1f / 240f, 1f / 30f);

        float targetW = _isExpanded ? GetTargetExpandedWidth() : GetTargetCollapsedWidth();
        float targetH = _isExpanded ? GetTargetExpandedHeight() : GetTargetCollapsedHeight();
        float targetR = _isExpanded ? _config.EffectiveExpandedRadius : GetTargetCollapsedRadius();
        float targetTop = TargetTopMargin;
        float targetFillet = TargetFilletRadius;
        float targetExpandProgress = _isExpanded ? 1f : 0f;

        // Damped harmonic spring physics:
        // - Expanding / HUD pop-ups: lively iOS Dynamic Island settle (slight ~2.5% bounce)
        // - Collapsing: crisp critically damped tuck-away with zero wobble
        float smoothing = Math.Clamp(_config.Smoothing, 0.05f, 0.9f);
        float stiffness = 152f + smoothing * 125f;
        bool opening = _isExpanded || IsHudPopupActive || IsAlertBannerActive || IsGameBarAlertActive;
        bool morphingOutFromHandle = !IsTopEdgeHandleActive && _currentH < (_config.EffectiveCollapsedHeight - 1f);
        float geomDampingRatio = opening ? 0.86f : (morphingOutFromHandle ? 0.90f : 0.94f);
        float geomDamping = 2f * geomDampingRatio * MathF.Sqrt(stiffness);
        float progressDamping = 2f * 1.00f * MathF.Sqrt(stiffness * 1.15f);

        // Sub-step integration (<= 8ms per step) for unconditional stability across 30–240Hz
        const float maxSubStep = 0.008f;
        float remaining = dt;
        while (remaining > 0f)
        {
            float step = MathF.Min(remaining, maxSubStep);
            remaining -= step;

            StepSpring(ref _currentW, ref _velW, targetW, stiffness, geomDamping, step);
            StepSpring(ref _currentH, ref _velH, targetH, stiffness, geomDamping, step);
            StepSpring(ref _currentR, ref _velR, targetR, stiffness, geomDamping, step);
            StepSpring(ref _currentTopMargin, ref _velTopMargin, targetTop, stiffness, progressDamping, step);
            StepSpring(ref _currentFilletRadius, ref _velFilletRadius, targetFillet, stiffness, progressDamping, step);
            StepSpring(ref _currentExpandProgress, ref _velExpandProgress, targetExpandProgress, stiffness * 1.15f, progressDamping, step);
        }

        // Clamp geometry inside swapchain bounds while leaving full clearance for concave top ears
        float filletClearance = EffectiveMode == IslandMode.Notch ? (_currentFilletRadius * 2f + 8f) : 8f;
        float maxW = MathF.Max(16f, _config.MaxLogicalWidth - filletClearance);
        float maxH = MathF.Max(5f, _config.MaxLogicalHeight - MathF.Max(0f, _currentTopMargin) - 8f);
        _currentW = Math.Clamp(_currentW, 12f, maxW);
        _currentH = Math.Clamp(_currentH, 4f, maxH);
        _currentR = Math.Clamp(_currentR, 0f, MathF.Min(_currentW, _currentH) * 0.5f);
        _currentTopMargin = MathF.Max(0f, _currentTopMargin);
        _currentFilletRadius = MathF.Max(0f, _currentFilletRadius);

        if (_tabTransitionActive && (now - _tabTransitionStartTicks) / (double)Stopwatch.Frequency >= TabTransitionSeconds)
        {
            _tabTransitionActive = false;
        }

        for (int i = _completingReminders.Count - 1; i >= 0; i--)
        {
            if ((now - _completingReminders[i].StartTicks) / (double)Stopwatch.Frequency >= TodoDoneAnimSeconds)
            {
                _completingReminders.RemoveAt(i);
            }
        }

        bool settled =
            IsSpringSettled(_currentW, _velW, targetW, 0.25f, 0.5f) &&
            IsSpringSettled(_currentH, _velH, targetH, 0.25f, 0.5f) &&
            IsSpringSettled(_currentR, _velR, targetR, 0.25f, 0.5f) &&
            IsSpringSettled(_currentTopMargin, _velTopMargin, targetTop, 0.25f, 0.5f) &&
            IsSpringSettled(_currentFilletRadius, _velFilletRadius, targetFillet, 0.25f, 0.5f) &&
            IsSpringSettled(_currentExpandProgress, _velExpandProgress, targetExpandProgress, 0.004f, 0.02f);

        if (settled)
        {
            _currentW = targetW;
            _currentH = targetH;
            _currentR = targetR;
            _currentTopMargin = targetTop;
            _currentFilletRadius = targetFillet;
            _currentExpandProgress = targetExpandProgress;
            ResetSpringVelocities();
            if (!_tabTransitionActive && _completingReminders.Count == 0)
            {
                _isAnimating = false;
                SetAnimationGcLatency(false);
                CompositionTarget.Rendering -= OnCompositionRendering;
            }
        }

        // Never block spring animation frames with synchronous DXGI desktop capture;
        // TIMER_OPTICAL_BACKDROP refreshes the lens texture cleanly off the animation hot path.
        RenderCurrentFrame();
    }

    private void RenderCurrentFrame()
    {
        if (_windowHidden)
        {
            return;
        }

        float clampedProgress = Math.Clamp(_currentExpandProgress, 0f, 1f);
        float handleProgress = GetTopEdgeHandleProgress(clampedProgress);

        float phase = (float)((Stopwatch.GetTimestamp() - _startTimestamp) / (double)Stopwatch.Frequency);
        float tabProgress = _tabTransitionActive
            ? Math.Clamp((float)((Stopwatch.GetTimestamp() - _tabTransitionStartTicks) / (double)Stopwatch.Frequency / TabTransitionSeconds), 0f, 1f)
            : 1f;

        var frame = new NotchRenderFrame(
            EffectiveMode,
            _config.ThemePreset,
            _activeTab,
            _config.RestingFace,
            _config.Use24HourClock,
            EffectiveHiddenUntilHover,
            handleProgress,
            _config.ShowSongTitleInClosedPill,
            _config.VisualizerStyle,
            _config.ProgressBarStyle,
            _config.AmbientAlbumArtBackground,
            _config.EnableSyncedLyrics,
            _showLyrics,
            _config.FontFamily,
            _config.GlassBlurRadius,
            _config.UsesBackdropBlur,
            IsGameStripActive,
            _config.GameStripBackground,
            _config.GameStripShowFps,
            _config.GameStripShowGpu,
            _config.GameStripShowUsageBars,
            _config.GameStripShowNetwork,
            _config.GameStripShowClock,
            _currentFilletRadius,
            _currentW,
            _currentH,
            _currentR,
            _currentTopMargin,
            _dpiScale,
            clampedProgress,
            Math.Clamp(MathF.Min(
                GetTargetExpandedWidth() / 420f,
                GetTargetExpandedHeight() / 176f), 0.85f, 1.35f),
            phase,
            _config.BackgroundColor,
            _config.BorderColor,
            _config.AccentColor,
            _config.TextColor,
            _mediaState,
            _systemStatus,
            _lyrics,
            _controlsState,
            _notificationsState,
            _hudPopupState,
            _monitorLabel,
            _config.Placement,
            _hoveredControl,
            _pressedControl,
            _scrubPreviewRatio,
            _notificationScrollOffset,
            _hoveredDynamicHit?.NotificationId ?? 0,
            _hoveredDynamicHit?.ReminderId ?? default,
            DateTime.UtcNow.Ticks < _copiedOtpExpiresUtcTicks ? _copiedOtpCode : null,
            _unreadBadgeCleared,
            _clipboardState,
            _shelfState,
            GetLiveCallsState(),
            _agentsState,
            _launcherState,
            _focusTimerState,
            _config.WebBookmarks,
            _config.EnableWebModule,
            _config.EnableAgentsModule,
            _config.EnableShelfModule,
            _config.EnableClipboardModule,
            _config.EnableWidgetsModule,
            _config.EnableControlsModule,
            _config.EnableLauncherModule,
            _config.EnableCallsModule,
            _config.EnableDeckModule,
            _config.EnablePrivacySensorDot,
            _config.WorldClockCity,
            _config.WorldClockOffsetHours,
            _hoveredDynamicHit?.ItemId ?? default,
            DateTime.UtcNow.Ticks < _copiedClipExpiresUtcTicks ? _copiedClipTitle : null,
            _hoveredDynamicHit?.Index ?? -1,
            _webIcons,
            _pcDeckState,
            _config.WidgetSlots,
            _config.WorldClockTimeZoneId,
            _agentStatusFilter,
            _agentScrollOffset,
            DateTime.UtcNow.Ticks < _copiedAgentHookExpiresUtcTicks,
            _openWebHosts,
            LyricsFontFamily: _config.LyricsFontFamily,
            PreviousTab: _previousTab,
            TabTransitionProgress: tabProgress,
            IsCollapsing: !_isExpanded,
            IsHoveringRecordStop: _isHoveringCollapsedStopRecord,
            RecordPulsePhase: (Environment.TickCount64 % 1200L) / 1200f,
            CompletingReminders: BuildCompletingRemindersSnapshot());

        _hitLayout = _renderer.Render(frame);
        UpdateInputRegion(clampedProgress, handleProgress);
    }

    private float GetTopEdgeHandleProgress(float expandProgress)
    {
        if (IsAlertBannerActive || IsHudPopupActive)
        {
            return 0f;
        }

        if (_config.HiddenUntilHover)
        {
            return _isExpanded
                ? 1f - SmoothStep(Math.Clamp(expandProgress / 0.55f, 0f, 1f))
                : 1f;
        }

        if (_isExpanded)
        {
            return IsTopEdgeHandleActive
                ? 1f - SmoothStep(Math.Clamp(expandProgress / 0.55f, 0f, 1f))
                : 0f;
        }

        float normalWidth = _config.EffectiveCollapsedWidth;
        float normalHeight = _config.EffectiveCollapsedHeight;
        bool morphingFromHandle = IsTopEdgeHandleActive ||
                                  _currentW < normalWidth - 0.5f ||
                                  _currentH < normalHeight - 0.5f;
        if (!morphingFromHandle)
        {
            return 0f;
        }

        float handleWidth = MathF.Min(TopEdgeHandleWidth, normalWidth);
        float widthProgress = (normalWidth - _currentW) / MathF.Max(1f, normalWidth - handleWidth);
        float heightProgress = (normalHeight - _currentH) / MathF.Max(1f, normalHeight - TopEdgeHandleHeight);
        return Math.Clamp(MathF.Max(widthProgress, heightProgress), 0f, 1f);
    }

    private static float SmoothStep(float value) => value * value * (3f - 2f * value);

    private void UpdateInputRegion(float expandProgress = 0f, float handleProgress = 0f)
    {
        if (_hwnd == 0 || _dpiScale <= 0f)
        {
            return;
        }

        bool hiddenPeek = EffectiveHiddenUntilHover && handleProgress >= 0.98f && expandProgress < 0.04f && !_isExpanded;
        int left;
        int top;
        int right;
        int bottom;
        int radiusPx;
        int filletPx;
        bool isNotch = EffectiveMode == IslandMode.Notch;
        bool bridgeTopEdge = false;

        if (hiddenPeek)
        {
            float handleW = MathF.Min(MathF.Max(_currentW, 108f), 112f);
            float handleH = 10f; // generous 10px top-edge hover trigger strip covering flush Notch & floating Island pill
            float l = (_config.MaxLogicalWidth - handleW) / 2f;
            float t = _currentTopMargin;
            left = (int)MathF.Floor(l * _dpiScale);
            top = (int)MathF.Floor(t * _dpiScale);
            right = (int)MathF.Ceiling((l + handleW) * _dpiScale);
            bottom = (int)MathF.Ceiling((t + handleH) * _dpiScale);
            radiusPx = (int)MathF.Round(4f * _dpiScale);
            filletPx = 0;
        }
        else if (_isAnimating)
        {
            // Single cached union of start + target silhouettes: avoids a DWM region rebuild on every spring frame.
            GetAnimationEnvelope(out left, out top, out right, out bottom);
            bridgeTopEdge = !isNotch && (_isExpanded || EffectiveHiddenUntilHover);
            if (bridgeTopEdge)
            {
                top = 0;
            }
            radiusPx = 0;
            filletPx = 0;
        }
        else
        {
            // Expand the GDI window region by 2px so GDI's 1-bit aliased edge never clips Skia's anti-aliased border/corners.
            const int aaPad = 2;
            float pillLeft = (_config.MaxLogicalWidth - _currentW) / 2f;
            float pillTop = _currentTopMargin;
            // In Island mode, bridge the top-edge gap (y = 0..pillTop) while expanded or transitioning
            // from a top-edge handle so a cursor at y = 0..10px never falls out of the window region
            // and triggers a WM_MOUSELEAVE -> collapse -> re-hover oscillation loop.
            bridgeTopEdge = !isNotch && (_isExpanded || EffectiveHiddenUntilHover);
            left = (int)MathF.Floor(pillLeft * _dpiScale) - aaPad;
            top = bridgeTopEdge
                ? 0
                : Math.Max(0, (int)MathF.Floor(pillTop * _dpiScale) - (isNotch ? 0 : aaPad));
            right = (int)MathF.Ceiling((pillLeft + _currentW) * _dpiScale) + aaPad;
            bottom = (int)MathF.Ceiling((pillTop + _currentH) * _dpiScale) + aaPad;
            float radius = Math.Clamp(_currentR, 0f, MathF.Min(_currentW, _currentH) / 2f);
            radiusPx = (int)MathF.Ceiling(radius * _dpiScale) + aaPad;
            float activeFillet = isNotch ? MathF.Min(_currentFilletRadius, MathF.Max(0f, (_currentH - 6f) * 0.35f)) : 0f;
            filletPx = activeFillet > 0.5f ? (int)MathF.Ceiling(activeFillet * 1.20f * _dpiScale) + aaPad : 0;
        }

        bool recording = _launcherState.IsRecording;
        SKRect stopRect = recording ? _renderer.CollapsedStopRecordRect : SKRect.Empty;
        int stopLeft = (int)MathF.Floor(stopRect.Left * _dpiScale);
        int stopTop = (int)MathF.Floor(stopRect.Top * _dpiScale);
        int stopRight = (int)MathF.Ceiling(stopRect.Right * _dpiScale);
        int stopBottom = (int)MathF.Ceiling(stopRect.Bottom * _dpiScale);

        if (_disposed || _hwnd == 0 || right <= left || bottom <= top)
        {
            return;
        }

        var key = (Left: left, Top: top, Right: right, Bottom: bottom, Radius: radiusPx, Fillet: filletPx, IsNotch: isNotch, HiddenPeek: hiddenPeek, BridgeTop: bridgeTopEdge,
            Recording: recording, StopLeft: stopLeft, StopTop: stopTop, StopRight: stopRight, StopBottom: stopBottom);
        if (_inputRegionKey == key)
        {
            return;
        }

        nint region = radiusPx > 0
            ? CreateRoundRectRgn(left, top, right, bottom, radiusPx * 2, radiusPx * 2)
            : CreateRectRgn(left, top, right, bottom);
        if (region == 0)
        {
            return;
        }

        if (key.HiddenPeek && key.StopRight > key.StopLeft && key.StopBottom > key.StopTop)
        {
            nint stopRegion = CreateRectRgn(key.StopLeft, key.StopTop, key.StopRight, key.StopBottom);
            if (stopRegion != 0)
            {
                CombineRgn(region, region, stopRegion, 2); // RGN_OR: top-edge recording capsule stays clickable
                DeleteObject(stopRegion);
            }
        }

        if ((key.IsNotch || key.BridgeTop) && !hiddenPeek && radiusPx > 0)
        {
            int bridgeBottom = key.IsNotch
                ? top + radiusPx
                : Math.Max(top + radiusPx, (int)MathF.Ceiling(_currentTopMargin * _dpiScale) + 2);
            nint topRect = CreateRectRgn(left, top, right, Math.Min(bottom, bridgeBottom));
            if (topRect != 0)
            {
                CombineRgn(region, region, topRect, 2); // RGN_OR: square top corners / bridge Island top-edge gap cleanly
                DeleteObject(topRect);
            }
        }

        if (key.IsNotch && !hiddenPeek && filletPx > 1)
        {
            int earLeft = Math.Max(0, left - filletPx);
            int earRight = Math.Min(_winW, right + filletPx);
            nint earsRect = CreateRectRgn(earLeft, top, earRight, Math.Min(_winH, top + filletPx));
            if (earsRect != 0)
            {
                nint leftCut = CreateEllipticRgn(left - 2 * filletPx, top, left, top + 2 * filletPx);
                if (leftCut != 0)
                {
                    CombineRgn(earsRect, earsRect, leftCut, 4); // RGN_DIFF: click-through outside left concave ear
                    DeleteObject(leftCut);
                }

                nint rightCut = CreateEllipticRgn(right, top, right + 2 * filletPx, top + 2 * filletPx);
                if (rightCut != 0)
                {
                    CombineRgn(earsRect, earsRect, rightCut, 4); // RGN_DIFF: click-through outside right concave ear
                    DeleteObject(rightCut);
                }

                CombineRgn(region, region, earsRect, 2);
                DeleteObject(earsRect);
            }
        }

        if (SetWindowRgn(_hwnd, region, false) != 0)
        {
            _inputRegionKey = key;
        }
        else
        {
            int err = Marshal.GetLastWin32Error();
            DeleteObject(region);
            if (err != 0)
            {
                AppLog.Write("SetWindowRgn failed", err);
            }
        }
    }

    private bool IsPointOnCollapsedStopRecord(float logicalX, float logicalY)
    {
        if (_isExpanded)
        {
            return false;
        }

        SKRect stop = _renderer.CollapsedStopRecordRect;
        return !stop.IsEmpty && stop.Contains(logicalX, logicalY);
    }

    private bool IsPointInCollapsedHoverTarget(float logicalX, float logicalY)
    {
        if (EffectiveHiddenUntilHover)
        {
            float handleW = MathF.Min(MathF.Max(_currentW, 108f), 112f);
            const float handleH = 12f;
            float hl = (_config.MaxLogicalWidth - handleW) / 2f;
            float ht = TargetTopMargin;
            return logicalX >= hl - 2f && logicalX <= hl + handleW + 2f &&
                   logicalY >= 0f && logicalY <= ht + handleH;
        }

        float targetW = GetTargetCollapsedWidth();
        float targetH = GetTargetCollapsedHeight();
        float pillLeft = (_config.MaxLogicalWidth - targetW) / 2f;
        float pillTop = TargetTopMargin;
        float hitTop = EffectiveMode == IslandMode.Notch ? pillTop : 0f;
        return logicalX >= pillLeft - 2f && logicalX <= pillLeft + targetW + 2f &&
               logicalY >= hitTop && logicalY <= pillTop + targetH + 2f;
    }

    private bool IsCursorInCollapsedHoverTarget()
    {
        if (_hwnd == 0 || _dpiScale <= 0f)
        {
            return false;
        }

        var pt = new POINT();
        if (!GetCursorPos(ref pt) || !ScreenToClient(_hwnd, ref pt))
        {
            return false;
        }

        return IsPointInCollapsedHoverTarget(pt.X / _dpiScale, pt.Y / _dpiScale);
    }

    private void GetAnimationEnvelope(out int left, out int top, out int right, out int bottom)
    {
        float targetW = _isExpanded ? GetTargetExpandedWidth() : GetTargetCollapsedWidth();
        float targetH = _isExpanded ? GetTargetExpandedHeight() : GetTargetCollapsedHeight();
        float targetTop = TargetTopMargin;
        bool targetChanged = !_animEnvelopeValid ||
                             MathF.Abs(targetW - _animTargetW) > 0.5f ||
                             MathF.Abs(targetH - _animTargetH) > 0.5f ||
                             MathF.Abs(targetTop - _animTargetTop) > 0.5f;
        if (targetChanged)
        {
            const float padX = 24f;
            const float padY = 16f;
            float maxW = _config.MaxLogicalWidth;
            float maxH = _config.MaxLogicalHeight;
            float curL = (maxW - _currentW) * 0.5f;
            float tgtL = (maxW - targetW) * 0.5f;
            _animEnvL = MathF.Max(0f, MathF.Min(curL, tgtL) - padX);
            _animEnvR = MathF.Min(maxW, MathF.Max(curL + _currentW, tgtL + targetW) + padX);
            _animEnvT = MathF.Max(0f, MathF.Min(_currentTopMargin, targetTop) - padY);
            _animEnvB = MathF.Min(maxH, MathF.Max(_currentTopMargin + _currentH, targetTop + targetH) + padY);
            _animTargetW = targetW;
            _animTargetH = targetH;
            _animTargetTop = targetTop;
            _animEnvelopeValid = true;
        }

        left = (int)MathF.Floor(_animEnvL * _dpiScale);
        top = (int)MathF.Floor(_animEnvT * _dpiScale);
        right = (int)MathF.Ceiling(_animEnvR * _dpiScale);
        bottom = (int)MathF.Ceiling(_animEnvB * _dpiScale);
    }

    private static void StepSpring(ref float value, ref float velocity, float target, float stiffness, float damping, float dt)
    {
        float displacement = value - target;
        float accel = (-stiffness * displacement) - (damping * velocity);
        velocity += accel * dt;
        value += velocity * dt;
    }

    private static bool IsSpringSettled(float value, float velocity, float target, float posEps, float velEps) =>
        MathF.Abs(target - value) < posEps && MathF.Abs(velocity) < velEps;

    private void ResetSpringVelocities()
    {
        _velW = 0f;
        _velH = 0f;
        _velR = 0f;
        _velExpandProgress = 0f;
        _velTopMargin = 0f;
        _velFilletRadius = 0f;
    }

    private bool IsScreenshotClickThroughActive() =>
        FullscreenMonitorService.IsScreenshotOverlayForeground() ||
        (_tempScreenshotVisible && Stopwatch.GetTimestamp() < _tempScreenshotClickThroughGraceTicks);

    public void ActivateTemporaryScreenshotVisibility(int holdMs = 1800)
    {
        if (_disposed || _hwnd == 0 || _windowHidden || _config.CaptureVisibility != CaptureVisibilityMode.Auto)
        {
            return;
        }

        long now = Stopwatch.GetTimestamp();
        _tempScreenshotUntilTicks = now + (long)(holdMs * Stopwatch.Frequency / 1000.0);
        _tempScreenshotClickThroughGraceTicks = now + (long)(750.0 * Stopwatch.Frequency / 1000.0);
        KillTimer(_hwnd, TIMER_COLLAPSE);
        CancelPendingOpen();

        if (!_tempScreenshotVisible)
        {
            _tempScreenshotVisible = true;
            SyncCaptureAffinity();
            SyncOpticalBackdropState(forceCapture: false);
            RenderCurrentFrame();
            TemporaryCaptureVisibilityChanged?.Invoke(true);
        }
        SetTimer(_hwnd, TIMER_SCREENSHOT_RESTORE, 85u, 0);
    }

    private void TickTemporaryScreenshotVisibility()
    {
        if (_disposed || !_tempScreenshotVisible)
        {
            KillTimer(_hwnd, TIMER_SCREENSHOT_RESTORE);
        KillTimer(_hwnd, TIMER_IDLE_TRIM);
            return;
        }

        if (FullscreenMonitorService.IsScreenshotOverlayForeground())
        {
            _tempScreenshotUntilTicks = Stopwatch.GetTimestamp() + (long)(380.0 * Stopwatch.Frequency / 1000.0);
            return;
        }

        if (Stopwatch.GetTimestamp() < _tempScreenshotUntilTicks)
        {
            return;
        }

        KillTimer(_hwnd, TIMER_SCREENSHOT_RESTORE);
        _tempScreenshotVisible = false;
        SyncCaptureAffinity();
        SyncOpticalBackdropState(forceCapture: true, deferCapture: true);
        RenderCurrentFrame();
        TemporaryCaptureVisibilityChanged?.Invoke(false);

        if (!_trackingMouse && !_pinnedExpanded && _isExpanded)
        {
            SetTimer(_hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
        }
    }

    private void SyncGameStripClickThrough()
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        bool wantClickThrough = IsGameStripActive;
        if (wantClickThrough == _clickThroughExActive)
        {
            return;
        }

        nint style = GetWindowLongPtr(_hwnd, GWL_EXSTYLE);
        long raw = style.ToInt64();
        long updated = wantClickThrough ? (raw | WS_EX_TRANSPARENT) : (raw & ~WS_EX_TRANSPARENT);
        if (updated != raw)
        {
            SetWindowLongPtr(_hwnd, GWL_EXSTYLE, new nint(updated));
        }
        _clickThroughExActive = wantClickThrough;
    }

    private bool WantsOpticalRefraction() =>
        !_disposed &&
        !_windowHidden &&
        !_sessionLocked &&
        !_tempScreenshotVisible &&
        !IsGameStripActive &&
        Stopwatch.GetTimestamp() >= _opticalFallbackUntilTicks &&
        _config.CaptureVisibility != CaptureVisibilityMode.AlwaysVisibleInCaptures &&
        _config.UsesBackdropBlur &&
        _config.ThemePreset != NotchThemePreset.Acrylic &&
        !(EffectiveHiddenUntilHover && !_isExpanded);

    private void SyncCaptureAffinity()
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        SyncGameStripClickThrough();

        // Auto enables true DXGI optical Liquid Glass (requiring WDA_EXCLUDEFROMCAPTURE to avoid self-capture
        // feedback) unless temporarily flipped visible for an active desktop screenshot. While collapsed as a
        // fullscreen TopEdgeHandle in Auto mode, keep the slim 92x5 bar excluded during screenshots so it never
        // marks fullscreen captures or blocks selection.
        bool autoHideTopHandleInSs = IsTopEdgeHandleActive && !_isExpanded && _config.CaptureVisibility == CaptureVisibilityMode.Auto;
        bool excludeCapture = ((_config.ExcludeFromCaptures || WantsOpticalRefraction()) && !_tempScreenshotVisible) ||
                              (autoHideTopHandleInSs && (_tempScreenshotVisible || FullscreenMonitorService.IsScreenshotOverlayForeground()));
        excludeCapture = excludeCapture && !_windowHidden;
        uint targetAffinity = excludeCapture ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
        if (!_affinityInitialized || excludeCapture != _captureExcluded)
        {
            if (SetWindowDisplayAffinity(_hwnd, targetAffinity))
            {
                _captureExcluded = excludeCapture;
                _affinityInitialized = true;
            }
            else
            {
                AppLog.Write("SetWindowDisplayAffinity failed", Marshal.GetLastWin32Error());
            }
        }
    }

    private void SyncOpticalBackdropState(bool forceCapture, bool deferCapture = false)
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        bool wantsOptical = WantsOpticalRefraction() && _captureExcluded;
        if (!wantsOptical)
        {
            _opticalDeferredCapturePending = false;
            if (_opticalTimerRunning)
            {
                _opticalTimerRunning = false;
                _opticalTimerIntervalMs = 0;
                KillTimer(_hwnd, TIMER_OPTICAL_BACKDROP);
            }
            _renderer.ClearOpticalBackdrop();
            return;
        }

        if (forceCapture)
        {
            if (deferCapture)
            {
                _opticalDeferredCapturePending = true;
                _opticalTimerRunning = true;
                _opticalTimerIntervalMs = 24u;
                SetTimer(_hwnd, TIMER_OPTICAL_BACKDROP, 24u, 0);
                return;
            }

            _opticalDeferredCapturePending = false;
            _renderer.RefreshOpticalBackdrop(_winX, _winY, _winW, _winH, forceCapture: true);
        }

        uint desiredMs = _isExpanded
            ? (_config.MotionMode == MotionMode.BatterySaver ? 120u : 66u)
            : 500u;
        if (!_opticalTimerRunning || _opticalTimerIntervalMs != desiredMs)
        {
            _opticalTimerRunning = true;
            _opticalTimerIntervalMs = desiredMs;
            SetTimer(_hwnd, TIMER_OPTICAL_BACKDROP, desiredMs, 0);
        }
    }

    private IReadOnlyList<CompletingReminder>? BuildCompletingRemindersSnapshot()
    {
        if (_completingReminders.Count == 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        var list = new List<CompletingReminder>(_completingReminders.Count);
        for (int i = 0; i < _completingReminders.Count; i++)
        {
            var (item, startTicks) = _completingReminders[i];
            float p = Math.Clamp((float)((now - startTicks) / (double)Stopwatch.Frequency / TodoDoneAnimSeconds), 0f, 1f);
            if (p < 1f)
            {
                list.Add(new CompletingReminder(item, p));
            }
        }
        return list.Count > 0 ? list : null;
    }

    private void ApplyDpiChange(nuint wParam, nint lParam)
    {
        uint newDpi = (uint)((wParam.ToUInt64() >> 16) & 0xFFFF);
        _dpiScale = newDpi > 0 ? newDpi / 96f : GetWindowDpiScale(_hwnd);
        if (_inMonitorMove)
        {
            return;
        }

        MonitorService.InvalidateCache();
        DisplayMonitorInfo mon = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        _cachedMonitorW = Math.Max(340, mon.Width);
        _cachedMonitorH = Math.Max(200, mon.Height);

        var (winX, winY, winW, winH, monLabel) = ComputeWindowBounds(_config, _dpiScale);
        _monitorLabel = monLabel;
        _winX = winX;
        _winY = winY;
        _winW = winW;
        _winH = winH;
        SetWindowPos(
            _hwnd,
            0,
            winX,
            winY,
            winW,
            winH,
            SWP_NOZORDER | SWP_NOACTIVATE);
        _renderer.Resize(winW, winH);
        _renderer.ClearOpticalBackdrop();
        _inputRegionKey = null;
        if (WantsOpticalRefraction() && _captureExcluded)
        {
            _renderer.RefreshOpticalBackdrop(_winX, _winY, _winW, _winH, forceCapture: true);
        }
        UpdateInputRegion(_isExpanded ? 1f : 0f, EffectiveHiddenUntilHover ? 1f : 0f);
        RenderCurrentFrame();
    }

    private static float GetSystemDpiScale()
    {
        uint dpi = GetDpiForSystem();
        return dpi > 0 ? dpi / 96f : 1f;
    }

    private static float GetWindowDpiScale(nint hwnd)
    {
        uint dpi = GetDpiForWindow(hwnd);
        return dpi > 0 ? dpi / 96f : 1f;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _isAnimating = false;
        _progressTimerRunning = false;
        CompositionTarget.Rendering -= OnCompositionRendering;
        CancelPendingOpen();
        _opticalTimerRunning = false;
        KillTimer(_hwnd, TIMER_COLLAPSE);
        KillTimer(_hwnd, TIMER_PROGRESS);
        KillTimer(_hwnd, TIMER_OPTICAL_BACKDROP);
        KillTimer(_hwnd, TIMER_SCREENSHOT_RESTORE);
        KillTimer(_hwnd, TIMER_REC_PULSE);
        WTSUnRegisterSessionNotification(_hwnd);
        _renderer.Dispose();
        DestroyWindow(_hwnd);
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public nint hIconSm;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [StructLayout(LayoutKind.Sequential)]
    private struct CHANGEFILTERSTRUCT { public uint cbSize, ExtStatus; }

    private void TrimIdleMemory()
    {
        try
        {
            _renderer.TrimIdleCaches(
                releaseOpticalBackdrop: !WantsOpticalRefraction(),
                releaseAlbumBackdrop: !_mediaState.HasSession);

            if (!_startupTrimDone)
            {
                // One-time boot trim: drops startup-only pages. Working-set trimming is never repeated, because
                // it forces a page-fault storm on the next expand.
                _startupTrimDone = true;
                _ = Task.Run(() =>
                {
                    try
                    {
                        GC.Collect(2, GCCollectionMode.Optimized, blocking: false, compacting: true);
                        _ = SetProcessWorkingSetSizeEx(GetCurrentProcess(), (nint)(-1), (nint)(-1), 0);
                    }
                    catch
                    {
                    }
                });
                return;
            }

            GC.Collect(2, GCCollectionMode.Optimized, blocking: false);
        }
        catch
        {
        }
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("wtsapi32.dll")] private static extern bool WTSRegisterSessionNotification(nint hWnd, uint dwFlags);
    [DllImport("wtsapi32.dll")] private static extern bool WTSUnRegisterSessionNotification(nint hWnd);
    [DllImport("kernel32.dll")] private static extern nint GetCurrentProcess();
    [DllImport("kernel32.dll", SetLastError = true)] private static extern bool SetProcessWorkingSetSizeEx(nint hProcess, nint dwMinimumWorkingSetSize, nint dwMaximumWorkingSetSize, uint flags);
    [DllImport("shell32.dll")] private static extern void DragAcceptFiles(nint hWnd, bool fAccept);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern uint DragQueryFile(nint hDrop, uint iFile, System.Text.StringBuilder? lpszFile, uint cch);
    [DllImport("shell32.dll")] private static extern void DragFinish(nint hDrop);
    [DllImport("user32.dll")] private static extern bool ChangeWindowMessageFilterEx(nint hwnd, uint message, uint action, ref CHANGEFILTERSTRUCT pChangeFilterStruct);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string? cls, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint processId);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref POINT pt);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(ref POINT pt);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint hInstance, nint lpCursorName);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint hCursor);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, nint proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateEllipticRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern int CombineRgn(nint dest, nint src1, nint src2, int mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hWnd, int nIndex);
    [DllImport("user32.dll")] private static extern nint SetWindowLongPtr(nint hWnd, int nIndex, nint dwNewLong);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint dwAffinity);
}