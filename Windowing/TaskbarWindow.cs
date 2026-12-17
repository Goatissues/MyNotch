using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Rendering;
using MyNotch.Services;
using SkiaSharp;

namespace MyNotch.Windowing;

/// <summary>
/// OpenPixel-style macOS Liquid Glass bottom taskbar rendered via UpdateLayeredWindow + SkiaSharp:
/// live desktop backdrop blur (WDA_EXCLUDEFROMCAPTURE + Skia blur & vibrancy when blur/capture
/// policy allows), macOS specular top-edge highlight, whole-dock hover lift + cursor specular wave,
/// cosine dock magnification with overflow-safe neighbor nudge, sticky PrintWindow hover preview cards
/// with inline close button, themed Liquid Glass right-click context menu, Start button, Bell notification
/// trigger, multi-monitor awareness, 1s clock sync, and Show Desktop sliver.
/// </summary>
public sealed class TaskbarWindow : IDisposable
{
    private const string WindowClassName = "MyNotchLiquidGlassTaskbar";
    private const float BaseIconSize = 38f;
    private const float BaseIconGap = 8f;
    private const float DockHeight = 58f;
    private const float DockCornerRadius = 21f;
    private const float DockBottomMargin = 10f;
    private const float TopCanvasPad = 174f; // transparent click-through headroom for live previews & context menu
    private const float SideCanvasPad = 36f;
    private const float MaxMagnification = 1.46f;
    private const float MagnificationRadius = 102f;
    private const float PreviewCardW = 224f;
    private const float PreviewCardH = 148f;

    private enum ContextMenuAction { ActivateOrMinimize, TogglePin, CloseWindow, ToggleNativeTaskbar }
    private sealed record ContextMenuEntry(string Label, ContextMenuAction Action, bool IsDestructive);

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    private readonly WndProcDelegate _wndProcDelegate;
    private readonly TaskbarAppService _service;
    private readonly DispatcherTimer _idleRefreshTimer;

    private readonly SKPaint _fillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _strokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
    private readonly SKPaint _imagePaint = new() { IsAntialias = true };
    private readonly SKPaint _textPaint = new() { IsAntialias = true };
    private readonly SKPaint _glassBlurPaint;
    private readonly SKColorFilter _vibrancyFilter;
    private SKImageFilter _dockBlurFilter;
    private int _lastBlurRadius = -1;
    private readonly SKImageFilter _iconShadowFilter;
    private readonly SKImageFilter _dockShadowLight = SKImageFilter.CreateDropShadowOnly(0f, 8f, 16f, 16f, new SKColor(0, 0, 0, 52));
    private readonly SKImageFilter _dockShadowDark = SKImageFilter.CreateDropShadowOnly(0f, 8f, 16f, 16f, new SKColor(0, 0, 0, 128));

    private string _fontFamilyName = string.Empty;
    private SKTypeface? _regularTypeface;
    private SKTypeface? _mediumTypeface;
    private SKTypeface? _semiboldTypeface;
    private SKFont _clockFont = null!;
    private SKFont _dateFont = null!;
    private SKFont _tooltipFont = null!;
    private SKFont _menuFont = null!;
    private SKFont _previewTitleFont = null!;
    private SKFont _mutedFont = null!;
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private NotchConfig _config;
    private TaskbarSnapshot _snapshot = TaskbarSnapshot.Empty;
    private QuickControlsState _controls = QuickControlsState.Empty;
    private int _notificationCount;
    private nint _hwnd;
    private bool _captureExcluded;

    public event Action<int, int>? StartPopoutRequested;
    public event Action<int, int>? ClockTrayPopoutRequested;
    public event Action? BellClickedRequested;

    // Output layered DIB
    private nint _memDc;
    private nint _dibBitmap;
    private nint _oldBitmap;
    private nint _dibBits;
    private int _bufW;
    private int _bufH;

    // Reusable desktop backdrop capture DIB (behind the dock only)
    private nint _bgDc;
    private nint _bgBitmap;
    private nint _bgOldBitmap;
    private nint _bgBits;
    private int _bgW;
    private int _bgH;
    private SKImage? _backdropImage;
    private SKImage? _softBackdropImage;
    private long _lastBackdropCaptureTick;

    private float _dpiScale = 1f;
    private int _winX;
    private int _winY;
    private int _winW;
    private int _winH;

    private bool _trackingMouse;
    private bool _mouseInside;
    private float _mouseX;
    private float _mouseY;
    private float _lastRenderedMouseX = -9999f;
    private float _lastRenderedMouseY = -9999f;
    private float _hoverStrength; // 0 -> 1 smooth spring
    private float _dockLift;      // 0 -> 3.5px whole-dock hover lift
    private bool _isAnimating;
    private long _lastTick;
    private long _lastIdleBackdropTick;
    private string _lastClockKey = string.Empty;
    private bool _fullscreenHidden;
    private bool _enabled = true;
    private bool _tempScreenshotVisible;
    private bool _disposed;

    // Hit-test regions updated every frame
    private SKRect _dockRect;
    private SKRect _startRect;
    private SKRect _bellRect;
    private SKRect _trayRect;
    private SKRect _clockRect;
    private SKRect _showDesktopRect;
    private readonly List<(SKRect Bounds, SKRect IconRect, TaskbarAppItem Item)> _appHits = new();

    // Live hover preview state (sticky while cursor moves from icon -> preview card)
    private TaskbarAppItem? _activePreviewItem;
    private SKRect _previewCardRect;
    private SKRect _previewCloseRect;
    private SKRect _previewBridgeRect;

    // Liquid Glass right-click context menu state
    private TaskbarAppItem? _contextMenuItem;
    private float _contextMenuAnchorX;
    private SKRect _contextMenuRect;
    private readonly List<(SKRect Bounds, ContextMenuEntry Entry)> _contextMenuHits = new();

    public TaskbarWindow(NotchConfig config, TaskbarAppService service)
    {
        _config = config.Clone();
        _enabled = _config.EnableGlassTaskbar;
        _service = service;
        _snapshot = service.Current;
        _wndProcDelegate = WndProc;

        float[] vibrancyMatrix =
        {
            1.16f, -0.08f, -0.08f, 0f, 0.01f,
            -0.08f, 1.16f, -0.08f, 0f, 0.01f,
            -0.08f, -0.08f, 1.16f, 0f, 0.01f,
            0f,     0f,     0f,    1f, 0f
        };
        _vibrancyFilter = SKColorFilter.CreateColorMatrix(vibrancyMatrix);
        _dockBlurFilter = SKImageFilter.CreateBlur(12f, 12f, SKShaderTileMode.Clamp);
        _iconShadowFilter = SKImageFilter.CreateDropShadowOnly(0f, 3.5f, 4.5f, 4.5f, new SKColor(0, 0, 0, 95));
        _glassBlurPaint = new SKPaint
        {
            IsAntialias = true,
            ImageFilter = _dockBlurFilter,
            ColorFilter = _vibrancyFilter
        };

        EnsureFonts(_config.FontFamily);
        EnsureBlurFilter();
        CreateLayeredHostWindow();
        SyncCaptureExclusion();
        _service.SnapshotChanged += OnSnapshotChanged;

        _idleRefreshTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _idleRefreshTimer.Tick += OnIdleTick;

        if (_enabled)
        {
            _idleRefreshTimer.Start();
            Render(forceBackdropRefresh: true);
            if (_hwnd != 0 && !_fullscreenHidden)
            {
                ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
            }
        }
    }

    public void UpdateConfig(NotchConfig config)
    {
        _config = config.Clone();
        EnsureFonts(_config.FontFamily);
        EnsureBlurFilter();
        SyncCaptureExclusion();

        if (_enabled != _config.EnableGlassTaskbar)
        {
            SetEnabled(_config.EnableGlassTaskbar);
            return;
        }

        if (_enabled && !_fullscreenHidden && !_disposed)
        {
            Render(forceBackdropRefresh: true);
        }
    }

