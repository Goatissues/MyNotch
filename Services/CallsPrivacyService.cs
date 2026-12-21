using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using MyNotch.Models;
using SkiaSharp;
using Windows.Devices.Enumeration;
using Windows.Graphics.Imaging;
using Windows.Media.Capture;
using Windows.Media.Capture.Frames;
using Windows.Media.MediaProperties;
using WinRT;

namespace MyNotch.Services;

/// <summary>
/// Monitors microphone/camera privacy state via Windows CapabilityAccessManager + Core Audio capture
/// endpoints, streams real-time WASAPI mic peak levels while the Calls panel is visible, supports
/// switching the default input device, playing a speaker chime, and opening an in-memory Camera Mirror.
/// </summary>
public sealed class CallsPrivacyService : IDisposable
{
    private const int eCapture = 1;
    private const int eConsole = 0;
    private const int eMultimedia = 1;
    private const int eCommunications = 2;
    private const int DEVICE_STATE_ACTIVE = 0x00000001;
    private const int STGM_READ = 0;
    private const int CLSCTX_ALL = 23;
    private const uint AUDCLNT_STREAMFLAGS_NOPERSIST = 0x00080000;
    private const uint AUDCLNT_BUFFERFLAGS_SILENT = 0x00000002;
    private const uint SND_SYNC = 0x0000;
    private const uint SND_NODEFAULT = 0x0002;
    private const uint SND_MEMORY = 0x0004;

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly Guid IidIAudioMeterInformation = new("C02216F6-8C67-4B5B-9D00-D008E73E0064");
    private static readonly Guid IidIAudioClient = new("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2");
    private static readonly Guid IidIAudioCaptureClient = new("C8ADBD64-E71E-48A0-A4DE-185C395CD317");
    private static readonly Guid IidIAudioSessionManager2 = new("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F");
    private static readonly int OwnProcessId = Environment.ProcessId;
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly string OwnExeName = Path.GetFileNameWithoutExtension(Environment.ProcessPath ?? "MyNotch");

    private readonly Dispatcher _dispatcher;
    private static readonly TimeSpan IdlePollActiveInterval = TimeSpan.FromMilliseconds(900);
    private static readonly TimeSpan IdlePollInterval = TimeSpan.FromMilliseconds(2000);
    private readonly DispatcherTimer _pollTimer;
    private readonly DispatcherTimer _meterTimer;
    private readonly object _cameraLock = new();

    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _captureDevice;
    private IAudioEndpointVolume? _captureVolume;
    private IAudioMeterInformation? _captureMeter;
    private string _captureFriendlyName = "Default Microphone";

    private IAudioClient? _monitorAudioClient;
    private IAudioCaptureClient? _monitorCaptureClient;
    private bool _monitorFloatSamples;
    private int _monitorChannels = 1;
    private int _monitorBitsPerSample = 32;
    private bool _monitorActive;

    private DateTimeOffset? _callStartedAt;
    private IReadOnlyList<AudioEndpointInfo> _cachedInputs = Array.Empty<AudioEndpointInfo>();
    private long _lastInputEnumTick;
    private long _lastCameraEnumTick;

    private bool _callsTabVisible;
    private bool _isTestingAudio;
    private bool _isMicTesting;
    private long _micTestEndsTick;
    private int _micTestPeakPercent;
    private float _micLevel;

    private bool _hasCamera;
    private string _cameraName = "Camera";
    private bool _isCameraPreviewOpen;
    private SKImage? _cameraPreviewFrame;
    private string _cameraStatusNote = string.Empty;
    private CancellationTokenSource? _cameraCts;
    private MediaCapture? _mediaCapture;
    private MediaFrameReader? _frameReader;
    private long _lastCameraFrameTick;
    private int _cameraFramePending;
    private int _privacyScanRunning;

    private bool _disposed;

    public CallsPrivacyState Current { get; private set; } = CallsPrivacyState.Empty;
    public event Action<CallsPrivacyState>? StateChanged;
    public event Action<bool>? MicMuteToggled;

    public CallsPrivacyService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        InitCaptureEndpoint();

