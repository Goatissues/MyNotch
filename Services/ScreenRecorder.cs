using System.Collections.Concurrent;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>One concrete encoder configuration in the fallback ladder.</summary>
internal readonly record struct RecordingEncodeStep(int Width, int Height, int Fps, long Bitrate, bool Hardware)
{
    public string Label => $"{Height}p{Fps} {(Hardware ? "hardware" : "software")}";
}

internal static class RecordingPlan
{
    private static readonly int[] StepDownHeights = { 1440, 1080 };

    /// <summary>
    /// Builds the ordered fallback ladder for a preset. Presets never upscale: the target height is capped to the
    /// monitor's native height, the width keeps the monitor's aspect ratio, and both are made even for H.264.
    /// Order: the requested step on hardware, then software, then 60 fps, then 1440p and 1080p.
    /// </summary>
    public static IReadOnlyList<RecordingEncodeStep> Build(DisplayMonitorInfo monitor, RecordingQualityPreset preset)
    {
        int nativeW = Even(monitor.Width);
        int nativeH = Even(monitor.Height);
        (int presetHeight, int fps) = preset switch
        {
            RecordingQualityPreset.Hd1080p60 => (1080, 60),
            RecordingQualityPreset.Hd1080p120 => (1080, 120),
            RecordingQualityPreset.Qhd1440p60 => (1440, 60),
            RecordingQualityPreset.Uhd2160p60 => (2160, 60),
            _ => (int.MaxValue, 60)
        };

        int topHeight = Math.Min(presetHeight, nativeH);
        var heights = new List<int> { topHeight };
        foreach (int rung in StepDownHeights)
        {
            if (rung < topHeight)
            {
                heights.Add(rung);
            }
        }

        var steps = new List<RecordingEncodeStep>();
        foreach (int height in heights)
        {
            int width = Math.Min(nativeW, Even((int)Math.Round(nativeW * (double)height / nativeH)));
            int[] fpsLadder = fps > 60 ? new[] { fps, 60 } : new[] { fps };
            foreach (int stepFps in fpsLadder)
            {
                long bitrate = BitrateFor(width, height, stepFps);
                steps.Add(new RecordingEncodeStep(width, height, stepFps, bitrate, Hardware: true));
                steps.Add(new RecordingEncodeStep(width, height, stepFps, bitrate, Hardware: false));
            }
        }

        return steps;
    }

    internal static long BitrateFor(int width, int height, int fps)
    {
        double pixelRatio = (double)width * height / (1920.0 * 1080.0);
        double mbps = 12.0 * Math.Pow(pixelRatio, 0.85) * (fps >= 120 ? 1.83 : 1.0);
        return (long)(Math.Clamp(mbps, 6.0, 35.0) * 1_000_000.0);
    }

    private static int Even(int value) => Math.Max(2, value & ~1);
}

/// <summary>
/// Runs one recording on a dedicated MTA thread: probes the encoder ladder, opens the MP4, pulls NV12 frames from the
/// capture source at a fixed frame rate, and hands them to a writer thread through a bounded queue. Frames that
/// cannot be queued are dropped, which keeps memory flat on slow PCs. The MP4 is always finalized, even when
/// capture or encoding fails midway.
/// </summary>
internal sealed class ScreenRecorder
{
    private const int QueueCapacity = 3;
    private const int ProbeFrameCount = 6;
    private const uint MediaFoundationVersion = 0x00020070u;
    private const int EFail = unchecked((int)0x80004005);
    private static readonly ConcurrentDictionary<string, RecordingEncodeStep> ProvenSteps = new();

    private readonly DisplayMonitorInfo _monitor;
    private readonly RecordingQualityPreset _preset;
    private readonly string _outputPath;
    private readonly Action<ScreenRecorder> _onEnded;
    private readonly CancellationTokenSource _stop = new();
    private readonly Thread _thread;

    public ScreenRecorder(DisplayMonitorInfo monitor, RecordingQualityPreset preset, string outputPath, Action<ScreenRecorder> onEnded)
    {
        _monitor = monitor;
        _preset = preset;
        _outputPath = outputPath;
        _onEnded = onEnded;
        _thread = new Thread(Run) { IsBackground = true, Name = "MyNotch screen recorder" };
        _thread.SetApartmentState(ApartmentState.MTA);
    }

