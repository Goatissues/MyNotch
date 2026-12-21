using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Text;
using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Detects fullscreen D3D games and fullscreen borderless/video windows on the notch's target monitor.
/// </summary>
public sealed class FullscreenMonitorService : IDisposable
{
    private const uint QUNS_BUSY = 2;
    private const uint QUNS_RUNNING_D3D_FULL_SCREEN = 3;
    private const uint QUNS_PRESENTATION_MODE = 4;
    private const uint EVENT_SYSTEM_FOREGROUND = 0x0003;
    private const uint EVENT_SYSTEM_MOVESIZESTART = 0x000A;
    private const uint EVENT_SYSTEM_MINIMIZESTART = 0x0016;
    private const uint EVENT_OBJECT_LOCATIONCHANGE = 0x800B;
    private const uint WINEVENT_OUTOFCONTEXT = 0x0000;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private const uint GW_HWNDNEXT = 2;
    private const int GWL_EXSTYLE = -20;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint DWMWA_EXTENDED_FRAME_BOUNDS = 9;
    private const uint DWMWA_CLOAKED = 14;
    private const int VK_LBUTTON = 0x01;

    private readonly DispatcherTimer _timer;
    private readonly WinEventProc _foregroundProc;
    private readonly int _ownPid = Environment.ProcessId;
    private readonly StringBuilder _classBuffer = new(128);

    private NotchConfig _config = new();
    private nint _foregroundHook;
    private nint _moveHook;
    private nint _locationHook;
    private long _fullscreenExitCandidateTicks;
    private long _overlapExitCandidateTicks;
    private long _lastLocationEvalTicks;
    private long _lastTopmostPingTicks;
    private Func<IReadOnlyList<(int Left, int Top, int Right, int Bottom)>>? _extraRectsProvider;
    private bool _disposed;

    public bool IsFullscreenActive { get; private set; }
    public bool IsTrueFullscreenActive { get; private set; }
    public bool IsOverlappedActive { get; private set; }

    public event Action<bool>? FullscreenChanged;
    public event Action<bool>? TrueFullscreenChanged;
    public event Action<bool>? OverlapChanged;
    public event Action? FullscreenEnsureTopmostRequested;

    public void SetExtraWindowRectsProvider(Func<IReadOnlyList<(int Left, int Top, int Right, int Bottom)>>? provider)
        => _extraRectsProvider = provider;