        _pollTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = IdlePollActiveInterval
        };
        _pollTimer.Tick += (_, _) => SchedulePrivacyScan(forcePublish: false);
        _pollTimer.Start();

        _meterTimer = new DispatcherTimer(DispatcherPriority.Render, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(33)
        };
        _meterTimer.Tick += (_, _) => TickMicMeter();

        _ = RefreshCameraListAsync();
        SchedulePrivacyScan(forcePublish: true);
    }

    public void SetCallsTabVisible(bool visible)
    {
        if (_disposed || _callsTabVisible == visible) return;
        _callsTabVisible = visible;
        if (!visible)
        {
            _isMicTesting = false;
            if (_isCameraPreviewOpen)
            {
                CloseCameraPreview();
            }
        }
        else
        {
            _ = RefreshCameraListAsync();
        }
        SyncMonitorState();
        PollState();
    }

    public void ToggleMicMute()
    {
        if (_captureVolume is null) InitCaptureEndpoint();
        if (_captureVolume is null) return;

        try
        {
            if (_captureVolume.GetMute(out bool muted) == 0)
            {
                bool next = !muted;
                Guid ctx = Guid.Empty;
                _captureVolume.SetMute(next, ref ctx);
                if (next) _micLevel = 0f;
                SyncMonitorState();
                PollState();
                MicMuteToggled?.Invoke(next);
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle global mic mute", ex);
        }
    }

    public void CycleInputDevice()
    {
        if (_disposed) return;
        _lastInputEnumTick = 0;
        _cachedInputs = RefreshInputEndpoints(_enumerator, _captureDevice);
        if (_cachedInputs.Count > 1)
        {
            string currentId = string.Empty;
            try { _captureDevice?.GetId(out currentId!); } catch { }
            int idx = -1;
            for (int i = 0; i < _cachedInputs.Count; i++)
            {
                if (string.Equals(_cachedInputs[i].Id, currentId, StringComparison.OrdinalIgnoreCase))
                {
                    idx = i;
                    break;
                }
            }
            AudioEndpointInfo next = _cachedInputs[(idx + 1) % _cachedInputs.Count];
            try
            {
                var policy = (IPolicyConfig)new CPolicyConfigClient();
                try
                {
                    policy.SetDefaultEndpoint(next.Id, eConsole);
                    policy.SetDefaultEndpoint(next.Id, eMultimedia);
                    policy.SetDefaultEndpoint(next.Id, eCommunications);
                }
                finally
                {
                    Marshal.FinalReleaseComObject(policy);
                }

                StopCaptureMonitor();
                InitCaptureEndpoint();
                _cachedInputs = RefreshInputEndpoints(_enumerator, _captureDevice);
                _lastInputEnumTick = Environment.TickCount64;
                _micLevel = 0f;
                SyncMonitorState();
            }
            catch (Exception ex)
            {
                AppLog.Write("Cycle input device", ex);
            }
        }
        PollState();
    }

    public void PlayTestTone()
    {
        if (_isTestingAudio) return;
        _isTestingAudio = true;
        PollState();
        _ = Task.Run(() =>
        {
            try
            {
                byte[] wav = BuildTestChimeWav();
                PlaySound(wav, 0, SND_MEMORY | SND_SYNC | SND_NODEFAULT);
            }
            catch (Exception ex)
            {
                AppLog.Write("Play speaker test chime", ex);
            }
            finally
            {
                _ = _dispatcher.BeginInvoke(() =>
                {
                    _isTestingAudio = false;
                    PollState();
                });
            }
        });
    }

    public void StartMicTest()
    {
        if (_disposed) return;
        if (_isMicTesting)
        {
            _isMicTesting = false;
            SyncMonitorState();
            PollState();
            return;
        }

        _isMicTesting = true;
        _micTestPeakPercent = 0;
        _micTestEndsTick = Environment.TickCount64 + 6000;
        SyncMonitorState();
        PollState();
    }

    public void ToggleCameraPreview()
    {
        if (_disposed) return;
        if (_isCameraPreviewOpen)
        {
            CloseCameraPreview();
        }
        else
        {
            _ = OpenCameraPreviewAsync();
        }
    }

    public void CloseCameraPreview()
    {
        CancellationTokenSource? cts;
        MediaFrameReader? reader;
        MediaCapture? cap;

        lock (_cameraLock)
        {
            cts = _cameraCts;
            _cameraCts = null;
            reader = _frameReader;
            _frameReader = null;
            cap = _mediaCapture;
            _mediaCapture = null;
        }

        try { cts?.Cancel(); } catch { }
        try { cts?.Dispose(); } catch { }

        if (reader is not null || cap is not null)
        {
            _ = Task.Run(async () =>
            {
                if (reader is not null)
                {
                    try { await reader.StopAsync(); } catch { }
                    try { reader.Dispose(); } catch { }
                }
                if (cap is not null)
                {
                    try { cap.Dispose(); } catch { }
                }
            });
        }

        _isCameraPreviewOpen = false;
        _cameraStatusNote = string.Empty;
        SKImage? old = _cameraPreviewFrame;
        _cameraPreviewFrame = null;
        PublishCameraFrameOnly();
        if (old is not null)
        {
            _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => old.Dispose());
        }
    }

    private async Task RefreshCameraListAsync()
    {
        long now = Environment.TickCount64;
        if (_lastCameraEnumTick != 0 && (now - _lastCameraEnumTick) < 10000) return;
        _lastCameraEnumTick = now;

        try
        {
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (_disposed) return;
            await _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                _hasCamera = devices.Count > 0;
                _cameraName = _hasCamera && !string.IsNullOrWhiteSpace(devices[0].Name) ? devices[0].Name : "Camera";
                PollState();
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Enumerate video capture devices", ex);
        }
    }

    private async Task OpenCameraPreviewAsync()
    {
        CloseCameraPreview();

        var cts = new CancellationTokenSource();
        lock (_cameraLock) { _cameraCts = cts; }

        _isCameraPreviewOpen = true;
        _cameraStatusNote = "Starting camera...";
        PollState(forcePublish: true);

        try
        {
            DeviceInformationCollection devices = await DeviceInformation.FindAllAsync(DeviceClass.VideoCapture);
            if (cts.IsCancellationRequested || _disposed) return;

            if (devices.Count == 0)
            {
                await _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || cts.IsCancellationRequested) return;
                    _hasCamera = false;
                    _cameraStatusNote = "No webcam detected";
                    PollState(forcePublish: true);
                });
                return;
            }

            string camName = devices[0].Name;
            var capture = new MediaCapture();
            var settings = new MediaCaptureInitializationSettings
            {
                VideoDeviceId = devices[0].Id,
                StreamingCaptureMode = StreamingCaptureMode.Video,
                SharingMode = MediaCaptureSharingMode.SharedReadOnly,
                MemoryPreference = MediaCaptureMemoryPreference.Cpu
            };

            try
            {
                await capture.InitializeAsync(settings);
            }
            catch
            {
                // Fallback to exclusive control if SharedReadOnly isn't supported by the webcam driver
                capture.Dispose();
                capture = new MediaCapture();
                settings.SharingMode = MediaCaptureSharingMode.ExclusiveControl;
                await capture.InitializeAsync(settings);
            }

            if (cts.IsCancellationRequested || _disposed)
            {
                capture.Dispose();
                return;
            }

            MediaFrameSource? colorSource = capture.FrameSources.Values.FirstOrDefault(s => s.Info.SourceKind == MediaFrameSourceKind.Color)
                ?? capture.FrameSources.Values.FirstOrDefault();
            if (colorSource is null)
            {
                capture.Dispose();
                await _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || cts.IsCancellationRequested) return;
                    _cameraStatusNote = "Camera feed unavailable";
                    PollState(forcePublish: true);
                });
                return;
            }

            MediaFrameReader reader = await capture.CreateFrameReaderAsync(colorSource, MediaEncodingSubtypes.Bgra8);
            reader.AcquisitionMode = MediaFrameReaderAcquisitionMode.Realtime;
            reader.FrameArrived += OnCameraFrameArrived;
            MediaFrameReaderStartStatus status = await reader.StartAsync();

            if (status != MediaFrameReaderStartStatus.Success || cts.IsCancellationRequested || _disposed)
            {
                reader.FrameArrived -= OnCameraFrameArrived;
                try { await reader.StopAsync(); } catch { }
                reader.Dispose();
                capture.Dispose();
                await _dispatcher.BeginInvoke(() =>
                {
                    if (_disposed || cts.IsCancellationRequested) return;
                    _cameraStatusNote = status == MediaFrameReaderStartStatus.ExclusiveControlNotAvailable
                        ? "Camera in use by another app"
                        : "Could not start camera preview";
                    PollState(forcePublish: true);
                });
                return;
            }

            lock (_cameraLock)
            {
                if (cts.IsCancellationRequested || _disposed)
                {
                    reader.FrameArrived -= OnCameraFrameArrived;
                    _ = Task.Run(async () => { try { await reader.StopAsync(); } catch { } reader.Dispose(); capture.Dispose(); });
                    return;
                }
                _mediaCapture = capture;
                _frameReader = reader;
            }

            await _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || cts.IsCancellationRequested) return;
                _hasCamera = true;
                _cameraName = string.IsNullOrWhiteSpace(camName) ? "Camera" : camName;
                _cameraStatusNote = string.Empty;
                PollState(forcePublish: true);
            });
        }
        catch (UnauthorizedAccessException)
        {
            await _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || cts.IsCancellationRequested) return;
                _cameraStatusNote = "Enable Camera access in Windows Privacy settings";
                PollState(forcePublish: true);
            });
        }
        catch (COMException ex)
        {
            AppLog.Write("Open camera mirror COM", ex);
            await _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || cts.IsCancellationRequested) return;
                _cameraStatusNote = (uint)ex.HResult == 0xC00D3704
                    ? "Camera in use by another app"
                    : "Camera could not be opened";
                PollState(forcePublish: true);
            });
        }
        catch (Exception ex)
        {
            AppLog.Write("Open camera mirror", ex);
            await _dispatcher.BeginInvoke(() =>
            {
                if (_disposed || cts.IsCancellationRequested) return;
                _cameraStatusNote = "Camera unavailable";
                PollState(forcePublish: true);
            });
        }
    }

    private void OnCameraFrameArrived(MediaFrameReader sender, MediaFrameArrivedEventArgs args)
    {
        if (_disposed || !_isCameraPreviewOpen) return;
        long now = Environment.TickCount64;
        if ((now - _lastCameraFrameTick) < 48 || Interlocked.CompareExchange(ref _cameraFramePending, 1, 0) != 0)
        {
            return;
        }
        _lastCameraFrameTick = now;

        try
        {
            using MediaFrameReference? frame = sender.TryAcquireLatestFrame();
            SoftwareBitmap? raw = frame?.VideoMediaFrame?.SoftwareBitmap;
            if (raw is null)
            {
                Volatile.Write(ref _cameraFramePending, 0);
                return;
            }

            SoftwareBitmap? converted = null;
            SoftwareBitmap src = raw;
            try
            {
                if (raw.BitmapPixelFormat != BitmapPixelFormat.Bgra8 || raw.BitmapAlphaMode != BitmapAlphaMode.Premultiplied)
                {
                    converted = SoftwareBitmap.Convert(raw, BitmapPixelFormat.Bgra8, BitmapAlphaMode.Premultiplied);
                    src = converted;
                }

                SKImage? mirrored = ConvertMirroredSkImage(src);
                if (mirrored is null)
                {
                    Volatile.Write(ref _cameraFramePending, 0);
                    return;
                }

                _ = _dispatcher.BeginInvoke(() =>
                {
                    try
                    {
                        if (_disposed || !_isCameraPreviewOpen)
                        {
                            mirrored.Dispose();
                            return;
                        }
                        SKImage? prev = _cameraPreviewFrame;
                        _cameraPreviewFrame = mirrored;
                        _cameraStatusNote = string.Empty;
                        PublishCameraFrameOnly();
                        if (prev is not null)
                        {
                            _ = _dispatcher.BeginInvoke(DispatcherPriority.Background, () => prev.Dispose());
                        }
                    }
                    finally
                    {
                        Volatile.Write(ref _cameraFramePending, 0);
                    }
                });
                return;
            }
            finally
            {
                converted?.Dispose();
                raw.Dispose();
            }
        }
        catch
        {
            Volatile.Write(ref _cameraFramePending, 0);
        }
    }

    private static unsafe SKImage? ConvertMirroredSkImage(SoftwareBitmap bitmap)
    {
        int srcW = bitmap.PixelWidth;
        int srcH = bitmap.PixelHeight;
        if (srcW <= 0 || srcH <= 0) return null;

        using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Read);
        using Windows.Foundation.IMemoryBufferReference reference = buffer.CreateReference();
        var plane = buffer.GetPlaneDescription(0);

        var byteAccess = reference.As<IMemoryBufferByteAccess>();
        byteAccess.GetBuffer(out byte* srcPtr, out uint capacity);
        if (srcPtr == null || capacity == 0) return null;

        int dstW = Math.Min(320, srcW);
        int dstH = Math.Max(1, (int)MathF.Round(srcH * (dstW / (float)srcW)));

        using var srcBmp = new SKBitmap();
        var srcInfo = new SKImageInfo(srcW, srcH, SKColorType.Bgra8888, SKAlphaType.Premul);
        if (!srcBmp.InstallPixels(srcInfo, (nint)(srcPtr + plane.StartIndex), plane.Stride))
        {
            return null;
        }

        var dstInfo = new SKImageInfo(dstW, dstH, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var surface = SKSurface.Create(dstInfo);
        if (surface is null) return null;

        SKCanvas c = surface.Canvas;
        c.Save();
        c.Translate(dstW, 0);
        c.Scale(-1f, 1f); // Mirror horizontally like macOS FaceTime / NotchPixel mirror
        using var paint = new SKPaint { IsAntialias = true };
        c.DrawBitmap(srcBmp, new SKRect(0, 0, dstW, dstH), paint);
        c.Restore();
        c.Flush();
        return surface.Snapshot();
    }

    private void InitCaptureEndpoint()
    {
        try
        {
            StopCaptureMonitor();
            _captureFriendlyName = "Default Microphone";
            if (_captureMeter is not null) { try { Marshal.FinalReleaseComObject(_captureMeter); } catch { } _captureMeter = null; }
            if (_captureVolume is not null) { try { Marshal.FinalReleaseComObject(_captureVolume); } catch { } _captureVolume = null; }
            if (_captureDevice is not null) { try { Marshal.FinalReleaseComObject(_captureDevice); } catch { } _captureDevice = null; }

            Type? type = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (type is null) return;
            _enumerator ??= Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (_enumerator is null) return;

            if (_enumerator.GetDefaultAudioEndpoint(eCapture, eCommunications, out IMMDevice? dev) != 0 || dev is null)
            {
                _enumerator.GetDefaultAudioEndpoint(eCapture, eMultimedia, out dev);
            }
            if (dev is null) return;

            _captureDevice = dev;
            _captureFriendlyName = ReadFriendlyName(dev);
            Guid iidVol = IidIAudioEndpointVolume;
            if (dev.Activate(ref iidVol, CLSCTX_ALL, 0, out nint ptr) == 0 && ptr != 0)
            {
                try { _captureVolume = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(ptr); }
                finally { Marshal.Release(ptr); }
            }

            Guid iidMeter = IidIAudioMeterInformation;
            if (dev.Activate(ref iidMeter, CLSCTX_ALL, 0, out nint meterPtr) == 0 && meterPtr != 0)
            {
                try { _captureMeter = (IAudioMeterInformation)Marshal.GetObjectForIUnknown(meterPtr); }
                finally { Marshal.Release(meterPtr); }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Init capture endpoint", ex);
        }
    }

    private void SyncMonitorState()
    {
        bool muted = false;
        if (_captureVolume is not null)
        {
            try { _captureVolume.GetMute(out muted); } catch { }
        }

        bool wantLiveMeter = (_callsTabVisible || _isMicTesting) && !muted;
        if (wantLiveMeter)
        {
            EnsureCaptureMonitorStarted();
            if (!_meterTimer.IsEnabled) _meterTimer.Start();
        }
        else
        {
            _meterTimer.Stop();
            StopCaptureMonitor();
            if (_micLevel > 0.001f)
            {
                _micLevel = 0f;
            }
        }
    }

    private void EnsureCaptureMonitorStarted()
    {
        if (_monitorActive || _captureDevice is null) return;

        nint mixFmtPtr = 0;
        try
        {
            Guid iidClient = IidIAudioClient;
            if (_captureDevice.Activate(ref iidClient, CLSCTX_ALL, 0, out nint clientPtr) != 0 || clientPtr == 0)
            {
                return;
            }

            IAudioClient client;
            try { client = (IAudioClient)Marshal.GetObjectForIUnknown(clientPtr); }
            finally { Marshal.Release(clientPtr); }

            if (client.GetMixFormat(out mixFmtPtr) != 0 || mixFmtPtr == 0)
            {
                Marshal.FinalReleaseComObject(client);
                return;
            }

            ushort formatTag = (ushort)Marshal.ReadInt16(mixFmtPtr, 0);
            ushort channels = (ushort)Marshal.ReadInt16(mixFmtPtr, 2);
            ushort bits = (ushort)Marshal.ReadInt16(mixFmtPtr, 14);
            _monitorChannels = Math.Max(1, (int)channels);
            _monitorBitsPerSample = bits > 0 ? bits : 32;
            _monitorFloatSamples = formatTag == 3 || (formatTag == 0xFFFE && bits == 32);

            Guid session = Guid.Empty;
            int hr = client.Initialize(0, AUDCLNT_STREAMFLAGS_NOPERSIST, 1_000_000L, 0, mixFmtPtr, ref session);
            if (hr != 0)
            {
                Marshal.FinalReleaseComObject(client);
                return;
            }

            Guid iidCap = IidIAudioCaptureClient;
            if (client.GetService(ref iidCap, out nint capPtr) == 0 && capPtr != 0)
            {
                try { _monitorCaptureClient = (IAudioCaptureClient)Marshal.GetObjectForIUnknown(capPtr); }
                finally { Marshal.Release(capPtr); }
            }

            if (client.Start() != 0)
            {
                if (_monitorCaptureClient is not null) { try { Marshal.FinalReleaseComObject(_monitorCaptureClient); } catch { } _monitorCaptureClient = null; }
                Marshal.FinalReleaseComObject(client);
                return;
            }

            _monitorAudioClient = client;
            _monitorActive = true;
        }
        catch (Exception ex)
        {
            AppLog.Write("Start WASAPI mic monitor", ex);
            StopCaptureMonitor();
        }
        finally
        {
            if (mixFmtPtr != 0) Marshal.FreeCoTaskMem(mixFmtPtr);
        }
    }

    private void StopCaptureMonitor()
    {
        _monitorActive = false;
        if (_monitorAudioClient is not null)
        {
            try { _monitorAudioClient.Stop(); } catch { }
        }
        if (_monitorCaptureClient is not null)
        {
            try { Marshal.FinalReleaseComObject(_monitorCaptureClient); } catch { }
            _monitorCaptureClient = null;
        }
        if (_monitorAudioClient is not null)
        {
            try { Marshal.FinalReleaseComObject(_monitorAudioClient); } catch { }
            _monitorAudioClient = null;
        }
    }

    private void TickMicMeter()
    {
        if (_disposed) return;

        if (_isMicTesting && Environment.TickCount64 >= _micTestEndsTick)
        {
            _isMicTesting = false;
            SyncMonitorState();
        }

        bool muted = Current.IsMicMuted;
        float rawPeak = 0f;

        if (!muted)
        {
            if (_captureMeter is not null)
            {
                try
                {
                    if (_captureMeter.GetPeakValue(out float hwPeak) == 0)
                    {
                        rawPeak = MathF.Max(rawPeak, hwPeak);
                    }
                }
                catch { }
            }

            if (_monitorCaptureClient is not null)
            {
                rawPeak = MathF.Max(rawPeak, DrainCapturePeak(_monitorCaptureClient));
            }
        }

        // Perceptual speech curve: clean ambient noise gate + responsive mid-level boost
        float target = rawPeak < 0.0028f ? 0f : MathF.Pow(Math.Clamp(rawPeak * 2.6f, 0f, 1f), 0.52f);
        float nextLevel = target >= _micLevel
            ? _micLevel + (target - _micLevel) * 0.68f
            : _micLevel * 0.78f;
        if (nextLevel < 0.004f) nextLevel = 0f;

        bool peakUpdated = false;
        if (_isMicTesting)
        {
            int pct = Math.Clamp((int)MathF.Round(nextLevel * 100f), 0, 100);
            if (pct > _micTestPeakPercent)
            {
                _micTestPeakPercent = pct;
                peakUpdated = true;
            }
        }

        if (MathF.Abs(nextLevel - _micLevel) >= 0.012f || (nextLevel == 0f && _micLevel > 0f) || peakUpdated)
        {
            _micLevel = nextLevel;
            PublishMeterOnly();
        }
    }

    private void PublishMeterOnly()
    {
        if (_disposed) return;
        if (!_callsTabVisible && !_isMicTesting)
        {
            return;
        }
        float level = Current.IsMicMuted ? 0f : _micLevel;
        if (MathF.Abs(level - Current.MicInputLevel) < 0.005f &&
            _micTestPeakPercent == Current.MicTestPeakPercent &&
            _isMicTesting == Current.IsMicTesting)
        {
            return;
        }
        Current = Current with
        {
            MicInputLevel = level,
            IsMicTesting = _isMicTesting,
            MicTestPeakPercent = _micTestPeakPercent
        };
        StateChanged?.Invoke(Current);
    }

    private void PublishCameraFrameOnly()
    {
        if (_disposed) return;
        Current = Current with
        {
            IsCameraPreviewOpen = _isCameraPreviewOpen,
            CameraPreviewFrame = _cameraPreviewFrame,
            CameraStatusNote = _cameraStatusNote
        };
        StateChanged?.Invoke(Current);
    }

    private unsafe float DrainCapturePeak(IAudioCaptureClient captureClient)
    {
        float peak = 0f;
        try
        {
            int guard = 0;
            while (++guard <= 16 && captureClient.GetNextPacketSize(out uint packetFrames) == 0 && packetFrames > 0)
            {
                if (captureClient.GetBuffer(out nint dataPtr, out uint framesRead, out uint flags, out _, out _) != 0)
                {
                    break;
                }
                try
                {
                    if ((flags & AUDCLNT_BUFFERFLAGS_SILENT) == 0 && dataPtr != 0 && framesRead > 0)
                    {
                        int sampleCount = (int)framesRead * _monitorChannels;
                        if (_monitorFloatSamples)
                        {
                            float* p = (float*)dataPtr;
                            for (int i = 0; i < sampleCount; i++)
                            {
                                float abs = MathF.Abs(p[i]);
                                if (abs > peak) peak = abs;
                            }
                        }
                        else if (_monitorBitsPerSample == 16)
                        {
                            short* p = (short*)dataPtr;
                            for (int i = 0; i < sampleCount; i++)
                            {
                                float abs = MathF.Abs(p[i] / 32768f);
                                if (abs > peak) peak = abs;
                            }
                        }
                    }
                }
                finally
                {
                    captureClient.ReleaseBuffer(framesRead);
                }
            }
        }
        catch
        {
        }
        return peak;
    }

    private void PollState(bool forcePublish = false) => SchedulePrivacyScan(forcePublish);

    private void SchedulePrivacyScan(bool forcePublish)
    {
        if (_disposed) return;

        bool micMuted = false;
        if (_captureVolume is not null)
        {
            try { _captureVolume.GetMute(out micMuted); } catch { }
        }

        if (_isMicTesting && Environment.TickCount64 >= _micTestEndsTick)
        {
            _isMicTesting = false;
        }

        SyncMonitorState();

        // Fast hardware meter update if external call is active on Calls tab
        if (!_monitorActive && !micMuted && _captureMeter is not null && (_callsTabVisible || Current.MicInUse))
        {
            try
            {
                if (_captureMeter.GetPeakValue(out float p) == 0)
                {
                    _micLevel = p < 0.0028f ? 0f : MathF.Pow(Math.Clamp(p * 2.6f, 0f, 1f), 0.52f);
                }
            }
            catch { }
        }

        long nowTick = Environment.TickCount64;
        bool needInputEnum = _lastInputEnumTick == 0 || (nowTick - _lastInputEnumTick) >= 5000;
        if (forcePublish)
        {
            PublishSnapshot(
                micMuted: micMuted,
                micApp: Current.ActiveMicApp,
                camApp: Current.ActiveCameraApp,
                inputs: _cachedInputs,
                forcePublish: true);
        }

        if (Interlocked.CompareExchange(ref _privacyScanRunning, 1, 0) != 0)
        {
            return;
        }

        _ = Task.Run(() =>
        {
            string micApp = string.Empty;
            string camApp = string.Empty;
            IReadOnlyList<AudioEndpointInfo>? newInputs = null;
            try
            {
                if (_disposed) return;
                micApp = DetectActiveCapabilityApp("microphone");
                camApp = DetectActiveCapabilityApp("webcam");

                if (string.IsNullOrEmpty(micApp) || needInputEnum)
                {
                    Type? enumType = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
                    if (enumType is not null && Activator.CreateInstance(enumType) is IMMDeviceEnumerator localEnum)
                    {
                        try
                        {
                            IMMDevice? localDev = null;
                            try
                            {
                                if (localEnum.GetDefaultAudioEndpoint(eCapture, eCommunications, out localDev) != 0 || localDev is null)
                                {
                                    localEnum.GetDefaultAudioEndpoint(eCapture, eMultimedia, out localDev);
                                }
                                if (string.IsNullOrEmpty(micApp) && localDev is not null)
                                {
                                    micApp = DetectActiveCaptureSessionApp(localDev);
                                }
                                if (needInputEnum)
                                {
                                    newInputs = RefreshInputEndpoints(localEnum, localDev);
                                }
                            }
                            finally
                            {
                                if (localDev is not null)
                                {
                                    try { Marshal.FinalReleaseComObject(localDev); } catch { }
                                }
                            }
                        }
                        finally
                        {
                            try { Marshal.FinalReleaseComObject(localEnum); } catch { }
                        }
                    }
                }
            }
            catch
            {
            }
            finally
            {
                Volatile.Write(ref _privacyScanRunning, 0);
            }

            if (_disposed) return;
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_disposed) return;
                bool liveMuted = false;
                if (_captureVolume is not null)
                {
                    try { _captureVolume.GetMute(out liveMuted); } catch { }
                }
                if (newInputs is not null)
                {
                    _cachedInputs = newInputs;
                    _lastInputEnumTick = Environment.TickCount64;
                }
                PublishSnapshot(liveMuted, micApp, camApp, _cachedInputs, forcePublish);
            });
        });
    }

    private void PublishSnapshot(bool micMuted, string micApp, string camApp, IReadOnlyList<AudioEndpointInfo> inputs, bool forcePublish)
    {
        if (_disposed) return;
        bool micInUse = !string.IsNullOrEmpty(micApp);
        bool camInUse = !string.IsNullOrEmpty(camApp);
        TimeSpan wantedPoll = micInUse || camInUse || _callsTabVisible ? IdlePollActiveInterval : IdlePollInterval;
        if (_pollTimer.Interval != wantedPoll)
        {
            _pollTimer.Interval = wantedPoll;
        }

        if (micInUse)
        {
            _callStartedAt ??= DateTimeOffset.Now;
        }
        else
        {
            _callStartedAt = null;
        }

        TimeSpan elapsed = _callStartedAt is DateTimeOffset started ? DateTimeOffset.Now - started : TimeSpan.Zero;
        CallsPrivacyState next = new(
            MicInUse: micInUse,
            CameraInUse: camInUse,
            IsMicMuted: micMuted,
            ActiveMicApp: micApp,
            ActiveCameraApp: camApp,
            CallElapsed: elapsed,
            InputDeviceName: _captureFriendlyName,
            InputDevices: inputs,
            IsTestingAudio: _isTestingAudio,
            MicInputLevel: micMuted ? 0f : _micLevel,
            IsMicTesting: _isMicTesting,
            MicTestPeakPercent: _micTestPeakPercent,
            HasCamera: _hasCamera,
            CameraName: _cameraName,
            IsCameraPreviewOpen: _isCameraPreviewOpen,
            CameraPreviewFrame: _cameraPreviewFrame,
            CameraStatusNote: _cameraStatusNote);

        if (forcePublish || !Equals(Current, next))
        {
            Current = next;
            StateChanged?.Invoke(Current);
        }
    }

    private static IReadOnlyList<AudioEndpointInfo> RefreshInputEndpoints(IMMDeviceEnumerator? enumerator, IMMDevice? captureDevice)
    {
        if (enumerator is null) return Array.Empty<AudioEndpointInfo>();
        string defaultId = string.Empty;
        try { captureDevice?.GetId(out defaultId!); } catch { }

        try
        {
            var list = new List<AudioEndpointInfo>();
            if (enumerator.EnumAudioEndpoints(eCapture, DEVICE_STATE_ACTIVE, out IMMDeviceCollection? coll) == 0 && coll is not null)
            {
                try
                {
                    if (coll.GetCount(out uint count) == 0)
                    {
                        for (uint i = 0; i < count; i++)
                        {
                            if (coll.Item(i, out IMMDevice? dev) == 0 && dev is not null)
                            {
                                try
                                {
                                    dev.GetId(out string id);
                                    bool isDef = !string.IsNullOrEmpty(defaultId)
                                        ? string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase)
                                        : i == 0;
                                    list.Add(new AudioEndpointInfo(id ?? string.Empty, ReadFriendlyName(dev), isDef));
                                }
                                finally { Marshal.FinalReleaseComObject(dev); }
                            }
                        }
                    }
                }
                finally { Marshal.FinalReleaseComObject(coll); }
            }
            return list;
        }
        catch
        {
            return Array.Empty<AudioEndpointInfo>();
        }
    }

    private static string DetectActiveCaptureSessionApp(IMMDevice? captureDevice)
    {
        if (captureDevice is null) return string.Empty;
        try
        {
            Guid iidMgr = IidIAudioSessionManager2;
            if (captureDevice.Activate(ref iidMgr, CLSCTX_ALL, 0, out nint mgrPtr) != 0 || mgrPtr == 0)
            {
                return string.Empty;
            }

            IAudioSessionManager2 mgr;
            try { mgr = (IAudioSessionManager2)Marshal.GetObjectForIUnknown(mgrPtr); }
            finally { Marshal.Release(mgrPtr); }

            try
            {
                if (mgr.GetSessionEnumerator(out IAudioSessionEnumerator? enumr) != 0 || enumr is null)
                {
                    return string.Empty;
                }

                try
                {
                    if (enumr.GetCount(out int count) != 0 || count <= 0)
                    {
                        return string.Empty;
                    }

                    for (int i = 0; i < count; i++)
                    {
                        if (enumr.GetSession(i, out IAudioSessionControl? ctl) != 0 || ctl is null)
                        {
                            continue;
                        }

                        try
                        {
                            if (ctl.GetState(out int state) == 0 && state == 1 && ctl is IAudioSessionControl2 ctl2)
                            {
                                if (ctl2.GetProcessId(out uint pid) == 0 && pid != 0 && pid != (uint)OwnProcessId)
                                {
                                    try
                                    {
                                        using Process p = Process.GetProcessById((int)pid);
                                        string name = p.ProcessName;
                                        if (!string.IsNullOrWhiteSpace(name) &&
                                            !string.Equals(name, OwnExeName, StringComparison.OrdinalIgnoreCase))
                                        {
                                            return name;
                                        }
                                    }
                                    catch
                                    {
                                    }
                                }
                            }
                        }
                        finally
                        {
                            Marshal.FinalReleaseComObject(ctl);
                        }
                    }
                }
                finally
                {
                    Marshal.FinalReleaseComObject(enumr);
                }
            }
            finally
            {
                Marshal.FinalReleaseComObject(mgr);
            }
        }
        catch
        {
        }
        return string.Empty;
    }

    private static string DetectActiveCapabilityApp(string capability)
    {
        string basePath = $@"SOFTWARE\Microsoft\Windows\CurrentVersion\CapabilityAccessManager\ConsentStore\{capability}";
        foreach (RegistryKey hive in new[] { Registry.CurrentUser, Registry.LocalMachine })
        {
            try
            {
                using RegistryKey? root = hive.OpenSubKey(basePath);
                if (root is null) continue;

                string direct = ScanConsentSubkeys(root, verifyRunningExe: false);
                if (!string.IsNullOrEmpty(direct)) return direct;

                using RegistryKey? nonPkg = root.OpenSubKey("NonPackaged");
                if (nonPkg is not null)
                {
                    string np = ScanConsentSubkeys(nonPkg, verifyRunningExe: true);
                    if (!string.IsNullOrEmpty(np)) return np;
                }
            }
            catch
            {
            }
        }
        return string.Empty;
    }

    private static string ScanConsentSubkeys(RegistryKey parent, bool verifyRunningExe)
    {
        foreach (string subName in parent.GetSubKeyNames())
        {
            if (string.Equals(subName, "NonPackaged", StringComparison.OrdinalIgnoreCase)) continue;
            try
            {
                using RegistryKey? sub = parent.OpenSubKey(subName);
                if (sub is null) continue;
                object? stopObj = sub.GetValue("LastUsedTimeStop");
                object? startObj = sub.GetValue("LastUsedTimeStart");
                if (startObj is long start && start > 0 && stopObj is long stop && (stop == 0 || stop < start))
                {
                    string clean = subName.Replace('#', '\\');
                    string file = Path.GetFileNameWithoutExtension(clean);
                    if (file.Contains('_')) file = file[..file.IndexOf('_')];

                    // Never report MyNotch's own temporary mic meter or Camera Mirror as an external call
                    if (string.Equals(file, OwnExeName, StringComparison.OrdinalIgnoreCase)) continue;

                    if (verifyRunningExe && clean.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
                    {
                        Process[] procs = Process.GetProcessesByName(file);
                        bool alive = procs.Length > 0;
                        foreach (Process p in procs) p.Dispose();
                        if (!alive) continue;
                    }

                    return file;
                }
            }
            catch
            {
            }
        }
        return string.Empty;
    }

    private static string ReadFriendlyName(IMMDevice dev)
    {
        try
        {
            if (dev.OpenPropertyStore(STGM_READ, out IPropertyStore? store) == 0 && store is not null)
            {
                try
                {
                    var key = PkeyDeviceFriendlyName;
                    if (store.GetValue(ref key, out PROPVARIANT val) == 0 && val.vt == 31 && val.pwszVal != 0)
                    {
                        string? s = Marshal.PtrToStringUni(val.pwszVal);
                        PropVariantClear(ref val);
                        if (!string.IsNullOrWhiteSpace(s)) return s;
                    }
                }
                finally { Marshal.FinalReleaseComObject(store); }
            }
        }
        catch { }
        return "Microphone";
    }

    private static byte[] BuildTestChimeWav()
    {
        const int sampleRate = 44100;
        const float durSeconds = 0.40f;
        int samples = (int)(sampleRate * durSeconds);
        using var ms = new MemoryStream(44 + samples * 2);
        using var bw = new BinaryWriter(ms);

        bw.Write(System.Text.Encoding.ASCII.GetBytes("RIFF"));
        bw.Write(36 + samples * 2);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("WAVE"));
        bw.Write(System.Text.Encoding.ASCII.GetBytes("fmt "));
        bw.Write(16);
        bw.Write((short)1); // PCM
        bw.Write((short)1); // Mono
        bw.Write(sampleRate);
        bw.Write(sampleRate * 2);
        bw.Write((short)2);
        bw.Write((short)16);
        bw.Write(System.Text.Encoding.ASCII.GetBytes("data"));
        bw.Write(samples * 2);

        int split = (int)(sampleRate * 0.14f);
        for (int i = 0; i < samples; i++)
        {
            float t = i / (float)sampleRate;
            float env1 = i < split
                ? MathF.Sin(MathF.Min(1f, i / 450f) * MathF.PI * 0.5f) * MathF.Exp(-t * 9f)
                : 0f;
            float env2 = i >= split
                ? MathF.Sin(MathF.Min(1f, (i - split) / 450f) * MathF.PI * 0.5f) * MathF.Exp(-(t - 0.14f) * 10f)
                : 0f;
            float wave = (MathF.Sin(2f * MathF.PI * 587.33f * t) * env1 +
                          MathF.Sin(2f * MathF.PI * 880.0f * t) * env2) * 0.34f;
            bw.Write((short)Math.Clamp(wave * 32767f, -32767f, 32767f));
        }
        bw.Flush();
        return ms.ToArray();
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _pollTimer.Stop();
        _meterTimer.Stop();
        CloseCameraPreview();
        StopCaptureMonitor();
        if (_captureMeter is not null) { try { Marshal.FinalReleaseComObject(_captureMeter); } catch { } _captureMeter = null; }
        if (_captureVolume is not null) { try { Marshal.FinalReleaseComObject(_captureVolume); } catch { } _captureVolume = null; }
        if (_captureDevice is not null) { try { Marshal.FinalReleaseComObject(_captureDevice); } catch { } _captureDevice = null; }
        if (_enumerator is not null) { try { Marshal.FinalReleaseComObject(_enumerator); } catch { } _enumerator = null; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;
        public PropertyKey(Guid fmtid, uint pid) { this.fmtid = fmtid; this.pid = pid; }
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PROPVARIANT
    {
        public ushort vt, wReserved1, wReserved2, wReserved3;
        public nint pwszVal;
        public nint padding;
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PROPVARIANT pvar);

    [DllImport("winmm.dll", SetLastError = true)]
    private static extern bool PlaySound(byte[] pszSound, nint hmod, uint fdwSound);

    [ComImport, Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private unsafe interface IMemoryBufferByteAccess
    {
        void GetBuffer(out byte* value, out uint capacity);
    }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        int GetCount(out uint pcDevices);
        int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        int Activate(ref Guid iid, int dwClsCtx, nint pActivationParams, out nint ppInterface);
        int OpenPropertyStore(int stgmAccess, out IPropertyStore? ppProperties);
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string ppstrId);
    }

    [ComImport, Guid("886d8eeb-8cf2-4446-8d02-cdba1dbdcf99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        int GetCount(out uint cProps);
        int GetAt(uint iProp, out PropertyKey pkey);
        int GetValue(ref PropertyKey key, out PROPVARIANT pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        int RegisterControlChangeNotify(nint pNotify);
        int UnregisterControlChangeNotify(nint pNotify);
        int GetChannelCount(out uint pnChannelCount);
        int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        int GetMasterVolumeLevel(out float pfLevelDB);
        int GetMasterVolumeLevelScalar(out float pfLevel);
        int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("C02216F6-8C67-4B5B-9D00-D008E73E0064"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioMeterInformation
    {
        [PreserveSig] int GetPeakValue(out float pfPeak);
        [PreserveSig] int GetMeteringChannelCount(out uint pnChannelCount);
        [PreserveSig] int GetChannelsPeakValues(uint u32ChannelCount, nint afPeakValues);
        [PreserveSig] int QueryHardwareSupport(out uint pdwHardwareSupportMask);
    }

    [ComImport, Guid("1CB9AD4C-DBFA-4C32-B178-C2F568A703B2"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioClient
    {
        [PreserveSig] int Initialize(int ShareMode, uint StreamFlags, long hnsBufferDuration, long hnsPeriodicity, nint pFormat, ref Guid AudioSessionGuid);
        [PreserveSig] int GetBufferSize(out uint pNumBufferFrames);
        [PreserveSig] int GetStreamLatency(out long phnsLatency);
        [PreserveSig] int GetCurrentPadding(out uint pNumPaddingFrames);
        [PreserveSig] int IsFormatSupported(int ShareMode, nint pFormat, out nint ppClosestMatch);
        [PreserveSig] int GetMixFormat(out nint ppDeviceFormat);
        [PreserveSig] int GetDevicePeriod(out long phnsDefaultDevicePeriod, out long phnsMinimumDevicePeriod);
        [PreserveSig] int Start();
        [PreserveSig] int Stop();
        [PreserveSig] int Reset();
        [PreserveSig] int SetEventHandle(nint eventHandle);
        [PreserveSig] int GetService(ref Guid riid, out nint ppv);
    }

    [ComImport, Guid("C8ADBD64-E71E-48A0-A4DE-185C395CD317"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioCaptureClient
    {
        [PreserveSig] int GetBuffer(out nint ppData, out uint pNumFramesToRead, out uint pdwFlags, out ulong pu64DevicePosition, out ulong pu64QPCPosition);
        [PreserveSig] int ReleaseBuffer(uint NumFramesRead);
        [PreserveSig] int GetNextPacketSize(out uint pNumFramesInNextPacket);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string d, out nint f);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d, [MarshalAs(UnmanagedType.Bool)] bool b, out nint f);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d, nint e, nint m);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string d, [MarshalAs(UnmanagedType.Bool)] bool b, out long p, out long m);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string d, long p);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string d, out nint m);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string d, nint m);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string d, nint k, out PROPVARIANT v);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string d, nint k, ref PROPVARIANT v);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, int eRole);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string d, [MarshalAs(UnmanagedType.Bool)] bool v);
    }

    [ComImport, Guid("77AA99A0-1BD6-484F-8BC7-2C654C9A9B6F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionManager2
    {
        [PreserveSig] int GetAudioSessionControl(nint AudioSessionGuid, uint StreamFlags, out IAudioSessionControl? SessionControl);
        [PreserveSig] int GetSimpleAudioVolume(nint AudioSessionGuid, uint StreamFlags, out nint AudioVolume);
        [PreserveSig] int GetSessionEnumerator(out IAudioSessionEnumerator? SessionEnum);
    }

    [ComImport, Guid("E2F5BB11-0570-40CA-ACDD-3AA01277DEE8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionEnumerator
    {
        [PreserveSig] int GetCount(out int SessionCount);
        [PreserveSig] int GetSession(int SessionCount, out IAudioSessionControl? Session);
    }

    [ComImport, Guid("F4B1A599-7266-4319-A8CA-E70ACB11E8CD"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint NewNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(nint NewNotifications);
    }

    [ComImport, Guid("BFB7FF88-7239-4FC9-8FA2-07C950BE9C6D"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioSessionControl2
    {
        [PreserveSig] int GetState(out int pRetVal);
        [PreserveSig] int GetDisplayName([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetDisplayName([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetIconPath([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int SetIconPath([MarshalAs(UnmanagedType.LPWStr)] string Value, ref Guid EventContext);
        [PreserveSig] int GetGroupingParam(out Guid pRetVal);
        [PreserveSig] int SetGroupingParam(ref Guid Override, ref Guid EventContext);
        [PreserveSig] int RegisterAudioSessionNotification(nint NewNotifications);
        [PreserveSig] int UnregisterAudioSessionNotification(nint NewNotifications);
        [PreserveSig] int GetSessionIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetSessionInstanceIdentifier([MarshalAs(UnmanagedType.LPWStr)] out string pRetVal);
        [PreserveSig] int GetProcessId(out uint pRetVal);
        [PreserveSig] int IsSystemSoundsSession();
        [PreserveSig] int SetDuckingPreference([MarshalAs(UnmanagedType.Bool)] bool optOut);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class CPolicyConfigClient { }
}