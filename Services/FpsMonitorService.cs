using System.Diagnostics;
using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// Anti-cheat-safe, zero-injection real-time FPS monitor powered by native Win32 ETW
/// (Microsoft-Windows-DXGI and Microsoft-Windows-D3D9 Present events).
/// Runs strictly on demand while the Game Strip is active and FPS display is enabled.
/// </summary>
public sealed class FpsMonitorService : IDisposable
{
    private const string SessionName = "MyNotchFpsEtwSession";

    private static readonly Guid DxgiProviderGuid = new("CA11C036-0102-4A2D-A6AD-F03CFED5D3C9");
    private static readonly Guid D3D9ProviderGuid = new("783ACA0A-790E-4D7F-8451-AA850511C6B9");

    private const ushort DxgiEventPresentStart = 42;
    private const ushort DxgiEventPresentMpoStart = 55;
    private const ushort D3D9EventPresentStart = 1;

    private const uint ErrorSuccess = 0;
    private const uint ErrorAccessDenied = 5;
    private const uint ErrorAlreadyExists = 183;
    private const uint ErrorNotFound = 1168;
    private const uint ErrorWmiInstanceNotFound = 4201;

    private const uint WnodeFlagTracedGuid = 0x00020000;
    private const uint EventTraceRealTimeMode = 0x00000100;
    private const uint EventTraceControlStop = 1;
    private const uint EventControlCodeEnableProvider = 1;
    private const byte TraceLevelInformation = 4;

    private const uint ProcessTraceModeRealTime = 0x00000100;
    private const uint ProcessTraceModeRawTimestamp = 0x00001000;
    private const uint ProcessTraceModeEventRecord = 0x10000000;
    private const ulong InvalidProcessTraceHandle = unchecked((ulong)-1);

    private const int RingCapacity = 2048;
    private const int RingMask = RingCapacity - 1;
    private const int MaxDeltaSamples = 1024;
    private const double MinWindowSeconds = 0.20;
    private const double SampleWindowSeconds = 1.15;
    private const double MaxStaleSeconds = 2.40;
    private const double MaxValidFrameMs = 250.0;

    private readonly object _lifecycleLock = new();
    private readonly uint _selfPid = (uint)Environment.ProcessId;
    private readonly long[] _targetRing = new long[RingCapacity];
    private readonly long[] _fallbackRing = new long[RingCapacity];
    private readonly FallbackCandidate[] _fallbackCandidates = new FallbackCandidate[4];
    private readonly double[] _deltaScratch = new double[MaxDeltaSamples];
    private readonly System.Text.StringBuilder _procNameBuf = new(64);

    // Keep callback delegate alive for the lifetime of the service to prevent GC collection during ProcessTrace.
    private readonly EventRecordCallback _eventCallback;

    private ulong _sessionHandle;
    private ulong _traceHandle = InvalidProcessTraceHandle;
    private Thread? _traceThread;
    private long _targetRingWriteSeq;
    private long _fallbackRingWriteSeq;
    private uint _targetPid;
    private uint _fallbackPid;
    private uint _dwmPid;
    private uint _explorerPid;
    private long _lastShellPidRefreshTicks;
    private bool _active;
    private bool _permissionDenied;
    private bool _loggedPermissionHint;
    private bool _disposed;
    private long _fileTimeThreshold;

    public bool PermissionDenied => Volatile.Read(ref _permissionDenied);

    public FpsMonitorService()
    {
        _eventCallback = OnEventRecord;
        RefreshExcludedShellPids();
    }

    public void SetActive(bool active)
    {
        lock (_lifecycleLock)
        {
            if (_disposed || _active == active)
            {
                return;
            }

            if (active)
            {
                StartSessionLocked();
            }
            else
            {
                StopSessionLocked();
            }
        }
    }

