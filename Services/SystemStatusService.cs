using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Provides low-overhead CPU usage, RAM %, battery status, network throughput, and clock updates only when active.
/// </summary>
public sealed class SystemStatusService : IDisposable
{
    private const int HistoryCapacity = 24;
    private readonly DispatcherTimer _timer;
    private readonly FpsMonitorService _fpsMonitor = new();
    private readonly Queue<float> _cpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _ramHistory = new(HistoryCapacity);
    private readonly Queue<float> _gpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _fpsHistory = new(HistoryCapacity);
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevTimes;

    private long _prevBytesRecv;
    private long _prevBytesSent;
    private long _prevNetTimestamp;
    private bool _hasPrevNet;
    private bool _sampleNetwork;
    private bool _sampleFps;
    private bool _nvmlProbed;
    private bool _nvmlReady;
    private nint _nvmlDevice;
    private bool _disposed;

    public SystemStatus Current { get; private set; } = SystemStatus.Empty;

    public event Action<SystemStatus>? StatusUpdated;

    public SystemStatusService(Dispatcher dispatcher)
    {
        _timer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _timer.Tick += (_, _) => SampleAndPublish();

        SampleAndPublish();
    }

    public void SetActive(bool active, bool includeNetwork = false, bool includeFps = false)
    {
        if (_disposed)
        {
            return;
        }

        _sampleNetwork = includeNetwork;
        if (!includeNetwork)
        {
            _hasPrevNet = false;
        }

        bool enableFps = active && includeFps;
        if (_sampleFps != enableFps)
        {
            _sampleFps = enableFps;
            _fpsMonitor.SetActive(enableFps);
            if (!enableFps)
            {
                _fpsHistory.Clear();
            }
        }

        if (active && !_timer.IsEnabled)
        {
            SampleAndPublish();
            _timer.Start();
        }
        else if (!active && _timer.IsEnabled)
        {
            _timer.Stop();
        }
    }

    public void SampleNow()
    {
        if (!_disposed)
        {
            SampleAndPublish();
        }
    }

    private void SampleAndPublish()
    {
        float cpu = SampleCpuPercent();
        float ram = SampleRamPercent();
        var (gpuPct, gpuTemp) = SampleGpuTelemetry();
        var (batteryPct, isCharging, onAc) = SamplePowerStatus();
        var (downMbps, upMbps) = _sampleNetwork ? SampleNetworkMbps() : (0f, 0f);
        int? fps = _sampleFps ? _fpsMonitor.SampleFps() : null;

        PushHistory(_cpuHistory, cpu);
        PushHistory(_ramHistory, ram);
        if (gpuPct is float g)
        {
            PushHistory(_gpuHistory, g);
        }
        if (fps is int f)
        {
            PushHistory(_fpsHistory, f);
        }

        Current = new SystemStatus(cpu, ram, batteryPct, isCharging, onAc, downMbps, upMbps, DateTime.Now)
        {
            LocalArea = Current.LocalArea,
            TemperatureC = Current.TemperatureC,
            HighTempC = Current.HighTempC,
            LowTempC = Current.LowTempC,
            WeatherCode = Current.WeatherCode,
            WeatherDescription = Current.WeatherDescription,
            LocationStatus = Current.LocationStatus,
            GpuPercent = gpuPct,
            GpuTempC = gpuTemp,
            CpuHistory = _cpuHistory.ToArray(),
            RamHistory = _ramHistory.ToArray(),
            GpuHistory = _gpuHistory.Count > 0 ? _gpuHistory.ToArray() : null,
            Fps = fps,
            FpsHistory = _fpsHistory.Count > 0 ? _fpsHistory.ToArray() : null,
            FpsPermissionDenied = _sampleFps && _fpsMonitor.PermissionDenied
        };
        StatusUpdated?.Invoke(Current);
    }

    private static void PushHistory(Queue<float> queue, float value)
    {
        if (queue.Count >= HistoryCapacity)
        {
            queue.Dequeue();
        }
        queue.Enqueue(value);
    }

