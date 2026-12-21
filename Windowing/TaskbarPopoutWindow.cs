using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyNotch.Models;
using MyNotch.Rendering;
using MyNotch.Services;
using SkiaSharp;

namespace MyNotch.Windowing;

public enum TaskbarPopoutKind
{
    StartMenu,
    CalendarQuick
}

/// <summary>
/// Frameless Liquid Glass layered popout host rendered directly above the floating dock:
/// 1) StartMenu: search bar, pinned dock/essential apps grid, scrollable All Apps catalog, user &amp; power bar.
/// 2) CalendarQuick: media/focus card, interactive Wi-Fi/BT/DND/Night Light + Volume/Brightness sliders, monthly calendar.
/// </summary>
public sealed class TaskbarPopoutWindow : IDisposable
{
    private const float StartWidth = 468f;
    private const float StartHeight = 498f;
    private const float CalendarWidth = 346f;
    private const float CalendarHeight = 462f;
    private const float PanelRadius = 24f;
    private const float CanvasPad = 18f;
    private const int ToggleDebounceMs = 240;

    private enum PopoutActionKind
    {
        LaunchStartApp,
        LaunchTaskbarItem,
        ClearSearch,
        OpenSettings,
        TogglePowerMenu,
        ExecutePower,
        MediaPrev,
        MediaPlayPause,
        MediaNext,
        FocusToggle,
        ToggleWifi,
        ToggleBluetooth,
        ToggleDnd,
        ToggleNightLight,
        ToggleMute,
        SetPowerMode,
        PrevMonth,
        NextMonth,
        JumpToday,
        SelectCalendarDate,
        OpenNotifications
    }

    private sealed record PopoutHit(
        SKRect Bounds,
        PopoutActionKind Kind,
        StartMenuAppEntry? StartApp = null,
        TaskbarAppItem? DockItem = null,
        PowerActionKind PowerAction = PowerActionKind.Lock,
        PowerProfileKind PowerProfile = PowerProfileKind.Balanced,
        DateTime DateValue = default);

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    private readonly WndProcDelegate _wndProcDelegate;
    private readonly TaskbarAppService _taskbarService;
    private readonly DispatcherTimer _clockTimer;

    private readonly SKPaint _fillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _strokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
    private readonly SKPaint _imagePaint = new() { IsAntialias = true };
    private readonly SKPaint _textPaint = new() { IsAntialias = true };
    private readonly SKImageFilter _shadowLight = SKImageFilter.CreateDropShadowOnly(0f, 10f, 16f, 16f, new SKColor(0, 0, 0, 56));
    private readonly SKImageFilter _shadowDark = SKImageFilter.CreateDropShadowOnly(0f, 10f, 16f, 16f, new SKColor(0, 0, 0, 142));
    private static readonly SKSamplingOptions LinearSampling = new(SKFilterMode.Linear, SKMipmapMode.Linear);

    private string _fontFamilyName = string.Empty;
    private SKTypeface? _regularTypeface;
    private SKTypeface? _mediumTypeface;
    private SKTypeface? _semiboldTypeface;
    private SKFont _titleFont = null!;
    private SKFont _sectionFont = null!;
    private SKFont _bodyFont = null!;
    private SKFont _smallFont = null!;
    private SKFont _tinyFont = null!;

    private NotchConfig _config;
    private MediaState _media = MediaState.Empty;
    private QuickControlsState _controls = QuickControlsState.Empty;
    private SystemStatus _status = SystemStatus.Empty;
    private FocusTimerState _focus = FocusTimerState.Default;
    private NotificationFeedState _notifications = NotificationFeedState.Empty;

    private nint _hwnd;
    private bool _visible;
    private TaskbarPopoutKind _kind = TaskbarPopoutKind.StartMenu;
    private int _anchorCenterScreenX;
    private int _anchorTopScreenY;
    private int _winX;
    private int _winY;
    private int _winW;
    private int _winH;
    private float _dpiScale = 1f;
    private bool _captureExcluded;

    private nint _memDc;
    private nint _dibBitmap;
    private nint _oldBitmap;
    private nint _dibBits;
    private int _bufW;
    private int _bufH;

    private nint _bgDc;
    private nint _bgBitmap;
    private nint _bgOldBitmap;
    private nint _bgBits;
    private int _bgW;
    private int _bgH;
    private SKImage? _sharpBackdrop;
    private SKImage? _softBackdrop;

    private bool _mouseInside;
    private bool _trackingMouse;
    private float _mouseX;
    private float _mouseY;

    // Start menu state
    private string _searchQuery = string.Empty;
    private float _scrollOffset;
    private float _maxScroll;
    private int _selectedResultIndex;
    private bool _powerMenuOpen;
    private SKRect _startListViewport;

    // Calendar & Quick settings state
    private DateTime _viewedMonth = new(DateTime.Now.Year, DateTime.Now.Month, 1);
    private DateTime _selectedDate = DateTime.Today;
    private SKRect _volumeTrackRect;
    private SKRect _brightnessTrackRect;
    private string? _draggingSlider; // "volume" or "brightness"

    private readonly List<PopoutHit> _hits = new();
    private long _lastDeactivatedTick;
    private TaskbarPopoutKind? _lastClosedKind;
    private bool _disposed;

    public bool IsVisible => _visible;
    public TaskbarPopoutKind CurrentKind => _kind;

    public event Action? OpenSettingsRequested;
    public event Action? MediaPlayPauseRequested;
    public event Action? MediaNextRequested;
    public event Action? MediaPreviousRequested;
    public event Action? FocusToggleRequested;
    public event Action? WifiToggleRequested;
    public event Action? BluetoothToggleRequested;
    public event Action? DndToggleRequested;
    public event Action? NightLightToggleRequested;
    public event Action? VolumeMuteToggleRequested;
    public event Action<float>? VolumeSetRequested;
    public event Action<int>? BrightnessSetRequested;
    public event Action<PowerProfileKind>? PowerModeSetRequested;
    public event Action? NotificationsOpenRequested;

    public TaskbarPopoutWindow(NotchConfig config, TaskbarAppService taskbarService)
    {
        _config = config.Clone();
        _taskbarService = taskbarService;
        _wndProcDelegate = WndProc;

        EnsureFonts(_config.FontFamily);
        CreateHostWindow();
        SyncCaptureExclusion();

        _taskbarService.SnapshotChanged += _ =>
        {
            if (_visible && _kind == TaskbarPopoutKind.StartMenu)
            {
                Render();
            }
        };
        _taskbarService.StartMenuCatalogUpdated += () =>
        {
            if (_visible && _kind == TaskbarPopoutKind.StartMenu)
            {
                Render();
            }
        };

        _clockTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _clockTimer.Tick += (_, _) =>
        {
            if (_visible && _kind == TaskbarPopoutKind.CalendarQuick)
            {
                Render();
            }
        };
    }

    public void UpdateConfig(NotchConfig config)
    {
        _config = config.Clone();
        EnsureFonts(_config.FontFamily);
        SyncCaptureExclusion();
        if (_visible)
        {
            Render(refreshBackdrop: true);
        }
    }

    public void UpdateMedia(MediaState media)
    {
        _media = media;
        if (_visible && _kind == TaskbarPopoutKind.CalendarQuick) Render();
    }

    public void UpdateControls(QuickControlsState controls)
    {
        _controls = controls;
        if (_visible && _kind == TaskbarPopoutKind.CalendarQuick) Render();
    }

    public void UpdateSystemStatus(SystemStatus status)
    {
        _status = status;
        if (_visible && _kind == TaskbarPopoutKind.CalendarQuick) Render();
    }

    public void UpdateFocus(FocusTimerState focus)
    {
        _focus = focus;
        if (_visible && _kind == TaskbarPopoutKind.CalendarQuick) Render();
    }

    public void UpdateNotifications(NotificationFeedState feed)
    {
        _notifications = feed;
        if (_visible) Render();
    }

    public void Toggle(TaskbarPopoutKind kind, int anchorCenterScreenX, int anchorTopScreenY)
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        if (_visible && _kind == kind)
        {
            Hide();
            return;
        }

        long elapsedMs = (Stopwatch.GetTimestamp() - _lastDeactivatedTick) * 1000 / Stopwatch.Frequency;
        if (!_visible && _lastClosedKind == kind && elapsedMs >= 0 && elapsedMs < ToggleDebounceMs)
        {
            _lastClosedKind = null;
            return;
        }