    public FullscreenMonitorService(Dispatcher dispatcher)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(80)
        };
        _timer.Tick += (_, _) => EvaluateNow();
        _foregroundProc = OnForegroundWindowChanged;
    }

    public void UpdateConfig(NotchConfig config)
    {
        _config = config.Clone();

        if (_disposed)
        {
            return;
        }

        if (_config.FullscreenBehavior == FullscreenBehavior.ShowNormal)
        {
            _fullscreenExitCandidateTicks = 0;
            SetFullscreenActive(false);
        }

        HookForegroundEvents();
        EvaluateNow();
        if (!_timer.IsEnabled)
        {
            _timer.Start();
        }
    }

    public void EvaluateNow()
    {
        if (_disposed)
        {
            return;
        }

        bool fgIsScreenshot = IsForegroundScreenshotOverlay();
        if (fgIsScreenshot)
        {
            // Never alter fullscreen/overlap state or steal Z-order above ScreenClippingHost / Snipping Tool overlays
            return;
        }

        EvaluateOverlap();

        if (_config.FullscreenBehavior == FullscreenBehavior.ShowNormal)
        {
            return;
        }

        bool detected = DetectFullscreen(out bool trueFullscreen);
        if (detected)
        {
            _fullscreenExitCandidateTicks = 0;
            bool wasActive = IsFullscreenActive;
            SetFullscreenState(true, trueFullscreen);
            long nowTicks = Stopwatch.GetTimestamp();
            if (!wasActive || (nowTicks - _lastTopmostPingTicks) / (double)Stopwatch.Frequency >= 2.5)
            {
                _lastTopmostPingTicks = nowTicks;
                FullscreenEnsureTopmostRequested?.Invoke();
            }
            return;
        }

        if (!IsFullscreenActive && !IsTrueFullscreenActive)
        {
            _fullscreenExitCandidateTicks = 0;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_fullscreenExitCandidateTicks == 0)
        {
            _fullscreenExitCandidateTicks = now;
        }
        else if ((now - _fullscreenExitCandidateTicks) / (double)Stopwatch.Frequency >= 0.14)
        {
            _fullscreenExitCandidateTicks = 0;
            SetFullscreenState(false, false);
        }
    }

    private void SetFullscreenActive(bool active)
    {
        SetFullscreenState(active, active && IsTrueFullscreenActive);
    }

    private void SetFullscreenState(bool active, bool trueFullscreen)
    {
        bool notchChanged = IsFullscreenActive != active;
        bool trueChanged = IsTrueFullscreenActive != trueFullscreen;
        if (!notchChanged && !trueChanged)
        {
            return;
        }

        IsFullscreenActive = active;
        IsTrueFullscreenActive = trueFullscreen;
        if (notchChanged)
        {
            FullscreenChanged?.Invoke(active);
        }
        if (trueChanged)
        {
            TrueFullscreenChanged?.Invoke(trueFullscreen);
        }
    }

    private void EvaluateOverlap()
    {
        bool overlappedNow = DetectWindowOverlap();
        if (overlappedNow)
        {
            _overlapExitCandidateTicks = 0;
            SetOverlappedState(true);
            return;
        }

        if (!IsOverlappedActive)
        {
            _overlapExitCandidateTicks = 0;
            return;
        }

        long now = Stopwatch.GetTimestamp();
        if (_overlapExitCandidateTicks == 0)
        {
            _overlapExitCandidateTicks = now;
        }
        else if ((now - _overlapExitCandidateTicks) / (double)Stopwatch.Frequency >= 0.26)
        {
            _overlapExitCandidateTicks = 0;
            SetOverlappedState(false);
        }
    }

    private void SetOverlappedState(bool overlapped)
    {
        if (IsOverlappedActive == overlapped) return;
        IsOverlappedActive = overlapped;
        OverlapChanged?.Invoke(overlapped);
    }

    private bool DetectWindowOverlap()
    {
        DisplayMonitorInfo targetMonitor = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        RECT box = GetNotchCollisionRect(targetMonitor);

        if (_extraRectsProvider is not null)
        {
            foreach (var r in _extraRectsProvider())
            {
                if (r.Right > box.Left && r.Left < box.Right && r.Bottom > box.Top && r.Top < box.Bottom)
                {
                    return true;
                }
            }
        }

        bool isDraggingWithMouse = (GetAsyncKeyState(VK_LBUTTON) & 0x8000) != 0;
        nint fg = GetForegroundWindow();

        nint current = GetTopWindow(0);
        int scanned = 0;
        while (current != 0 && scanned < 96)
        {
            scanned++;
            if (IsCandidateFullscreenWindow(current, out uint pid) &&
                !IsProcessExcluded(pid) &&
                TryGetVisibleFrameRect(current, out RECT rect))
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                if (w >= 100 && h >= 48 && IsWindowOnMonitor(current, targetMonitor))
                {
                    if (rect.Right > box.Left && rect.Left < box.Right && rect.Bottom > box.Top && rect.Top < box.Bottom)
                    {
                        return true;
                    }

                    // Snap-Layouts & smooth drag clearance: collapse slightly early when dragging toward top center
                    if (isDraggingWithMouse && current == fg &&
                        rect.Top <= targetMonitor.Top + 20 &&
                        rect.Right > box.Left - 80 && rect.Left < box.Right + 80)
                    {
                        return true;
                    }
                }
            }
            current = GetWindow(current, GW_HWNDNEXT);
        }

        return false;
    }

    private RECT GetNotchCollisionRect(DisplayMonitorInfo monitor)
    {
        float dpi = monitor.DpiScale > 0f ? monitor.DpiScale : 1f;
        int winW = Math.Max(1, (int)MathF.Ceiling(_config.MaxLogicalWidth * dpi));
        int offsetX = (int)MathF.Round(_config.HorizontalOffset * dpi);
        int edgeMargin = (int)MathF.Round(12f * dpi);

        int baseX = _config.Placement switch
        {
            NotchPlacement.Left => monitor.Left + edgeMargin,
            NotchPlacement.Right => monitor.Right - winW - edgeMargin,
            _ => monitor.Left + ((monitor.Width - winW) / 2)
        };
        int startX = Math.Clamp(baseX + offsetX, monitor.Left - winW + 40, monitor.Right - 40);

        float pillW = _config.EffectiveCollapsedWidth * dpi;
        float pillH = _config.EffectiveCollapsedHeight * dpi;
        float topMargin = _config.EffectiveTopMargin * dpi;
        int left = startX + (int)MathF.Round((winW - pillW) * 0.5f) - 8;
        int top = monitor.Top + (int)MathF.Round(topMargin) - 2;
        int right = left + (int)MathF.Ceiling(pillW) + 16;
        int bottom = top + (int)MathF.Ceiling(pillH) + 8;
        return new RECT { Left = left, Top = top, Right = right, Bottom = bottom };
    }

    private static bool TryGetVisibleFrameRect(nint hwnd, out RECT rect)
    {
        if (DwmGetWindowAttributeRect(hwnd, DWMWA_EXTENDED_FRAME_BOUNDS, out rect, Marshal.SizeOf<RECT>()) == 0 &&
            rect.Right > rect.Left && rect.Bottom > rect.Top)
        {
            return true;
        }
        return GetWindowRect(hwnd, out rect);
    }

    private void HookForegroundEvents()
    {
        if (_foregroundHook == 0)
        {
            _foregroundHook = SetWinEventHook(
                EVENT_SYSTEM_FOREGROUND,
                EVENT_SYSTEM_FOREGROUND,
                0,
                _foregroundProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT);
        }
        if (_moveHook == 0)
        {
            _moveHook = SetWinEventHook(
                EVENT_SYSTEM_MOVESIZESTART,
                EVENT_SYSTEM_MINIMIZESTART,
                0,
                _foregroundProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT);
        }
        if (_locationHook == 0)
        {
            _locationHook = SetWinEventHook(
                EVENT_OBJECT_LOCATIONCHANGE,
                EVENT_OBJECT_LOCATIONCHANGE,
                0,
                _foregroundProc,
                0,
                0,
                WINEVENT_OUTOFCONTEXT);
        }
    }

    private void UnhookForegroundEvents()
    {
        if (_foregroundHook != 0) { UnhookWinEvent(_foregroundHook); _foregroundHook = 0; }
        if (_moveHook != 0) { UnhookWinEvent(_moveHook); _moveHook = 0; }
        if (_locationHook != 0) { UnhookWinEvent(_locationHook); _locationHook = 0; }
    }

    private void OnForegroundWindowChanged(
        nint hook,
        uint eventType,
        nint hwnd,
        int idObject,
        int idChild,
        uint eventThread,
        uint eventTime)
    {
        if (_disposed || !_timer.IsEnabled) return;

        if (eventType == EVENT_OBJECT_LOCATIONCHANGE)
        {
            if (idObject != 0 || idChild != 0 || hwnd == 0) return;
            long now = Stopwatch.GetTimestamp();
            if ((now - _lastLocationEvalTicks) / (double)Stopwatch.Frequency < 0.045) return;
            _lastLocationEvalTicks = now;
        }

        if (eventType == EVENT_SYSTEM_FOREGROUND && IsFullscreenActive)
        {
            _lastTopmostPingTicks = 0; // Re-verify topmost immediately on foreground transitions.
        }
        try
        {
            EvaluateNow();
        }
        catch (Exception ex)
        {
            AppLog.Write("Evaluate fullscreen/overlap after window event", ex);
        }
    }

    private bool DetectFullscreen(out bool isTrueFullscreen)
    {
        isTrueFullscreen = false;
        DisplayMonitorInfo targetMonitor = MonitorService.GetTargetMonitor(_config.MonitorDeviceName);
        RECT targetWork = GetMonitorWorkRect(targetMonitor);
        nint fg = GetForegroundWindow();
        const int tolerance = 8;
        bool isGameStripMode = _config.FullscreenBehavior == FullscreenBehavior.GameStrip;
        bool allowMaximizedAsPill = _config.FullscreenBehavior is FullscreenBehavior.TopEdgeHandle or FullscreenBehavior.FloatingPill &&
                                    _config.PillOnMaximizedWindows;

        // 1. Check the active foreground window first (D3D fullscreen, presentations, Chrome/Brave/Edge F11, video, or maximized)
        if (fg != 0 && IsCandidateFullscreenWindow(fg, out uint fgPid) && IsWindowOnMonitor(fg, targetMonitor))
        {
            if (IsProcessExcluded(fgPid) || (isGameStripMode && IsNonGameProcessForGameStrip(fgPid)))
            {
                return false;
            }

            if (SHQueryUserNotificationState(out uint quns) == 0)
            {
                if (quns == QUNS_RUNNING_D3D_FULL_SCREEN || (!isGameStripMode && quns == QUNS_PRESENTATION_MODE))
                {
                    isTrueFullscreen = true;
                    return true;
                }

                if (_config.DetectEveryFullscreenApp && quns == QUNS_BUSY)
                {
                    isTrueFullscreen = true;
                    return true;
                }
            }

            if ((_config.DetectEveryFullscreenApp || allowMaximizedAsPill) &&
                GetWindowRect(fg, out RECT fgRect) &&
                IsMatchingWindow(fg, fgRect, targetMonitor, targetWork, tolerance, allowMaximizedAsPill, out bool fgTrueFs))
            {
                isTrueFullscreen = fgTrueFs;
                return true;
            }
        }

        if (!_config.DetectEveryFullscreenApp && !allowMaximizedAsPill)
        {
            return false;
        }

        // 2. Walk Z-order from front to back (up to 512 HWNDs) so fullscreen/maximized browsers & videos stay detected
        //    even when interacting with a second monitor or when hidden/cloaked layers sit ahead in Z-order.
        long monitorArea = Math.Max(1L, (long)targetMonitor.Width * targetMonitor.Height);
        nint current = GetTopWindow(0);
        int scanned = 0;

        while (current != 0 && scanned < 512)
        {
            scanned++;
            if (IsCandidateFullscreenWindow(current, out uint pid) &&
                GetWindowRect(current, out RECT rect))
            {
                int w = rect.Right - rect.Left;
                int h = rect.Bottom - rect.Top;
                bool overlapsTarget = w >= 200 && h >= 140 &&
                                      rect.Right > targetMonitor.Left &&
                                      rect.Left < targetMonitor.Right &&
                                      rect.Bottom > targetMonitor.Top &&
                                      rect.Top < targetMonitor.Bottom;

                if (overlapsTarget && IsWindowOnMonitor(current, targetMonitor))
                {
                    if (IsMatchingWindow(current, rect, targetMonitor, targetWork, tolerance, allowMaximizedAsPill, out bool curTrueFs))
                    {
                        if (IsProcessExcluded(pid) || (isGameStripMode && IsNonGameProcessForGameStrip(pid)))
                        {
                            return false;
                        }
                        isTrueFullscreen = curTrueFs;
                        return true;
                    }

                    // Only stop scanning if a substantial non-fullscreen window covers >=35% of the monitor;
                    // tiny floating dialogs/PiP windows shouldn't hide a fullscreen video behind them.
                    long interW = Math.Max(0, Math.Min(rect.Right, targetMonitor.Right) - Math.Max(rect.Left, targetMonitor.Left));
                    long interH = Math.Max(0, Math.Min(rect.Bottom, targetMonitor.Bottom) - Math.Max(rect.Top, targetMonitor.Top));
                    if ((interW * interH) >= (monitorArea * 35L) / 100L)
                    {
                        return false;
                    }
                }
            }

            current = GetWindow(current, GW_HWNDNEXT);
        }

        return false;
    }

    private bool IsMatchingWindow(
        nint hwnd,
        RECT rect,
        DisplayMonitorInfo monitor,
        RECT work,
        int tolerance,
        bool allowMaximizedAsPill,
        out bool isTrueFullscreen)
    {
        isTrueFullscreen = false;
        if (_config.DetectEveryFullscreenApp && IsRectCoveringMonitor(rect, monitor, tolerance))
        {
            isTrueFullscreen = true;
            return true;
        }

        if (allowMaximizedAsPill)
        {
            bool touchesTop = rect.Top <= work.Top + 12;
            bool spansWorkWidth = rect.Left <= work.Left + 12 && rect.Right >= work.Right - 12;
            bool fillsWorkHeight = rect.Bottom >= work.Bottom - 12;
            if (touchesTop && (IsZoomed(hwnd) || (spansWorkWidth && fillsWorkHeight)) && spansWorkWidth)
            {
                return true;
            }
        }

        return false;
    }

    private static RECT GetMonitorWorkRect(DisplayMonitorInfo target)
    {
        nint hMon = MonitorFromPoint(new POINT { X = target.Left + 4, Y = target.Top + 4 }, MONITOR_DEFAULTTONEAREST);
        if (hMon != 0)
        {
            var info = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
            if (GetMonitorInfo(hMon, ref info))
            {
                return info.Work;
            }
        }

        return new RECT { Left = target.Left, Top = target.Top, Right = target.Right, Bottom = target.Bottom };
    }

    private static bool IsRectCoveringMonitor(RECT rect, DisplayMonitorInfo monitor, int tolerance) =>
        rect.Left <= monitor.Left + tolerance &&
        rect.Top <= monitor.Top + tolerance &&
        rect.Right >= monitor.Right - tolerance &&
        rect.Bottom >= monitor.Bottom - tolerance;

    private bool IsCandidateFullscreenWindow(nint hwnd, out uint pid)
    {
        pid = 0;
        if (!IsWindowVisible(hwnd) || IsIconic(hwnd) || IsWindowCloaked(hwnd))
        {
            return false;
        }

        nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        if ((exStyle.ToInt64() & WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        GetWindowThreadProcessId(hwnd, out pid);
        if (pid == 0 || pid == _ownPid || IsScreenshotOverlayPid(pid))
        {
            return false;
        }

        _classBuffer.Clear();
        if (GetClassName(hwnd, _classBuffer, _classBuffer.Capacity) > 0)
        {
            string cls = _classBuffer.ToString();
            if (cls is "Progman" or "WorkerW" or "Shell_TrayWnd" or "Shell_SecondaryTrayWnd"
                or "Windows.UI.Core.CoreWindow" or "CEF-OSC-WIDGET")
            {
                return false;
            }
        }

        return true;
    }

    internal static bool IsScreenshotOverlayForeground()
    {
        nint fg = GetForegroundWindow();
        if (fg == 0) return false;
        GetWindowThreadProcessId(fg, out uint pid);
        return pid != 0 && IsScreenshotOverlayPid(pid);
    }

    private const long ProcessNameCacheTtlMs = 5_000;
    private static readonly System.Collections.Concurrent.ConcurrentDictionary<uint, (string Name, long ExpiresTick)> ProcessNameCache = new();

    private static string? GetCachedProcessName(uint pid)
    {
        long now = Environment.TickCount64;
        if (ProcessNameCache.TryGetValue(pid, out var cached) && now < cached.ExpiresTick)
        {
            return cached.Name;
        }

        if (ProcessNameCache.Count > 256)
        {
            foreach (var entry in ProcessNameCache)
            {
                if (now >= entry.Value.ExpiresTick)
                {
                    ProcessNameCache.TryRemove(entry.Key, out _);
                }
            }
        }

        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            string name = proc.ProcessName;
            ProcessNameCache[pid] = (name, now + ProcessNameCacheTtlMs);
            return name;
        }
        catch
        {
            ProcessNameCache[pid] = (string.Empty, now + ProcessNameCacheTtlMs);
            return null;
        }
    }

    internal static bool IsScreenshotOverlayPid(uint pid)
    {
        string? name = GetCachedProcessName(pid);
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        return string.Equals(name, "ScreenClippingHost", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "SnippingTool", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "ShareX", StringComparison.OrdinalIgnoreCase) ||
               string.Equals(name, "Greenshot", StringComparison.OrdinalIgnoreCase);
    }

    private static bool IsForegroundScreenshotOverlay() => IsScreenshotOverlayForeground();

    private static bool IsWindowCloaked(nint hwnd) =>
        DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0;

    private static readonly HashSet<string> NonGameProcessNames = new(StringComparer.OrdinalIgnoreCase)
    {
        // Web browsers (YouTube, Twitch, Netflix, web videos, F11 reading)
        "chrome", "msedge", "brave", "firefox", "opera", "opera_gx", "vivaldi",
        "arc", "zen", "floorp", "waterfox", "librewolf", "thorium", "chromium", "iexplore",
        // Video & media players
        "vlc", "mpv", "mpc-hc", "mpc-hc64", "mpc-be", "mpc-be64",
        "potplayermini", "potplayermini64", "potplayer", "kmplayer",
        "video.ui", "microsoft.media.player", "wmplayer", "kodi", "plex", "stremio",
        "netflix", "primevideo", "spotify",
        // Presentations, documents, photo viewers, creative suites
        "powerpnt", "winword", "excel", "acrord32", "acrobat", "sumatrapdf", "foxitpdfreader",
        "photos", "microsoft.photos", "irfanview", "figma", "blender", "photoshop", "premiere", "afterfx",
        // IDEs, editors, terminals, shell, chat, conferencing & streaming tools
        "code", "devenv", "rider64", "idea64", "pycharm64", "webstorm64", "notepad++", "sublime_text",
        "windowsterminal", "wt", "powershell", "pwsh", "cmd", "explorer",
        "discord", "teams", "ms-teams", "zoom", "slack", "telegram", "whatsapp",
        "obs64", "obs32", "mstsc", "anydesk", "teamviewer"
    };

    private static bool IsNonGameProcessForGameStrip(uint pid)
    {
        string? name = GetCachedProcessName(pid);
        return !string.IsNullOrEmpty(name) && NonGameProcessNames.Contains(name);
    }

    private bool IsProcessExcluded(uint pid)
    {
        if (string.IsNullOrWhiteSpace(_config.FullscreenExcludedApps))
        {
            return false;
        }

        string? name = GetCachedProcessName(pid);
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        string[] tokens = _config.FullscreenExcludedApps.Split([',', ';'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        return tokens.Any(t => name.Contains(t, StringComparison.OrdinalIgnoreCase));
    }

    private static bool IsWindowOnMonitor(nint hwnd, DisplayMonitorInfo target)
    {
        nint hMon = MonitorFromWindow(hwnd, MONITOR_DEFAULTTONEAREST);
        if (hMon == 0)
        {
            return false;
        }

        var info = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
        if (!GetMonitorInfo(hMon, ref info))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(target.DeviceName) && !string.IsNullOrEmpty(info.DeviceName))
        {
            return string.Equals(target.DeviceName, info.DeviceName, StringComparison.OrdinalIgnoreCase);
        }

        return info.Monitor.Left == target.Left && info.Monitor.Top == target.Top;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _timer.Stop();
        UnhookForegroundEvents();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct MONITORINFOEX
    {
        public int Size;
        public RECT Monitor;
        public RECT Work;
        public uint Flags;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;
    }

    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern nint GetTopWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, uint cmd);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hwnd, int index);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsZoomed(nint hwnd);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint pid);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder sb, int max);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT rect);
    [DllImport("user32.dll")] private static extern nint MonitorFromWindow(nint hwnd, uint flags);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool GetMonitorInfo(nint monitor, ref MONITORINFOEX info);
    [DllImport("shell32.dll")] private static extern int SHQueryUserNotificationState(out uint state);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, uint attr, out int value, int size);
    [DllImport("dwmapi.dll", EntryPoint = "DwmGetWindowAttribute")] private static extern int DwmGetWindowAttributeRect(nint hwnd, uint attr, out RECT value, int size);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern nint SetWinEventHook(uint eventMin, uint eventMax, nint eventHookAssembly, WinEventProc callback, uint processId, uint threadId, uint flags);
    [DllImport("user32.dll")] private static extern bool UnhookWinEvent(nint hook);

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void WinEventProc(nint hook, uint eventType, nint hwnd, int idObject, int idChild, uint eventThread, uint eventTime);
}
