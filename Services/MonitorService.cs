using System.Runtime.InteropServices;

namespace MyNotch.Services;

public sealed record DisplayMonitorInfo(
    string DeviceName,
    string FriendlyName,
    int Left,
    int Top,
    int Right,
    int Bottom,
    bool IsPrimary,
    float DpiScale = 1f)
{
    public int Width => Right - Left;
    public int Height => Bottom - Top;
}

/// <summary>
/// Enumerates connected displays and resolves monitor bounds for multi-monitor notch placement.
/// </summary>
public static class MonitorService
{
    private const uint MONITORINFOF_PRIMARY = 0x00000001;
    private const uint MONITOR_DEFAULTTOPRIMARY = 0x00000001;

    private static readonly object CacheLock = new();
    private static IReadOnlyList<DisplayMonitorInfo>? _cachedMonitors;
    private static long _cacheTickMs;

    public static void InvalidateCache()
    {
        lock (CacheLock)
        {
            _cachedMonitors = null;
            _cacheTickMs = 0;
        }
    }

    public static IReadOnlyList<DisplayMonitorInfo> GetMonitors()
    {
        long now = Environment.TickCount64;
        lock (CacheLock)
        {
            if (_cachedMonitors is not null && (now - _cacheTickMs) < 5000)
            {
                return _cachedMonitors;
            }
        }

        var monitors = new List<DisplayMonitorInfo>();
        int index = 1;

        EnumDisplayMonitors(
            0,
            0,
            (nint hMonitor, nint _, ref RECT _, nint _) =>
            {
                var info = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
                if (GetMonitorInfo(hMonitor, ref info))
                {
                    bool isPrimary = (info.Flags & MONITORINFOF_PRIMARY) != 0;
                    int w = info.Monitor.Right - info.Monitor.Left;
                    int h = info.Monitor.Bottom - info.Monitor.Top;
                    string label = isPrimary
                        ? $"Display {index} (Primary • {w}×{h})"
                        : $"Display {index} ({w}×{h})";

                    monitors.Add(new DisplayMonitorInfo(
                        info.DeviceName,
                        label,
                        info.Monitor.Left,
                        info.Monitor.Top,
                        info.Monitor.Right,
                        info.Monitor.Bottom,
                        isPrimary,
                        ResolveMonitorDpiScale(hMonitor)));
                    index++;
                }

                return true;
            },
            0);

        var snapshot = monitors.ToArray();
        lock (CacheLock)
        {
            _cachedMonitors = snapshot;
            _cacheTickMs = Environment.TickCount64;
        }

        return snapshot;
    }

    public static DisplayMonitorInfo GetTargetMonitor(string? deviceName)
    {
        IReadOnlyList<DisplayMonitorInfo> monitors = GetMonitors();
        if (!string.IsNullOrWhiteSpace(deviceName))
        {
            DisplayMonitorInfo? matched = monitors.FirstOrDefault(m =>
                string.Equals(m.DeviceName, deviceName, StringComparison.OrdinalIgnoreCase));
            if (matched is not null)
            {
                return matched;
            }
        }

        DisplayMonitorInfo? primary = monitors.FirstOrDefault(m => m.IsPrimary) ?? monitors.FirstOrDefault();
        if (primary is not null)
        {
            return primary;
        }

        nint hMon = MonitorFromPoint(new POINT { X = 0, Y = 0 }, MONITOR_DEFAULTTOPRIMARY);
        var info = new MONITORINFOEX { Size = Marshal.SizeOf<MONITORINFOEX>() };
        if (hMon != 0 && GetMonitorInfo(hMon, ref info))
        {
            return new DisplayMonitorInfo(
                info.DeviceName,
                "Primary Display",
                info.Monitor.Left,
                info.Monitor.Top,
                info.Monitor.Right,
                info.Monitor.Bottom,
                true,
                ResolveMonitorDpiScale(hMon));
        }

        return new DisplayMonitorInfo(string.Empty, "Primary Display", 0, 0, GetSystemMetrics(0), GetSystemMetrics(1), true, 1f);
    }

    private static float ResolveMonitorDpiScale(nint hMonitor)
    {
        try
        {
            if (GetDpiForMonitor(hMonitor, 0, out uint dpiX, out _) == 0 && dpiX > 0)
            {
                return dpiX / 96f;
            }
        }
        catch
        {
        }
        return 1f;
    }

    private delegate bool MonitorEnumProc(nint hMonitor, nint hdcMonitor, ref RECT lprcMonitor, nint dwData);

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

    [DllImport("user32.dll")]
    private static extern bool EnumDisplayMonitors(nint hdc, nint lprcClip, MonitorEnumProc lpfnEnum, nint dwData);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern bool GetMonitorInfo(nint hMonitor, ref MONITORINFOEX lpmi);

    [DllImport("user32.dll")]
    private static extern nint MonitorFromPoint(POINT pt, uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int index);

    [DllImport("shcore.dll")]
    private static extern int GetDpiForMonitor(nint hmonitor, int dpiType, out uint dpiX, out uint dpiY);
}