    public void Start() => _thread.Start();

    public void RequestStop()
    {
        try
        {
            _stop.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }
    }

    public bool Join(int milliseconds) => _thread.Join(milliseconds);

    private void Run()
    {
        try
        {
            Encode();
        }
        catch (Exception ex)
        {
            AppLog.Write("Screen recording", ex);
        }
        finally
        {
            try
            {
                _onEnded(this);
            }
            catch (Exception ex)
            {
                AppLog.Write("Screen recording end", ex);
            }
            finally
            {
                _stop.Dispose();
            }
        }
    }

    private void Encode()
    {
        int startHr = MfNative.MFStartup(MediaFoundationVersion, 0);
        if (startHr < 0)
        {
            throw new InvalidOperationException($"MFStartup failed (0x{startHr:X8}).");
        }

        timeBeginPeriod(1);
        try
        {
            EncodeCore();
        }
        finally
        {
            timeEndPeriod(1);
            MfNative.MFShutdown();
        }
    }

    private void EncodeCore()
    {
        string cacheKey = $"{_monitor.Width}x{_monitor.Height}|{_preset}";
        RecordingEncodeStep step = default;
        H264SinkWriter? sink = null;
        if (ProvenSteps.TryGetValue(cacheKey, out RecordingEncodeStep cached) &&
            H264SinkWriter.TryCreate(_outputPath, cached, out sink) >= 0 && sink is not null)
        {
            step = cached;
        }
        else
        {
            sink = null;
            ProvenSteps.TryRemove(cacheKey, out _);
            TryDeleteFile(_outputPath);
            RecordingEncodeStep? chosen = ProbeLadder();
            if (chosen is null)
            {
                if (_stop.IsCancellationRequested)
                {
                    return;
                }

                throw new InvalidOperationException("No H.264 encoder accepted any recording step.");
            }

            step = chosen.Value;
            int sinkHr = H264SinkWriter.TryCreate(_outputPath, step, out sink);
            if (sinkHr < 0 || sink is null)
            {
                TryDeleteFile(_outputPath);
                throw new InvalidOperationException($"Could not open the recording file (0x{sinkHr:X8}).");
            }

            ProvenSteps[cacheKey] = step;
        }

        if (_stop.IsCancellationRequested)
        {
            sink.Dispose();
            TryDeleteFile(_outputPath);
            return;
        }

        IScreenFrameSource? source = null;
        BlockingCollection<PendingFrame>? queue = null;
        Thread? writerThread = null;
        var writerState = new WriterState();
        long written = 0;
        long dropped = 0;
        try
        {
            var dxgi = DxgiDesktopNv12Source.TryCreate(_monitor, step.Width, step.Height, step.Fps);
            if (dxgi is null)
            {
                if (step.Fps > 60)
                {
                    var gdiStep = step with { Fps = 60, Bitrate = RecordingPlan.BitrateFor(step.Width, step.Height, 60) };
                    sink.Dispose();
                    sink = null;
                    TryDeleteFile(_outputPath);
                    if (H264SinkWriter.TryCreate(_outputPath, gdiStep, out H264SinkWriter? gdiSink) >= 0 && gdiSink is not null)
                    {
                        sink = gdiSink;
                        step = gdiStep;
                        AppLog.Write("Screen recording capture", "DXGI Desktop Duplication unavailable; using GDI BitBlt capped at 60 fps.");
                    }
                    else if (H264SinkWriter.TryCreate(_outputPath, step, out H264SinkWriter? restoredSink) >= 0 && restoredSink is not null)
                    {
                        sink = restoredSink;
                        AppLog.Write("Screen recording capture", "DXGI Desktop Duplication unavailable; using GDI BitBlt.");
                    }
                    else
                    {
                        throw new InvalidOperationException("Could not reopen the recording file for GDI fallback.");
                    }
                }
                else
                {
                    AppLog.Write("Screen recording capture", "DXGI Desktop Duplication unavailable; using GDI BitBlt.");
                }
            }

            source = (IScreenFrameSource?)dxgi ?? new GdiNv12Source(_monitor, step.Width, step.Height);
            queue = new BlockingCollection<PendingFrame>(QueueCapacity);
            BlockingCollection<PendingFrame> frames = queue;
            H264SinkWriter activeSink = sink;
            writerThread = new Thread(() => WriteFrames(frames, activeSink, writerState))
            {
                IsBackground = true,
                Name = "MyNotch recording writer"
            };
            writerThread.SetApartmentState(ApartmentState.MTA);
            writerThread.Start();

            int frameBytes = Nv12Frame.ByteCount(step.Width, step.Height);
            long freq = Stopwatch.Frequency;
            long start = Stopwatch.GetTimestamp();
            long frameIndex = 0;
            long durationHns = 10_000_000L / step.Fps;
            while (!_stop.IsCancellationRequested && !writerState.Failed)
            {
                WaitUntil(start + frameIndex * freq / step.Fps, freq);
                if (_stop.IsCancellationRequested)
                {
                    break;
                }

                long nowIndex = (Stopwatch.GetTimestamp() - start) * step.Fps / freq;
                if (nowIndex - frameIndex >= 2)
                {
                    dropped += nowIndex - frameIndex;
                    frameIndex = nowIndex;
                }

                long timeHns = frameIndex * 10_000_000L / step.Fps;
                frameIndex++;

                if (queue.Count >= QueueCapacity)
                {
                    dropped++;
                    continue;
                }

                int bufferHr = MfNative.MFCreateMemoryBuffer((uint)frameBytes, out MfNative.IMFMediaBuffer? buffer);
                if (bufferHr < 0 || buffer is null)
                {
                    dropped++;
                    continue;
                }

                if (!FillBuffer(buffer, source, frameBytes))
                {
                    Marshal.ReleaseComObject(buffer);
                    dropped++;
                    continue;
                }

                if (source.ShouldFallback && source is DxgiDesktopNv12Source)
                {
                    AppLog.Write("Screen recording capture", "DXGI capture stalled; switching to GDI BitBlt.");
                    source.Dispose();
                    source = new GdiNv12Source(_monitor, step.Width, step.Height);
                }

                if (queue.TryAdd(new PendingFrame(buffer, timeHns, durationHns)))
                {
                    continue;
                }

                Marshal.ReleaseComObject(buffer);
                dropped++;
            }
        }
        finally
        {
            queue?.CompleteAdding();
            writerThread?.Join(5_000);
            written = writerState.Written;

            if (sink is not null)
            {
                int finishHr = sink.FinishWriting();
                if (finishHr < 0)
                {
                    AppLog.Write("Screen recording finalize", $"Finish failed (0x{finishHr:X8}).");
                }
            }

            if (writerState.Failed)
            {
                AppLog.Write("Screen recording encoder", $"Frame write failed mid-recording (0x{writerState.FailureHr:X8}); saved frames so far.");
            }

            string captureName = source?.Name ?? "none";
            source?.Dispose();
            sink?.Dispose();
            queue?.Dispose();

            if (written == 0)
            {
                TryDeleteFile(_outputPath);
            }
            else
            {
                Mp4ColorMetadata.TryInjectBt709Limited(_outputPath);
                AppLog.Write(
                    "Screen recording",
                    $"Saved {Path.GetFileName(_outputPath)}: {step.Width}x{step.Height}@{step.Fps} {(step.Hardware ? "hardware" : "software")} H.264, " +
                    $"{written} frames, {dropped} dropped, capture {captureName}.");
            }
        }

    }