    public void UpdateControlsState(QuickControlsState controls)
    {
        _controls = controls;
        if (_enabled && !_fullscreenHidden && !_disposed)
        {
            Render();
        }
    }

    public void UpdateNotificationCount(int count)
    {
        if (_notificationCount == count)
        {
            return;
        }
        _notificationCount = count;
        if (_enabled && !_fullscreenHidden && !_disposed)
        {
            Render();
        }
    }

    public void SetEnabled(bool enabled)
    {
        if (_disposed || _enabled == enabled)
        {
            return;
        }

        _enabled = enabled;
        if (!enabled)
        {
            _isAnimating = false;
            _mouseInside = false;
            _trackingMouse = false;
            _hoverStrength = 0f;
            _dockLift = 0f;
            _activePreviewItem = null;
            _contextMenuItem = null;
            CompositionTarget.Rendering -= OnRenderTick;
            _idleRefreshTimer.Stop();
            ReleaseBackdropBuffer();
            if (_hwnd != 0)
            {
                ShowWindow(_hwnd, SW_HIDE);
            }
            return;
        }

        SyncCaptureExclusion();
        if (!_idleRefreshTimer.IsEnabled)
        {
            _idleRefreshTimer.Start();
        }

        if (_hwnd != 0 && !_fullscreenHidden)
        {
            Render(forceBackdropRefresh: true);
            ShowWindow(_hwnd, SW_SHOWNOACTIVATE);
        }
    }

    public void SetFullscreenActive(bool isFullscreen)
    {
        if (_fullscreenHidden == isFullscreen)
        {
            return;
        }

        _fullscreenHidden = isFullscreen;
        if (_hwnd != 0)
        {
            bool shouldShow = _enabled && !isFullscreen;
            ShowWindow(_hwnd, shouldShow ? SW_SHOWNOACTIVATE : SW_HIDE);
            if (shouldShow)
            {
                Render(forceBackdropRefresh: true);
            }
        }
    }

    public void SetTemporaryCaptureVisible(bool visible)
    {
        if (_disposed || _tempScreenshotVisible == visible)
        {
            return;
        }

        _tempScreenshotVisible = visible;
        SyncCaptureExclusion();
        if (_enabled && !_fullscreenHidden)
        {
            Render(forceBackdropRefresh: !visible);
        }
    }

    private bool WantsLiveBackdropCapture =>
        _enabled &&
        !_fullscreenHidden &&
        !_tempScreenshotVisible &&
        _config.UsesBackdropBlur &&
        _config.CaptureVisibility != CaptureVisibilityMode.AlwaysVisibleInCaptures;

    private void SyncCaptureExclusion()
    {
        if (_hwnd == 0)
        {
            return;
        }

        // Note: live desktop BitBlt backdrop capture requires WDA_EXCLUDEFROMCAPTURE so the dock
        // doesn't sample itself in a feedback loop; AlwaysVisibleInCaptures disables BitBlt capture.
        bool exclude = _config.ExcludeFromCaptures || WantsLiveBackdropCapture;
        uint targetAffinity = exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
        if (exclude != _captureExcluded ||
            (GetWindowDisplayAffinity(_hwnd, out uint actualAffinity) && actualAffinity != targetAffinity))
        {
            if (SetWindowDisplayAffinity(_hwnd, targetAffinity))
            {
                _captureExcluded = exclude;
            }
        }

        if (!WantsLiveBackdropCapture || !_captureExcluded)
        {
            _backdropImage?.Dispose();
            _backdropImage = null;
            _softBackdropImage?.Dispose();
            _softBackdropImage = null;
        }
    }

    private void EnsureFonts(string requestedFamily)
    {
        string normalized = string.IsNullOrWhiteSpace(requestedFamily) ? "Segoe UI" : requestedFamily.Trim();
        if (_clockFont is not null && string.Equals(_fontFamilyName, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _fontFamilyName = normalized;
        _clockFont?.Dispose();
        _dateFont?.Dispose();
        _tooltipFont?.Dispose();
        _menuFont?.Dispose();
        _previewTitleFont?.Dispose();
        _mutedFont?.Dispose();
        _regularTypeface?.Dispose();
        _mediumTypeface?.Dispose();
        _semiboldTypeface?.Dispose();

        _regularTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _mediumTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _semiboldTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);

        _clockFont = new SKFont(_semiboldTypeface, 12.5f) { Subpixel = true };
        _dateFont = new SKFont(_regularTypeface, 10f) { Subpixel = true };
        _tooltipFont = new SKFont(_semiboldTypeface, 11.5f) { Subpixel = true };
        _menuFont = new SKFont(_mediumTypeface, 12f) { Subpixel = true };
        _previewTitleFont = new SKFont(_semiboldTypeface, 11f) { Subpixel = true };
        _mutedFont = new SKFont(_regularTypeface, 10.5f) { Subpixel = true };
    }

    private void EnsureBlurFilter()
    {
        int blurSigma = Math.Clamp(_config.ThemePreset == NotchThemePreset.Glass ? Math.Max(8, _config.GlassBlurRadius) : _config.GlassBlurRadius, 4, 24);
        if (blurSigma == _lastBlurRadius)
        {
            return;
        }

        _lastBlurRadius = blurSigma;
        _dockBlurFilter.Dispose();
        _dockBlurFilter = SKImageFilter.CreateBlur(blurSigma, blurSigma, SKShaderTileMode.Clamp);
        _glassBlurPaint.ImageFilter = _dockBlurFilter;
        if (_backdropImage is not null)
        {
            _softBackdropImage?.Dispose();
            _softBackdropImage = LiquidGlassSurface.BuildBlurredBackdrop(_backdropImage, blurSigma);
        }
    }

    private void OnSnapshotChanged(TaskbarSnapshot snapshot)
    {
        _snapshot = snapshot;
        if (_activePreviewItem is not null)
        {
            _activePreviewItem = snapshot.Items.FirstOrDefault(i => i.Key == _activePreviewItem.Key);
        }
        if (_contextMenuItem is not null)
        {
            _contextMenuItem = snapshot.Items.FirstOrDefault(i => i.Key == _contextMenuItem.Key);
        }

        if (_enabled && !_fullscreenHidden && !_disposed)
        {
            Render(forceBackdropRefresh: true);
        }
    }

    private void OnIdleTick(object? sender, EventArgs e)
    {
        if (!_enabled || _isAnimating || _fullscreenHidden || _disposed)
        {
            return;
        }

        long nowTicks = Stopwatch.GetTimestamp();
        DateTime now = DateTime.Now;
        string clockKey = _config.Use24HourClock
            ? now.ToString("yyyyMMddHHmm")
            : now.ToString("yyyyMMddhhmmtt");
        bool minuteChanged = !string.Equals(clockKey, _lastClockKey, StringComparison.Ordinal);
        bool backdropDue = WantsLiveBackdropCapture && (nowTicks - _lastIdleBackdropTick) >= Stopwatch.Frequency * 2;

        if (minuteChanged || backdropDue)
        {
            _lastIdleBackdropTick = nowTicks;
            Render(forceBackdropRefresh: backdropDue);
        }
    }

    private void CreateLayeredHostWindow()
    {
        nint hInst = GetModuleHandle(null);
        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = hInst,
            lpszClassName = WindowClassName,
            hCursor = LoadCursor(0, IDC_ARROW)
        };
        RegisterClassEx(ref wc);

        const uint exStyle = WS_EX_LAYERED | WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE;
        _hwnd = CreateWindowEx(
            exStyle,
            WindowClassName,
            "MyNotchTaskbar",
            WS_POPUP,
            0, 0, 420, 240,
            0, 0, hInst, 0);

        uint dpi = _hwnd != 0 ? GetDpiForWindow(_hwnd) : 96;
        _dpiScale = dpi > 0 ? dpi / 96f : 1f;
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_DPICHANGED:
            {
                uint dpi = (uint)(wParam.ToUInt64() & 0xFFFF);
                if (dpi > 0)
                {
                    _dpiScale = dpi / 96f;
                }
                if (_enabled && !_fullscreenHidden)
                {
                    Render(forceBackdropRefresh: true);
                }
                return 0;
            }

            case WM_MOUSEMOVE:
            {
                if (!_trackingMouse)
                {
                    var tme = new TRACKMOUSEEVENT
                    {
                        cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                        dwFlags = TME_LEAVE,
                        hwndTrack = hwnd
                    };
                    TrackMouseEvent(ref tme);
                    _trackingMouse = true;
                }

                float lx = (short)(lParam.ToInt64() & 0xFFFF) / _dpiScale;
                float ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF) / _dpiScale;
                bool moved = MathF.Abs(lx - _mouseX) > 0.25f || MathF.Abs(ly - _mouseY) > 0.25f;
                bool entering = !_mouseInside;

                _mouseInside = true;
                _mouseX = lx;
                _mouseY = ly;
                if (entering || moved || _hoverStrength < 0.995f || _dockLift < 3.45f)
                {
                    StartAnimation();
                }
                return 0;
            }