    private (float? Percent, int? TempC) SampleGpuTelemetry()
    {
        if (!_nvmlProbed)
        {
            _nvmlProbed = true;
            try
            {
                if (nvmlInit_v2() == 0 && nvmlDeviceGetHandleByIndex_v2(0, out nint dev) == 0 && dev != 0)
                {
                    _nvmlDevice = dev;
                    _nvmlReady = true;
                }
            }
            catch
            {
                _nvmlReady = false;
            }
        }

        if (!_nvmlReady || _nvmlDevice == 0)
        {
            return (null, null);
        }

        try
        {
            float? gpuPct = nvmlDeviceGetUtilizationRates(_nvmlDevice, out NvmlUtilization util) == 0
                ? Math.Clamp(util.Gpu, 0, 100)
                : null;
            int? gpuTemp = nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint temp) == 0
                ? (int)temp
                : null;
            return (gpuPct, gpuTemp);
        }
        catch
        {
            _nvmlReady = false;
            return (null, null);
        }
    }

    public void UpdateLocalConditions(string area, float? temperatureC, int? weatherCode, string description, float? highTempC = null, float? lowTempC = null, string? locationStatus = null)
    {
        if (_disposed) return;
        Current = Current with
        {
            LocalArea = area,
            TemperatureC = temperatureC,
            HighTempC = highTempC ?? Current.HighTempC,
            LowTempC = lowTempC ?? Current.LowTempC,
            WeatherCode = weatherCode,
            WeatherDescription = description,
            LocationStatus = locationStatus ?? Current.LocationStatus
        };
        StatusUpdated?.Invoke(Current);
    }

    private float SampleCpuPercent()
    {
        if (!GetSystemTimes(out FILETIME idleFt, out FILETIME kernelFt, out FILETIME userFt))
        {
            return Current.CpuPercent;
        }

        ulong idle = ToUInt64(idleFt);
        ulong kernel = ToUInt64(kernelFt);
        ulong user = ToUInt64(userFt);

        if (!_hasPrevTimes)
        {
            _prevIdle = idle;
            _prevKernel = kernel;
            _prevUser = user;
            _hasPrevTimes = true;
            return 0f;
        }

        ulong idleDiff = idle - _prevIdle;
        ulong totalDiff = (kernel - _prevKernel) + (user - _prevUser);

        _prevIdle = idle;
        _prevKernel = kernel;
        _prevUser = user;

        if (totalDiff == 0)
        {
            return Current.CpuPercent;
        }

        double busy = (double)(totalDiff - idleDiff) / totalDiff;
        return Math.Clamp((float)(busy * 100.0), 0f, 100f);
    }

    private static float SampleRamPercent()
    {
        var mem = new MEMORYSTATUSEX { dwLength = (uint)Marshal.SizeOf<MEMORYSTATUSEX>() };
        if (GlobalMemoryStatusEx(ref mem))
        {
            return Math.Clamp(mem.dwMemoryLoad, 0f, 100f);
        }

        return 0f;
    }

    private (float DownMbps, float UpMbps) SampleNetworkMbps()
    {
        try
        {
            long totalRecv = 0;
            long totalSent = 0;

            foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
            {
                if (nic.OperationalStatus != OperationalStatus.Up ||
                    nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel)
                {
                    continue;
                }

                IPInterfaceStatistics stats = nic.GetIPStatistics();
                totalRecv += stats.BytesReceived;
                totalSent += stats.BytesSent;
            }

            long now = Stopwatch.GetTimestamp();
            if (!_hasPrevNet)
            {
                _prevBytesRecv = totalRecv;
                _prevBytesSent = totalSent;
                _prevNetTimestamp = now;
                _hasPrevNet = true;
                return (0f, 0f);
            }

            double elapsed = (now - _prevNetTimestamp) / (double)Stopwatch.Frequency;
            long diffRecv = Math.Max(0, totalRecv - _prevBytesRecv);
            long diffSent = Math.Max(0, totalSent - _prevBytesSent);

            _prevBytesRecv = totalRecv;
            _prevBytesSent = totalSent;
            _prevNetTimestamp = now;

            if (elapsed <= 0.05)
            {
                return (Current.DownloadMbps, Current.UploadMbps);
            }

            float down = (float)((diffRecv * 8.0) / (elapsed * 1_000_000.0));
            float up = (float)((diffSent * 8.0) / (elapsed * 1_000_000.0));
            return (MathF.Max(0f, down), MathF.Max(0f, up));
        }
        catch
        {
            return (0f, 0f);
        }
    }

    private static (int? Percent, bool IsCharging, bool OnAcPower) SamplePowerStatus()
    {
        if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS status))
        {
            return (null, false, true);
        }

        bool noBattery = (status.BatteryFlag & 128) != 0 || status.BatteryLifePercent == 255;
        int? pct = noBattery ? null : Math.Clamp((int)status.BatteryLifePercent, 0, 100);
        bool charging = (status.BatteryFlag & 8) != 0;
        bool onAc = status.ACLineStatus == 1;
        return (pct, charging, onAc);
    }

    private static ulong ToUInt64(FILETIME ft) => ((ulong)ft.dwHighDateTime << 32) | ft.dwLowDateTime;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _timer.Stop();
        _fpsMonitor.Dispose();
        if (_nvmlReady)
        {
            try { nvmlShutdown(); } catch { }
            _nvmlReady = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlUtilization
    {
        public uint Gpu;
        public uint Memory;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlInit_v2();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlShutdown();

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetHandleByIndex_v2(uint index, out nint device);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetUtilizationRates(nint device, out NvmlUtilization utilization);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, uint sensorType, out uint temp);

    [StructLayout(LayoutKind.Sequential)]
    private struct FILETIME
    {
        public uint dwLowDateTime;
        public uint dwHighDateTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public int BatteryLifeTime;
        public int BatteryFullLifeTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MEMORYSTATUSEX
    {
        public uint dwLength;
        public uint dwMemoryLoad;
        public ulong ullTotalPhys;
        public ulong ullAvailPhys;
        public ulong ullTotalPageFile;
        public ulong ullAvailPageFile;
        public ulong ullTotalVirtual;
        public ulong ullAvailVirtual;
        public ulong ullAvailExtendedVirtual;
    }

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemTimes(out FILETIME idleTime, out FILETIME kernelTime, out FILETIME userTime);

    [DllImport("kernel32.dll")]
    private static extern bool GlobalMemoryStatusEx(ref MEMORYSTATUSEX lpBuffer);

    [DllImport("kernel32.dll")]
    private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS lpSystemPowerStatus);
}