        Show(kind, anchorCenterScreenX, anchorTopScreenY);
    }

    public void Show(TaskbarPopoutKind kind, int anchorCenterScreenX, int anchorTopScreenY)
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        _kind = kind;
        _anchorCenterScreenX = anchorCenterScreenX;
        _anchorTopScreenY = anchorTopScreenY;
        _powerMenuOpen = false;
        _draggingSlider = null;

        if (kind == TaskbarPopoutKind.StartMenu)
        {
            _searchQuery = string.Empty;
            _scrollOffset = 0f;
            _selectedResultIndex = 0;
        }
        else
        {
            _viewedMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
            _selectedDate = DateTime.Today;
        }

        UpdateWindowBounds();
        _visible = true;
        SyncCaptureExclusion();
        Render(refreshBackdrop: true);

        ShowWindow(_hwnd, SW_SHOW);
        SetForegroundWindow(_hwnd);
        _clockTimer.Start();
    }

    public void Hide()
    {
        if (_disposed || !_visible)
        {
            return;
        }

        _visible = false;
        _draggingSlider = null;
        _powerMenuOpen = false;
        _clockTimer.Stop();
        if (_hwnd != 0)
        {
            ShowWindow(_hwnd, SW_HIDE);
        }
    }

    private void UpdateWindowBounds()
    {
        DisplayMonitorInfo monitor = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        uint dpi = _hwnd != 0 ? GetDpiForWindow(_hwnd) : 0;
        _dpiScale = dpi > 0 ? dpi / 96f : 1f;

        float panelW = _kind == TaskbarPopoutKind.StartMenu ? StartWidth : CalendarWidth;
        float panelH = _kind == TaskbarPopoutKind.StartMenu ? StartHeight : CalendarHeight;
        float logicalW = panelW + CanvasPad * 2f;
        float logicalH = panelH + CanvasPad * 2f;

        _winW = Math.Max(64, (int)MathF.Ceiling(logicalW * _dpiScale));
        _winH = Math.Max(64, (int)MathF.Ceiling(logicalH * _dpiScale));

        int halfPanelPhys = _winW / 2;
        int minX = monitor.Left + 8 - (int)MathF.Round(CanvasPad * _dpiScale);
        int maxX = monitor.Right - _winW - 8 + (int)MathF.Round(CanvasPad * _dpiScale);

        int desiredX = _anchorCenterScreenX - halfPanelPhys;
        if (_kind == TaskbarPopoutKind.CalendarQuick)
        {
            // Anchor right-aligned with the tray/clock cluster cleanly without clipping monitor right
            desiredX = _anchorCenterScreenX - _winW + (int)MathF.Round((CanvasPad + 48f) * _dpiScale);
        }

        _winX = Math.Clamp(desiredX, minX, Math.Max(minX, maxX));
        int desiredY = _anchorTopScreenY - _winH + (int)MathF.Round((CanvasPad - 8f) * _dpiScale);
        int minY = monitor.Top + 8;
        _winY = Math.Max(minY, desiredY);
    }

    private bool WantsLiveBackdropCapture =>
        _visible &&
        _config.UsesBackdropBlur &&
        _config.CaptureVisibility != CaptureVisibilityMode.AlwaysVisibleInCaptures;

    private void SyncCaptureExclusion()
    {
        if (_hwnd == 0)
        {
            return;
        }

        bool exclude = _config.ExcludeFromCaptures || WantsLiveBackdropCapture;
        uint target = exclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE;
        if (exclude != _captureExcluded ||
            (GetWindowDisplayAffinity(_hwnd, out uint actual) && actual != target))
        {
            if (SetWindowDisplayAffinity(_hwnd, target))
            {
                _captureExcluded = exclude;
            }
        }

        if (!WantsLiveBackdropCapture || !_captureExcluded)
        {
            ReleaseBackdropImages();
        }
    }

    private void Render(bool refreshBackdrop = false)
    {
        if (_disposed || !_visible || _hwnd == 0)
        {
            return;
        }

        UpdateWindowBounds();
        if (!EnsureOutputBuffer(_winW, _winH))
        {
            return;
        }

        if (WantsLiveBackdropCapture && _captureExcluded && (refreshBackdrop || _sharpBackdrop is null))
        {
            CaptureBackdropBehindPopout(_winW, _winH);
        }

        var info = new SKImageInfo(_winW, _winH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, _dibBits, _winW * 4);
        if (surface is null)
        {
            return;
        }

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Scale(_dpiScale);

        float logicalW = _winW / _dpiScale;
        float logicalH = _winH / _dpiScale;
        var cardRect = new SKRect(CanvasPad, CanvasPad, logicalW - CanvasPad, logicalH - CanvasPad);
        bool isLight = NotchThemes.IsLightTheme(_config.BackgroundColor);

        _fillPaint.ImageFilter = isLight ? _shadowLight : _shadowDark;
        _fillPaint.Color = SKColors.Black;
        canvas.DrawRoundRect(cardRect, PanelRadius, PanelRadius, _fillPaint);
        _fillPaint.ImageFilter = null;

        LiquidGlassSurface.Draw(
            canvas,
            cardRect,
            PanelRadius,
            _config,
            isLight,
            WantsLiveBackdropCapture && _captureExcluded ? _sharpBackdrop : null,
            WantsLiveBackdropCapture && _captureExcluded ? _softBackdrop : null,
            logicalW,
            logicalH,
            _fillPaint,
            _strokePaint);

        _hits.Clear();
        if (_kind == TaskbarPopoutKind.StartMenu)
        {
            DrawStartMenuContent(canvas, cardRect, isLight);
        }
        else
        {
            DrawCalendarQuickContent(canvas, cardRect, isLight);
        }

        PresentLayeredBuffer();
    }

    private void DrawStartMenuContent(SKCanvas canvas, SKRect card, bool isLight)
    {
        const float padX = 18f;
        float x0 = card.Left + padX;
        float x1 = card.Right - padX;
        float innerW = x1 - x0;
        float y = card.Top + 16f;

        // 1. Search bar
        var searchRect = new SKRect(x0, y, x1, y + 36f);
        _fillPaint.Color = isLight ? new SKColor(0, 0, 0, 14) : new SKColor(255, 255, 255, 16);
        canvas.DrawRoundRect(searchRect, 12f, 12f, _fillPaint);
        _strokePaint.StrokeWidth = 1f;
        _strokePaint.Color = _config.AccentColor.WithAlpha(string.IsNullOrEmpty(_searchQuery) ? (byte)36 : (byte)155);
        canvas.DrawRoundRect(searchRect, 12f, 12f, _strokePaint);

        DrawSearchIcon(canvas, searchRect.Left + 16f, searchRect.MidY, _config.TextColor.WithAlpha(168));
        if (string.IsNullOrEmpty(_searchQuery))
        {
            _textPaint.Color = _config.TextColor.WithAlpha(128);
            canvas.DrawText("Search apps, settings, or tools...", searchRect.Left + 34f, searchRect.MidY + 4.5f, SKTextAlign.Left, _bodyFont, _textPaint);
        }
        else
        {
            string qText = TruncateText(_searchQuery, _bodyFont, searchRect.Width - 68f);
            _textPaint.Color = _config.TextColor.WithAlpha(245);
            canvas.DrawText(qText, searchRect.Left + 34f, searchRect.MidY + 4.5f, SKTextAlign.Left, _bodyFont, _textPaint);

            var clearRect = new SKRect(searchRect.Right - 28f, searchRect.Top + 6f, searchRect.Right - 6f, searchRect.Bottom - 6f);
            _fillPaint.Color = _config.TextColor.WithAlpha(clearRect.Contains(_mouseX, _mouseY) ? (byte)42 : (byte)20);
            canvas.DrawRoundRect(clearRect, 7f, 7f, _fillPaint);
            _textPaint.Color = _config.TextColor.WithAlpha(210);
            canvas.DrawText("×", clearRect.MidX, clearRect.MidY + 4.5f, SKTextAlign.Center, _bodyFont, _textPaint);
            _hits.Add(new PopoutHit(clearRect, PopoutActionKind.ClearSearch));
        }

        y = searchRect.Bottom + 14f;
        float footerTop = card.Bottom - 48f;

        IReadOnlyList<StartMenuAppEntry> allCatalog = _taskbarService.GetStartMenuApps();
        IReadOnlyList<TaskbarAppItem> dockItems = _taskbarService.Current.Items;

        if (string.IsNullOrWhiteSpace(_searchQuery))
        {
            // 2. Pinned Apps Grid (4x2)
            _textPaint.Color = _config.TextColor.WithAlpha(220);
            canvas.DrawText("Pinned", x0, y + 10f, SKTextAlign.Left, _sectionFont, _textPaint);
            y += 18f;

            var pinnedEntries = BuildPinnedStartTiles(dockItems, allCatalog);
            const int cols = 4;
            const float tileGapX = 8f;
            const float tileGapY = 6f;
            float tileW = (innerW - tileGapX * (cols - 1)) / cols;
            const float tileH = 60f;

            int tileCount = Math.Min(8, pinnedEntries.Count);
            for (int i = 0; i < tileCount; i++)
            {
                int row = i / cols;
                int col = i % cols;
                float tx = x0 + col * (tileW + tileGapX);
                float ty = y + row * (tileH + tileGapY);
                var tileRect = new SKRect(tx, ty, tx + tileW, ty + tileH);

                bool hovered = _mouseInside && tileRect.Contains(_mouseX, _mouseY);
                _fillPaint.Color = hovered
                    ? _config.TextColor.WithAlpha(isLight ? (byte)28 : (byte)32)
                    : _config.TextColor.WithAlpha(isLight ? (byte)10 : (byte)12);
                canvas.DrawRoundRect(tileRect, 12f, 12f, _fillPaint);

                var (name, icon, dockMatch, startMatch) = pinnedEntries[i];
                var iconDst = new SKRect(tileRect.MidX - 14f, tileRect.Top + 8f, tileRect.MidX + 14f, tileRect.Top + 36f);
                DrawAppIconOrMonogram(canvas, icon, name, iconDst, 8f);

                if (dockMatch?.IsRunning == true)
                {
                    _fillPaint.Color = _config.AccentColor;
                    canvas.DrawCircle(tileRect.Right - 9f, tileRect.Top + 9f, 2.3f, _fillPaint);
                }

                string label = TruncateText(name, _tinyFont, tileW - 8f);
                _textPaint.Color = _config.TextColor.WithAlpha(226);
                canvas.DrawText(label, tileRect.MidX, tileRect.Bottom - 8f, SKTextAlign.Center, _tinyFont, _textPaint);

                if (dockMatch is not null)
                {
                    _hits.Add(new PopoutHit(tileRect, PopoutActionKind.LaunchTaskbarItem, DockItem: dockMatch));
                }
                else if (startMatch is not null)
                {
                    _hits.Add(new PopoutHit(tileRect, PopoutActionKind.LaunchStartApp, StartApp: startMatch));
                }
            }

            int rows = Math.Max(1, (tileCount + cols - 1) / cols);
            y += rows * tileH + (rows - 1) * tileGapY + 14f;
        }

        // 3. All Apps / Filtered Search Results List
        List<StartMenuAppEntry> filtered = FilterStartApps(allCatalog, _searchQuery);
        string listHeading = string.IsNullOrWhiteSpace(_searchQuery)
            ? $"All apps ({filtered.Count})"
            : $"Matches ({filtered.Count})";
        _textPaint.Color = _config.TextColor.WithAlpha(220);
        canvas.DrawText(listHeading, x0, y + 10f, SKTextAlign.Left, _sectionFont, _textPaint);
        y += 18f;

        _startListViewport = new SKRect(x0, y, x1, footerTop - 8f);
        const float rowH = 32f;
        float contentH = filtered.Count * rowH;
        _maxScroll = MathF.Max(0f, contentH - _startListViewport.Height);
        _scrollOffset = Math.Clamp(_scrollOffset, 0f, _maxScroll);

        canvas.Save();
        canvas.ClipRect(_startListViewport);

        if (filtered.Count == 0)
        {
            _textPaint.Color = _config.TextColor.WithAlpha(138);
            string emptyMsg = !_taskbarService.IsStartMenuLoaded && string.IsNullOrWhiteSpace(_searchQuery)
                ? "Scanning installed apps..."
                : "No installed apps match that search.";
            canvas.DrawText(emptyMsg, _startListViewport.MidX, _startListViewport.MidY + 4f, SKTextAlign.Center, _bodyFont, _textPaint);
        }
        else
        {
            int firstVisible = Math.Max(0, (int)(_scrollOffset / rowH));
            int lastVisible = Math.Min(filtered.Count - 1, (int)((_scrollOffset + _startListViewport.Height) / rowH) + 1);
            float thumbReserve = _maxScroll > 1f ? 10f : 0f;

            for (int i = firstVisible; i <= lastVisible; i++)
            {
                float ry = _startListViewport.Top + i * rowH - _scrollOffset;
                var rowRect = new SKRect(_startListViewport.Left, ry + 1f, _startListViewport.Right - thumbReserve, ry + rowH - 1f);
                bool hovered = _mouseInside && _startListViewport.Contains(_mouseX, _mouseY) && rowRect.Contains(_mouseX, _mouseY);
                bool selected = !string.IsNullOrWhiteSpace(_searchQuery) && i == _selectedResultIndex;

                if (hovered || selected)
                {
                    _fillPaint.Color = selected
                        ? _config.AccentColor.WithAlpha(78)
                        : _config.TextColor.WithAlpha(isLight ? (byte)22 : (byte)26);
                    canvas.DrawRoundRect(rowRect, 9f, 9f, _fillPaint);
                }

                StartMenuAppEntry entry = filtered[i];
                var iconRect = new SKRect(rowRect.Left + 8f, rowRect.MidY - 9f, rowRect.Left + 26f, rowRect.MidY + 9f);
                DrawAppIconOrMonogram(canvas, entry.Icon, entry.DisplayName, iconRect, 5f);

                string label = TruncateText(entry.DisplayName, _bodyFont, rowRect.Width - 44f);
                _textPaint.Color = _config.TextColor.WithAlpha(235);
                canvas.DrawText(label, rowRect.Left + 34f, rowRect.MidY + 4.2f, SKTextAlign.Left, _bodyFont, _textPaint);

                SKRect hitClipped = rowRect;
                hitClipped.Intersect(_startListViewport);
                if (hitClipped.Height > 4f)
                {
                    _hits.Add(new PopoutHit(hitClipped, PopoutActionKind.LaunchStartApp, StartApp: entry));
                }
            }

            if (_maxScroll > 1f)
            {
                float thumbH = MathF.Max(22f, _startListViewport.Height * (_startListViewport.Height / contentH));
                float trackRange = _startListViewport.Height - thumbH;
                float thumbY = _startListViewport.Top + (_scrollOffset / _maxScroll) * trackRange;
                var thumbRect = new SKRect(_startListViewport.Right - 4f, thumbY, _startListViewport.Right, thumbY + thumbH);
                _fillPaint.Color = _config.TextColor.WithAlpha(65);
                canvas.DrawRoundRect(thumbRect, 2f, 2f, _fillPaint);
            }
        }

        canvas.Restore();

        // 4. Footer bar (User badge, Settings button, Power menu toggle)
        _strokePaint.StrokeWidth = 1f;
        _strokePaint.Color = _config.TextColor.WithAlpha(isLight ? (byte)24 : (byte)28);
        canvas.DrawLine(card.Left + 12f, footerTop, card.Right - 12f, footerTop, _strokePaint);

        float footerMidY = (footerTop + card.Bottom) * 0.5f;
        string user = Environment.UserName;
        var avatarRect = new SKRect(x0, footerMidY - 12f, x0 + 24f, footerMidY + 12f);
        _fillPaint.Color = _config.AccentColor.WithAlpha(215);
        canvas.DrawOval(avatarRect, _fillPaint);
        _textPaint.Color = SKColors.White;
        string initial = string.IsNullOrEmpty(user) ? "U" : user[0].ToString().ToUpperInvariant();
        canvas.DrawText(initial, avatarRect.MidX, avatarRect.MidY + 4f, SKTextAlign.Center, _smallFont, _textPaint);

        _textPaint.Color = _config.TextColor.WithAlpha(226);
        canvas.DrawText(TruncateText(user, _bodyFont, 180f), avatarRect.Right + 10f, footerMidY + 4f, SKTextAlign.Left, _bodyFont, _textPaint);

        var powerBtnRect = new SKRect(x1 - 32f, footerMidY - 15f, x1, footerMidY + 15f);
        bool hoverPower = _mouseInside && powerBtnRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = (_powerMenuOpen || hoverPower) ? _config.AccentColor.WithAlpha(48) : _config.TextColor.WithAlpha(18);
        canvas.DrawRoundRect(powerBtnRect, 9f, 9f, _fillPaint);
        DrawPowerGlyph(canvas, powerBtnRect.MidX, powerBtnRect.MidY, _powerMenuOpen || hoverPower ? _config.AccentColor : _config.TextColor.WithAlpha(220));
        _hits.Add(new PopoutHit(powerBtnRect, PopoutActionKind.TogglePowerMenu));

        var settingsBtnRect = new SKRect(powerBtnRect.Left - 88f, footerMidY - 15f, powerBtnRect.Left - 8f, footerMidY + 15f);
        bool hoverSettings = _mouseInside && settingsBtnRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = hoverSettings ? _config.TextColor.WithAlpha(30) : _config.TextColor.WithAlpha(16);
        canvas.DrawRoundRect(settingsBtnRect, 9f, 9f, _fillPaint);
        _textPaint.Color = _config.TextColor.WithAlpha(228);
        canvas.DrawText("Settings", settingsBtnRect.MidX, settingsBtnRect.MidY + 4f, SKTextAlign.Center, _smallFont, _textPaint);
        _hits.Add(new PopoutHit(settingsBtnRect, PopoutActionKind.OpenSettings));

        // 5. Expandable floating Power Action bar when toggled
        if (_powerMenuOpen)
        {
            var menuRect = new SKRect(x1 - 244f, footerTop - 44f, x1, footerTop - 6f);
            _fillPaint.Color = isLight ? new SKColor(246, 248, 252, 245) : new SKColor(20, 23, 30, 245);
            canvas.DrawRoundRect(menuRect, 12f, 12f, _fillPaint);
            _strokePaint.StrokeWidth = 1f;
            _strokePaint.Color = SKColors.White.WithAlpha(isLight ? (byte)190 : (byte)55);
            canvas.DrawRoundRect(menuRect, 12f, 12f, _strokePaint);

            (string Label, PowerActionKind Action, bool Danger)[] actions =
            {
                ("Lock", PowerActionKind.Lock, false),
                ("Sleep", PowerActionKind.Sleep, false),
                ("Restart", PowerActionKind.Restart, false),
                ("Shut down", PowerActionKind.Shutdown, true)
            };
            float itemW = (menuRect.Width - 10f) / actions.Length;
            for (int i = 0; i < actions.Length; i++)
            {
                var r = new SKRect(menuRect.Left + 5f + i * itemW, menuRect.Top + 4f, menuRect.Left + 5f + (i + 1) * itemW, menuRect.Bottom - 4f);
                bool h = _mouseInside && r.Contains(_mouseX, _mouseY);
                if (h)
                {
                    _fillPaint.Color = actions[i].Danger
                        ? new SKColor(225, 65, 65, 195)
                        : _config.TextColor.WithAlpha(28);
                    canvas.DrawRoundRect(r, 8f, 8f, _fillPaint);
                }
                _textPaint.Color = h && actions[i].Danger
                    ? SKColors.White
                    : _config.TextColor.WithAlpha(235);
                canvas.DrawText(actions[i].Label, r.MidX, r.MidY + 4f, SKTextAlign.Center, _tinyFont, _textPaint);
                _hits.Add(new PopoutHit(r, PopoutActionKind.ExecutePower, PowerAction: actions[i].Action));
            }
        }
    }

    private void DrawCalendarQuickContent(SKCanvas canvas, SKRect card, bool isLight)
    {
        const float padX = 16f;
        float x0 = card.Left + padX;
        float x1 = card.Right - padX;
        float innerW = x1 - x0;
        float y = card.Top + 14f;

        // 1. Live Media / Focus & Telemetry Header Card
        var mediaCard = new SKRect(x0, y, x1, y + 62f);
        _fillPaint.Color = isLight ? new SKColor(0, 0, 0, 12) : new SKColor(255, 255, 255, 14);
        canvas.DrawRoundRect(mediaCard, 15f, 15f, _fillPaint);

        if (_media.HasSession)
        {
            var artRect = new SKRect(mediaCard.Left + 10f, mediaCard.Top + 10f, mediaCard.Left + 52f, mediaCard.Top + 52f);
            if (_media.AlbumArt is SKImage art && art.Handle != 0)
            {
                canvas.Save();
                using var artClip = new SKRoundRect(artRect, 9f, 9f);
                canvas.ClipRoundRect(artClip, SKClipOperation.Intersect, antialias: true);
                canvas.DrawImage(art, artRect, LinearSampling, _imagePaint);
                canvas.Restore();
            }
            else
            {
                _fillPaint.Color = _config.AccentColor.WithAlpha(185);
                canvas.DrawRoundRect(artRect, 9f, 9f, _fillPaint);
                DrawMusicNoteGlyph(canvas, artRect.MidX, artRect.MidY, SKColors.White);
            }

            float ctrlRight = mediaCard.Right - 10f;
            float btnMidY = mediaCard.MidY;
            var nextRect = new SKRect(ctrlRight - 24f, btnMidY - 12f, ctrlRight, btnMidY + 12f);
            var playRect = new SKRect(nextRect.Left - 30f, btnMidY - 13f, nextRect.Left - 4f, btnMidY + 13f);
            var prevRect = new SKRect(playRect.Left - 28f, btnMidY - 12f, playRect.Left - 4f, btnMidY + 12f);

            float textMaxW = MathF.Max(40f, prevRect.Left - artRect.Right - 12f);
            string title = TruncateText(string.IsNullOrWhiteSpace(_media.Title) ? "Media Playing" : _media.Title, _sectionFont, textMaxW);
            string artist = TruncateText(string.IsNullOrWhiteSpace(_media.Artist) ? _media.SourceApp : _media.Artist, _tinyFont, textMaxW);

            _textPaint.Color = _config.TextColor.WithAlpha(242);
            canvas.DrawText(title, artRect.Right + 10f, mediaCard.Top + 26f, SKTextAlign.Left, _sectionFont, _textPaint);
            _textPaint.Color = _config.TextColor.WithAlpha(156);
            canvas.DrawText(artist, artRect.Right + 10f, mediaCard.Top + 43f, SKTextAlign.Left, _tinyFont, _textPaint);

            DrawTransportButton(canvas, prevRect, isPlay: false, isPrev: true, hovered: _mouseInside && prevRect.Contains(_mouseX, _mouseY));
            DrawTransportButton(canvas, playRect, isPlay: true, isPrev: false, hovered: _mouseInside && playRect.Contains(_mouseX, _mouseY), isPlaying: _media.IsPlaying);
            DrawTransportButton(canvas, nextRect, isPlay: false, isPrev: false, hovered: _mouseInside && nextRect.Contains(_mouseX, _mouseY));

            _hits.Add(new PopoutHit(prevRect, PopoutActionKind.MediaPrev));
            _hits.Add(new PopoutHit(playRect, PopoutActionKind.MediaPlayPause));
            _hits.Add(new PopoutHit(nextRect, PopoutActionKind.MediaNext));
        }
        else
        {
            string clockNow = _config.Use24HourClock ? DateTime.Now.ToString("HH:mm") : DateTime.Now.ToString("h:mm tt");
            _textPaint.Color = _config.TextColor.WithAlpha(242);
            canvas.DrawText(clockNow, mediaCard.Left + 14f, mediaCard.Top + 28f, SKTextAlign.Left, _titleFont, _textPaint);

            string subLine = _status.TemperatureC.HasValue
                ? $"{_status.TemperatureC.Value:0}°C · {(_status.BatteryPercent.HasValue ? $"{_status.BatteryPercent}% Bat" : $"CPU {_status.CpuPercent:0}%")}"
                : $"CPU {_status.CpuPercent:0}% · RAM {_status.RamPercent:0}%";
            _textPaint.Color = _config.TextColor.WithAlpha(160);
            canvas.DrawText(TruncateText(subLine, _tinyFont, 155f), mediaCard.Left + 14f, mediaCard.Top + 46f, SKTextAlign.Left, _tinyFont, _textPaint);

            var focusBtn = new SKRect(mediaCard.Right - 102f, mediaCard.MidY - 14f, mediaCard.Right - 10f, mediaCard.MidY + 14f);
            bool hoverFocus = _mouseInside && focusBtn.Contains(_mouseX, _mouseY);
            _fillPaint.Color = _focus.IsRunning
                ? _config.AccentColor.WithAlpha(215)
                : _config.TextColor.WithAlpha(hoverFocus ? (byte)32 : (byte)20);
            canvas.DrawRoundRect(focusBtn, 10f, 10f, _fillPaint);
            string focusTxt = _focus.IsRunning
                ? $"Focus {(int)_focus.Remaining.TotalMinutes}:{_focus.Remaining.Seconds:D2}"
                : $"Focus {(int)_focus.Remaining.TotalMinutes}m";
            _textPaint.Color = _focus.IsRunning ? SKColors.White : _config.TextColor.WithAlpha(230);
            canvas.DrawText(focusTxt, focusBtn.MidX, focusBtn.MidY + 4f, SKTextAlign.Center, _tinyFont, _textPaint);
            _hits.Add(new PopoutHit(focusBtn, PopoutActionKind.FocusToggle));
        }

        y = mediaCard.Bottom + 10f;

        // 2. Quick Settings Controls Card
        var controlsCard = new SKRect(x0, y, x1, y + 148f);
        _fillPaint.Color = isLight ? new SKColor(0, 0, 0, 12) : new SKColor(255, 255, 255, 14);
        canvas.DrawRoundRect(controlsCard, 15f, 15f, _fillPaint);

        float cx0 = controlsCard.Left + 10f;
        float cx1 = controlsCard.Right - 10f;
        float cw = cx1 - cx0;
        const float toggleGap = 8f;
        float toggleW = (cw - toggleGap) * 0.5f;
        const float toggleH = 34f;
        float ty0 = controlsCard.Top + 10f;
        float ty1 = ty0 + toggleH + 6f;

        DrawQuickTogglePill(canvas, new SKRect(cx0, ty0, cx0 + toggleW, ty0 + toggleH), "Wi-Fi",
            _controls.WifiEnabled == false ? "Off" : "On", _controls.WifiEnabled == true, isLight, PopoutActionKind.ToggleWifi);
        DrawQuickTogglePill(canvas, new SKRect(cx0 + toggleW + toggleGap, ty0, cx1, ty0 + toggleH), "Bluetooth",
            _controls.BluetoothEnabled == true ? "On" : "Off", _controls.BluetoothEnabled == true, isLight, PopoutActionKind.ToggleBluetooth);
        DrawQuickTogglePill(canvas, new SKRect(cx0, ty1, cx0 + toggleW, ty1 + toggleH), "Focus DND",
            _controls.DoNotDisturb ? "Quiet" : "Off", _controls.DoNotDisturb, isLight, PopoutActionKind.ToggleDnd);
        DrawQuickTogglePill(canvas, new SKRect(cx0 + toggleW + toggleGap, ty1, cx1, ty1 + toggleH), "Night Light",
            _controls.NightLightEnabled ? "Warm" : "Off", _controls.NightLightEnabled, isLight, PopoutActionKind.ToggleNightLight);

        // Volume slider
        float sliderY = ty1 + toggleH + 14f;
        var muteHit = new SKRect(cx0, sliderY - 4f, cx0 + 24f, sliderY + 20f);
        DrawSpeakerGlyph(canvas, muteHit.MidX, muteHit.MidY, _controls.IsMuted,
            _controls.IsMuted ? _config.AccentColor : _config.TextColor.WithAlpha(220));
        _hits.Add(new PopoutHit(muteHit, PopoutActionKind.ToggleMute));

        _volumeTrackRect = new SKRect(cx0 + 30f, sliderY, cx1 - 36f, sliderY + 16f);
        DrawHorizontalSlider(canvas, _volumeTrackRect, _controls.IsMuted ? 0f : _controls.VolumePercent / 100f, isLight);
        _textPaint.Color = _config.TextColor.WithAlpha(186);
        canvas.DrawText($"{MathF.Round(_controls.VolumePercent):0}%", cx1, sliderY + 12f, SKTextAlign.Right, _tinyFont, _textPaint);

        // Brightness slider OR Power Mode chips
        float row2Y = sliderY + 26f;
        if (_controls.HasBrightnessControl)
        {
            DrawSunGlyph(canvas, cx0 + 12f, row2Y + 8f, _config.TextColor.WithAlpha(220));
            _brightnessTrackRect = new SKRect(cx0 + 30f, row2Y, cx1 - 36f, row2Y + 16f);
            DrawHorizontalSlider(canvas, _brightnessTrackRect, _controls.BrightnessPercent / 100f, isLight);
            _textPaint.Color = _config.TextColor.WithAlpha(186);
            canvas.DrawText($"{_controls.BrightnessPercent}%", cx1, row2Y + 12f, SKTextAlign.Right, _tinyFont, _textPaint);
        }
        else
        {
            _brightnessTrackRect = SKRect.Empty;
            (string Label, PowerProfileKind Mode)[] profiles =
            {
                ("Battery", PowerProfileKind.PowerSaver),
                ("Balanced", PowerProfileKind.Balanced),
                ("Perf", PowerProfileKind.HighPerformance)
            };
            float segW = cw / 3f;
            for (int i = 0; i < 3; i++)
            {
                var r = new SKRect(cx0 + i * segW + 1f, row2Y - 2f, cx0 + (i + 1) * segW - 1f, row2Y + 18f);
                bool active = _controls.PowerMode == profiles[i].Mode;
                _fillPaint.Color = active ? _config.AccentColor.WithAlpha(220) : _config.TextColor.WithAlpha(16);
                canvas.DrawRoundRect(r, 8f, 8f, _fillPaint);
                _textPaint.Color = active ? SKColors.White : _config.TextColor.WithAlpha(215);
                canvas.DrawText(profiles[i].Label, r.MidX, r.MidY + 4f, SKTextAlign.Center, _tinyFont, _textPaint);
                _hits.Add(new PopoutHit(r, PopoutActionKind.SetPowerMode, PowerProfile: profiles[i].Mode));
            }
        }

        y = controlsCard.Bottom + 10f;

        // 3. Interactive Monthly Calendar Card
        var calCard = new SKRect(x0, y, x1, card.Bottom - 14f);
        _fillPaint.Color = isLight ? new SKColor(0, 0, 0, 12) : new SKColor(255, 255, 255, 14);
        canvas.DrawRoundRect(calCard, 15f, 15f, _fillPaint);

        float calLeft = calCard.Left + 12f;
        float calRight = calCard.Right - 12f;
        float calTop = calCard.Top + 10f;

        _textPaint.Color = _config.TextColor.WithAlpha(242);
        canvas.DrawText(_viewedMonth.ToString("MMMM yyyy"), calLeft, calTop + 14f, SKTextAlign.Left, _sectionFont, _textPaint);

        var nextMonRect = new SKRect(calRight - 22f, calTop, calRight, calTop + 20f);
        var prevMonRect = new SKRect(nextMonRect.Left - 26f, calTop, nextMonRect.Left - 4f, calTop + 20f);
        DrawChevronNavButton(canvas, prevMonRect, left: true);
        DrawChevronNavButton(canvas, nextMonRect, left: false);
        _hits.Add(new PopoutHit(prevMonRect, PopoutActionKind.PrevMonth));
        _hits.Add(new PopoutHit(nextMonRect, PopoutActionKind.NextMonth));

        if (_viewedMonth.Year != DateTime.Today.Year || _viewedMonth.Month != DateTime.Today.Month)
        {
            var todayBtn = new SKRect(prevMonRect.Left - 48f, calTop, prevMonRect.Left - 6f, calTop + 20f);
            _fillPaint.Color = _config.AccentColor.WithAlpha(38);
            canvas.DrawRoundRect(todayBtn, 7f, 7f, _fillPaint);
            _textPaint.Color = _config.AccentColor;
            canvas.DrawText("Today", todayBtn.MidX, todayBtn.MidY + 3.5f, SKTextAlign.Center, _tinyFont, _textPaint);
            _hits.Add(new PopoutHit(todayBtn, PopoutActionKind.JumpToday));
        }

        string[] weekDays = { "Su", "Mo", "Tu", "We", "Th", "Fr", "Sa" };
        float cellW = (calRight - calLeft) / 7f;
        float headerY = calTop + 34f;
        _textPaint.Color = _config.TextColor.WithAlpha(135);
        for (int c = 0; c < 7; c++)
        {
            canvas.DrawText(weekDays[c], calLeft + (c + 0.5f) * cellW, headerY, SKTextAlign.Center, _tinyFont, _textPaint);
        }

        DateTime firstOfMonth = new(_viewedMonth.Year, _viewedMonth.Month, 1);
        int startDow = (int)firstOfMonth.DayOfWeek;
        DateTime gridStart = firstOfMonth.AddDays(-startDow);
        float gridTop = headerY + 8f;
        float bottomInfoH = 22f;
        float cellH = MathF.Max(18f, (calCard.Bottom - 8f - bottomInfoH - gridTop) / 6f);

        for (int r = 0; r < 6; r++)
        {
            for (int c = 0; c < 7; c++)
            {
                DateTime day = gridStart.AddDays(r * 7 + c);
                bool inMonth = day.Month == _viewedMonth.Month;
                bool isToday = day.Date == DateTime.Today;
                bool isSelected = day.Date == _selectedDate.Date;

                var cellRect = new SKRect(calLeft + c * cellW + 2f, gridTop + r * cellH + 1f, calLeft + (c + 1) * cellW - 2f, gridTop + (r + 1) * cellH - 1f);
                bool hovered = _mouseInside && cellRect.Contains(_mouseX, _mouseY);

                if (isToday)
                {
                    _fillPaint.Color = _config.AccentColor;
                    canvas.DrawRoundRect(cellRect, 8f, 8f, _fillPaint);
                }
                else if (isSelected || hovered)
                {
                    _fillPaint.Color = _config.TextColor.WithAlpha(isSelected ? (byte)36 : (byte)20);
                    canvas.DrawRoundRect(cellRect, 8f, 8f, _fillPaint);
                }

                _textPaint.Color = isToday
                    ? SKColors.White
                    : _config.TextColor.WithAlpha(inMonth ? (byte)230 : (byte)85);
                canvas.DrawText(day.Day.ToString(), cellRect.MidX, cellRect.MidY + 3.8f, SKTextAlign.Center, _tinyFont, _textPaint);
                _hits.Add(new PopoutHit(cellRect, PopoutActionKind.SelectCalendarDate, DateValue: day));
            }
        }

        // Bottom Calendar summary / Notifications shortcut
        var footerBar = new SKRect(calLeft, calCard.Bottom - 22f, calRight, calCard.Bottom - 4f);
        ReminderItem? nextReminder = _notifications.Reminders.FirstOrDefault(r => !r.IsDone);
        string footerLabel = nextReminder is not null
            ? $"Reminder: {nextReminder.Title} ({nextReminder.DueAt.ToLocalTime():h:mm tt})"
            : $"{_selectedDate:dddd, MMM d} · {_notifications.PendingCount} alerts";
        _textPaint.Color = _config.TextColor.WithAlpha(165);
        canvas.DrawText(TruncateText(footerLabel, _tinyFont, footerBar.Width - 6f), footerBar.Left, footerBar.MidY + 3.5f, SKTextAlign.Left, _tinyFont, _textPaint);
        _hits.Add(new PopoutHit(footerBar, PopoutActionKind.OpenNotifications));
    }

    private void DrawQuickTogglePill(SKCanvas canvas, SKRect rect, string title, string state, bool isOn, bool isLight, PopoutActionKind action)
    {
        bool hovered = _mouseInside && rect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = isOn
            ? _config.AccentColor.WithAlpha(hovered ? (byte)240 : (byte)210)
            : _config.TextColor.WithAlpha(hovered ? (byte)30 : (isLight ? (byte)14 : (byte)16));
        canvas.DrawRoundRect(rect, 10f, 10f, _fillPaint);

        _textPaint.Color = isOn ? SKColors.White : _config.TextColor.WithAlpha(235);
        canvas.DrawText(title, rect.Left + 10f, rect.Top + 14.5f, SKTextAlign.Left, _smallFont, _textPaint);
        _textPaint.Color = isOn ? SKColors.White.WithAlpha(210) : _config.TextColor.WithAlpha(142);
        canvas.DrawText(state, rect.Left + 10f, rect.Top + 27.5f, SKTextAlign.Left, _tinyFont, _textPaint);

        _hits.Add(new PopoutHit(rect, action));
    }

    private void DrawHorizontalSlider(SKCanvas canvas, SKRect trackRect, float ratio, bool isLight)
    {
        float clamped = Math.Clamp(ratio, 0f, 1f);
        float midY = trackRect.MidY;
        var bg = new SKRect(trackRect.Left, midY - 3f, trackRect.Right, midY + 3f);
        _fillPaint.Color = _config.TextColor.WithAlpha(isLight ? (byte)32 : (byte)38);
        canvas.DrawRoundRect(bg, 3f, 3f, _fillPaint);

        float fillEnd = MathF.Max(bg.Left + 6f, bg.Left + bg.Width * clamped);
        var fg = new SKRect(bg.Left, bg.Top, fillEnd, bg.Bottom);
        _fillPaint.Color = _config.AccentColor;
        canvas.DrawRoundRect(fg, 3f, 3f, _fillPaint);

        _fillPaint.Color = SKColors.White;
        canvas.DrawCircle(fillEnd, midY, 5.5f, _fillPaint);
    }

    private void DrawTransportButton(SKCanvas canvas, SKRect rect, bool isPlay, bool isPrev, bool hovered, bool isPlaying = false)
    {
        _fillPaint.Color = isPlay
            ? _config.AccentColor.WithAlpha(hovered ? (byte)245 : (byte)210)
            : _config.TextColor.WithAlpha(hovered ? (byte)38 : (byte)20);
        canvas.DrawOval(rect, _fillPaint);

        float cx = rect.MidX;
        float cy = rect.MidY;
        _fillPaint.Color = isPlay ? SKColors.White : _config.TextColor.WithAlpha(225);
        if (isPlay)
        {
            if (isPlaying)
            {
                canvas.DrawRect(cx - 3.6f, cy - 4.2f, 2.5f, 8.4f, _fillPaint);
                canvas.DrawRect(cx + 1.1f, cy - 4.2f, 2.5f, 8.4f, _fillPaint);
            }
            else
            {
                using var path = new SKPath();
                path.MoveTo(cx - 2.6f, cy - 4.5f);
                path.LineTo(cx + 4.4f, cy);
                path.LineTo(cx - 2.6f, cy + 4.5f);
                path.Close();
                canvas.DrawPath(path, _fillPaint);
            }
        }
        else if (isPrev)
        {
            using var path = new SKPath();
            path.MoveTo(cx + 2.8f, cy - 3.8f);
            path.LineTo(cx - 3.2f, cy);
            path.LineTo(cx + 2.8f, cy + 3.8f);
            path.Close();
            canvas.DrawPath(path, _fillPaint);
        }
        else
        {
            using var path = new SKPath();
            path.MoveTo(cx - 2.8f, cy - 3.8f);
            path.LineTo(cx + 3.2f, cy);
            path.LineTo(cx - 2.8f, cy + 3.8f);
            path.Close();
            canvas.DrawPath(path, _fillPaint);
        }
    }

    private void DrawChevronNavButton(SKCanvas canvas, SKRect rect, bool left)
    {
        bool hovered = _mouseInside && rect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = _config.TextColor.WithAlpha(hovered ? (byte)32 : (byte)16);
        canvas.DrawRoundRect(rect, 7f, 7f, _fillPaint);

        _strokePaint.StrokeWidth = 1.5f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = _config.TextColor.WithAlpha(220);
        float cx = rect.MidX;
        float cy = rect.MidY;
        float dx = left ? 2.5f : -2.5f;
        canvas.DrawLine(cx + dx, cy - 3.5f, cx - dx, cy, _strokePaint);
        canvas.DrawLine(cx - dx, cy, cx + dx, cy + 3.5f, _strokePaint);
    }

    private void DrawSearchIcon(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.StrokeWidth = 1.5f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = color;
        canvas.DrawCircle(cx - 1f, cy - 1f, 4.8f, _strokePaint);
        canvas.DrawLine(cx + 2.4f, cy + 2.4f, cx + 5.6f, cy + 5.6f, _strokePaint);
    }

    private void DrawMusicNoteGlyph(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.StrokeWidth = 1.8f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = color;
        canvas.DrawLine(cx - 1.5f, cy + 4f, cx - 1.5f, cy - 6.5f, _strokePaint);
        canvas.DrawLine(cx + 5f, cy + 2.5f, cx + 5f, cy - 8f, _strokePaint);
        canvas.DrawLine(cx - 1.5f, cy - 6.5f, cx + 5f, cy - 8f, _strokePaint);
        _fillPaint.Color = color;
        canvas.DrawCircle(cx - 3.6f, cy + 4.8f, 2.4f, _fillPaint);
        canvas.DrawCircle(cx + 2.9f, cy + 3.3f, 2.4f, _fillPaint);
    }

    private void DrawSpeakerGlyph(SKCanvas canvas, float cx, float cy, bool isMuted, SKColor color)
    {
        using (var cone = new SKPath())
        {
            cone.MoveTo(cx - 5f, cy - 2f);
            cone.LineTo(cx - 2.6f, cy - 2f);
            cone.LineTo(cx + 1f, cy - 5f);
            cone.LineTo(cx + 1f, cy + 5f);
            cone.LineTo(cx - 2.6f, cy + 2f);
            cone.LineTo(cx - 5f, cy + 2f);
            cone.Close();
            _fillPaint.Color = color;
            canvas.DrawPath(cone, _fillPaint);
        }

        _strokePaint.StrokeWidth = 1.4f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        if (isMuted)
        {
            _strokePaint.Color = new SKColor(245, 92, 92, 235);
            canvas.DrawLine(cx + 2.6f, cy - 2.6f, cx + 6.4f, cy + 2.6f, _strokePaint);
            canvas.DrawLine(cx + 6.4f, cy - 2.6f, cx + 2.6f, cy + 2.6f, _strokePaint);
        }
        else
        {
            _strokePaint.Color = color.WithAlpha(210);
            using var arc = new SKPath();
            arc.AddArc(new SKRect(cx - 0.5f, cy - 4f, cx + 5.2f, cy + 4f), -50f, 100f);
            canvas.DrawPath(arc, _strokePaint);
        }
    }

    private void DrawSunGlyph(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.StrokeWidth = 1.45f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = color;
        canvas.DrawCircle(cx, cy, 3.1f, _strokePaint);
        for (int i = 0; i < 8; i++)
        {
            float ang = i * MathF.PI * 0.25f;
            float c = MathF.Cos(ang);
            float s = MathF.Sin(ang);
            canvas.DrawLine(cx + c * 4.8f, cy + s * 4.8f, cx + c * 6.4f, cy + s * 6.4f, _strokePaint);
        }
    }

    private void DrawPowerGlyph(SKCanvas canvas, float cx, float cy, SKColor color)
    {
        _strokePaint.StrokeWidth = 1.7f;
        _strokePaint.StrokeCap = SKStrokeCap.Round;
        _strokePaint.Color = color;
        using var arc = new SKPath();
        arc.AddArc(new SKRect(cx - 5.5f, cy - 5.5f, cx + 5.5f, cy + 5.5f), -52f, 284f);
        canvas.DrawPath(arc, _strokePaint);
        canvas.DrawLine(cx, cy - 6.8f, cx, cy - 0.5f, _strokePaint);
    }

    private void DrawAppIconOrMonogram(SKCanvas canvas, SKImage? icon, string name, SKRect dst, float radius)
    {
        if (icon is not null)
        {
            canvas.DrawImage(icon, dst, LinearSampling, _imagePaint);
            return;
        }

        _fillPaint.Color = _config.AccentColor.WithAlpha(205);
        canvas.DrawRoundRect(dst, radius, radius, _fillPaint);
        string ch = string.IsNullOrEmpty(name) ? "?" : name[0].ToString().ToUpperInvariant();
        _textPaint.Color = SKColors.White;
        canvas.DrawText(ch, dst.MidX, dst.MidY + 4f, SKTextAlign.Center, _smallFont, _textPaint);
    }

    private static List<(string Name, SKImage? Icon, TaskbarAppItem? DockItem, StartMenuAppEntry? StartItem)> BuildPinnedStartTiles(
        IReadOnlyList<TaskbarAppItem> dockItems,
        IReadOnlyList<StartMenuAppEntry> catalog)
    {
        var tiles = new List<(string, SKImage?, TaskbarAppItem?, StartMenuAppEntry?)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (TaskbarAppItem item in dockItems)
        {
            if (item.IsPinned && seen.Add(item.DisplayName))
            {
                tiles.Add((item.DisplayName, item.Icon, item, null));
            }
        }

        foreach (StartMenuAppEntry app in catalog)
        {
            if (tiles.Count >= 8) break;
            if (seen.Add(app.DisplayName))
            {
                tiles.Add((app.DisplayName, app.Icon, null, app));
            }
        }

        return tiles;
    }

    private static List<StartMenuAppEntry> FilterStartApps(IReadOnlyList<StartMenuAppEntry> catalog, string query)
    {
        if (string.IsNullOrWhiteSpace(query))
        {
            return catalog.ToList();
        }

        string q = query.Trim();
        return catalog
            .Where(a => a.DisplayName.Contains(q, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(a => a.DisplayName.StartsWith(q, StringComparison.OrdinalIgnoreCase))
            .ThenBy(a => a.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_ACTIVATE:
            {
                ushort state = (ushort)(wParam.ToUInt64() & 0xFFFF);
                if (state == WA_INACTIVE && _visible)
                {
                    _lastDeactivatedTick = Stopwatch.GetTimestamp();
                    _lastClosedKind = _kind;
                    Hide();
                }
                return 0;
            }
            case WM_MOUSEMOVE:
            {
                EnsureMouseTracking();
                _mouseInside = true;
                _mouseX = GetSignedLoWord(lParam) / _dpiScale;
                _mouseY = GetSignedHiWord(lParam) / _dpiScale;

                if (_draggingSlider == "volume" && !_volumeTrackRect.IsEmpty)
                {
                    float pct = Math.Clamp((_mouseX - _volumeTrackRect.Left) / _volumeTrackRect.Width, 0f, 1f) * 100f;
                    VolumeSetRequested?.Invoke(pct);
                }
                else if (_draggingSlider == "brightness" && !_brightnessTrackRect.IsEmpty)
                {
                    int pct = (int)MathF.Round(Math.Clamp((_mouseX - _brightnessTrackRect.Left) / _brightnessTrackRect.Width, 0f, 1f) * 100f);
                    BrightnessSetRequested?.Invoke(pct);
                }

                Render();
                return 0;
            }
            case WM_MOUSELEAVE:
            {
                _trackingMouse = false;
                _mouseInside = false;
                Render();
                return 0;
            }
            case WM_LBUTTONDOWN:
            {
                float lx = GetSignedLoWord(lParam) / _dpiScale;
                float ly = GetSignedHiWord(lParam) / _dpiScale;
                _mouseX = lx;
                _mouseY = ly;

                if (_kind == TaskbarPopoutKind.CalendarQuick)
                {
                    if (!_volumeTrackRect.IsEmpty && _volumeTrackRect.Contains(lx, ly))
                    {
                        _draggingSlider = "volume";
                        SetCapture(_hwnd);
                        float pct = Math.Clamp((lx - _volumeTrackRect.Left) / _volumeTrackRect.Width, 0f, 1f) * 100f;
                        VolumeSetRequested?.Invoke(pct);
                        return 0;
                    }
                    if (!_brightnessTrackRect.IsEmpty && _brightnessTrackRect.Contains(lx, ly))
                    {
                        _draggingSlider = "brightness";
                        SetCapture(_hwnd);
                        int pct = (int)MathF.Round(Math.Clamp((lx - _brightnessTrackRect.Left) / _brightnessTrackRect.Width, 0f, 1f) * 100f);
                        BrightnessSetRequested?.Invoke(pct);
                        return 0;
                    }
                }
                return 0;
            }
            case WM_LBUTTONUP:
            {
                if (_draggingSlider is not null)
                {
                    _draggingSlider = null;
                    ReleaseCapture();
                    Render();
                    return 0;
                }

                float lx = GetSignedLoWord(lParam) / _dpiScale;
                float ly = GetSignedHiWord(lParam) / _dpiScale;
                HandleClick(lx, ly);
                return 0;
            }
            case WM_MOUSEWHEEL:
            {
                if (_kind == TaskbarPopoutKind.StartMenu && _maxScroll > 0f)
                {
                    short delta = (short)((wParam.ToUInt64() >> 16) & 0xFFFF);
                    _scrollOffset = Math.Clamp(_scrollOffset - (delta / 120f) * 44f, 0f, _maxScroll);
                    Render();
                }
                return 0;
            }
            case WM_KEYDOWN:
            {
                uint vk = (uint)(wParam.ToUInt64() & 0xFFFF);
                if (vk == VK_ESCAPE)
                {
                    if (_kind == TaskbarPopoutKind.StartMenu && !string.IsNullOrEmpty(_searchQuery))
                    {
                        _searchQuery = string.Empty;
                        _scrollOffset = 0f;
                        _selectedResultIndex = 0;
                        Render();
                    }
                    else
                    {
                        Hide();
                    }
                    return 0;
                }

                if (_kind == TaskbarPopoutKind.StartMenu)
                {
                    var filtered = FilterStartApps(_taskbarService.GetStartMenuApps(), _searchQuery);
                    if (vk == VK_BACK && _searchQuery.Length > 0)
                    {
                        _searchQuery = _searchQuery[..^1];
                        _scrollOffset = 0f;
                        _selectedResultIndex = 0;
                        Render();
                    }
                    else if (vk == VK_DOWN && filtered.Count > 0)
                    {
                        _selectedResultIndex = Math.Min(filtered.Count - 1, _selectedResultIndex + 1);
                        Render();
                    }
                    else if (vk == VK_UP && filtered.Count > 0)
                    {
                        _selectedResultIndex = Math.Max(0, _selectedResultIndex - 1);
                        Render();
                    }
                    else if (vk == VK_RETURN && filtered.Count > 0)
                    {
                        int idx = Math.Clamp(_selectedResultIndex, 0, filtered.Count - 1);
                        _taskbarService.LaunchStartMenuApp(filtered[idx]);
                        Hide();
                    }
                }
                return 0;
            }
            case WM_CHAR:
            {
                if (_kind == TaskbarPopoutKind.StartMenu)
                {
                    char ch = (char)(wParam.ToUInt64() & 0xFFFF);
                    if (!char.IsControl(ch) && _searchQuery.Length < 48)
                    {
                        _searchQuery += ch;
                        _scrollOffset = 0f;
                        _selectedResultIndex = 0;
                        Render();
                    }
                }
                return 0;
            }
            case WM_DISPLAYCHANGE:
            {
                if (_visible) Render(refreshBackdrop: true);
                return 0;
            }
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void HandleClick(float lx, float ly)
    {
        for (int i = _hits.Count - 1; i >= 0; i--)
        {
            PopoutHit hit = _hits[i];
            if (!hit.Bounds.Contains(lx, ly))
            {
                continue;
            }

            switch (hit.Kind)
            {
                case PopoutActionKind.LaunchStartApp when hit.StartApp is not null:
                    _taskbarService.LaunchStartMenuApp(hit.StartApp);
                    Hide();
                    return;
                case PopoutActionKind.LaunchTaskbarItem when hit.DockItem is not null:
                    _taskbarService.ActivateOrLaunch(hit.DockItem);
                    Hide();
                    return;
                case PopoutActionKind.ClearSearch:
                    _searchQuery = string.Empty;
                    _scrollOffset = 0f;
                    _selectedResultIndex = 0;
                    Render();
                    return;
                case PopoutActionKind.OpenSettings:
                    Hide();
                    OpenSettingsRequested?.Invoke();
                    return;
                case PopoutActionKind.TogglePowerMenu:
                    _powerMenuOpen = !_powerMenuOpen;
                    Render();
                    return;
                case PopoutActionKind.ExecutePower:
                    Hide();
                    _taskbarService.ExecutePowerAction(hit.PowerAction);
                    return;
                case PopoutActionKind.MediaPrev:
                    MediaPreviousRequested?.Invoke();
                    return;
                case PopoutActionKind.MediaPlayPause:
                    MediaPlayPauseRequested?.Invoke();
                    return;
                case PopoutActionKind.MediaNext:
                    MediaNextRequested?.Invoke();
                    return;
                case PopoutActionKind.FocusToggle:
                    FocusToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.ToggleWifi:
                    WifiToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.ToggleBluetooth:
                    BluetoothToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.ToggleDnd:
                    DndToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.ToggleNightLight:
                    NightLightToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.ToggleMute:
                    VolumeMuteToggleRequested?.Invoke();
                    return;
                case PopoutActionKind.SetPowerMode:
                    PowerModeSetRequested?.Invoke(hit.PowerProfile);
                    return;
                case PopoutActionKind.PrevMonth:
                    _viewedMonth = _viewedMonth.AddMonths(-1);
                    Render();
                    return;
                case PopoutActionKind.NextMonth:
                    _viewedMonth = _viewedMonth.AddMonths(1);
                    Render();
                    return;
                case PopoutActionKind.JumpToday:
                    _viewedMonth = new DateTime(DateTime.Now.Year, DateTime.Now.Month, 1);
                    _selectedDate = DateTime.Today;
                    Render();
                    return;
                case PopoutActionKind.SelectCalendarDate:
                    _selectedDate = hit.DateValue;
                    Render();
                    return;
                case PopoutActionKind.OpenNotifications:
                    Hide();
                    NotificationsOpenRequested?.Invoke();
                    return;
            }
        }
    }

    private void EnsureFonts(string requestedFamily)
    {
        string normalized = string.IsNullOrWhiteSpace(requestedFamily) ? "Segoe UI" : requestedFamily.Trim();
        if (_titleFont is not null && string.Equals(_fontFamilyName, normalized, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _fontFamilyName = normalized;
        _titleFont?.Dispose();
        _sectionFont?.Dispose();
        _bodyFont?.Dispose();
        _smallFont?.Dispose();
        _tinyFont?.Dispose();
        _regularTypeface?.Dispose();
        _mediumTypeface?.Dispose();
        _semiboldTypeface?.Dispose();

        _regularTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.Normal, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _mediumTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.Medium, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);
        _semiboldTypeface = SKTypeface.FromFamilyName(normalized, SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright);

        _titleFont = new SKFont(_semiboldTypeface, 16f) { Subpixel = true };
        _sectionFont = new SKFont(_semiboldTypeface, 12.5f) { Subpixel = true };
        _bodyFont = new SKFont(_mediumTypeface, 12f) { Subpixel = true };
        _smallFont = new SKFont(_mediumTypeface, 11f) { Subpixel = true };
        _tinyFont = new SKFont(_regularTypeface, 10f) { Subpixel = true };
    }

    private static string TruncateText(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth)
        {
            return text;
        }

        const string ellipsis = "...";
        int lo = 0;
        int hi = text.Length;
        while (lo < hi)
        {
            int mid = (lo + hi + 1) / 2;
            if (font.MeasureText(text[..mid] + ellipsis) <= maxWidth) lo = mid;
            else hi = mid - 1;
        }
        return lo > 0 ? text[..lo].TrimEnd() + ellipsis : ellipsis;
    }

    private unsafe void CaptureBackdropBehindPopout(int physW, int physH)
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

            ReleaseBackdropImages();
            _sharpBackdrop = bgSurface.Snapshot();
            int blurRadius = _config.ThemePreset == NotchThemePreset.Glass ? Math.Max(8, _config.GlassBlurRadius) : _config.GlassBlurRadius;
            _softBackdrop = LiquidGlassSurface.BuildBlurredBackdrop(_sharpBackdrop, blurRadius);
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
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    private void CreateHostWindow()
    {
        var wndClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            style = 0,
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(0, IDC_ARROW),
            lpszClassName = "MyNotchTaskbarPopout"
        };
        RegisterClassEx(ref wndClass);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST,
            "MyNotchTaskbarPopout",
            "MyNotch Taskbar Popout",
            WS_POPUP,
            0, 0, 100, 100,
            0, 0, wndClass.hInstance, 0);
    }

    private void EnsureMouseTracking()
    {
        if (!_trackingMouse && _hwnd != 0)
        {
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = _hwnd,
                dwHoverTime = 0
            };
            if (TrackMouseEvent(ref tme)) _trackingMouse = true;
        }
    }

    private bool EnsureOutputBuffer(int width, int height)
    {
        if (_memDc != 0 && _dibBitmap != 0 && width == _bufW && height == _bufH) return true;
        ReleaseOutputBuffer();
        return CreateDib(width, height, out _memDc, out _dibBitmap, out _oldBitmap, out _dibBits, out _bufW, out _bufH);
    }

    private bool EnsureBackdropBuffer(int width, int height)
    {
        if (_bgDc != 0 && _bgBitmap != 0 && width == _bgW && height == _bgH) return true;
        ReleaseBackdropBuffer();
        return CreateDib(width, height, out _bgDc, out _bgBitmap, out _bgOldBitmap, out _bgBits, out _bgW, out _bgH);
    }

    private static bool CreateDib(int width, int height, out nint dc, out nint bmp, out nint oldBmp, out nint bits, out int outW, out int outH)
    {
        dc = 0; bmp = 0; oldBmp = 0; bits = 0; outW = 0; outH = 0;
        nint screenDc = GetDC(0);
        try
        {
            dc = CreateCompatibleDC(screenDc);
            if (dc == 0) return false;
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
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    private void ReleaseOutputBuffer()
    {
        if (_memDc != 0 && _oldBitmap != 0) { SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
        if (_dibBitmap != 0) { DeleteObject(_dibBitmap); _dibBitmap = 0; }
        if (_memDc != 0) { DeleteDC(_memDc); _memDc = 0; }
        _dibBits = 0; _bufW = 0; _bufH = 0;
    }

    private void ReleaseBackdropImages()
    {
        _sharpBackdrop?.Dispose();
        _sharpBackdrop = null;
        _softBackdrop?.Dispose();
        _softBackdrop = null;
    }

    private void ReleaseBackdropBuffer()
    {
        ReleaseBackdropImages();
        if (_bgDc != 0 && _bgOldBitmap != 0) { SelectObject(_bgDc, _bgOldBitmap); _bgOldBitmap = 0; }
        if (_bgBitmap != 0) { DeleteObject(_bgBitmap); _bgBitmap = 0; }
        if (_bgDc != 0) { DeleteDC(_bgDc); _bgDc = 0; }
        _bgBits = 0; _bgW = 0; _bgH = 0;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _clockTimer.Stop();
        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
            _hwnd = 0;
        }
        ReleaseOutputBuffer();
        ReleaseBackdropBuffer();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        _imagePaint.Dispose();
        _textPaint.Dispose();
        _shadowLight.Dispose();
        _shadowDark.Dispose();
        _titleFont.Dispose();
        _sectionFont.Dispose();
        _bodyFont.Dispose();
        _smallFont.Dispose();
        _tinyFont.Dispose();
        _regularTypeface?.Dispose();
        _mediumTypeface?.Dispose();
        _semiboldTypeface?.Dispose();
    }

    private static short GetSignedLoWord(nint lp) => unchecked((short)(lp.ToInt64() & 0xFFFF));
    private static short GetSignedHiWord(nint lp) => unchecked((short)((lp.ToInt64() >> 16) & 0xFFFF));

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const uint ULW_ALPHA = 0x00000002;
    private const uint TME_LEAVE = 0x00000002;
    private const uint SRCCOPY = 0x00CC0020;
    private const uint WDA_NONE = 0x00000000;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x00000011;
    private const uint IDC_ARROW = 32512;
    private const ushort WA_INACTIVE = 0;
    private const uint WM_ACTIVATE = 0x0006;
    private const uint WM_DISPLAYCHANGE = 0x007E;
    private const uint WM_KEYDOWN = 0x0100;
    private const uint WM_CHAR = 0x0102;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSEWHEEL = 0x020A;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint VK_BACK = 0x08;
    private const uint VK_RETURN = 0x0D;
    private const uint VK_ESCAPE = 0x1B;
    private const uint VK_UP = 0x26;
    private const uint VK_DOWN = 0x28;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)] private struct WNDCLASSEX { public uint cbSize, style; public nint lpfnWndProc; public int cbClsExtra, cbWndExtra; public nint hInstance, hIcon, hCursor, hbrBackground; public string? lpszMenuName; public string lpszClassName; public nint hIconSm; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? lpModuleName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX lpwcx);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint dwExStyle, string lpClassName, string lpWindowName, uint dwStyle, int x, int y, int nWidth, int nHeight, nint hWndParent, nint hMenu, nint hInstance, nint lpParam);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hWnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hWnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hWnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint hInstance, uint lpCursorName);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT lpEventTrack);
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern bool GetWindowDisplayAffinity(nint hwnd, out uint pdwAffinity);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
}