            case WM_MOUSELEAVE:
                _trackingMouse = false;
                _mouseInside = false;
                _activePreviewItem = null;
                _contextMenuItem = null;
                StartAnimation();
                return 0;

            case WM_SETCURSOR:
                if ((nint)(short)(lParam.ToInt64() & 0xFFFF) == HTCLIENT)
                {
                    bool interactive = _mouseInside && IsInteractivePoint(_mouseX, _mouseY);
                    SetCursor(LoadCursor(0, interactive ? IDC_HAND : IDC_ARROW));
                    return 1;
                }
                break;

            case WM_LBUTTONUP:
            {
                float lx = (short)(lParam.ToInt64() & 0xFFFF) / _dpiScale;
                float ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF) / _dpiScale;
                HandleLeftClick(lx, ly);
                return 0;
            }

            case WM_RBUTTONUP:
            {
                float lx = (short)(lParam.ToInt64() & 0xFFFF) / _dpiScale;
                float ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF) / _dpiScale;
                HandleRightClick(lx, ly);
                return 0;
            }

            case WM_MBUTTONUP:
            {
                float lx = (short)(lParam.ToInt64() & 0xFFFF) / _dpiScale;
                float ly = (short)((lParam.ToInt64() >> 16) & 0xFFFF) / _dpiScale;
                foreach (var (bounds, _, item) in _appHits)
                {
                    if (bounds.Contains(lx, ly))
                    {
                        _service.CloseWindow(item);
                        _activePreviewItem = null;
                        break;
                    }
                }
                return 0;
            }
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private bool IsInteractivePoint(float lx, float ly)
    {
        if (_contextMenuItem is not null && !_contextMenuRect.IsEmpty && _contextMenuRect.Contains(lx, ly))
        {
            return true;
        }

        if (_activePreviewItem is not null && !_previewCardRect.IsEmpty && _previewCardRect.Contains(lx, ly))
        {
            return true;
        }

        if (_startRect.Contains(lx, ly) || _bellRect.Contains(lx, ly) || _trayRect.Contains(lx, ly) || _clockRect.Contains(lx, ly) || _showDesktopRect.Contains(lx, ly))
        {
            return true;
        }

        foreach (var (bounds, _, _) in _appHits)
        {
            if (bounds.Contains(lx, ly))
            {
                return true;
            }
        }

        return false;
    }

    private void HandleLeftClick(float lx, float ly)
    {
        if (_contextMenuItem is not null)
        {
            foreach (var (bounds, entry) in _contextMenuHits)
            {
                if (bounds.Contains(lx, ly))
                {
                    ExecuteContextMenuAction(_contextMenuItem, entry.Action);
                    _contextMenuItem = null;
                    Render();
                    return;
                }
            }

            _contextMenuItem = null;
            Render();
            if (!_dockRect.Contains(lx, ly))
            {
                return;
            }
        }

        if (_activePreviewItem is not null && !_previewCardRect.IsEmpty && _previewCardRect.Contains(lx, ly))
        {
            if (_previewCloseRect.Contains(lx, ly))
            {
                _service.CloseWindow(_activePreviewItem);
                _activePreviewItem = null;
                Render();
                return;
            }

            _service.ActivateOrLaunch(_activePreviewItem, forceFocus: true);
            _activePreviewItem = null;
            Render();
            return;
        }

        if (_startRect.Contains(lx, ly))
        {
            if (StartPopoutRequested is not null)
            {
                int anchorX = _winX + (int)MathF.Round(_startRect.MidX * _dpiScale);
                int anchorY = _winY + (int)MathF.Round(_dockRect.Top * _dpiScale);
                StartPopoutRequested.Invoke(anchorX, anchorY);
            }
            else
            {
                _service.TriggerStartMenu();
            }
            return;
        }

        if (_trayRect.Contains(lx, ly) || _clockRect.Contains(lx, ly))
        {
            if (ClockTrayPopoutRequested is not null)
            {
                int anchorX = _winX + (int)MathF.Round(_clockRect.MidX * _dpiScale);
                int anchorY = _winY + (int)MathF.Round(_dockRect.Top * _dpiScale);
                ClockTrayPopoutRequested.Invoke(anchorX, anchorY);
            }
            else
            {
                _service.TriggerNotificationCenter();
            }
            return;
        }

        if (_bellRect.Contains(lx, ly))
        {
            if (BellClickedRequested is not null)
            {
                BellClickedRequested.Invoke();
            }
            else
            {
                _service.TriggerNotificationCenter();
            }
            return;
        }

        if (_showDesktopRect.Contains(lx, ly))
        {
            _service.TriggerShowDesktop();
            return;
        }

        foreach (var (bounds, _, item) in _appHits)
        {
            if (bounds.Contains(lx, ly))
            {
                _service.ActivateOrLaunch(item);
                return;
            }
        }
    }

    private void HandleRightClick(float lx, float ly)
    {
        foreach (var (bounds, iconRect, item) in _appHits)
        {
            if (bounds.Contains(lx, ly))
            {
                _activePreviewItem = null;
                _contextMenuItem = item;
                _contextMenuAnchorX = iconRect.MidX;
                Render();
                return;
            }
        }

        if (_clockRect.Contains(lx, ly) || _trayRect.Contains(lx, ly) || _bellRect.Contains(lx, ly))
        {
            _contextMenuItem = null;
            _service.ToggleNativeTaskbar();
            Render();
            return;
        }

        if (_contextMenuItem is not null)
        {
            _contextMenuItem = null;
            Render();
        }
    }

    private void ExecuteContextMenuAction(TaskbarAppItem item, ContextMenuAction action)
    {
        switch (action)
        {
            case ContextMenuAction.ActivateOrMinimize:
                _service.ActivateOrLaunch(item);
                break;
            case ContextMenuAction.TogglePin:
                _service.TogglePin(item);
                break;
            case ContextMenuAction.CloseWindow:
                _service.CloseWindow(item);
                break;
            case ContextMenuAction.ToggleNativeTaskbar:
                _service.ToggleNativeTaskbar();
                break;
        }
    }

    private void StartAnimation()
    {
        if (!_isAnimating)
        {
            _isAnimating = true;
            _lastTick = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnRenderTick;
        }
    }

    private void OnRenderTick(object? sender, EventArgs e)
    {
        if (_disposed || !_isAnimating)
        {
            CompositionTarget.Rendering -= OnRenderTick;
            return;
        }

        if (_mouseInside && GetCursorPos(out POINT pt))
        {
            _mouseX = (pt.X - _winX) / _dpiScale;
            _mouseY = (pt.Y - _winY) / _dpiScale;
        }

        long now = Stopwatch.GetTimestamp();
        float dt = Math.Clamp((float)((now - _lastTick) / (double)Stopwatch.Frequency), 0.001f, 0.05f);
        _lastTick = now;

        bool mouseInDockBand = _mouseInside && _mouseY >= (TopCanvasPad - 22f);
        bool activeHover = _mouseInside && _contextMenuItem is null && (mouseInDockBand || _activePreviewItem is not null);
        float targetHover = (mouseInDockBand && _contextMenuItem is null) ? 1f : 0f;
        float speed = targetHover > _hoverStrength ? 15f : 11f;
        _hoverStrength += (targetHover - _hoverStrength) * Math.Clamp(dt * speed, 0f, 1f);

        float targetLift = (_mouseInside || _contextMenuItem is not null) ? 3.5f : 0f;
        _dockLift += (targetLift - _dockLift) * Math.Clamp(dt * 12f, 0f, 1f);

        bool settledHover = MathF.Abs(_hoverStrength - targetHover) < 0.004f;
        bool settledLift = MathF.Abs(_dockLift - targetLift) < 0.04f;
        if (settledHover)
        {
            _hoverStrength = targetHover;
        }
        if (settledLift)
        {
            _dockLift = targetLift;
        }

        bool mouseStationary = MathF.Abs(_mouseX - _lastRenderedMouseX) < 0.25f &&
                               MathF.Abs(_mouseY - _lastRenderedMouseY) < 0.25f;

        Render();
        _lastRenderedMouseX = _mouseX;
        _lastRenderedMouseY = _mouseY;

        if (settledHover && settledLift && ((!_mouseInside && _contextMenuItem is null) || (mouseStationary && !activeHover) || (mouseStationary && _activePreviewItem is null)))
        {
            _isAnimating = false;
            CompositionTarget.Rendering -= OnRenderTick;
        }
    }

    private void Render(bool forceBackdropRefresh = false)
    {
        if (_disposed || !_enabled || _hwnd == 0 || _fullscreenHidden)
        {
            return;
        }

        DisplayMonitorInfo monitor = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        uint dpi = GetDpiForWindow(_hwnd);
        if (dpi > 0)
        {
            _dpiScale = dpi / 96f;
        }

        IReadOnlyList<TaskbarAppItem> items = _snapshot.Items;
        float maxDockLogicalW = MathF.Max(340f, (monitor.Width / _dpiScale) - 48f);

        const float startBlockW = 40f;
        const float bellBlockW = 28f;
        const float trayBlockW = 44f;
        const float clockBlockW = 72f;
        const float desktopSliverW = 14f;
        const float innerPadX = 12f;
        const float dividerGap = 14f;

        float fixedChromeW = innerPadX * 2f + startBlockW + dividerGap + dividerGap + bellBlockW + 3f + trayBlockW + 4f + clockBlockW + desktopSliverW;
        float maxIconsBudgetW = MathF.Max(80f, maxDockLogicalW - fixedChromeW);

        float rawIconsW = items.Count > 0 ? items.Count * BaseIconSize + (items.Count - 1) * BaseIconGap : 0f;
        float iconFitScale = rawIconsW > maxIconsBudgetW && rawIconsW > 0f
            ? Math.Clamp(maxIconsBudgetW / rawIconsW, 0.50f, 1f)
            : 1f;

        float iconUnit = BaseIconSize * iconFitScale;
        float gapUnit = BaseIconGap * iconFitScale;

        float iconsStartX = SideCanvasPad + innerPadX + startBlockW + dividerGap;
        float[] scales = new float[items.Count];
        float extraMagnifiedW = 0f;
        bool mouseInDockBand = _mouseInside && _mouseY >= (TopCanvasPad - 22f);

        for (int i = 0; i < items.Count; i++)
        {
            float baseCx = iconsStartX + i * (iconUnit + gapUnit) + iconUnit * 0.5f;
            float dist = MathF.Abs(_mouseX - baseCx);
            float mag = 1f;
            if (_hoverStrength > 0.005f && mouseInDockBand && dist < MagnificationRadius)
            {
                float cos = 0.5f * (1f + MathF.Cos(MathF.PI * dist / MagnificationRadius));
                mag = 1f + (MaxMagnification - 1f) * cos * _hoverStrength;
            }
            scales[i] = mag;
            extraMagnifiedW += (mag - 1f) * iconUnit * 0.74f;
        }

        float unexpandedIconsW = items.Count > 0 ? items.Count * iconUnit + (items.Count - 1) * gapUnit : 0f;
        float maxExtraAllowed = MathF.Max(0f, maxIconsBudgetW - unexpandedIconsW);
        if (extraMagnifiedW > maxExtraAllowed && extraMagnifiedW > 0.001f)
        {
            float dampen = maxExtraAllowed / extraMagnifiedW;
            extraMagnifiedW = maxExtraAllowed;
            for (int i = 0; i < scales.Length; i++)
            {
                scales[i] = 1f + (scales[i] - 1f) * dampen;
            }
        }

        float dockW = MathF.Min(maxDockLogicalW, fixedChromeW + unexpandedIconsW + extraMagnifiedW);
        float logicalW = dockW + SideCanvasPad * 2f;
        float logicalH = DockHeight + TopCanvasPad + DockBottomMargin;

        int physW = Math.Max(64, (int)MathF.Ceiling(logicalW * _dpiScale));
        int physH = Math.Max(64, (int)MathF.Ceiling(logicalH * _dpiScale));
        _winW = physW;
        _winH = physH;
        _winX = monitor.Left + (monitor.Width - physW) / 2;
        _winY = monitor.Bottom - physH;

        if (!EnsureBuffer(physW, physH))
        {
            return;
        }

        if (WantsLiveBackdropCapture && _captureExcluded)
        {
            long nowTick = Stopwatch.GetTimestamp();
            if (forceBackdropRefresh ||
                _backdropImage is null ||
                (nowTick - _lastBackdropCaptureTick) > (Stopwatch.Frequency / 15))
            {
                CaptureBackdropBehindDock(physW, physH);
                _lastBackdropCaptureTick = nowTick;
            }
        }

        var info = new SKImageInfo(physW, physH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, _dibBits, physW * 4);
        if (surface is null)
        {
            return;
        }

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(_dpiScale);

        bool isLight = NotchThemes.IsLightTheme(_config.BackgroundColor);
        float dockTop = TopCanvasPad - _dockLift;
        _dockRect = new SKRect(SideCanvasPad, dockTop, SideCanvasPad + dockW, dockTop + DockHeight);

        // 1. Ambient soft elevation shadow underneath the Liquid Glass dock (cached filter, zero per-frame alloc)
        _fillPaint.ImageFilter = isLight ? _dockShadowLight : _dockShadowDark;
        _fillPaint.Color = SKColors.Black;
        canvas.DrawRoundRect(_dockRect, DockCornerRadius, DockCornerRadius, _fillPaint);
        _fillPaint.ImageFilter = null;

        // 2. Real Liquid Glass Surface (Blurred live desktop backdrop + vibrancy + tint + specular rim)
        DrawLiquidGlassSurface(canvas, _dockRect, DockCornerRadius, isLight, highlightWaveX: _mouseInside ? _mouseX : null);

        // 3. Left Start button (rounded 4-pane Windows glyph)
        float cursorX = _dockRect.Left + innerPadX;
        float cy = _dockRect.MidY;
        _startRect = new SKRect(cursorX, cy - 18f, cursorX + 36f, cy + 18f);
        bool hoverStart = _mouseInside && _startRect.Contains(_mouseX, _mouseY);
        if (hoverStart)
        {
            _fillPaint.Color = _config.AccentColor.WithAlpha(58);
            canvas.DrawRoundRect(_startRect, 11f, 11f, _fillPaint);
        }
        DrawStartGlyph(canvas, _startRect.MidX, _startRect.MidY, hoverStart ? _config.AccentColor : _config.TextColor);
        cursorX += startBlockW;

        DrawGlassDivider(canvas, cursorX + 4f, _dockRect.Top + 13f, _dockRect.Bottom - 13f, isLight);
        cursorX += dividerGap;

        // 4. Pinned & Running App Icons with cosine magnification + per-icon shadow + glow dots
        _appHits.Clear();
        TaskbarAppItem? directHoveredItem = null;
        SKRect directHoveredRect = default;
        float halfGap = gapUnit * 0.5f;

        for (int i = 0; i < items.Count; i++)
        {
            TaskbarAppItem item = items[i];
            float mag = scales[i];
            float sz = iconUnit * mag;
            float lift = (mag - 1f) * 32f * iconFitScale;
            float slotW = iconUnit + (mag - 1f) * iconUnit * 0.74f;
            float iconCx = cursorX + slotW * 0.5f;
            float iconCy = cy - 1.5f - lift;

            var iconRect = new SKRect(iconCx - sz * 0.5f, iconCy - sz * 0.5f, iconCx + sz * 0.5f, iconCy + sz * 0.5f);
            var hitRect = new SKRect(cursorX - halfGap, _dockRect.Top - 22f, cursorX + slotW + halfGap, _dockRect.Bottom + 4f);
            _appHits.Add((hitRect, iconRect, item));

            if (_mouseInside && _contextMenuItem is null && hitRect.Contains(_mouseX, _mouseY))
            {
                directHoveredItem = item;
                directHoveredRect = iconRect;
            }

            if (item.IsActive)
            {
                var activeBg = iconRect;
                activeBg.Inflate(3.5f, 3.5f);
                _fillPaint.Color = SKColors.White.WithAlpha(isLight ? (byte)95 : (byte)30);
                canvas.DrawRoundRect(activeBg, 11f, 11f, _fillPaint);
            }

            if (item.Icon is not null)
            {
                _imagePaint.ImageFilter = _iconShadowFilter;
                canvas.DrawImage(item.Icon, iconRect, LinearSampling, _imagePaint);
                _imagePaint.ImageFilter = null;
                canvas.DrawImage(item.Icon, iconRect, LinearSampling, _imagePaint);
            }
            else
            {
                _fillPaint.Color = _config.AccentColor.WithAlpha(220);
                canvas.DrawRoundRect(iconRect, 10f, 10f, _fillPaint);
                _textPaint.Color = SKColors.White;
                string ch = string.IsNullOrEmpty(item.DisplayName) ? "?" : item.DisplayName[0].ToString().ToUpperInvariant();
                canvas.DrawText(ch, iconRect.MidX, iconRect.MidY + 4.5f, SKTextAlign.Center, _clockFont, _textPaint);
            }

            if (item.IsRunning)
            {
                float pillW = item.IsActive ? 13f : 4.5f;
                var dotRect = new SKRect(iconCx - pillW * 0.5f, _dockRect.Bottom - 6f, iconCx + pillW * 0.5f, _dockRect.Bottom - 2.8f);
                _fillPaint.Color = item.IsActive ? _config.AccentColor : _config.TextColor.WithAlpha(185);
                canvas.DrawRoundRect(dotRect, 1.6f, 1.6f, _fillPaint);
            }

            cursorX += slotW + gapUnit;
        }

        // Right cluster: Divider 2 + Bell + Quick Tray (Wi-Fi / Audio) + Clock/Date + Show Desktop sliver
        float rightClusterStart = _dockRect.Right - innerPadX - desktopSliverW - clockBlockW - 4f - trayBlockW - 3f - bellBlockW;
        DrawGlassDivider(canvas, rightClusterStart - 7f, _dockRect.Top + 13f, _dockRect.Bottom - 13f, isLight);

        // 5. Bell (Notification Center / Alerts)
        _bellRect = new SKRect(rightClusterStart, cy - 16f, rightClusterStart + bellBlockW, cy + 16f);
        bool hoverBell = _mouseInside && _bellRect.Contains(_mouseX, _mouseY);
        if (hoverBell)
        {
            _fillPaint.Color = _config.TextColor.WithAlpha(28);
            canvas.DrawRoundRect(_bellRect, 9f, 9f, _fillPaint);
        }
        DrawBellGlyph(canvas, _bellRect.MidX, _bellRect.MidY, hoverBell ? _config.AccentColor : _config.TextColor.WithAlpha(220));
        if (_notificationCount > 0)
        {
            _fillPaint.Color = _config.AccentColor;
            canvas.DrawCircle(_bellRect.Right - 6f, _bellRect.Top + 7f, 2.6f, _fillPaint);
        }

        // 6. Tray quick cluster (Wi-Fi + Speaker state -> Quick Settings & Calendar popout)
        float trayX = _bellRect.Right + 3f;
        _trayRect = new SKRect(trayX, cy - 16f, trayX + trayBlockW, cy + 16f);
        bool hoverTray = _mouseInside && _trayRect.Contains(_mouseX, _mouseY);
        if (hoverTray)
        {
            _fillPaint.Color = _config.TextColor.WithAlpha(26);
            canvas.DrawRoundRect(_trayRect, 9f, 9f, _fillPaint);
        }
        DrawTrayClusterGlyphs(canvas, _trayRect, hoverTray, isLight);

        // 7. Live Clock + Date
        float clockX = _trayRect.Right + 4f;
        _clockRect = new SKRect(clockX, _dockRect.Top + 8f, clockX + clockBlockW, _dockRect.Bottom - 8f);
        bool hoverClock = _mouseInside && _clockRect.Contains(_mouseX, _mouseY);
        if (hoverClock)
        {
            _fillPaint.Color = _config.TextColor.WithAlpha(26);
            canvas.DrawRoundRect(_clockRect, 10f, 10f, _fillPaint);
        }

        DateTime now = DateTime.Now;
        _lastClockKey = _config.Use24HourClock
            ? now.ToString("yyyyMMddHHmm")
            : now.ToString("yyyyMMddhhmmtt");
        string timeStr = _config.Use24HourClock ? now.ToString("HH:mm") : now.ToString("h:mm tt");
        string dateStr = now.ToString("ddd, d MMM");
        _textPaint.Color = _config.TextColor.WithAlpha(245);
        canvas.DrawText(timeStr, _clockRect.MidX, _clockRect.MidY - 1f, SKTextAlign.Center, _clockFont, _textPaint);
        _textPaint.Color = _config.TextColor.WithAlpha(172);
        canvas.DrawText(dateStr, _clockRect.MidX, _clockRect.MidY + 12f, SKTextAlign.Center, _dateFont, _textPaint);

        // 7. Show Desktop sliver
        _showDesktopRect = new SKRect(_clockRect.Right + 4f, _dockRect.Top + 11f, _dockRect.Right - 4f, _dockRect.Bottom - 11f);
        bool hoverDesktop = _mouseInside && _showDesktopRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = _config.TextColor.WithAlpha(hoverDesktop ? (byte)160 : (byte)52);
        canvas.DrawRoundRect(
            new SKRect(_showDesktopRect.MidX - 1.5f, _showDesktopRect.Top + 4f, _showDesktopRect.MidX + 1.5f, _showDesktopRect.Bottom - 4f),
            1.5f,
            1.5f,
            _fillPaint);

        // 8. Context Menu / Sticky Live Preview Card / Tooltip
        if (_contextMenuItem is not null)
        {
            _previewCardRect = SKRect.Empty;
            _previewCloseRect = SKRect.Empty;
            DrawContextMenu(canvas, logicalW, isLight);
        }
        else
        {
            if (directHoveredItem is not null)
            {
                _activePreviewItem = directHoveredItem;
            }
            else if (_activePreviewItem is not null)
            {
                bool onPreview = _mouseInside && (_previewCardRect.Contains(_mouseX, _mouseY) || _previewBridgeRect.Contains(_mouseX, _mouseY));
                if (!onPreview)
                {
                    _activePreviewItem = null;
                }
            }

            if (_activePreviewItem is not null && _mouseInside)
            {
                var hitEntry = _appHits.FirstOrDefault(h => h.Item.Key == _activePreviewItem.Key);
                SKRect anchorIconRect = hitEntry.Item is not null ? hitEntry.IconRect : directHoveredRect;
                if (!anchorIconRect.IsEmpty)
                {
                    if (_activePreviewItem.IsRunning)
                    {
                        DrawLivePreviewCard(canvas, _activePreviewItem, anchorIconRect, logicalW, isLight);
                    }
                    else
                    {
                        _previewCardRect = SKRect.Empty;
                        _previewCloseRect = SKRect.Empty;
                        DrawCompactTooltip(canvas, _activePreviewItem.DisplayName, anchorIconRect, logicalW, isLight);
                    }
                }
            }
            else
            {
                _previewCardRect = SKRect.Empty;
                _previewCloseRect = SKRect.Empty;
            }
        }

        PresentLayeredBuffer();
    }

    private void DrawLiquidGlassSurface(SKCanvas canvas, SKRect rect, float radius, bool isLight, float? highlightWaveX = null)
    {
        bool useLive = WantsLiveBackdropCapture && _captureExcluded;
        LiquidGlassSurface.Draw(
            canvas,
            rect,
            radius,
            _config,
            isLight,
            useLive ? _backdropImage : null,
            useLive ? _softBackdropImage : null,
            _winW / _dpiScale,
            _winH / _dpiScale,
            _fillPaint,
            _strokePaint,
            highlightWaveX,
            _hoverStrength);
    }

    private void DrawLivePreviewCard(SKCanvas canvas, TaskbarAppItem item, SKRect iconRect, float logicalW, bool isLight)
    {
        float cardX = Math.Clamp(iconRect.MidX - PreviewCardW * 0.5f, 8f, MathF.Max(8f, logicalW - PreviewCardW - 8f));
        float cardY = MathF.Max(6f, _dockRect.Top - PreviewCardH - 12f);
        _previewCardRect = new SKRect(cardX, cardY, cardX + PreviewCardW, cardY + PreviewCardH);
        _previewBridgeRect = new SKRect(
            MathF.Min(_previewCardRect.Left, iconRect.Left),
            _previewCardRect.Bottom - 2f,
            MathF.Max(_previewCardRect.Right, iconRect.Right),
            _dockRect.Top + 4f);

        using (var shadow = SKImageFilter.CreateDropShadowOnly(0f, 8f, 14f, 14f, new SKColor(0, 0, 0, isLight ? (byte)55 : (byte)130)))
        {
            _fillPaint.ImageFilter = shadow;
            _fillPaint.Color = SKColors.Black;
            canvas.DrawRoundRect(_previewCardRect, 15f, 15f, _fillPaint);
            _fillPaint.ImageFilter = null;
        }

        DrawLiquidGlassSurface(canvas, _previewCardRect, 15f, isLight);

        float headerY = _previewCardRect.Top + 15f;
        float titleLeft = _previewCardRect.Left + 10f;
        if (item.Icon is not null)
        {
            canvas.DrawImage(item.Icon, new SKRect(titleLeft, _previewCardRect.Top + 7f, titleLeft + 15f, _previewCardRect.Top + 22f), LinearSampling, _imagePaint);
            titleLeft += 20f;
        }

        _previewCloseRect = new SKRect(_previewCardRect.Right - 24f, _previewCardRect.Top + 6f, _previewCardRect.Right - 6f, _previewCardRect.Top + 24f);
        bool hoverClose = _previewCloseRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = hoverClose
            ? new SKColor(232, 68, 68, 225)
            : _config.TextColor.WithAlpha(isLight ? (byte)24 : (byte)30);
        canvas.DrawOval(_previewCloseRect, _fillPaint);

        _strokePaint.StrokeWidth = 1.4f;
        _strokePaint.Color = hoverClose ? SKColors.White : _config.TextColor.WithAlpha(210);
        float cx = _previewCloseRect.MidX;
        float cy = _previewCloseRect.MidY;
        canvas.DrawLine(cx - 3.2f, cy - 3.2f, cx + 3.2f, cy + 3.2f, _strokePaint);
        canvas.DrawLine(cx + 3.2f, cy - 3.2f, cx - 3.2f, cy + 3.2f, _strokePaint);

        float maxTitleW = _previewCloseRect.Left - titleLeft - 6f;
        string title = TruncateText(string.IsNullOrWhiteSpace(item.WindowTitle) ? item.DisplayName : item.WindowTitle, _previewTitleFont, maxTitleW);
        _textPaint.Color = _config.TextColor.WithAlpha(240);
        canvas.DrawText(title, titleLeft, headerY + 3.5f, SKTextAlign.Left, _previewTitleFont, _textPaint);

        var thumbBox = new SKRect(_previewCardRect.Left + 8f, _previewCardRect.Top + 28f, _previewCardRect.Right - 8f, _previewCardRect.Bottom - 8f);
        _fillPaint.Color = isLight ? new SKColor(0, 0, 0, 18) : new SKColor(0, 0, 0, 72);
        canvas.DrawRoundRect(thumbBox, 9f, 9f, _fillPaint);

        SKImage? preview = _service.GetWindowPreview(item.WindowHandle, (int)(thumbBox.Width * _dpiScale), (int)(thumbBox.Height * _dpiScale));
        if (preview is not null)
        {
            float scale = MathF.Min(thumbBox.Width / preview.Width, thumbBox.Height / preview.Height);
            float drawW = preview.Width * scale;
            float drawH = preview.Height * scale;
            var dst = new SKRect(thumbBox.MidX - drawW * 0.5f, thumbBox.MidY - drawH * 0.5f, thumbBox.MidX + drawW * 0.5f, thumbBox.MidY + drawH * 0.5f);

            canvas.Save();
            using var clip = new SKRoundRect(thumbBox, 9f, 9f);
            canvas.ClipRoundRect(clip, SKClipOperation.Intersect, antialias: true);
            canvas.DrawImage(preview, dst, LinearSampling, _imagePaint);
            canvas.Restore();
        }
        else
        {
            if (item.Icon is not null)
            {
                canvas.DrawImage(item.Icon, new SKRect(thumbBox.MidX - 18f, thumbBox.MidY - 24f, thumbBox.MidX + 18f, thumbBox.MidY + 12f), LinearSampling, _imagePaint);
            }
            _textPaint.Color = _config.TextColor.WithAlpha(165);
            string sub = item.IsMinimized ? "Minimized · click to restore" : "Click to focus";
            canvas.DrawText(sub, thumbBox.MidX, thumbBox.MidY + 28f, SKTextAlign.Center, _mutedFont, _textPaint);
        }
    }

    private void DrawCompactTooltip(SKCanvas canvas, string text, SKRect iconRect, float logicalW, bool isLight)
    {
        float tipW = MathF.Min(190f, _tooltipFont.MeasureText(text) + 22f);
        float tipH = 26f;
        float tipX = Math.Clamp(iconRect.MidX - tipW * 0.5f, 8f, MathF.Max(8f, logicalW - tipW - 8f));
        float tipY = MathF.Max(8f, iconRect.Top - tipH - 8f);
        var tipRect = new SKRect(tipX, tipY, tipX + tipW, tipY + tipH);

        DrawLiquidGlassSurface(canvas, tipRect, 13f, isLight);
        _textPaint.Color = _config.TextColor.WithAlpha(245);
        canvas.DrawText(text, tipRect.MidX, tipRect.MidY + 4f, SKTextAlign.Center, _tooltipFont, _textPaint);
    }

    private void DrawContextMenu(SKCanvas canvas, float logicalW, bool isLight)
    {
        if (_contextMenuItem is null)
        {
            return;
        }
        TaskbarAppItem item = _contextMenuItem;

        var entries = new List<ContextMenuEntry>();
        string primaryLabel = !item.IsRunning ? $"Open {item.DisplayName}"
            : item.IsMinimized ? "Restore Window"
            : item.IsActive ? "Minimize Window"
            : "Focus Window";
        entries.Add(new ContextMenuEntry(primaryLabel, ContextMenuAction.ActivateOrMinimize, false));
        entries.Add(new ContextMenuEntry(item.IsPinned ? "Unpin from Dock" : "Pin to Dock", ContextMenuAction.TogglePin, false));
        if (item.IsRunning)
        {
            entries.Add(new ContextMenuEntry("Close Window", ContextMenuAction.CloseWindow, true));
        }
        entries.Add(new ContextMenuEntry(_service.IsNativeTaskbarHidden ? "Show Windows Taskbar" : "Hide Windows Taskbar", ContextMenuAction.ToggleNativeTaskbar, false));

        const float menuW = 186f;
        const float rowH = 30f;
        const float pad = 6f;
        float menuH = pad * 2f + entries.Count * rowH;
        float menuX = Math.Clamp(_contextMenuAnchorX - menuW * 0.5f, 8f, MathF.Max(8f, logicalW - menuW - 8f));
        float menuY = MathF.Max(8f, _dockRect.Top - menuH - 10f);
        _contextMenuRect = new SKRect(menuX, menuY, menuX + menuW, menuY + menuH);

        using (var shadow = SKImageFilter.CreateDropShadowOnly(0f, 8f, 14f, 14f, new SKColor(0, 0, 0, isLight ? (byte)55 : (byte)135)))
        {
            _fillPaint.ImageFilter = shadow;
            _fillPaint.Color = SKColors.Black;
            canvas.DrawRoundRect(_contextMenuRect, 13f, 13f, _fillPaint);
            _fillPaint.ImageFilter = null;
        }

        DrawLiquidGlassSurface(canvas, _contextMenuRect, 13f, isLight);

        _contextMenuHits.Clear();
        float y = _contextMenuRect.Top + pad;
        foreach (ContextMenuEntry entry in entries)
        {
            var rowRect = new SKRect(_contextMenuRect.Left + pad, y, _contextMenuRect.Right - pad, y + rowH);
            _contextMenuHits.Add((rowRect, entry));

            bool hovered = _mouseInside && rowRect.Contains(_mouseX, _mouseY);
            if (hovered)
            {
                _fillPaint.Color = entry.IsDestructive
                    ? new SKColor(232, 68, 68, 195)
                    : _config.AccentColor.WithAlpha(185);
                canvas.DrawRoundRect(rowRect, 8f, 8f, _fillPaint);
            }

            _textPaint.Color = hovered
                ? SKColors.White
                : entry.IsDestructive ? new SKColor(255, 118, 118, 240) : _config.TextColor.WithAlpha(240);
            string label = TruncateText(entry.Label, _menuFont, rowRect.Width - 16f);
            canvas.DrawText(label, rowRect.Left + 10f, rowRect.MidY + 4.2f, SKTextAlign.Left, _menuFont, _textPaint);

            y += rowH;
        }
    }

    private void DrawGlassDivider(SKCanvas canvas, float x, float top, float bottom, bool isLight)
    {
        _strokePaint.StrokeWidth = 1f;
        _strokePaint.Color = (isLight ? SKColors.Black : SKColors.White).WithAlpha(isLight ? (byte)34 : (byte)42);
        canvas.DrawLine(x, top, x, bottom, _strokePaint);
    }

    private void DrawStartGlyph(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _fillPaint.Color = color.WithAlpha(242);
        const float cell = 6.4f;
        const float gap = 2.0f;
        canvas.DrawRoundRect(new SKRect(cx - cell - gap * 0.5f, cy - cell - gap * 0.5f, cx - gap * 0.5f, cy - gap * 0.5f), 1.5f, 1.5f, _fillPaint);
        canvas.DrawRoundRect(new SKRect(cx + gap * 0.5f, cy - cell - gap * 0.5f, cx + cell + gap * 0.5f, cy - gap * 0.5f), 1.5f, 1.5f, _fillPaint);
        canvas.DrawRoundRect(new SKRect(cx - cell - gap * 0.5f, cy + gap * 0.5f, cx - gap * 0.5f, cy + cell + gap * 0.5f), 1.5f, 1.5f, _fillPaint);
        canvas.DrawRoundRect(new SKRect(cx + gap * 0.5f, cy + gap * 0.5f, cx + cell + gap * 0.5f, cy + cell + gap * 0.5f), 1.5f, 1.5f, _fillPaint);
    }

    private void DrawTrayClusterGlyphs(SKCanvas canvas, SKRect rect, bool hovered, bool isLight)
    {
        SKColor color = hovered
            ? _config.AccentColor
            : _config.TextColor.WithAlpha(isLight ? (byte)215 : (byte)222);

        // Left: Wi-Fi arcs
        float wx = rect.Left + 13f;
        float wy = rect.MidY + 4f;
        bool wifiOff = _controls.WifiEnabled == false;
        _strokePaint.StrokeWidth = 1.45f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = wifiOff ? color.WithAlpha(110) : color;
        using (var a1 = new SKPath())
        {
            a1.AddArc(new SKRect(wx - 6.5f, wy - 8.5f, wx + 6.5f, wy + 4.5f), -135f, 90f);
            canvas.DrawPath(a1, _strokePaint);
        }
        using (var a2 = new SKPath())
        {
            a2.AddArc(new SKRect(wx - 3.8f, wy - 5.8f, wx + 3.8f, wy + 1.8f), -135f, 90f);
            canvas.DrawPath(a2, _strokePaint);
        }
        _fillPaint.Color = wifiOff ? color.WithAlpha(110) : color;
        canvas.DrawCircle(wx, wy, 1.3f, _fillPaint);

        // Right: Speaker icon (+ mute slash or wave arc)
        float sx = rect.Left + 30f;
        float sy = rect.MidY;
        using (var cone = new SKPath())
        {
            cone.MoveTo(sx - 4.5f, sy - 2f);
            cone.LineTo(sx - 2.2f, sy - 2f);
            cone.LineTo(sx + 1.2f, sy - 4.8f);
            cone.LineTo(sx + 1.2f, sy + 4.8f);
            cone.LineTo(sx - 2.2f, sy + 2f);
            cone.LineTo(sx - 4.5f, sy + 2f);
            cone.Close();
            _fillPaint.Color = color;
            canvas.DrawPath(cone, _fillPaint);
        }

        if (_controls.IsMuted)
        {
            _strokePaint.StrokeWidth = 1.35f;
            _strokePaint.Color = new SKColor(245, 92, 92, 235);
            canvas.DrawLine(sx + 3f, sy - 2.6f, sx + 6.8f, sy + 2.6f, _strokePaint);
            canvas.DrawLine(sx + 6.8f, sy - 2.6f, sx + 3f, sy + 2.6f, _strokePaint);
        }
        else
        {
            _strokePaint.StrokeWidth = 1.35f;
            _strokePaint.Color = color.WithAlpha(205);
            using var wave = new SKPath();
            wave.AddArc(new SKRect(sx - 0.5f, sy - 3.8f, sx + 5.2f, sy + 3.8f), -52f, 104f);
            canvas.DrawPath(wave, _strokePaint);
        }
    }

    private void DrawBellGlyph(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.StrokeWidth = 1.55f;
        _strokePaint.Color = color;
        using var path = new SKPath();
        path.MoveTo(cx - 5.5f, cy + 2.8f);
        path.LineTo(cx - 4.4f, cy - 1.5f);
        path.QuadTo(cx - 4.2f, cy - 6.2f, cx, cy - 6.2f);
        path.QuadTo(cx + 4.2f, cy - 6.2f, cx + 4.4f, cy - 1.5f);
        path.LineTo(cx + 5.5f, cy + 2.8f);
        path.Close();
        canvas.DrawPath(path, _strokePaint);

        _fillPaint.Color = color;
        canvas.DrawCircle(cx, cy + 5.2f, 1.4f, _fillPaint);
    }

    private static string TruncateText(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "…";
        int lo = 0, hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.MeasureText(text[..mid] + ellipsis) <= maxWidth)
            {
                lo = mid;
            }
            else
            {
                hi = mid - 1;
            }
        }
        return lo > 0 ? text[..lo].TrimEnd() + ellipsis : ellipsis;
    }

    private unsafe void CaptureBackdropBehindDock(int physW, int physH)
    {
        if (!EnsureBackdropBuffer(physW, physH))
        {
            return;
        }

        nint screenDc = GetDC(0);
        if (screenDc == 0)
        {
            return;
        }

        try
        {
            if (!BitBlt(_bgDc, 0, 0, physW, physH, screenDc, _winX, _winY, SRCCOPY))
            {
                return;
            }

            byte* p = (byte*)_bgBits;
            int totalPx = physW * physH;
            for (int i = 0; i < totalPx; i++)
            {
                p[i * 4 + 3] = 255;
            }

            using var bgSurface = SKSurface.Create(
                new SKImageInfo(physW, physH, SKColorType.Bgra8888, SKAlphaType.Premul),
                _bgBits,
                physW * 4);
            if (bgSurface is null)
            {
                return;
            }

            _backdropImage?.Dispose();
            _backdropImage = bgSurface.Snapshot();
            _softBackdropImage?.Dispose();
            _softBackdropImage = LiquidGlassSurface.BuildBlurredBackdrop(_backdropImage, Math.Max(4, _lastBlurRadius));
        }
        finally
        {
            ReleaseDC(0, screenDc);
        }
    }

    private void PresentLayeredBuffer()
    {
        nint screenDc = GetDC(0);
        try
        {
            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = _winW, cy = _winH };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION
            {
                BlendOp = 0, // AC_SRC_OVER
                BlendFlags = 0,
                SourceConstantAlpha = 255,
                AlphaFormat = 1 // AC_SRC_ALPHA
            };

            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (screenDc != 0)
            {
                ReleaseDC(0, screenDc);
            }
        }
    }

    private bool EnsureBuffer(int width, int height)
    {
        if (_memDc != 0 && _dibBitmap != 0 && width == _bufW && height == _bufH)
        {
            return true;
        }
        ReleaseBuffer();
        return CreateDib(width, height, out _memDc, out _dibBitmap, out _oldBitmap, out _dibBits, out _bufW, out _bufH);
    }

    private bool EnsureBackdropBuffer(int width, int height)
    {
        if (_bgDc != 0 && _bgBitmap != 0 && width == _bgW && height == _bgH)
        {
            return true;
        }
        ReleaseBackdropBuffer();
        return CreateDib(width, height, out _bgDc, out _bgBitmap, out _bgOldBitmap, out _bgBits, out _bgW, out _bgH);
    }

    private static bool CreateDib(
        int width, int height,
        out nint dc, out nint bmp, out nint oldBmp, out nint bits, out int outW, out int outH)
    {
        dc = 0; bmp = 0; oldBmp = 0; bits = 0; outW = 0; outH = 0;
        nint screenDc = GetDC(0);
        try
        {
            dc = CreateCompatibleDC(screenDc);
            if (dc == 0)
            {
                return false;
            }

            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = -height,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };

            bmp = CreateDIBSection(dc, ref bmi, 0, out bits, 0, 0);
            if (bmp == 0 || bits == 0)
            {
                if (bmp != 0) DeleteObject(bmp);
                DeleteDC(dc);
                dc = 0; bmp = 0; bits = 0;
                return false;
            }

            oldBmp = SelectObject(dc, bmp);
            outW = width;
            outH = height;
            return true;
        }
        finally
        {
            if (screenDc != 0)
            {
                ReleaseDC(0, screenDc);
            }
        }
    }

    private void ReleaseBuffer()
    {
        if (_memDc != 0 && _oldBitmap != 0) { SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
        if (_dibBitmap != 0) { DeleteObject(_dibBitmap); _dibBitmap = 0; }
        if (_memDc != 0) { DeleteDC(_memDc); _memDc = 0; }
        _dibBits = 0; _bufW = 0; _bufH = 0;
    }

    private void ReleaseBackdropBuffer()
    {
        _backdropImage?.Dispose();
        _backdropImage = null;
        _softBackdropImage?.Dispose();
        _softBackdropImage = null;
        if (_bgDc != 0 && _bgOldBitmap != 0) { SelectObject(_bgDc, _bgOldBitmap); _bgOldBitmap = 0; }
        if (_bgBitmap != 0) { DeleteObject(_bgBitmap); _bgBitmap = 0; }
        if (_bgDc != 0) { DeleteDC(_bgDc); _bgDc = 0; }
        _bgBits = 0; _bgW = 0; _bgH = 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _isAnimating = false;
        CompositionTarget.Rendering -= OnRenderTick;
        _idleRefreshTimer.Stop();
        _service.SnapshotChanged -= OnSnapshotChanged;

        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }

        ReleaseBuffer();
        ReleaseBackdropBuffer();
        _glassBlurPaint.Dispose();
        _vibrancyFilter.Dispose();
        _dockBlurFilter.Dispose();
        _iconShadowFilter.Dispose();
        _dockShadowLight.Dispose();
        _dockShadowDark.Dispose();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        _imagePaint.Dispose();
        _textPaint.Dispose();
        _clockFont?.Dispose();
        _dateFont?.Dispose();
        _tooltipFont?.Dispose();
        _menuFont?.Dispose();
        _previewTitleFont?.Dispose();
        _mutedFont?.Dispose();
        _regularTypeface?.Dispose();
        _mediumTypeface?.Dispose();
        _semiboldTypeface?.Dispose();
    }

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint SRCCOPY = 0x00CC0020;
    private const int SW_HIDE = 0;
    private const int SW_SHOWNOACTIVATE = 4;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MBUTTONUP = 0x0208;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_SETCURSOR = 0x0020;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint TME_LEAVE = 0x00000002;
    private const int HTCLIENT = 1;
    private const uint ULW_ALPHA = 0x00000002;
    private const nint IDC_ARROW = 32512;
    private const nint IDC_HAND = 32649;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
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
    private struct BITMAPINFOHEADER
    {
        public uint biSize;
        public int biWidth, biHeight;
        public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage;
        public int biXPelsPerMeter, biYPelsPerMeter;
        public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint pdwAffinity);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint hInstance, nint lpCursorName);
    [DllImport("user32.dll")] private static extern nint SetCursor(nint hCursor);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdcDst, int xDst, int yDst, int cx, int cy, nint hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
}