    /// <summary>
    /// Samples Avg FPS, 1% Low FPS, and median frametime (ms) from lock-free ETW DXGI/D3D9 Present timestamps.
    /// Runs off the UI thread with zero allocations.
    /// </summary>
    public (int? Fps, int? OnePercentLowFps, float? FrameTimeMs) SampleMetrics()
    {
        if (!_active || Volatile.Read(ref _permissionDenied) || _disposed)
        {
            return (null, null, null);
        }

        RefreshTargetPid();
        long nowQpc = Stopwatch.GetTimestamp();
        long freq = Stopwatch.Frequency;
        if (freq <= 0)
        {
            return (null, null, null);
        }

        var primary = AnalyzeRing(_targetRing, ref _targetRingWriteSeq, nowQpc, freq);
        if (primary.Fps is int pFps && primary.PresentCount >= 2)
        {
            return (pFps, primary.OnePercentLowFps, primary.FrameTimeMs);
        }

        var fallback = AnalyzeRing(_fallbackRing, ref _fallbackRingWriteSeq, nowQpc, freq);
        if (fallback.Fps is int fFps && fallback.PresentCount >= 12)
        {
            return (fFps, fallback.OnePercentLowFps, fallback.FrameTimeMs);
        }

        return (null, null, null);
    }

    public int? SampleFps() => SampleMetrics().Fps;

    private (int? Fps, int? OnePercentLowFps, float? FrameTimeMs, int PresentCount) AnalyzeRing(
        long[] ring,
        ref long writeSeqField,
        long nowQpc,
        long freq)
    {
        long latestSeq = Volatile.Read(ref writeSeqField);
        if (latestSeq <= 1)
        {
            return (null, null, null, 0);
        }

        long maxStaleQpc = (long)(MaxStaleSeconds * freq);
        long windowQpc = (long)(SampleWindowSeconds * freq);
        long oldestReadableSeq = Math.Max(0, latestSeq - RingCapacity);

        int deltaCount = 0;
        int validPresents = 0;
        long newerTs = 0;
        long newestValidTs = 0;
        long oldestValidTs = 0;
        long minTimestamp = 0;

        for (long seq = latestSeq - 1; seq >= oldestReadableSeq && deltaCount < MaxDeltaSamples; seq--)
        {
            long ts = Volatile.Read(ref ring[(int)(seq & RingMask)]);
            if (ts <= 0 || ts > nowQpc + freq)
            {
                continue;
            }
            if (newestValidTs == 0)
            {
                // ETW flushes buffers periodically (1s FlushTimer), so check staleness relative to nowQpc
                // and anchor the 1.15s averaging window to the newest captured frame timestamp.
                if ((nowQpc - ts) > maxStaleQpc)
                {
                    return (null, null, null, 0);
                }
                newestValidTs = ts;
                minTimestamp = newestValidTs - windowQpc;
            }
            if (ts < minTimestamp)
            {
                break;
            }

            oldestValidTs = ts;
            validPresents++;

            if (newerTs > ts)
            {
                double dtMs = (newerTs - ts) * 1000.0 / freq;
                if (dtMs > 0.2 && dtMs <= MaxValidFrameMs)
                {
                    _deltaScratch[deltaCount++] = dtMs;
                }
            }
            newerTs = ts;
        }

        if (validPresents < 2 || deltaCount < 1)
        {
            return (null, null, null, validPresents);
        }

        double spanSec = Math.Max(MinWindowSeconds, (newestValidTs - oldestValidTs) / (double)freq);

        double sumMs = 0;
        for (int i = 0; i < deltaCount; i++)
        {
            sumMs += _deltaScratch[i];
        }
        double avgByDeltas = sumMs > 1.0 ? (deltaCount * 1000.0) / sumMs : 0;
        double rawFps = (validPresents - 1) / spanSec;
        double blendedFps = avgByDeltas > 0 ? Math.Min(Math.Max(avgByDeltas, rawFps * 0.85), Math.Max(rawFps, avgByDeltas)) : rawFps;
        int avgFps = Math.Clamp((int)Math.Round(blendedFps), 1, 999);

        Array.Sort(_deltaScratch, 0, deltaCount);
        double medianMs = _deltaScratch[deltaCount / 2];
        int p99Idx = Math.Clamp((int)Math.Ceiling(deltaCount * 0.99) - 1, 0, deltaCount - 1);
        double p99Ms = _deltaScratch[p99Idx];
        int onePctLow = p99Ms > 0.2
            ? Math.Clamp((int)Math.Round(1000.0 / p99Ms), 1, avgFps)
            : avgFps;

        return (avgFps, onePctLow, (float)Math.Round(medianMs, 1), validPresents);
    }