    /// <summary>
    /// Walks the fallback ladder and returns the first step whose probe file encodes cleanly, or null when the
    /// recording was stopped during probing or no step worked.
    /// </summary>
    private RecordingEncodeStep? ProbeLadder()
    {
        IReadOnlyList<RecordingEncodeStep> ladder = RecordingPlan.Build(_monitor, _preset);
        string probeDir = Path.Combine(Path.GetTempPath(), "MyNotch");
        Directory.CreateDirectory(probeDir);
        foreach (RecordingEncodeStep candidate in ladder)
        {
            if (_stop.IsCancellationRequested)
            {
                return null;
            }

            int probeHr = ProbeStep(candidate, probeDir);
            if (probeHr >= 0)
            {
                if (!candidate.Equals(ladder[0]))
                {
                    AppLog.Write("Screen recording encoder", $"Fallback in effect: {candidate.Label}.");
                }
                return candidate;
            }

            AppLog.Write("Screen recording encoder", $"{candidate.Label} rejected (0x{probeHr:X8}); stepping down.");
        }

        return null;
    }

    private static bool FillBuffer(MfNative.IMFMediaBuffer buffer, IScreenFrameSource source, int frameBytes)
    {
        if (buffer.Lock(out nint destination, out _, out _) != 0 || destination == 0)
        {
            return false;
        }

        try
        {
            source.CaptureNv12(destination);
        }
        finally
        {
            buffer.Unlock();
        }

        buffer.SetCurrentLength((uint)frameBytes);
        return true;
    }

