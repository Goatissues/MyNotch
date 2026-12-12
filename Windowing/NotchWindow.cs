using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Windows.Media;
using MyNotch.Models;
using MyNotch.Rendering;
using MyNotch.Services;

namespace MyNotch.Windowing;

/// <summary>
/// Borderless topmost Win32 window that hosts the DirectComposition notch surface,
/// handles region-based click-through, interactive controls, and DWM-synced animations.
/// </summary>
public sealed class NotchWindow : IDisposable
{
    private const uint WS_POPUP = 0x80000000;
    private const uint WS_VISIBLE = 0x10000000;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint WS_EX_NOREDIRECTIONBITMAP = 0x00200000;

    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_NOZORDER = 0x0004;

    private const uint WM_DESTROY = 0x0002;
    private const uint WM_NCHITTEST = 0x0084;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONDOWN = 0x0201;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_RBUTTONUP = 0x0205;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_CAPTURECHANGED = 0x0215;
    private const uint WM_TIMER = 0x0113;
    private const uint WM_DPICHANGED = 0x02E0;
    private const uint WM_DISPLAYCHANGE = 0x007E;

    private const nint HTCLIENT = 1;

    private const nuint TIMER_COLLAPSE = 2;
    private const nuint TIMER_PROGRESS = 3;

    private readonly WndProcDelegate _wndProc;
    private readonly nint _hwnd;
    private readonly NotchRenderer _renderer;

    private NotchConfig _config;
    private MediaState _mediaState = MediaState.Empty;
    private NotchHitLayout _hitLayout;
    private NotchControlId _hoveredControl = NotchControlId.None;
    private NotchControlId _pressedControl = NotchControlId.None;
    private float? _scrubPreviewRatio;

    private float _dpiScale;
    private float _currentW;
    private float _currentH;
    private float _currentR;
    private bool _isExpanded;
    private bool _pinnedExpanded;
    private bool _isAnimating;
    private bool _trackingMouse;
    private bool _progressTimerRunning;
    private bool _disposed;
    private long _lastTickTimestamp;
    private (int Left, int Top, int Right, int Bottom, int Radius, bool IsNotch)? _inputRegionKey;

    public event Action? SettingsRequested;
    public event Action? PlayPauseRequested;
    public event Action? NextRequested;
    public event Action? PreviousRequested;
    public event Action<float>? SeekRequested;

    public nint Handle => _hwnd;

    public NotchWindow(NotchConfig config)
    {
        _config = config.Clone();
        _currentW = _config.CollapsedWidth;
        _currentH = _config.CollapsedHeight;
        _currentR = _config.CollapsedRadius;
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
        var (winX, winY, winW, winH) = ComputeWindowBounds(_config, _dpiScale);

        _hwnd = CreateWindowEx(
            WS_EX_TOPMOST | WS_EX_TOOLWINDOW | WS_EX_NOACTIVATE | WS_EX_NOREDIRECTIONBITMAP,
            wc.lpszClassName,
            "MyNotch",
            WS_POPUP | WS_VISIBLE,
            winX, winY, winW, winH,
            0, 0, wc.hInstance, 0);

        _dpiScale = GetWindowDpiScale(_hwnd);
        var adjusted = ComputeWindowBounds(_config, _dpiScale);
        if (adjusted.Width != winW || adjusted.Height != winH || adjusted.X != winX || adjusted.Y != winY)
        {
            SetWindowPos(_hwnd, 0, adjusted.X, adjusted.Y, adjusted.Width, adjusted.Height, SWP_NOZORDER | SWP_NOACTIVATE);
            winW = adjusted.Width;
            winH = adjusted.Height;
        }

        _renderer = new NotchRenderer(_hwnd, winW, winH);
        UpdateInputRegion();
        RenderCurrentFrame();
    }

    public void UpdateConfig(NotchConfig newConfig)
    {
        _config = newConfig.Clone();
        _config.Normalize();
        if (!_isAnimating)
        {
            _currentW = _isExpanded ? _config.ExpandedWidth : _config.CollapsedWidth;
            _currentH = _isExpanded ? _config.ExpandedHeight : _config.CollapsedHeight;
            _currentR = _isExpanded ? _config.ExpandedRadius : _config.CollapsedRadius;
        }

        RepositionAndResize();
        RenderCurrentFrame();
    }

    public void UpdateMediaState(MediaState mediaState)
    {
        _mediaState = mediaState;
        UpdateProgressTimerState();
        RenderCurrentFrame();
    }