    private void StartSessionLocked()
    {
        if (_active)
        {
            return;
        }

        // Clean up any orphaned session left by an unclean previous shutdown.
        StopExistingSessionByName();

        nint propsMem = AllocSessionProperties(out uint bufferSize);
        try
        {
            uint status = StartTraceW(out ulong sessionHandle, SessionName, propsMem);
            if (status == ErrorAlreadyExists)
            {
                StopExistingSessionByName();
                status = StartTraceW(out sessionHandle, SessionName, propsMem);
            }

            if (status == ErrorAccessDenied)
            {
                Volatile.Write(ref _permissionDenied, true);
                if (!_loggedPermissionHint)
                {
                    _loggedPermissionHint = true;
                    AppLog.Write("FPS ETW", "Access denied starting DXGI trace session (requires Administrator or Performance Log Users group).");
                }
                return;
            }

            if (status != ErrorSuccess || sessionHandle == 0)
            {
                AppLog.Write("FPS ETW", $"StartTraceW failed with Win32 error {status}.");
                return;
            }

            Volatile.Write(ref _permissionDenied, false);
            _sessionHandle = sessionHandle;
            _fileTimeThreshold = DateTime.UtcNow.ToFileTimeUtc() - (long)TimeSpan.FromDays(365).TotalSeconds * 10_000_000L;

            // Enable DXGI and D3D9 Present providers at informational level (low volume, present-only).
            Guid dxgi = DxgiProviderGuid;
            Guid d3d9 = D3D9ProviderGuid;
            uint dxgiEn = EnableTraceEx2(_sessionHandle, ref dxgi, EventControlCodeEnableProvider, TraceLevelInformation, ulong.MaxValue, 0, 0, nint.Zero);
            uint d3d9En = EnableTraceEx2(_sessionHandle, ref d3d9, EventControlCodeEnableProvider, TraceLevelInformation, ulong.MaxValue, 0, 0, nint.Zero);
            if (dxgiEn == ErrorAccessDenied && d3d9En == ErrorAccessDenied)
            {
                Volatile.Write(ref _permissionDenied, true);
                if (!_loggedPermissionHint)
                {
                    _loggedPermissionHint = true;
                    AppLog.Write("FPS ETW", "Access denied enabling DXGI/D3D9 trace providers.");
                }
                StopSessionHandleOnly(_sessionHandle);
                _sessionHandle = 0;
                return;
            }

            var logFile = new EVENT_TRACE_LOGFILEW
            {
                LoggerName = SessionName,
                // Request raw QPC timestamps matching Wnode.ClientContext = 1 (Stopwatch.GetTimestamp units)
                // so ProcessTrace does not convert EVENT_HEADER.TimeStamp to UTC FILETIME.
                ProcessTraceMode = ProcessTraceModeRealTime | ProcessTraceModeEventRecord | ProcessTraceModeRawTimestamp,
                EventRecordCallback = Marshal.GetFunctionPointerForDelegate(_eventCallback)
            };

            ulong traceHandle = OpenTraceW(ref logFile);
            if (traceHandle == InvalidProcessTraceHandle)
            {
                int err = Marshal.GetLastWin32Error();
                AppLog.Write("FPS ETW", $"OpenTraceW failed with Win32 error {err}.");
                StopSessionHandleOnly(_sessionHandle);
                _sessionHandle = 0;
                return;
            }

            _traceHandle = traceHandle;
            Array.Clear(_targetRing);
            Array.Clear(_fallbackRing);
            Array.Clear(_fallbackCandidates);
            Volatile.Write(ref _targetRingWriteSeq, 0);
            Volatile.Write(ref _fallbackRingWriteSeq, 0);
            Volatile.Write(ref _fallbackPid, 0);
            RefreshTargetPid();

            _active = true;
            _traceThread = new Thread(RunTraceLoop)
            {
                Name = "MyNotch.FpsEtw",
                IsBackground = true,
                Priority = ThreadPriority.BelowNormal
            };
            _traceThread.Start(traceHandle);
        }
        finally
        {
            Marshal.FreeHGlobal(propsMem);
        }
    }

    private void RunTraceLoop(object? state)
    {
        if (state is not ulong handle || handle == InvalidProcessTraceHandle)
        {
            return;
        }

        try
        {
            ulong[] handles = { handle };
            ProcessTrace(handles, 1, nint.Zero, nint.Zero);
        }
        catch (Exception ex)
        {
            AppLog.Write("FPS ETW", ex);
        }
    }