    private void WaitUntil(long dueTicks, long freq)
    {
        long slack = freq / 500;
        while (true)
        {
            long remaining = dueTicks - Stopwatch.GetTimestamp();
            if (remaining <= 0 || _stop.IsCancellationRequested)
            {
                return;
            }

            if (remaining > slack)
            {
                Thread.Sleep(1);
            }
            else
            {
                Thread.SpinWait(30);
            }
        }
    }

    private static void WriteFrames(BlockingCollection<PendingFrame> frames, H264SinkWriter sink, WriterState state)
    {
        foreach (PendingFrame frame in frames.GetConsumingEnumerable())
        {
            try
            {
                if (state.Failed)
                {
                    continue;
                }

                int hr = sink.WriteFrame(frame.Buffer, frame.TimeHns, frame.DurationHns);
                if (hr < 0)
                {
                    state.FailureHr = hr;
                    state.Failed = true;
                }
                else
                {
                    state.Written++;
                }
            }
            finally
            {
                Marshal.ReleaseComObject(frame.Buffer);
            }
        }
    }

    /// <summary>
    /// Proves that an encoder accepts this step by writing real frames to a temporary MP4. Returns 0 on success
    /// or the failing HRESULT.
    /// </summary>
    private static int ProbeStep(RecordingEncodeStep step, string probeDir)
    {
        string probePath = Path.Combine(probeDir, $"probe-{Guid.NewGuid():N}.mp4");
        try
        {
            int hr = H264SinkWriter.TryCreate(probePath, step, out H264SinkWriter? sink);
            if (hr < 0 || sink is null)
            {
                return hr < 0 ? hr : EFail;
            }

            using (sink)
            {
                int frameBytes = Nv12Frame.ByteCount(step.Width, step.Height);
                hr = MfNative.MFCreateMemoryBuffer((uint)frameBytes, out MfNative.IMFMediaBuffer? buffer);
                if (hr < 0 || buffer is null)
                {
                    return hr < 0 ? hr : EFail;
                }

                try
                {
                    if (buffer.Lock(out nint destination, out _, out _) != 0 || destination == 0)
                    {
                        return EFail;
                    }

                    try
                    {
                        Nv12Frame.FillBlack(destination, step.Width, step.Height);
                    }
                    finally
                    {
                        buffer.Unlock();
                    }

                    buffer.SetCurrentLength((uint)frameBytes);

                    long duration = 10_000_000L / step.Fps;
                    for (int i = 0; i < ProbeFrameCount && hr >= 0; i++)
                    {
                        hr = sink.WriteFrame(buffer, i * duration, duration);
                    }

                    int finishHr = sink.FinishWriting();
                    if (hr < 0)
                    {
                        return hr;
                    }

                    if (finishHr < 0)
                    {
                        return finishHr;
                    }

                    var probeFile = new FileInfo(probePath);
                    return probeFile.Exists && probeFile.Length > 0 ? 0 : EFail;
                }
                finally
                {
                    Marshal.ReleaseComObject(buffer);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Screen recording probe", ex);
            return EFail;
        }
        finally
        {
            TryDeleteFile(probePath);
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
        }
    }

    private sealed class WriterState
    {
        public long Written;
        public volatile bool Failed;
        public int FailureHr;
    }

    private readonly record struct PendingFrame(MfNative.IMFMediaBuffer Buffer, long TimeHns, long DurationHns);

    [DllImport("winmm.dll")] private static extern uint timeBeginPeriod(uint uPeriod);
    [DllImport("winmm.dll")] private static extern uint timeEndPeriod(uint uPeriod);
}