    public void SetPinnedExpanded(bool pinned)
    {
        _pinnedExpanded = pinned;
        if (pinned)
        {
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
        _dpiScale = GetWindowDpiScale(_hwnd);
        var (winX, winY, winW, winH) = ComputeWindowBounds(_config, _dpiScale);
        SetWindowPos(_hwnd, 0, winX, winY, winW, winH, SWP_NOZORDER | SWP_NOACTIVATE);
        _renderer.Resize(winW, winH);
        _inputRegionKey = null;
    }

    private static (int X, int Y, int Width, int Height) ComputeWindowBounds(NotchConfig config, float dpiScale)
    {
        RECT monitor = GetPrimaryMonitorBounds();
        int winW = Math.Max(1, (int)MathF.Ceiling(config.MaxLogicalWidth * dpiScale));
        int winH = Math.Max(1, (int)MathF.Ceiling(config.MaxLogicalHeight * dpiScale));
        int offsetX = (int)MathF.Round(config.HorizontalOffset * dpiScale);
        int startX = monitor.Left + ((monitor.Right - monitor.Left - winW) / 2) + offsetX;
        startX = Math.Clamp(startX, monitor.Left - winW + 32, monitor.Right - 32);
        return (startX, monitor.Top, winW, winH);
    }

    private static RECT GetPrimaryMonitorBounds()
    {
        nint monitor = MonitorFromPoint(new POINT { X = 0, Y = 0 }, 1); // MONITOR_DEFAULTTOPRIMARY
        var info = new MONITORINFO { Size = Marshal.SizeOf<MONITORINFO>() };
        if (monitor != 0 && GetMonitorInfo(monitor, ref info))
        {
            return info.Monitor;
        }

        return new RECT { Left = 0, Top = 0, Right = GetSystemMetrics(0), Bottom = GetSystemMetrics(1) };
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
                return HTCLIENT;

            case WM_MOUSEMOVE:
            {
                KillTimer(hwnd, TIMER_COLLAPSE);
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

                SetExpanded(true);

                var (lx, ly) = ExtractLogicalPoint(lParam);
                if (_pressedControl == NotchControlId.Progress)
                {
                    _scrubPreviewRatio = ComputeScrubRatio(lx);
                    RenderCurrentFrame();
                }
                else
                {
                    NotchControlId hovered = HitTestControl(lx, ly);
                    if (hovered != _hoveredControl)
                    {
                        _hoveredControl = hovered;
                        RenderCurrentFrame();
                    }
                }
                return 0;
            }

            case WM_LBUTTONDOWN:
            {
                var (lx, ly) = ExtractLogicalPoint(lParam);
                NotchControlId hit = HitTestControl(lx, ly);
                if (hit != NotchControlId.None)
                {
                    _pressedControl = hit;
                    SetCapture(hwnd);
                    if (hit == NotchControlId.Progress)
                    {
                        _scrubPreviewRatio = ComputeScrubRatio(lx);
                    }
                    RenderCurrentFrame();
                }
                return 0;
            }

            case WM_LBUTTONUP:
            {
                if (_pressedControl != NotchControlId.None)
                {
                    var (lx, ly) = ExtractLogicalPoint(lParam);
                    NotchControlId pressed = _pressedControl;
                    float? scrubRatio = _scrubPreviewRatio;

                    _pressedControl = NotchControlId.None;
                    _scrubPreviewRatio = null;
                    ReleaseCapture();

                    if (pressed == NotchControlId.Progress)
                    {
                        float target = scrubRatio ?? ComputeScrubRatio(lx);
                        SeekRequested?.Invoke(target);
                    }
                    else if (HitTestControl(lx, ly) == pressed)
                    {
                        DispatchControlAction(pressed);
                    }

                    _hoveredControl = HitTestControl(lx, ly);
                    RenderCurrentFrame();
                }
                return 0;
            }

            case WM_CAPTURECHANGED:
                if (_pressedControl != NotchControlId.None)
                {
                    _pressedControl = NotchControlId.None;
                    _scrubPreviewRatio = null;
                    RenderCurrentFrame();
                }
                return 0;

            case WM_MOUSELEAVE:
                _trackingMouse = false;
                if (_hoveredControl != NotchControlId.None)
                {
                    _hoveredControl = NotchControlId.None;
                    RenderCurrentFrame();
                }
                if (!_pinnedExpanded && _pressedControl == NotchControlId.None)
                {
                    SetTimer(hwnd, TIMER_COLLAPSE, (uint)Math.Clamp(_config.CollapseDelayMs, 0, 5000), 0);
                }
                return 0;

            case WM_RBUTTONUP:
                SettingsRequested?.Invoke();
                return 0;

            case WM_TIMER:
                if (wParam == TIMER_COLLAPSE)
                {
                    KillTimer(hwnd, TIMER_COLLAPSE);
                    SetExpanded(false);
                }
                else if (wParam == TIMER_PROGRESS)
                {
                    if (_isExpanded && _mediaState.HasSession && _mediaState.IsPlaying)
                    {
                        RenderCurrentFrame();
                    }
                    else
                    {
                        UpdateProgressTimerState();
                    }
                }
                return 0;

            case WM_DPICHANGED:
                ApplyDpiChange(wParam, lParam);
                RenderCurrentFrame();
                return 0;

            case WM_DISPLAYCHANGE:
                RepositionAndResize();
                RenderCurrentFrame();
                return 0;

            case WM_DESTROY:
                return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private (float X, float Y) ExtractLogicalPoint(nint lParam)
    {
        int px = (short)(lParam.ToInt64() & 0xFFFF);
        int py = (short)((lParam.ToInt64() >> 16) & 0xFFFF);
        return (px / _dpiScale, py / _dpiScale);
    }

    private NotchControlId HitTestControl(float lx, float ly)
    {
        if (!_hitLayout.IsInteractive || !_mediaState.HasSession)
        {
            return NotchControlId.None;
        }

        if (_hitLayout.PlayPauseButton.Contains(lx, ly) && _mediaState.CanPlayPause) return NotchControlId.PlayPause;
        if (_hitLayout.PreviousButton.Contains(lx, ly) && _mediaState.CanPrevious) return NotchControlId.Previous;
        if (_hitLayout.NextButton.Contains(lx, ly) && _mediaState.CanNext) return NotchControlId.Next;
        if (_hitLayout.ProgressHitBox.Contains(lx, ly) && _mediaState.CanSeek)
        {
            return NotchControlId.Progress;
        }

        return NotchControlId.None;
    }

    private float ComputeScrubRatio(float lx)
    {
        float width = _hitLayout.ProgressTrack.Width;
        if (width <= 1f)
        {
            return 0f;
        }

        return Math.Clamp((lx - _hitLayout.ProgressTrack.Left) / width, 0f, 1f);
    }

    private void DispatchControlAction(NotchControlId control)
    {
        switch (control)
        {
            case NotchControlId.PlayPause:
                PlayPauseRequested?.Invoke();
                break;
            case NotchControlId.Next:
                NextRequested?.Invoke();
                break;
            case NotchControlId.Previous:
                PreviousRequested?.Invoke();
                break;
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
        if (!_isExpanded)
        {
            _hoveredControl = NotchControlId.None;
        }

        UpdateProgressTimerState();

        if (!_isAnimating)
        {
            _isAnimating = true;
            _lastTickTimestamp = Stopwatch.GetTimestamp();
            CompositionTarget.Rendering += OnCompositionRendering;
        }
    }

    private void UpdateProgressTimerState()
    {
        bool shouldRun = !_disposed && _isExpanded && _mediaState.HasSession && _mediaState.IsPlaying;
        if (shouldRun && !_progressTimerRunning)
        {
            _progressTimerRunning = true;
            SetTimer(_hwnd, TIMER_PROGRESS, 250, 0);
        }
        else if (!shouldRun && _progressTimerRunning)
        {
            _progressTimerRunning = false;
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
        _lastTickTimestamp = now;
        dt = Math.Clamp(dt, 0.001f, 0.05f);

        float smoothing = Math.Clamp(_config.Smoothing, 0.05f, 0.9f);
        float alpha = 1f - MathF.Pow(1f - smoothing, dt * 60f);

        float targetW = _isExpanded ? _config.ExpandedWidth : _config.CollapsedWidth;
        float targetH = _isExpanded ? _config.ExpandedHeight : _config.CollapsedHeight;
        float targetR = _isExpanded ? _config.ExpandedRadius : _config.CollapsedRadius;

        _currentW += (targetW - _currentW) * alpha;
        _currentH += (targetH - _currentH) * alpha;
        _currentR += (targetR - _currentR) * alpha;

        if (MathF.Abs(targetW - _currentW) < 0.35f && MathF.Abs(targetH - _currentH) < 0.35f)
        {
            _currentW = targetW;
            _currentH = targetH;
            _currentR = targetR;
            _isAnimating = false;
            CompositionTarget.Rendering -= OnCompositionRendering;
        }

        RenderCurrentFrame();
    }

    private void RenderCurrentFrame()
    {
        UpdateInputRegion();
        float denom = _config.ExpandedWidth - _config.CollapsedWidth;
        float progress = MathF.Abs(denom) < 0.01f
            ? (_isExpanded ? 1f : 0f)
            : (_currentW - _config.CollapsedWidth) / denom;

        var frame = new NotchRenderFrame(
            _config.Mode,
            _currentW,
            _currentH,
            _currentR,
            _config.EffectiveTopMargin,
            _dpiScale,
            Math.Clamp(progress, 0f, 1f),
            _config.BackgroundColor,
            _config.BorderColor,
            _config.AccentColor,
            _config.TextColor,
            _mediaState,
            _hoveredControl,
            _pressedControl,
            _scrubPreviewRatio);

        _hitLayout = _renderer.Render(frame);
    }

    private void UpdateInputRegion()
    {
        if (_hwnd == 0 || _dpiScale <= 0f)
        {
            return;
        }

        int left = (int)MathF.Floor(((_config.MaxLogicalWidth - _currentW) / 2f) * _dpiScale);
        int top = (int)MathF.Floor(_config.EffectiveTopMargin * _dpiScale);
        int right = (int)MathF.Ceiling(left + _currentW * _dpiScale);
        int bottom = (int)MathF.Ceiling(top + _currentH * _dpiScale);
        float radius = Math.Clamp(_currentR, 0f, MathF.Min(_currentW, _currentH) / 2f);
        int radiusPx = (int)MathF.Round(radius * _dpiScale);
        var key = (Left: left, Top: top, Right: right, Bottom: bottom, Radius: radiusPx, IsNotch: _config.Mode == IslandMode.Notch);
        if (_inputRegionKey == key)
        {
            return;
        }

        nint region = CreateRoundRectRgn(left, top, right, bottom, radiusPx * 2, radiusPx * 2);
        if (region == 0)
        {
            return;
        }

        if (key.IsNotch && radiusPx > 0)
        {
            nint topRect = CreateRectRgn(left, top, right, top + radiusPx);
            if (topRect != 0)
            {
                CombineRgn(region, region, topRect, 2); // RGN_OR: square top corners, rounded bottom corners.
                DeleteObject(topRect);
            }
        }

        if (SetWindowRgn(_hwnd, region, true) != 0)
        {
            _inputRegionKey = key;
        }
        else
        {
            DeleteObject(region);
            AppLog.Write("SetWindowRgn failed", Marshal.GetLastWin32Error());
        }
    }

    private void ApplyDpiChange(nuint wParam, nint lParam)
    {
        uint newDpi = (uint)((wParam.ToUInt64() >> 16) & 0xFFFF);
        _dpiScale = newDpi > 0 ? newDpi / 96f : GetWindowDpiScale(_hwnd);

        var suggested = Marshal.PtrToStructure<RECT>(lParam);
        int width = Math.Max(1, (int)MathF.Ceiling(_config.MaxLogicalWidth * _dpiScale));
        int height = Math.Max(1, (int)MathF.Ceiling(_config.MaxLogicalHeight * _dpiScale));
        SetWindowPos(
            _hwnd,
            0,
            suggested.Left,
            suggested.Top,
            width,
            height,
            SWP_NOZORDER | SWP_NOACTIVATE);
        _renderer.Resize(width, height);
        _inputRegionKey = null;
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
        KillTimer(_hwnd, TIMER_COLLAPSE);
        KillTimer(_hwnd, TIMER_PROGRESS);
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
    private struct MONITORINFO
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string? cls, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint insertAfter, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int index);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT point, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Auto)] private static extern bool GetMonitorInfo(nint monitor, ref MONITORINFO info);
    [DllImport("user32.dll")] private static extern bool ScreenToClient(nint hwnd, ref POINT pt);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [DllImport("user32.dll")] private static extern nuint SetTimer(nint hwnd, nuint id, uint ms, nint proc);
    [DllImport("user32.dll")] private static extern bool KillTimer(nint hwnd, nuint id);
    [DllImport("user32.dll")] private static extern nint SetCapture(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ReleaseCapture();
    [DllImport("user32.dll", SetLastError = true)] private static extern nint CreateRectRgn(int left, int top, int right, int bottom);
    [DllImport("gdi32.dll", SetLastError = true)] private static extern nint CreateRoundRectRgn(int left, int top, int right, int bottom, int widthEllipse, int heightEllipse);
    [DllImport("gdi32.dll")] private static extern int CombineRgn(nint dest, nint src1, nint src2, int mode);
    [DllImport("user32.dll", SetLastError = true)] private static extern int SetWindowRgn(nint hwnd, nint region, bool redraw);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint handle);
    [DllImport("user32.dll")] private static extern uint GetDpiForSystem();
    [DllImport("user32.dll")] private static extern uint GetDpiForWindow(nint hwnd);
}