    private unsafe void OnEventRecord(nint recordPtr)
    {
        if (recordPtr == nint.Zero || !_active)
        {
            return;
        }

        EVENT_HEADER* header = (EVENT_HEADER*)recordPtr;
        uint pid = header->ProcessId;
        if (pid <= 4 || pid == _selfPid)
        {
            return;
        }

        ushort eventId = header->EventDescriptor.Id;
        bool isPresent =
            (header->ProviderId == DxgiProviderGuid && (eventId == DxgiEventPresentStart || eventId == DxgiEventPresentMpoStart)) ||
            (header->ProviderId == D3D9ProviderGuid && eventId == D3D9EventPresentStart);

        if (!isPresent)
        {
            return;
        }

        uint targetPid = Volatile.Read(ref _targetPid);
        long ts = header->TimeStamp;
        if (ts <= 0 || (_fileTimeThreshold > 0 && ts >= _fileTimeThreshold))
        {
            ts = Stopwatch.GetTimestamp();
        }

        if (pid == targetPid)
        {
            long seq = _targetRingWriteSeq;
            Volatile.Write(ref _targetRing[(int)(seq & RingMask)], ts);
            Volatile.Write(ref _targetRingWriteSeq, seq + 1);
            return;
        }

        if (pid == Volatile.Read(ref _dwmPid) || pid == Volatile.Read(ref _explorerPid))
        {
            return;
        }

        int bestIdx = -1;
        int freeIdx = -1;
        int maxCount = -1;
        uint topPid = 0;

        for (int i = 0; i < _fallbackCandidates.Length; i++)
        {
            if (_fallbackCandidates[i].Pid == pid)
            {
                _fallbackCandidates[i].Count++;
                bestIdx = i;
            }
            else if (_fallbackCandidates[i].Pid == 0 && freeIdx < 0)
            {
                freeIdx = i;
            }

            if (_fallbackCandidates[i].Pid != 0 && _fallbackCandidates[i].Count > maxCount)
            {
                maxCount = _fallbackCandidates[i].Count;
                topPid = _fallbackCandidates[i].Pid;
            }
        }

        if (bestIdx < 0)
        {
            int slot = freeIdx >= 0 ? freeIdx : 0;
            _fallbackCandidates[slot] = new FallbackCandidate { Pid = pid, Count = 1 };
            if (1 > maxCount)
            {
                topPid = pid;
            }
        }

        if (topPid != 0 && pid == topPid)
        {
            if (Volatile.Read(ref _fallbackPid) != topPid)
            {
                Volatile.Write(ref _fallbackPid, topPid);
            }
            long seq = _fallbackRingWriteSeq;
            Volatile.Write(ref _fallbackRing[(int)(seq & RingMask)], ts);
            Volatile.Write(ref _fallbackRingWriteSeq, seq + 1);
        }
    }

    private void StopSessionLocked()
    {
        _active = false;

        ulong sessionHandle = _sessionHandle;
        ulong traceHandle = _traceHandle;
        Thread? thread = _traceThread;

        _sessionHandle = 0;
        _traceHandle = InvalidProcessTraceHandle;
        _traceThread = null;

        if (sessionHandle != 0)
        {
            StopSessionHandleOnly(sessionHandle);
        }

        if (traceHandle != InvalidProcessTraceHandle)
        {
            try { CloseTrace(traceHandle); } catch { }
        }

        if (thread is not null && thread.IsAlive)
        {
            try { thread.Join(500); } catch { }
        }

        Array.Clear(_targetRing);
        Array.Clear(_fallbackRing);
        Array.Clear(_fallbackCandidates);
        Volatile.Write(ref _targetRingWriteSeq, 0);
        Volatile.Write(ref _fallbackRingWriteSeq, 0);
    }

    private static void StopSessionHandleOnly(ulong sessionHandle)
    {
        nint propsMem = AllocSessionProperties(out _);
        try
        {
            ControlTraceW(sessionHandle, null, propsMem, EventTraceControlStop);
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(propsMem);
        }
    }

