using System.Diagnostics;
using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Provides low-overhead background CPU usage, RAM %, GPU/VRAM telemetry, battery status,
/// cached network throughput, FPS metrics, and clock updates off the UI thread.
/// </summary>
public sealed class SystemStatusService : IDisposable
{
    private const int HistoryCapacity = 24;
    private const uint PdhFmtDouble = 0x00000200;
    private const int PdhMoreData = unchecked((int)0x800007D2);

    private readonly Dispatcher _dispatcher;
    private readonly FpsMonitorService _fpsMonitor = new();
    private readonly object _stateLock = new();
    private readonly Queue<float> _cpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _ramHistory = new(HistoryCapacity);
    private readonly Queue<float> _gpuHistory = new(HistoryCapacity);
    private readonly Queue<float> _fpsHistory = new(HistoryCapacity);
    private ulong _prevIdle;
    private ulong _prevKernel;
    private ulong _prevUser;
    private bool _hasPrevTimes;

    private NetworkInterface[]? _cachedNics;
    private volatile bool _nicsDirty = true;
    private long _prevBytesRecv;
    private long _prevBytesSent;
    private long _prevNetTimestamp;
    private bool _hasPrevNet;
    private volatile bool _active;
    private volatile bool _sampleNetwork;
    private volatile bool _sampleFps;

    private bool _nvmlProbed;
    private bool _nvmlReady;
    private nint _nvmlDevice;

    private bool _pdhProbed;
    private bool _pdhReady;
    private nint _pdhQuery;
    private nint _pdhCounter;
    private nint _pdhBuffer;
    private uint _pdhBufferBytes;
    private long _lastPdhTick;
    private float? _lastPdhGpuPct;

    private CancellationTokenSource? _loopCts;
    private Task? _loopTask;
    private bool _disposed;

    public SystemStatus Current { get; private set; } = SystemStatus.Empty;

    public event Action<SystemStatus>? StatusUpdated;

