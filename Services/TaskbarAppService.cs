using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Windows.Threading;
using SkiaSharp;

namespace MyNotch.Services;

public sealed record TaskbarAppItem(
    string Key,
    string DisplayName,
    string WindowTitle,
    string ExePath,
    nint WindowHandle,
    bool IsRunning,
    bool IsActive,
    bool IsMinimized,
    bool IsPinned,
    SKImage? Icon);

public sealed record TaskbarSnapshot(IReadOnlyList<TaskbarAppItem> Items)
{
    public static readonly TaskbarSnapshot Empty = new(Array.Empty<TaskbarAppItem>());
}

public sealed record StartMenuAppEntry(
    string Key,
    string DisplayName,
    string LaunchTarget,
    SKImage? Icon,
    bool IsEssential = false);

public enum PowerActionKind
{
    Lock,
    Sleep,
    Restart,
    Shutdown
}

/// <summary>
/// Enumerates live Windows taskbar applications (including hosted UWP/ApplicationFrameWindow apps),
/// extracts crisp 64px native icons without shortcut overlays, captures live hover window thumbnails
/// via PrintWindow, persists pinned apps, and safely hides/restores the native Windows taskbar with
/// a detached crash-safe self-watchdog.
/// </summary>
public sealed class TaskbarAppService : IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private static readonly string PinsPath = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "MyNotch",
        "taskbar_pins.json");

    private static readonly HashSet<string> ExcludedWindowClasses = new(StringComparer.OrdinalIgnoreCase)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "Windows.UI.Core.CoreWindow",
        "ForegroundStaging",
        "ApplicationManager_DesktopShellWindow",
        "EdgeUiInputTopWndClass",
        "NativeHWNDHost",
        "MyNotchWindowClass",
        "MyNotchGlassTaskbarHost",
        "MyNotchLiquidGlassTaskbar"
    };

    private sealed record PinnedAppRecord(string DisplayName, string ExePath);

    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _pollTimer;
    private readonly Dictionary<string, SKImage> _iconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly object _iconCacheLock = new();
    private readonly Dictionary<string, SKImage> _startIconCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly List<PinnedAppRecord> _pins = new();
    private readonly object _startAppsLock = new();
    private readonly int _selfPid = Environment.ProcessId;
    private int _refreshRunning;
    private int _refreshQueued;

    private List<StartMenuAppEntry> _startMenuApps = new();
    private bool _startMenuLoaded;
    private int _startMenuLoading;
    private string _lastFingerprint = string.Empty;
    private bool _nativeTaskbarHidden;
    private bool _watchdogStarted;
    private bool _disposed;

    // Lightweight hover preview cache (1 window at a time, refreshed ~3x/sec while hovering)
    private nint _cachedPreviewHwnd;
    private long _cachedPreviewTick;
    private SKImage? _cachedPreviewImage;

    public TaskbarSnapshot Current { get; private set; } = TaskbarSnapshot.Empty;
    public bool IsNativeTaskbarHidden => _nativeTaskbarHidden;
    public bool IsStartMenuLoaded => _startMenuLoaded;

    public event Action<TaskbarSnapshot>? SnapshotChanged;
    public event Action? StartMenuCatalogUpdated;

    public TaskbarAppService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        LoadPins();

        AppDomain.CurrentDomain.ProcessExit += OnProcessExit;

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(450)
        };
        _pollTimer.Tick += (_, _) => Refresh();
    }

    public IReadOnlyList<StartMenuAppEntry> GetStartMenuApps()
    {
        lock (_startAppsLock)
        {
            if (!_startMenuLoaded && _startMenuApps.Count == 0)
            {
                _ = LoadStartMenuAppsAsync();
            }
            return _startMenuApps;
        }
    }

    public void RefreshStartMenuApps()
    {
        if (!_disposed)
        {
            _ = LoadStartMenuAppsAsync();
        }
    }

    public void LaunchStartMenuApp(StartMenuAppEntry entry)
    {
        if (_disposed || string.IsNullOrWhiteSpace(entry.LaunchTarget))
        {
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(entry.LaunchTarget)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Launch Start Menu app", ex);
        }
    }

    public void ExecutePowerAction(PowerActionKind action)
    {
        if (_disposed)
        {
            return;
        }

        try
        {
            switch (action)
            {
                case PowerActionKind.Lock:
                    LockWorkStation();
                    break;
                case PowerActionKind.Sleep:
                    SetSuspendState(false, false, false);
                    break;
                case PowerActionKind.Restart:
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/r /t 0")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    break;
                case PowerActionKind.Shutdown:
                    Process.Start(new ProcessStartInfo("shutdown.exe", "/s /t 0")
                    {
                        UseShellExecute = false,
                        CreateNoWindow = true
                    });
                    break;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write($"Execute power action: {action}", ex);
        }
    }

    private async Task LoadStartMenuAppsAsync()
    {
        if (_disposed || Interlocked.CompareExchange(ref _startMenuLoading, 1, 0) != 0)
        {
            return;
        }
        try
        {
            List<(string Name, string Target, bool Essential, SKImage? Icon)> scanned = await Task.Run(() =>
            {
                int hrCom = CoInitializeEx(0, 2); // COINIT_APARTMENTTHREADED for shell link SHGetFileInfo
                try
                {
                    var results = new List<(string Name, string Target, bool Essential, SKImage? Icon)>();
                    var seenNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

                    string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
                    string sysDir = Environment.SystemDirectory;
                    (string Name, string Target, string IconProbe)[] essentials =
                    {
                        ("File Explorer", Path.Combine(winDir, "explorer.exe"), Path.Combine(winDir, "explorer.exe")),
                        ("Settings", "ms-settings:", Path.Combine(winDir, @"ImmersiveControlPanel\SystemSettings.exe")),
                        ("Terminal", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\wt.exe"), Path.Combine(sysDir, "cmd.exe")),
                        ("Task Manager", Path.Combine(sysDir, "taskmgr.exe"), Path.Combine(sysDir, "taskmgr.exe")),
                        ("Notepad", Path.Combine(winDir, "notepad.exe"), Path.Combine(winDir, "notepad.exe")),
                        ("Calculator", "calc.exe", Path.Combine(sysDir, "calc.exe"))
                    };

                    foreach (var (name, target, iconProbe) in essentials)
                    {
                        if (!seenNames.Add(name))
                        {
                            continue;
                        }
                        SKImage? icon = File.Exists(iconProbe) ? TryExtractExeIcon(iconProbe, 64) : null;
                        results.Add((name, target, true, icon));
                    }

                    string[] roots =
                    {
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.CommonStartMenu), "Programs"),
                        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.StartMenu), "Programs")
                    };

                    foreach (string root in roots)
                    {
                        if (!Directory.Exists(root))
                        {
                            continue;
                        }

                        IEnumerable<string> files;
                        try
                        {
                            files = Directory.EnumerateFiles(root, "*.lnk", SearchOption.AllDirectories);
                        }
                        catch
                        {
                            continue;
                        }

                        foreach (string lnk in files)
                        {
                            string name = Path.GetFileNameWithoutExtension(lnk).Trim();
                            if (string.IsNullOrWhiteSpace(name) || IsNoiseShortcut(name) || !seenNames.Add(name))
                            {
                                continue;
                            }

                            SKImage? icon = TryExtractExeIcon(lnk, 64);
                            results.Add((name, lnk, false, icon));
                            if (results.Count >= 180)
                            {
                                break;
                            }
                        }
                    }

                    return results;
                }
                finally
                {
                    if (hrCom >= 0)
                    {
                        CoUninitialize();
                    }
                }
            });

            if (_disposed)
            {
                foreach (var (_, _, _, icon) in scanned)
                {
                    icon?.Dispose();
                }
                return;
            }

            await _dispatcher.InvokeAsync(() =>
            {
                if (_disposed)
                {
                    foreach (var (_, _, _, icon) in scanned)
                    {
                        icon?.Dispose();
                    }
                    return;
                }

                var entries = new List<StartMenuAppEntry>(scanned.Count);
                foreach (var (name, target, essential, icon) in scanned.OrderBy(static x => !x.Essential).ThenBy(static x => x.Name, StringComparer.OrdinalIgnoreCase))
                {
                    if (icon is not null)
                    {
                        if (_startIconCache.TryGetValue(target, out SKImage? prev))
                        {
                            prev.Dispose();
                        }
                        _startIconCache[target] = icon;
                    }
                    _startIconCache.TryGetValue(target, out SKImage? cachedIcon);
                    entries.Add(new StartMenuAppEntry(target, name, target, cachedIcon, essential));
                }

                lock (_startAppsLock)
                {
                    _startMenuApps = entries;
                    _startMenuLoaded = true;
                }

                StartMenuCatalogUpdated?.Invoke();
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Scan Start Menu shortcuts", ex);
        }
        finally
        {
            Volatile.Write(ref _startMenuLoading, 0);
        }
    }

    private static bool IsNoiseShortcut(string name)
    {
        return name.Contains("uninstall", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("remove ", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("readme", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("manual", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("documentation", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("website", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("license", StringComparison.OrdinalIgnoreCase) ||
               name.Contains("help", StringComparison.OrdinalIgnoreCase);
    }

    public static void ForceShowNativeTaskbar()
    {
        SetNativeTaskbarVisible(true);
    }

    public void SetEnabled(bool enabled, bool hideNativeTaskbar = false)
    {
        if (_disposed)
        {
            return;
        }

        if (enabled)
        {
            if (hideNativeTaskbar)
            {
                HideNativeTaskbar();
            }
            else
            {
                RestoreNativeTaskbar();
            }
            _lastFingerprint = string.Empty;
            if (!_pollTimer.IsEnabled)
            {
                _pollTimer.Start();
            }
            Refresh();
            if (!_startMenuLoaded && _startMenuApps.Count == 0)
            {
                _ = LoadStartMenuAppsAsync();
            }
        }
        else
        {
            if (_pollTimer.IsEnabled)
            {
                _pollTimer.Stop();
            }
            _lastFingerprint = string.Empty;
            ClearPreviewCache();
            RestoreNativeTaskbar();
        }
    }

    public void HideNativeTaskbar()
    {
        if (_disposed || _nativeTaskbarHidden)
        {
            return;
        }

        try
        {
            SetNativeTaskbarVisible(false);
            _nativeTaskbarHidden = true;
            EnsureCrashWatchdog();
        }
        catch (Exception ex)
        {
            AppLog.Write("Taskbar hide native", ex);
        }
    }

    public void RestoreNativeTaskbar()
    {
        try
        {
            SetNativeTaskbarVisible(true);
            _nativeTaskbarHidden = false;
        }
        catch (Exception ex)
        {
            AppLog.Write("Taskbar restore native", ex);
        }
    }

    public void ToggleNativeTaskbar()
    {
        if (_nativeTaskbarHidden)
        {
            RestoreNativeTaskbar();
        }
        else
        {
            HideNativeTaskbar();
        }
    }

    public void ActivateOrLaunch(TaskbarAppItem item, bool forceFocus = false)
    {
        try
        {
            if (item.IsRunning && item.WindowHandle != 0 && IsWindow(item.WindowHandle))
            {
                if (IsIconic(item.WindowHandle))
                {
                    ShowWindow(item.WindowHandle, SW_RESTORE);
                    ForceForegroundWindow(item.WindowHandle);
                }
                else if (!forceFocus && GetForegroundWindow() == item.WindowHandle)
                {
                    ShowWindow(item.WindowHandle, SW_MINIMIZE);
                }
                else
                {
                    ShowWindow(item.WindowHandle, SW_SHOW);
                    ForceForegroundWindow(item.WindowHandle);
                }

                Refresh();
                return;
            }

            if (!string.IsNullOrWhiteSpace(item.ExePath))
            {
                Process.Start(new ProcessStartInfo(item.ExePath)
                {
                    UseShellExecute = true,
                    WorkingDirectory = Path.GetDirectoryName(item.ExePath) ?? string.Empty
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Taskbar activate/launch", ex);
        }
    }

    private static void ForceForegroundWindow(nint hwnd)
    {
        AllowSetForegroundWindow(0xFFFFFFFF);
        nint foregroundHwnd = GetForegroundWindow();
        uint currentThreadId = GetCurrentThreadId();
        uint foregroundThreadId = foregroundHwnd != 0
            ? GetWindowThreadProcessId(foregroundHwnd, out _)
            : 0;
        uint targetThreadId = GetWindowThreadProcessId(hwnd, out _);

        bool attachedForeground = foregroundThreadId != 0 &&
                                  foregroundThreadId != currentThreadId &&
                                  AttachThreadInput(currentThreadId, foregroundThreadId, true);
        bool attachedTarget = targetThreadId != 0 &&
                              targetThreadId != currentThreadId &&
                              targetThreadId != foregroundThreadId &&
                              AttachThreadInput(currentThreadId, targetThreadId, true);
        try
        {
            BringWindowToTop(hwnd);
            if (!SetForegroundWindow(hwnd))
            {
                keybd_event(VK_MENU, 0, 0, 0);
                keybd_event(VK_MENU, 0, KEYEVENTF_KEYUP, 0);
                BringWindowToTop(hwnd);
                SetForegroundWindow(hwnd);
            }
        }
        finally
        {
            if (attachedTarget)
            {
                AttachThreadInput(currentThreadId, targetThreadId, false);
            }
            if (attachedForeground)
            {
                AttachThreadInput(currentThreadId, foregroundThreadId, false);
            }
        }
    }

    public void CloseWindow(TaskbarAppItem item)
    {
        if (!item.IsRunning || item.WindowHandle == 0 || !IsWindow(item.WindowHandle))
        {
            return;
        }

        try
        {
            PostMessage(item.WindowHandle, WM_CLOSE, 0, 0);
            ClearPreviewCache();
        }
        catch
        {
        }
    }

    public void TogglePin(TaskbarAppItem item)
    {
        if (string.IsNullOrWhiteSpace(item.ExePath))
        {
            return;
        }

        int existing = _pins.FindIndex(p => string.Equals(p.ExePath, item.ExePath, StringComparison.OrdinalIgnoreCase));
        if (existing >= 0)
        {
            _pins.RemoveAt(existing);
        }
        else
        {
            _pins.Add(new PinnedAppRecord(item.DisplayName, item.ExePath));
        }

        SavePins();
        _lastFingerprint = string.Empty;
        Refresh();
    }

    public void TriggerStartMenu()
    {
        try
        {
            keybd_event(VK_LWIN, 0, 0, 0);
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);
        }
        catch
        {
        }
    }

    public void TriggerShowDesktop()
    {
        try
        {
            keybd_event(VK_LWIN, 0, 0, 0);
            keybd_event((byte)'D', 0, 0, 0);
            keybd_event((byte)'D', 0, KEYEVENTF_KEYUP, 0);
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);
        }
        catch
        {
        }
    }

    public void TriggerNotificationCenter()
    {
        try
        {
            keybd_event(VK_LWIN, 0, 0, 0);
            keybd_event((byte)'N', 0, 0, 0);
            keybd_event((byte)'N', 0, KEYEVENTF_KEYUP, 0);
            keybd_event(VK_LWIN, 0, KEYEVENTF_KEYUP, 0);
        }
        catch
        {
        }
    }

    /// <summary>
    /// Captures a scaled live preview thumbnail of a running, non-minimized window using
    /// PrintWindow (PW_RENDERFULLCONTENT). Cached briefly per HWND so hover rendering stays fluid.
    /// </summary>
    public unsafe SKImage? GetWindowPreview(nint hwnd, int maxWidth = 224, int maxHeight = 128)
    {
        if (_disposed || hwnd == 0 || !IsWindow(hwnd) || IsIconic(hwnd))
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (_cachedPreviewHwnd == hwnd &&
            _cachedPreviewImage is not null &&
            (now - _cachedPreviewTick) < (Stopwatch.Frequency * 350 / 1000))
        {
            return _cachedPreviewImage;
        }

        if (!GetWindowRect(hwnd, out RECT rect))
        {
            return null;
        }

        int srcW = rect.Right - rect.Left;
        int srcH = rect.Bottom - rect.Top;
        if (srcW < 40 || srcH < 40 || srcW > 8192 || srcH > 8192)
        {
            return null;
        }

        nint screenDc = GetDC(0);
        nint srcDc = CreateCompatibleDC(screenDc);
        if (srcDc == 0)
        {
            if (screenDc != 0)
            {
                ReleaseDC(0, screenDc);
            }
            return null;
        }

        var srcBmi = new BITMAPINFO
        {
            bmiHeader = new BITMAPINFOHEADER
            {
                biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                biWidth = srcW,
                biHeight = -srcH,
                biPlanes = 1,
                biBitCount = 32,
                biCompression = 0
            }
        };

        nint srcDib = CreateDIBSection(srcDc, ref srcBmi, 0, out nint srcBits, 0, 0);
        if (screenDc != 0)
        {
            ReleaseDC(0, screenDc);
        }

        if (srcDib == 0 || srcBits == 0)
        {
            if (srcDib != 0) DeleteObject(srcDib);
            DeleteDC(srcDc);
            return null;
        }

        nint oldSrc = SelectObject(srcDc, srcDib);
        try
        {
            bool ok = PrintWindow(hwnd, srcDc, PW_RENDERFULLCONTENT);
            if (!ok)
            {
                ok = PrintWindow(hwnd, srcDc, 0);
            }

            if (!ok)
            {
                return _cachedPreviewHwnd == hwnd ? _cachedPreviewImage : null;
            }

            // Force opaque alpha on captured window pixels (GDI/DWM PrintWindow leaves alpha=0 on some Win32 surfaces)
            byte* p = (byte*)srcBits;
            int totalPx = srcW * srcH;
            bool hasContent = false;
            for (int i = 0; i < totalPx; i++)
            {
                int idx = i * 4;
                if (!hasContent && (p[idx] != 0 || p[idx + 1] != 0 || p[idx + 2] != 0))
                {
                    hasContent = true;
                }
                p[idx + 3] = 255;
            }

            if (!hasContent)
            {
                return _cachedPreviewHwnd == hwnd ? _cachedPreviewImage : null;
            }

            // Downscale cleanly to thumbnail size so Skia doesn't hold a full 4K bitmap in memory
            float scale = MathF.Min((float)Math.Max(32, maxWidth) / srcW, (float)Math.Max(20, maxHeight) / srcH);
            int dstW = Math.Max(32, (int)MathF.Round(srcW * scale));
            int dstH = Math.Max(20, (int)MathF.Round(srcH * scale));

            using var fullSurface = SKSurface.Create(
                new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul),
                srcBits,
                srcW * 4);
            if (fullSurface is null)
            {
                return null;
            }

            using SKImage fullSnapshot = fullSurface.Snapshot();
            using var thumbSurface = SKSurface.Create(new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Premul));
            if (thumbSurface is null)
            {
                return null;
            }

            thumbSurface.Canvas.DrawImage(
                fullSnapshot,
                new SKRect(0, 0, dstW, dstH),
                new SKSamplingOptions(SKFilterMode.Linear, SKMipmapMode.Linear));

            SKImage nextImg = thumbSurface.Snapshot();
            _cachedPreviewImage?.Dispose();
            _cachedPreviewImage = nextImg;
            _cachedPreviewHwnd = hwnd;
            _cachedPreviewTick = now;
            return _cachedPreviewImage;
        }
        finally
        {
            SelectObject(srcDc, oldSrc);
            DeleteObject(srcDib);
            DeleteDC(srcDc);
        }
    }

    public void ClearPreviewCache()
    {
        _cachedPreviewImage?.Dispose();
        _cachedPreviewImage = null;
        _cachedPreviewHwnd = 0;
        _cachedPreviewTick = 0;
    }

    public void Refresh()
    {
        if (_disposed)
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _refreshRunning, 1, 0) != 0)
        {
            Volatile.Write(ref _refreshQueued, 1);
            return;
        }

        PinnedAppRecord[] pinsSnap = _pins.ToArray();
        _ = Task.Run(() => RunBackgroundRefresh(pinsSnap));
    }

    private void RunBackgroundRefresh(PinnedAppRecord[] pinsSnap)
    {
        try
        {
            if (_disposed) return;

            var classBuf = new StringBuilder(128);
            nint foreground = GetForegroundWindow();
            var runningWindows = new List<(nint Hwnd, nint IconHwnd, string Title, string ExePath, bool Active, bool Minimized)>();

            EnumWindows((hwnd, _) =>
            {
                if (!IsTaskbarEligibleWindow(hwnd, classBuf, out string className))
                {
                    return true;
                }

                GetWindowThreadProcessId(hwnd, out uint pid);
                if (pid == 0 || pid == _selfPid)
                {
                    return true;
                }

                string title = GetWindowTitle(hwnd);
                if (string.IsNullOrWhiteSpace(title))
                {
                    return true;
                }

                nint iconHwnd = hwnd;
                string exePath = string.Empty;

                if (string.Equals(className, "ApplicationFrameWindow", StringComparison.OrdinalIgnoreCase))
                {
                    (nint childHwnd, uint childPid) = FindHostedAppChild(hwnd, pid);
                    if (childPid != 0 && childPid != pid)
                    {
                        exePath = TryGetProcessExePath(childPid);
                        if (childHwnd != 0)
                        {
                            iconHwnd = childHwnd;
                        }
                    }
                    else
                    {
                        return true;
                    }
                }

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    exePath = TryGetProcessExePath(pid);
                }

                if (string.IsNullOrWhiteSpace(exePath))
                {
                    return true;
                }

                runningWindows.Add((hwnd, iconHwnd, title, exePath, hwnd == foreground, IsIconic(hwnd)));
                return true;
            }, 0);

            var items = new List<TaskbarAppItem>();
            var matchedHwnds = new HashSet<nint>();

            foreach (PinnedAppRecord pin in pinsSnap)
            {
                var running = runningWindows.FirstOrDefault(w =>
                    !matchedHwnds.Contains(w.Hwnd) &&
                    string.Equals(w.ExePath, pin.ExePath, StringComparison.OrdinalIgnoreCase));

                if (running.Hwnd != 0)
                {
                    matchedHwnds.Add(running.Hwnd);
                    items.Add(new TaskbarAppItem(
                        Key: $"pin:{pin.ExePath}",
                        DisplayName: pin.DisplayName,
                        WindowTitle: running.Title,
                        ExePath: pin.ExePath,
                        WindowHandle: running.Hwnd,
                        IsRunning: true,
                        IsActive: running.Active,
                        IsMinimized: running.Minimized,
                        IsPinned: true,
                        Icon: GetOrExtractIcon(running.IconHwnd, running.Hwnd, pin.ExePath)));
                }
                else
                {
                    items.Add(new TaskbarAppItem(
                        Key: $"pin:{pin.ExePath}",
                        DisplayName: pin.DisplayName,
                        WindowTitle: pin.DisplayName,
                        ExePath: pin.ExePath,
                        WindowHandle: 0,
                        IsRunning: false,
                        IsActive: false,
                        IsMinimized: false,
                        IsPinned: true,
                        Icon: GetOrExtractIcon(0, 0, pin.ExePath)));
                }
            }

            var seenUnpinnedExes = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var w in runningWindows)
            {
                if (matchedHwnds.Contains(w.Hwnd) || !seenUnpinnedExes.Add(w.ExePath))
                {
                    continue;
                }

                string friendly = Path.GetFileNameWithoutExtension(w.ExePath);
                if (string.IsNullOrWhiteSpace(friendly) ||
                    string.Equals(friendly, "ApplicationFrameHost", StringComparison.OrdinalIgnoreCase))
                {
                    friendly = w.Title;
                }
                else
                {
                    friendly = char.ToUpperInvariant(friendly[0]) + friendly[1..];
                }

                if (friendly.EndsWith(".Root", StringComparison.OrdinalIgnoreCase) && friendly.Length > 5)
                {
                    friendly = friendly[..^5];
                }

                items.Add(new TaskbarAppItem(
                    Key: $"run:{w.ExePath}",
                    DisplayName: friendly,
                    WindowTitle: w.Title,
                    ExePath: w.ExePath,
                    WindowHandle: w.Hwnd,
                    IsRunning: true,
                    IsActive: w.Active,
                    IsMinimized: w.Minimized,
                    IsPinned: false,
                    Icon: GetOrExtractIcon(w.IconHwnd, w.Hwnd, w.ExePath)));
            }

            var fp = new StringBuilder(items.Count * 32);
            foreach (TaskbarAppItem it in items)
            {
                fp.Append(it.Key).Append('|').Append(it.IsRunning ? '1' : '0')
                  .Append(it.IsActive ? '1' : '0').Append(it.IsMinimized ? '1' : '0')
                  .Append('|').Append(it.WindowTitle).Append(';');
            }

            string nextFp = fp.ToString();
            if (_disposed || string.Equals(nextFp, _lastFingerprint, StringComparison.Ordinal))
            {
                return;
            }

            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || string.Equals(nextFp, _lastFingerprint, StringComparison.Ordinal))
                {
                    return;
                }
                _lastFingerprint = nextFp;
                Current = new TaskbarSnapshot(items);
                SnapshotChanged?.Invoke(Current);
            });
        }
        catch
        {
        }
        finally
        {
            Volatile.Write(ref _refreshRunning, 0);
            if (!_disposed && Interlocked.Exchange(ref _refreshQueued, 0) == 1)
            {
                _ = _dispatcher.BeginInvoke(Refresh);
            }
        }
    }

    private static bool IsTaskbarEligibleWindow(nint hwnd, StringBuilder classBuf, out string className)
    {
        className = string.Empty;
        if (!IsWindowVisible(hwnd))
        {
            return false;
        }

        nint exStyle = GetWindowLongPtr(hwnd, GWL_EXSTYLE);
        if ((exStyle & WS_EX_TOOLWINDOW) != 0)
        {
            return false;
        }

        bool isAppWindow = (exStyle & WS_EX_APPWINDOW) != 0;
        if ((exStyle & WS_EX_NOACTIVATE) != 0 && !isAppWindow)
        {
            return false;
        }

        if (GetWindow(hwnd, GW_OWNER) != 0 && !isAppWindow)
        {
            return false;
        }

        if (DwmGetWindowAttribute(hwnd, DWMWA_CLOAKED, out int cloaked, sizeof(int)) == 0 && cloaked != 0)
        {
            return false;
        }

        classBuf.Clear();
        int clsLen = GetClassName(hwnd, classBuf, classBuf.Capacity);
        if (clsLen > 0)
        {
            className = classBuf.ToString();
            if (ExcludedWindowClasses.Contains(className))
            {
                return false;
            }
        }

        return true;
    }

    private static (nint ChildHwnd, uint ChildPid) FindHostedAppChild(nint frameHwnd, uint framePid)
    {
        nint foundHwnd = 0;
        uint foundPid = 0;

        EnumChildWindows(frameHwnd, (child, _) =>
        {
            GetWindowThreadProcessId(child, out uint cpid);
            if (cpid != 0 && cpid != framePid)
            {
                foundHwnd = child;
                foundPid = cpid;
                return false;
            }
            return true;
        }, 0);

        return (foundHwnd, foundPid);
    }

    private static string GetWindowTitle(nint hwnd)
    {
        int len = GetWindowTextLength(hwnd);
        if (len <= 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(len + 1);
        _ = GetWindowText(hwnd, sb, sb.Capacity);
        return sb.ToString().Trim();
    }

    private static string TryGetProcessExePath(uint pid)
    {
        nint hProc = OpenProcess(PROCESS_QUERY_LIMITED_INFORMATION, false, pid);
        if (hProc == 0)
        {
            return string.Empty;
        }

        try
        {
            var sb = new StringBuilder(512);
            uint size = (uint)sb.Capacity;
            return QueryFullProcessImageName(hProc, 0, sb, ref size) ? sb.ToString() : string.Empty;
        }
        catch
        {
            return string.Empty;
        }
        finally
        {
            CloseHandle(hProc);
        }
    }

    private SKImage? GetOrExtractIcon(nint primaryHwnd, nint fallbackHwnd, string exePath)
    {
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            lock (_iconCacheLock)
            {
                if (_iconCache.TryGetValue(exePath, out SKImage? cached))
                {
                    return cached;
                }
            }
        }

        SKImage? img = null;
        if (!string.IsNullOrWhiteSpace(exePath) && File.Exists(exePath))
        {
            // Prefer crisp 64x64 private resource icon extraction (no shortcut overlay arrows)
            img = TryExtractPrivateExeIcon(exePath, 64) ?? TryExtractExeIcon(exePath, 64);
        }

        if (img is null && primaryHwnd != 0)
        {
            img = TryExtractWindowIcon(primaryHwnd);
        }

        if (img is null && fallbackHwnd != 0 && fallbackHwnd != primaryHwnd)
        {
            img = TryExtractWindowIcon(fallbackHwnd);
        }

        if (img is not null && !string.IsNullOrWhiteSpace(exePath))
        {
            lock (_iconCacheLock)
            {
                if (_iconCache.TryGetValue(exePath, out SKImage? existing))
                {
                    img.Dispose();
                    return existing;
                }
                _iconCache[exePath] = img;
            }
        }

        return img;
    }

    private static SKImage? TryExtractWindowIcon(nint hwnd)
    {
        nint hIcon = SendMessageTimeoutIcon(hwnd);
        if (hIcon == 0)
        {
            hIcon = GetClassLongPtr(hwnd, GCLP_HICON);
        }
        return hIcon != 0 ? RenderHIconToSkImage(hIcon, 64) : null;
    }

    private static SKImage? TryExtractPrivateExeIcon(string exePath, int size)
    {
        nint[] icons = new nint[1];
        uint[] ids = new uint[1];
        uint extracted = PrivateExtractIcons(exePath, 0, size, size, icons, ids, 1, 0);
        if (extracted == 0 || icons[0] == 0)
        {
            return null;
        }

        try
        {
            return RenderHIconToSkImage(icons[0], size);
        }
        finally
        {
            DestroyIcon(icons[0]);
        }
    }

    private static nint SendMessageTimeoutIcon(nint hwnd)
    {
        if (SendMessageTimeout(hwnd, WM_GETICON, ICON_BIG, 0, SMTO_ABORTIFHUNG, 60, out nint icon) != 0 && icon != 0)
        {
            return icon;
        }

        if (SendMessageTimeout(hwnd, WM_GETICON, ICON_SMALL2, 0, SMTO_ABORTIFHUNG, 60, out icon) != 0 && icon != 0)
        {
            return icon;
        }

        return 0;
    }

    private static SKImage? TryExtractExeIcon(string exePath, int size)
    {
        var shfi = new SHFILEINFO();
        const uint SHGFI_ICON = 0x000000100;
        const uint SHGFI_LARGEICON = 0x000000000;
        if (SHGetFileInfo(exePath, 0, ref shfi, (uint)Marshal.SizeOf<SHFILEINFO>(), SHGFI_ICON | SHGFI_LARGEICON) == 0 || shfi.hIcon == 0)
        {
            return null;
        }

        try
        {
            return RenderHIconToSkImage(shfi.hIcon, size);
        }
        finally
        {
            DestroyIcon(shfi.hIcon);
        }
    }

    private static unsafe SKImage? RenderHIconToSkImage(nint hIcon, int size)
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
        if (screenDc != 0)
        {
            ReleaseDC(0, screenDc);
        }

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
            Span<byte> pixels = new((void*)bitsPtr, byteLen);
            pixels.Clear();
            DrawIconEx(memDc, 0, 0, hIcon, size, size, 0, 0, 0x0003);

            // Handle legacy non-alpha mask icons where GDI leaves alpha bytes zeroed
            bool hasAlpha = false;
            bool hasRgb = false;
            for (int i = 0; i < byteLen; i += 4)
            {
                if (pixels[i + 3] != 0)
                {
                    hasAlpha = true;
                    break;
                }
                if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0)
                {
                    hasRgb = true;
                }
            }

            if (!hasAlpha && hasRgb)
            {
                for (int i = 0; i < byteLen; i += 4)
                {
                    if ((pixels[i] | pixels[i + 1] | pixels[i + 2]) != 0)
                    {
                        pixels[i + 3] = 255;
                    }
                }
            }

            var info = new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul);
            return SKImage.FromPixelCopy(info, bitsPtr, size * 4);
        }
        finally
        {
            SelectObject(memDc, oldBmp);
            DeleteObject(hDib);
            DeleteDC(memDc);
        }
    }

    private static void SetNativeTaskbarVisible(bool visible)
    {
        int cmd = visible ? SW_SHOW : SW_HIDE;
        nint primary = FindWindow("Shell_TrayWnd", null);
        if (primary != 0)
        {
            ShowWindow(primary, cmd);
        }

        nint secondary = 0;
        while ((secondary = FindWindowEx(0, secondary, "Shell_SecondaryTrayWnd", null)) != 0)
        {
            ShowWindow(secondary, cmd);
        }
    }

    private void EnsureCrashWatchdog()
    {
        if (_watchdogStarted)
        {
            return;
        }
        _watchdogStarted = true;

        try
        {
            string? exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return;
            }

            string args;
            if (string.Equals(Path.GetFileNameWithoutExtension(exePath), "dotnet", StringComparison.OrdinalIgnoreCase))
            {
                string entryDll = Path.Combine(AppContext.BaseDirectory, "MyNotch.dll");
                if (!File.Exists(entryDll))
                {
                    return;
                }
                args = $"\"{entryDll}\" --taskbar-watchdog {_selfPid}";
            }
            else
            {
                args = $"--taskbar-watchdog {_selfPid}";
            }

            Process.Start(new ProcessStartInfo(exePath, args)
            {
                UseShellExecute = false,
                CreateNoWindow = true
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Taskbar watchdog spawn", ex);
        }
    }

    private void LoadPins()
    {
        try
        {
            if (File.Exists(PinsPath))
            {
                using JsonDocument doc = JsonDocument.Parse(File.ReadAllBytes(PinsPath));
                if (doc.RootElement.ValueKind == JsonValueKind.Array)
                {
                    _pins.Clear();
                    foreach (JsonElement el in doc.RootElement.EnumerateArray())
                    {
                        if (el.ValueKind != JsonValueKind.Object) continue;
                        string? displayName = el.TryGetProperty("DisplayName", out JsonElement dnEl) ? dnEl.GetString() : null;
                        string? exePath = el.TryGetProperty("ExePath", out JsonElement epEl) ? epEl.GetString() : null;
                        if (!string.IsNullOrWhiteSpace(displayName) && !string.IsNullOrWhiteSpace(exePath))
                        {
                            _pins.Add(new PinnedAppRecord(displayName, exePath));
                        }
                    }
                    if (_pins.Count > 0) return;
                }
            }
        }
        catch
        {
        }

        string winDir = Environment.GetFolderPath(Environment.SpecialFolder.Windows);
        AddPinIfExists("File Explorer", Path.Combine(winDir, "explorer.exe"));
        AddPinIfExists("Edge", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86), @"Microsoft\Edge\Application\msedge.exe"));
        AddPinIfExists("Chrome", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles), @"Google\Chrome\Application\chrome.exe"));
        AddPinIfExists("Terminal", Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), @"Microsoft\WindowsApps\wt.exe"));
    }

    private void AddPinIfExists(string name, string path)
    {
        if (File.Exists(path))
        {
            _pins.Add(new PinnedAppRecord(name, path));
        }
    }

    private void SavePins()
    {
        try
        {
            string? dir = Path.GetDirectoryName(PinsPath);
            if (!string.IsNullOrWhiteSpace(dir))
            {
                Directory.CreateDirectory(dir);
            }
            using var ms = new MemoryStream();
            using (var writer = new Utf8JsonWriter(ms))
            {
                writer.WriteStartArray();
                foreach (PinnedAppRecord pin in _pins)
                {
                    writer.WriteStartObject();
                    writer.WriteString("DisplayName", pin.DisplayName);
                    writer.WriteString("ExePath", pin.ExePath);
                    writer.WriteEndObject();
                }
                writer.WriteEndArray();
            }
            File.WriteAllBytes(PinsPath, ms.ToArray());
        }
        catch
        {
        }
    }

    private void OnProcessExit(object? sender, EventArgs e)
    {
        if (_nativeTaskbarHidden)
        {
            try { SetNativeTaskbarVisible(true); } catch { }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }
        _disposed = true;
        _pollTimer.Stop();
        AppDomain.CurrentDomain.ProcessExit -= OnProcessExit;
        RestoreNativeTaskbar();
        ClearPreviewCache();

        lock (_iconCacheLock)
        {
            foreach (SKImage img in _iconCache.Values)
            {
                img.Dispose();
            }
            _iconCache.Clear();
        }

        foreach (SKImage img in _startIconCache.Values)
        {
            img.Dispose();
        }
        _startIconCache.Clear();
    }

    private const int SW_HIDE = 0;
    private const int SW_SHOW = 5;
    private const int SW_MINIMIZE = 6;
    private const int SW_RESTORE = 9;
    private const int GW_OWNER = 4;
    private const int GWL_EXSTYLE = -20;
    private const int GCLP_HICON = -14;
    private const nint WS_EX_TOOLWINDOW = 0x00000080;
    private const nint WS_EX_APPWINDOW = 0x00040000;
    private const nint WS_EX_NOACTIVATE = 0x08000000;
    private const int DWMWA_CLOAKED = 14;
    private const uint PROCESS_QUERY_LIMITED_INFORMATION = 0x1000;
    private const uint WM_CLOSE = 0x0010;
    private const uint WM_GETICON = 0x007F;
    private const nint ICON_BIG = 1;
    private const nint ICON_SMALL2 = 2;
    private const uint SMTO_ABORTIFHUNG = 0x0002;
    private const uint PW_RENDERFULLCONTENT = 0x00000002;
    private const byte VK_LWIN = 0x5B;
    private const byte VK_MENU = 0x12;
    private const uint KEYEVENTF_KEYUP = 0x0002;

    private delegate bool EnumWindowsProc(nint hwnd, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct RECT { public int Left, Top, Right, Bottom; }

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

    [DllImport("user32.dll")] private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool EnumChildWindows(nint hWndParent, EnumWindowsProc lpEnumFunc, nint lParam);
    [DllImport("user32.dll")] private static extern bool IsWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsWindowVisible(nint hwnd);
    [DllImport("user32.dll")] private static extern bool IsIconic(nint hwnd);
    [DllImport("user32.dll")] private static extern bool GetWindowRect(nint hwnd, out RECT lpRect);
    [DllImport("user32.dll")] private static extern bool PrintWindow(nint hwnd, nint hdcBlt, uint nFlags);
    [DllImport("user32.dll")] private static extern nint GetForegroundWindow();
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool AllowSetForegroundWindow(uint dwProcessId);
    [DllImport("user32.dll")] private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, bool fAttach);
    [DllImport("user32.dll")] private static extern bool BringWindowToTop(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int nCmdShow);
    [DllImport("user32.dll")] private static extern nint GetWindow(nint hwnd, int uCmd);
    [DllImport("user32.dll")] private static extern nint GetWindowLongPtr(nint hwnd, int nIndex);
    [DllImport("user32.dll")] private static extern nint GetClassLongPtr(nint hwnd, int nIndex);
    [DllImport("user32.dll")] private static extern uint GetWindowThreadProcessId(nint hwnd, out uint lpdwProcessId);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetClassName(nint hwnd, StringBuilder lpClassName, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowTextLength(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern int GetWindowText(nint hwnd, StringBuilder lpString, int nMaxCount);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindow(string? lpClassName, string? lpWindowName);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint FindWindowEx(nint parent, nint childAfter, string? className, string? windowName);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint SendMessageTimeout(nint hwnd, uint msg, nint wParam, nint lParam, uint fuFlags, uint uTimeout, out nint lpdwResult);
    [DllImport("user32.dll")] private static extern void keybd_event(byte bVk, byte bScan, uint dwFlags, nuint dwExtraInfo);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("user32.dll")] private static extern bool DrawIconEx(nint hdc, int xLeft, int yTop, nint hIcon, int cxWidth, int cyWidth, uint istepIfAniCur, nint hbrFlickerFreeDraw, uint diFlags);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern uint PrivateExtractIcons(string szFileName, int nIconIndex, int cxIcon, int cyIcon, [Out] nint[] phicon, [Out] uint[] piconid, uint nIcons, uint flags);
    [DllImport("dwmapi.dll")] private static extern int DwmGetWindowAttribute(nint hwnd, int dwAttribute, out int pvAttribute, int cbAttribute);
    [DllImport("kernel32.dll")] private static extern uint GetCurrentThreadId();
    [DllImport("kernel32.dll")] private static extern nint OpenProcess(uint dwDesiredAccess, bool bInheritHandle, uint dwProcessId);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern bool QueryFullProcessImageName(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);
    [DllImport("kernel32.dll")] private static extern bool CloseHandle(nint hObject);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern nint SHGetFileInfo(string pszPath, uint dwFileAttributes, ref SHFILEINFO psfi, uint cbFileInfo, uint uFlags);
    [DllImport("ole32.dll")] private static extern int CoInitializeEx(nint pvReserved, uint dwCoInit);
    [DllImport("ole32.dll")] private static extern void CoUninitialize();
    [DllImport("user32.dll")] private static extern bool LockWorkStation();
    [DllImport("powrprof.dll", SetLastError = true)] private static extern bool SetSuspendState(bool hibernate, bool forceCritical, bool disableWakeEvent);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
}