    private static void StopExistingSessionByName()
    {
        nint propsMem = AllocSessionProperties(out _);
        try
        {
            uint status = ControlTraceW(0, SessionName, propsMem, EventTraceControlStop);
            if (status != ErrorSuccess && status != ErrorWmiInstanceNotFound && status != ErrorNotFound && status != ErrorAccessDenied)
            {
                // Ignore harmless cleanup failures on non-existent sessions.
            }
        }
        catch { }
        finally
        {
            Marshal.FreeHGlobal(propsMem);
        }
    }

    private static nint AllocSessionProperties(out uint totalSize)
    {
        uint structSize = (uint)Marshal.SizeOf<EVENT_TRACE_PROPERTIES>();
        uint nameBytes = (uint)((SessionName.Length + 1) * sizeof(char));
        totalSize = structSize + nameBytes + 64u;

        nint mem = Marshal.AllocHGlobal((int)totalSize);
        unsafe
        {
            new Span<byte>((void*)mem, (int)totalSize).Clear();
        }

        var props = new EVENT_TRACE_PROPERTIES
        {
            Wnode = new WNODE_HEADER
            {
                BufferSize = totalSize,
                Flags = WnodeFlagTracedGuid,
                ClientContext = 1 // QPC clock resolution
            },
            BufferSize = 64,
            MinimumBuffers = 2,
            MaximumBuffers = 8,
            LogFileMode = EventTraceRealTimeMode,
            FlushTimer = 1,
            LoggerNameOffset = structSize
        };

        Marshal.StructureToPtr(props, mem, fDeleteOld: false);
        return mem;
    }

    private void RefreshTargetPid()
    {
        long now = Stopwatch.GetTimestamp();
        if (_lastShellPidRefreshTicks == 0 || (now - _lastShellPidRefreshTicks) / (double)Stopwatch.Frequency > 15.0)
        {
            _lastShellPidRefreshTicks = now;
            RefreshExcludedShellPids();
        }

        nint hwnd = GetForegroundWindow();
        if (hwnd == nint.Zero)
        {
            return;
        }

        _ = GetWindowThreadProcessId(hwnd, out uint pid);
        if (pid <= 4 || pid == _selfPid)
        {
            return;
        }

        _procNameBuf.Clear();
        if (GetClassName(hwnd, _procNameBuf, _procNameBuf.Capacity) > 0 &&
            string.Equals(_procNameBuf.ToString(), "ApplicationFrameWindow", StringComparison.Ordinal))
        {
            nint coreChild = FindWindowExW(hwnd, nint.Zero, "Windows.UI.Core.CoreWindow", null);
            if (coreChild != nint.Zero)
            {
                _ = GetWindowThreadProcessId(coreChild, out uint childPid);
                if (childPid > 4 && childPid != pid)
                {
                    pid = childPid;
                }
            }
        }

        if (Volatile.Read(ref _targetPid) != pid)
        {
            Volatile.Write(ref _targetPid, pid);
            Array.Clear(_fallbackCandidates);
            Volatile.Write(ref _fallbackPid, 0);
        }
    }