    public SystemStatusService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        NetworkChange.NetworkAddressChanged += OnNetworkAddressChanged;
        // Seed initial snapshot cheaply on a worker thread so startup UI stays unblocked.
        _ = Task.Run(() =>
        {
            if (!_disposed)
            {
                SampleAndPublish();
            }
        });
    }

    private void OnNetworkAddressChanged(object? sender, EventArgs e) => _nicsDirty = true;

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
                lock (_stateLock)
                {
                    _fpsHistory.Clear();
                }
            }
        }

        if (active == _active)
        {
            return;
        }

        _active = active;
        if (active)
        {
            StartLoop();
        }
        else
        {
            StopLoop();
        }
    }

    private void StartLoop()
    {
        StopLoop();
        var cts = new CancellationTokenSource();
        _loopCts = cts;
        _loopTask = Task.Run(() => RunSamplerLoopAsync(cts.Token), cts.Token);
    }

    private void StopLoop()
    {
        CancellationTokenSource? cts = Interlocked.Exchange(ref _loopCts, null);
        if (cts is not null)
        {
            try { cts.Cancel(); } catch { }
            cts.Dispose();
        }
        _loopTask = null;
    }

    private async Task RunSamplerLoopAsync(CancellationToken ct)
    {
        try
        {
            SampleAndPublish();
            using var timer = new PeriodicTimer(TimeSpan.FromSeconds(1));
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false))
            {
                if (_disposed || !_active)
                {
                    break;
                }
                SampleAndPublish();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            AppLog.Write("SystemStatus sampler loop", ex);
        }
    }

    public void SampleNow()
    {
        if (!_disposed)
        {
            _ = Task.Run(() =>
            {
                if (!_disposed)
                {
                    SampleAndPublish();
                }
            });
        }
    }

    private void SampleAndPublish()
    {
        float cpu = SampleCpuPercent();
        float ram = SampleRamPercent();
        var (gpuPct, gpuTemp, vramGb) = SampleGpuTelemetry();
        var (batteryPct, isCharging, onAc) = SamplePowerStatus();
        var (downMbps, upMbps) = _sampleNetwork ? SampleNetworkMbps() : (0f, 0f);
        var (fps, onePctLow, frameTimeMs) = _sampleFps ? _fpsMonitor.SampleMetrics() : (null, null, null);
        bool permDenied = _sampleFps && _fpsMonitor.PermissionDenied;

        SystemStatus snapshot;
        lock (_stateLock)
        {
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

            SystemStatus prev = Current;
            snapshot = new SystemStatus(cpu, ram, batteryPct, isCharging, onAc, downMbps, upMbps, DateTime.Now)
            {
                LocalArea = prev.LocalArea,
                TemperatureC = prev.TemperatureC,
                HighTempC = prev.HighTempC,
                LowTempC = prev.LowTempC,
                WeatherCode = prev.WeatherCode,
                WeatherDescription = prev.WeatherDescription,
                LocationStatus = prev.LocationStatus,
                GpuPercent = gpuPct,
                GpuTempC = gpuTemp,
                VramUsedGb = vramGb,
                CpuHistory = _cpuHistory.ToArray(),
                RamHistory = _ramHistory.ToArray(),
                GpuHistory = _gpuHistory.Count > 0 ? _gpuHistory.ToArray() : null,
                Fps = fps,
                OnePercentLowFps = onePctLow,
                FrameTimeMs = frameTimeMs,
                FpsHistory = _fpsHistory.Count > 0 ? _fpsHistory.ToArray() : null,
                FpsPermissionDenied = permDenied
            };
            Current = snapshot;
        }

        if (_disposed || _dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished)
        {
            return;
        }

        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_disposed)
            {
                StatusUpdated?.Invoke(snapshot);
            }
        });
    }

    private static void PushHistory(Queue<float> queue, float value)
    {
        if (queue.Count >= HistoryCapacity)
        {
            queue.Dequeue();
        }
        queue.Enqueue(value);
    }

    private (float? Percent, int? TempC, float? VramUsedGb) SampleGpuTelemetry()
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

        if (_nvmlReady && _nvmlDevice != 0)
        {
            try
            {
                float? gpuPct = nvmlDeviceGetUtilizationRates(_nvmlDevice, out NvmlUtilization util) == 0
                    ? Math.Clamp(util.Gpu, 0, 100)
                    : null;
                int? gpuTemp = nvmlDeviceGetTemperature(_nvmlDevice, 0, out uint temp) == 0
                    ? (int)temp
                    : null;
                float? vramGb = nvmlDeviceGetMemoryInfo(_nvmlDevice, out NvmlMemory mem) == 0 && mem.Used > 0
                    ? (float)Math.Round(mem.Used / (1024.0 * 1024.0 * 1024.0), 1)
                    : null;
                return (gpuPct, gpuTemp, vramGb);
            }
            catch
            {
                _nvmlReady = false;
            }
        }

        // Cross-vendor fallback (AMD / Intel / non-NVML): throttled 2s native pdh.dll 3D engine utilization.
        float? fallbackPct = SamplePdhGpu3dPercent();
        return (fallbackPct, null, null);
    }

    private float? SamplePdhGpu3dPercent()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastPdhTick != 0 && (now - _lastPdhTick) / (double)Stopwatch.Frequency < 2.0)
        {
            return _lastPdhGpuPct;
        }
        _lastPdhTick = now;

        try
        {
            if (!_pdhProbed)
            {
                _pdhProbed = true;
                if (PdhOpenQueryW(null, nint.Zero, out nint query) == 0 && query != nint.Zero)
                {
                    if (PdhAddEnglishCounterW(query, @"\GPU Engine(*engtype_3D)\Utilization Percentage", nint.Zero, out nint counter) == 0 && counter != nint.Zero)
                    {
                        _pdhQuery = query;
                        _pdhCounter = counter;
                        _ = PdhCollectQueryData(_pdhQuery); // Prime baseline delta sample.
                        _pdhReady = true;
                    }
                    else
                    {
                        PdhCloseQuery(query);
                    }
                }
                return _lastPdhGpuPct;
            }

            if (!_pdhReady || _pdhQuery == nint.Zero || _pdhCounter == nint.Zero)
            {
                return null;
            }

            if (PdhCollectQueryData(_pdhQuery) != 0)
            {
                return _lastPdhGpuPct;
            }

            uint bufSize = _pdhBufferBytes;
            uint itemCount = 0;
            int status = PdhGetFormattedCounterArrayW(_pdhCounter, PdhFmtDouble, ref bufSize, ref itemCount, _pdhBuffer);
            if (status == PdhMoreData || (_pdhBuffer == nint.Zero && bufSize > 0))
            {
                uint allocSize = Math.Max(bufSize, 4096u);
                if (_pdhBuffer != nint.Zero) Marshal.FreeHGlobal(_pdhBuffer);
                _pdhBuffer = Marshal.AllocHGlobal((int)allocSize);
                _pdhBufferBytes = allocSize;
                bufSize = allocSize;
                status = PdhGetFormattedCounterArrayW(_pdhCounter, PdhFmtDouble, ref bufSize, ref itemCount, _pdhBuffer);
            }

            if (status != 0 || itemCount == 0 || _pdhBuffer == nint.Zero)
            {
                return _lastPdhGpuPct;
            }

            double sum = 0;
            int itemStride = Marshal.SizeOf<PDH_FMT_COUNTERVALUE_ITEM_W>();
            for (int i = 0; i < (int)itemCount; i++)
            {
                nint ptr = _pdhBuffer + (i * itemStride);
                var item = Marshal.PtrToStructure<PDH_FMT_COUNTERVALUE_ITEM_W>(ptr);
                if (item.FmtValue.CStatus == 0 && double.IsFinite(item.FmtValue.DoubleValue) && item.FmtValue.DoubleValue > 0)
                {
                    sum += item.FmtValue.DoubleValue;
                }
            }

            _lastPdhGpuPct = Math.Clamp((float)sum, 0f, 100f);
            return _lastPdhGpuPct;
        }
        catch
        {
            _pdhReady = false;
            return _lastPdhGpuPct;
        }
    }

    public void UpdateLocalConditions(string area, float? temperatureC, int? weatherCode, string description, float? highTempC = null, float? lowTempC = null, string? locationStatus = null)
    {
        if (_disposed) return;
        SystemStatus snapshot;
        lock (_stateLock)
        {
            snapshot = Current with
            {
                LocalArea = area,
                TemperatureC = temperatureC,
                HighTempC = highTempC ?? Current.HighTempC,
                LowTempC = lowTempC ?? Current.LowTempC,
                WeatherCode = weatherCode,
                WeatherDescription = description,
                LocationStatus = locationStatus ?? Current.LocationStatus
            };
            Current = snapshot;
        }

        if (_dispatcher.HasShutdownStarted || _dispatcher.HasShutdownFinished) return;
        _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () =>
        {
            if (!_disposed)
            {
                StatusUpdated?.Invoke(snapshot);
            }
        });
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
            if (_nicsDirty || _cachedNics is null)
            {
                _nicsDirty = false;
                var active = new List<NetworkInterface>(4);
                foreach (NetworkInterface nic in NetworkInterface.GetAllNetworkInterfaces())
                {
                    if (nic.OperationalStatus == OperationalStatus.Up &&
                        nic.NetworkInterfaceType is not (NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel))
                    {
                        active.Add(nic);
                    }
                }
                _cachedNics = active.ToArray();
            }

            long totalRecv = 0;
            long totalSent = 0;

            foreach (NetworkInterface nic in _cachedNics)
            {
                if (nic.OperationalStatus != OperationalStatus.Up)
                {
                    _nicsDirty = true;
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
        NetworkChange.NetworkAddressChanged -= OnNetworkAddressChanged;
        StopLoop();
        _fpsMonitor.Dispose();
        if (_pdhQuery != nint.Zero)
        {
            try { PdhCloseQuery(_pdhQuery); } catch { }
            _pdhQuery = nint.Zero;
            _pdhCounter = nint.Zero;
        }
        if (_pdhBuffer != nint.Zero)
        {
            Marshal.FreeHGlobal(_pdhBuffer);
            _pdhBuffer = nint.Zero;
            _pdhBufferBytes = 0;
        }
        if (_nvmlReady)
        {
            try { nvmlShutdown(); } catch { }
            _nvmlReady = false;
        }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PDH_FMT_COUNTERVALUE
    {
        public uint CStatus;
        public double DoubleValue;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PDH_FMT_COUNTERVALUE_ITEM_W
    {
        public nint SzName;
        public PDH_FMT_COUNTERVALUE FmtValue;
    }

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhOpenQueryW(string? szDataSource, nint dwUserData, out nint phQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhAddEnglishCounterW(nint hQuery, string szFullCounterPath, nint dwUserData, out nint phCounter);

    [DllImport("pdh.dll")]
    private static extern int PdhCollectQueryData(nint hQuery);

    [DllImport("pdh.dll", CharSet = CharSet.Unicode)]
    private static extern int PdhGetFormattedCounterArrayW(
        nint hCounter,
        uint dwFormat,
        ref uint lpdwBufferSize,
        ref uint lpdwItemCount,
        nint itemBuffer);

    [DllImport("pdh.dll")]
    private static extern int PdhCloseQuery(nint hQuery);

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

    [StructLayout(LayoutKind.Sequential)]
    private struct NvmlMemory
    {
        public ulong Total;
        public ulong Free;
        public ulong Used;
    }

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetTemperature(nint device, uint sensorType, out uint temp);

    [DllImport("nvml.dll", CallingConvention = CallingConvention.Cdecl)]
    private static extern int nvmlDeviceGetMemoryInfo(nint device, out NvmlMemory memory);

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