    private void RefreshExcludedShellPids()
    {
        try
        {
            nint shellWnd = GetShellWindow();
            if (shellWnd != nint.Zero)
            {
                _ = GetWindowThreadProcessId(shellWnd, out uint exPid);
                Volatile.Write(ref _explorerPid, exPid);
            }
            if (Volatile.Read(ref _dwmPid) == 0)
            {
                foreach (Process p in Process.GetProcessesByName("dwm"))
                {
                    Volatile.Write(ref _dwmPid, (uint)p.Id);
                    p.Dispose();
                    break;
                }
            }
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        lock (_lifecycleLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            StopSessionLocked();
        }
    }

    private struct FallbackCandidate
    {
        public uint Pid;
        public int Count;
    }

    [UnmanagedFunctionPointer(CallingConvention.Winapi)]
    private delegate void EventRecordCallback(nint eventRecord);

    [StructLayout(LayoutKind.Sequential)]
    private struct WNODE_HEADER
    {
        public uint BufferSize;
        public uint ProviderId;
        public ulong HistoricalContext;
        public long TimeStamp;
        public Guid Guid;
        public uint ClientContext;
        public uint Flags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_PROPERTIES
    {
        public WNODE_HEADER Wnode;
        public uint BufferSize;
        public uint MinimumBuffers;
        public uint MaximumBuffers;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint FlushTimer;
        public uint EnableFlags;
        public int AgeLimit;
        public uint NumberOfBuffers;
        public uint FreeBuffers;
        public uint EventsLost;
        public uint BuffersWritten;
        public uint LogBuffersLost;
        public uint RealTimeBuffersLost;
        public nint LoggerThreadId;
        public uint LogFileNameOffset;
        public uint LoggerNameOffset;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_DESCRIPTOR
    {
        public ushort Id;
        public byte Version;
        public byte Channel;
        public byte Level;
        public byte Opcode;
        public ushort Task;
        public ulong Keyword;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_HEADER
    {
        public ushort Size;
        public ushort HeaderType;
        public ushort Flags;
        public ushort EventProperty;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid ProviderId;
        public EVENT_DESCRIPTOR EventDescriptor;
        public uint KernelTime;
        public uint UserTime;
        public Guid ActivityId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE_HEADER
    {
        public ushort Size;
        public ushort FieldTypeFlags;
        public uint Version;
        public uint ThreadId;
        public uint ProcessId;
        public long TimeStamp;
        public Guid Guid;
        public uint KernelTime;
        public uint UserTime;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct EVENT_TRACE
    {
        public EVENT_TRACE_HEADER Header;
        public uint InstanceId;
        public uint ParentInstanceId;
        public Guid ParentGuid;
        public nint MofData;
        public uint MofLength;
        public uint ClientContext;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEMTIME
    {
        public ushort Year;
        public ushort Month;
        public ushort DayOfWeek;
        public ushort Day;
        public ushort Hour;
        public ushort Minute;
        public ushort Second;
        public ushort Milliseconds;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct TIME_ZONE_INFORMATION
    {
        public int Bias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string StandardName;
        public SYSTEMTIME StandardDate;
        public int StandardBias;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DaylightName;
        public SYSTEMTIME DaylightDate;
        public int DaylightBias;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct TRACE_LOGFILE_HEADER
    {
        public uint BufferSize;
        public uint Version;
        public uint ProviderVersion;
        public uint NumberOfProcessors;
        public long EndTime;
        public uint TimerResolution;
        public uint MaximumFileSize;
        public uint LogFileMode;
        public uint BuffersWritten;
        public Guid LogInstanceGuid;
        public nint LoggerName;
        public nint LogFileName;
        public TIME_ZONE_INFORMATION TimeZone;
        public long BootTime;
        public long PerfFreq;
        public long StartTime;
        public uint ReservedFlags;
        public uint BuffersLost;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct EVENT_TRACE_LOGFILEW
    {
        public string? LogFileName;
        public string? LoggerName;
        public long CurrentTime;
        public uint BuffersRead;
        public uint ProcessTraceMode;
        public EVENT_TRACE CurrentEvent;
        public TRACE_LOGFILE_HEADER LogfileHeader;
        public nint BufferCallback;
        public uint BufferSize;
        public uint Filled;
        public uint EventsLost;
        public nint EventRecordCallback;
        public uint IsKernelTrace;
        public nint Context;
    }

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint StartTraceW(out ulong traceHandle, string instanceName, nint properties);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode)]
    private static extern uint ControlTraceW(ulong traceHandle, string? instanceName, nint properties, uint controlCode);

    [DllImport("advapi32.dll")]
    private static extern uint EnableTraceEx2(
        ulong traceHandle,
        ref Guid providerId,
        uint controlCode,
        byte level,
        ulong matchAnyKeyword,
        ulong matchAllKeyword,
        uint timeout,
        nint enableParameters);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern ulong OpenTraceW(ref EVENT_TRACE_LOGFILEW logFile);

    [DllImport("advapi32.dll")]
    private static extern uint ProcessTrace(
        [In] ulong[] handleArray,
        uint handleCount,
        nint startTime,
        nint endTime);

    [DllImport("advapi32.dll")]
    private static extern uint CloseTrace(ulong traceHandle);

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern int GetClassName(nint hWnd, System.Text.StringBuilder lpClassName, int nMaxCount);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindowExW(nint hwndParent, nint hwndChildAfter, string? lpszClass, string? lpszWindow);

    [DllImport("user32.dll")]
    private static extern nint GetShellWindow();
}
