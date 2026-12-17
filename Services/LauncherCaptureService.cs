using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using MyNotch.Models;
using SkiaSharp;

namespace MyNotch.Services;

/// <summary>
/// Handles Launcher quick actions (Screenshot, Snip, Screen Record timer/toggle, Color Picker eyedropper)
/// and up to 6 customizable application shortcut slots.
/// </summary>
public sealed class LauncherCaptureService : IDisposable
{
    private readonly Dispatcher _dispatcher;
    private readonly DispatcherTimer _recTimer;
    private readonly List<LauncherSlotConfig> _slots = new();
    private DateTimeOffset _recStartedAt;
    private bool _isRecording;
    private CancellationTokenSource? _recCts;
    private Task? _recTask;
    private string? _lastRecordingPath;
    private string? _lastPickedHex;
    private bool _disposed;

    public LauncherState Current => new(
        _isRecording,
        _isRecording ? DateTimeOffset.Now - _recStartedAt : TimeSpan.Zero,
        _lastPickedHex,
        _slots.ToArray());

    public event Action<LauncherState>? StateChanged;
    public event Action<string>? ScreenshotCaptured;
    public event Action<string>? ColorPicked;
    public event Action<IReadOnlyList<LauncherSlotConfig>>? SlotsChanged;

    public LauncherCaptureService(Dispatcher dispatcher, IReadOnlyList<LauncherSlotConfig>? initialSlots = null)
    {
        _dispatcher = dispatcher;
        if (initialSlots is not null)
        {
            _slots.AddRange(initialSlots.Take(6));
        }
        while (_slots.Count < 6)
        {
            _slots.Add(new LauncherSlotConfig(string.Empty, string.Empty));
        }

        _recTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromSeconds(1)
        };
        _recTimer.Tick += (_, _) => StateChanged?.Invoke(Current);
    }

    public void UpdateSlots(IReadOnlyList<LauncherSlotConfig> slots)
    {
        _slots.Clear();
        _slots.AddRange(slots.Take(6));
        while (_slots.Count < 6)
        {
            _slots.Add(new LauncherSlotConfig(string.Empty, string.Empty));
        }
        StateChanged?.Invoke(Current);
    }

    public void TakeScreenshot(string? monitorDeviceName = null)
    {
        if (_disposed) return;
        _ = CaptureScreenshotAsync(monitorDeviceName);
    }

    private async Task CaptureScreenshotAsync(string? monitorDeviceName)
    {
        try
        {
            var capture = await Task.Run(() =>
            {
                DisplayMonitorInfo mon = MonitorService.GetTargetMonitor(monitorDeviceName);
                int w = Math.Max(1, mon.Width);
                int h = Math.Max(1, mon.Height);

                using SKBitmap? bmp = CaptureRegionToSkBitmap(mon.Left, mon.Top, w, h);
                if (bmp is null) return (File: (string?)null, Image: (BitmapSource?)null);

                string dir = Path.Combine(
                    Environment.GetFolderPath(Environment.SpecialFolder.MyPictures),
                    "Screenshots");
                Directory.CreateDirectory(dir);
                string file = Path.Combine(dir, $"MyNotch_{DateTime.Now:yyyyMMdd_HHmmss_fff}.png");

                using (SKImage img = SKImage.FromBitmap(bmp))
                using (SKData data = img.Encode(SKEncodedImageFormat.Png, 100))
                using (FileStream fs = File.Create(file))
                {
                    data.SaveTo(fs);
                }

                BitmapSource image = BitmapSource.Create(
                    w, h, 96, 96,
                    System.Windows.Media.PixelFormats.Bgra32,
                    null,
                    bmp.GetPixels(),
                    bmp.ByteCount,
                    bmp.RowBytes);
                image.Freeze();
                return (File: file, Image: image);
            }).ConfigureAwait(false);

            if (capture.File is null || capture.Image is null || _disposed) return;

            await _dispatcher.InvokeAsync(() =>
            {
                try { Clipboard.SetImage(capture.Image); } catch { }
                ScreenshotCaptured?.Invoke(capture.File);
            }, DispatcherPriority.Background).Task.ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            AppLog.Write("Capture screenshot", ex);
        }
    }

    public void TriggerSnip()
    {
        try
        {
            Process.Start(new ProcessStartInfo("ms-screenclip:") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("Launch Windows Snipping", ex);
        }
    }

    public void ToggleRecording()
    {
        if (_disposed) return;

        if (!_isRecording)
        {
            StartScreenRecording();
        }
        else
        {
            StopScreenRecording(revealFile: true);
        }
        StateChanged?.Invoke(Current);
    }

    private void StartScreenRecording()
    {
        try
        {
            string videosDir = Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
                "MyNotch");
            Directory.CreateDirectory(videosDir);
            string outputPath = Path.Combine(videosDir, $"MyNotch_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");

            DisplayMonitorInfo mon = MonitorService.GetTargetMonitor(null);
            int capX = mon.Left;
            int capY = mon.Top;
            int capW = Math.Max(2, mon.Width & ~1);
            int capYAligned = capY;
            int capH = Math.Max(2, mon.Height & ~1);

            _recCts?.Cancel();
            _recCts?.Dispose();
            var cts = new CancellationTokenSource();
            _recCts = cts;
            _lastRecordingPath = outputPath;
            _isRecording = true;
            _recStartedAt = DateTimeOffset.Now;
            _recTimer.Start();

            _recTask = Task.Run(() => RecordScreenLoop(capX, capYAligned, capW, capH, outputPath, cts.Token));
        }
        catch (Exception ex)
        {
            _isRecording = false;
            _recTimer.Stop();
            AppLog.Write("Start screen recording", ex);
        }
    }

    private void StopScreenRecording(bool revealFile)
    {
        _isRecording = false;
        _recTimer.Stop();

        CancellationTokenSource? cts = _recCts;
        Task? recTask = _recTask;
        string? savedPath = _lastRecordingPath;
        _recCts = null;
        _recTask = null;

        try { cts?.Cancel(); } catch { }

        if (recTask is not null)
        {
            _ = Task.Run(async () =>
            {
                try { await recTask.ConfigureAwait(false); } catch { }
                try { cts?.Dispose(); } catch { }

                if (revealFile && !string.IsNullOrWhiteSpace(savedPath) && File.Exists(savedPath))
                {
                    try
                    {
                        Process.Start(new ProcessStartInfo("explorer.exe", $"/select,\"{savedPath}\"")
                        {
                            UseShellExecute = true
                        });
                    }
                    catch { }
                }
            });
        }
        else
        {
            try { cts?.Dispose(); } catch { }
        }
    }

    public void PickScreenColorAtCursor()
    {
        try
        {
            var overlayCanvas = new System.Windows.Controls.Canvas
            {
                IsHitTestVisible = false
            };

            // ColorZilla-style precision circular target ring with hollow center aperture
            var outerRing = new System.Windows.Shapes.Ellipse
            {
                Width = 16,
                Height = 16,
                Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 12, 14, 18)),
                StrokeThickness = 1.6,
                Fill = System.Windows.Media.Brushes.Transparent
            };
            var innerRing = new System.Windows.Shapes.Ellipse
            {
                Width = 13,
                Height = 13,
                Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(245, 255, 255, 255)),
                StrokeThickness = 1.3,
                Fill = System.Windows.Media.Brushes.Transparent
            };

            // Live ColorZilla-style swatch + hex readout pill next to target ring
            var liveSwatch = new System.Windows.Shapes.Ellipse
            {
                Width = 12,
                Height = 12,
                Stroke = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(220, 255, 255, 255)),
                StrokeThickness = 1.2,
                Fill = System.Windows.Media.Brushes.Black,
                Margin = new Thickness(0, 0, 6, 0)
            };
            var liveHexText = new System.Windows.Controls.TextBlock
            {
                Text = "#000000",
                Foreground = System.Windows.Media.Brushes.White,
                FontFamily = new System.Windows.Media.FontFamily("Consolas"),
                FontSize = 11.5,
                FontWeight = FontWeights.SemiBold,
                VerticalAlignment = VerticalAlignment.Center
            };
            var badgeRow = new System.Windows.Controls.StackPanel
            {
                Orientation = System.Windows.Controls.Orientation.Horizontal
            };
            badgeRow.Children.Add(liveSwatch);
            badgeRow.Children.Add(liveHexText);
            var liveBadge = new System.Windows.Controls.Border
            {
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(228, 16, 18, 24)),
                BorderBrush = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(90, 255, 255, 255)),
                BorderThickness = new Thickness(1),
                CornerRadius = new CornerRadius(999),
                Padding = new Thickness(7, 3, 9, 3),
                Child = badgeRow
            };

            overlayCanvas.Children.Add(outerRing);
            overlayCanvas.Children.Add(innerRing);
            overlayCanvas.Children.Add(liveBadge);

            var picker = new Window
            {
                WindowStyle = WindowStyle.None,
                AllowsTransparency = true,
                Background = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromArgb(1, 0, 0, 0)),
                Topmost = true,
                ShowInTaskbar = false,
                Left = SystemParameters.VirtualScreenLeft,
                Top = SystemParameters.VirtualScreenTop,
                Width = SystemParameters.VirtualScreenWidth,
                Height = SystemParameters.VirtualScreenHeight,
                Cursor = System.Windows.Input.Cursors.None,
                Content = overlayCanvas
            };

            void UpdateTargetVisual(System.Windows.Point localPos)
            {
                System.Windows.Controls.Canvas.SetLeft(outerRing, localPos.X - 8);
                System.Windows.Controls.Canvas.SetTop(outerRing, localPos.Y - 8);
                System.Windows.Controls.Canvas.SetLeft(innerRing, localPos.X - 6.5);
                System.Windows.Controls.Canvas.SetTop(innerRing, localPos.Y - 6.5);

                double badgeX = localPos.X + 16;
                double badgeY = localPos.Y + 16;
                if (badgeX + 108 > picker.Width) badgeX = localPos.X - 114;
                if (badgeY + 30 > picker.Height) badgeY = localPos.Y - 34;
                System.Windows.Controls.Canvas.SetLeft(liveBadge, badgeX);
                System.Windows.Controls.Canvas.SetTop(liveBadge, badgeY);

                if (GetCursorPos(out POINT pt))
                {
                    nint hdc = GetDC(0);
                    uint pixel = GetPixel(hdc, pt.X, pt.Y);
                    ReleaseDC(0, hdc);
                    byte r = (byte)(pixel & 0xFF);
                    byte g = (byte)((pixel >> 8) & 0xFF);
                    byte b = (byte)((pixel >> 16) & 0xFF);
                    liveSwatch.Fill = new System.Windows.Media.SolidColorBrush(System.Windows.Media.Color.FromRgb(r, g, b));
                    liveHexText.Text = $"#{r:X2}{g:X2}{b:X2}";
                }
            }

            picker.Loaded += (_, _) =>
            {
                if (GetCursorPos(out POINT pt))
                {
                    var local = picker.PointFromScreen(new System.Windows.Point(pt.X, pt.Y));
                    UpdateTargetVisual(local);
                }
            };

            picker.MouseMove += (_, e) => UpdateTargetVisual(e.GetPosition(overlayCanvas));

            picker.MouseLeftButtonDown += (_, _) =>
            {
                if (GetCursorPos(out POINT pt))
                {
                    nint hdc = GetDC(0);
                    uint pixel = GetPixel(hdc, pt.X, pt.Y);
                    ReleaseDC(0, hdc);
                    byte r = (byte)(pixel & 0xFF);
                    byte g = (byte)((pixel >> 8) & 0xFF);
                    byte b = (byte)((pixel >> 16) & 0xFF);
                    string hex = $"#{r:X2}{g:X2}{b:X2}";
                    _lastPickedHex = hex;
                    try { Clipboard.SetText(hex); } catch { }
                    picker.Close();
                    StateChanged?.Invoke(Current);
                    ColorPicked?.Invoke(hex);
                }
                else
                {
                    picker.Close();
                }
            };

            picker.KeyDown += (_, e) =>
            {
                if (e.Key == System.Windows.Input.Key.Escape)
                {
                    picker.Close();
                }
            };

            picker.MouseRightButtonDown += (_, _) => picker.Close();
            picker.Show();
            picker.Activate();
        }
        catch (Exception ex)
        {
            AppLog.Write("Open color picker", ex);
        }
    }

    public void ActivateSlot(int index)
    {
        if (index < 0 || index >= _slots.Count) return;
        LauncherSlotConfig slot = _slots[index];
        if (string.IsNullOrWhiteSpace(slot.TargetPath))
        {
            ConfigureSlot(index);
            return;
        }

        try
        {
            Process.Start(new ProcessStartInfo(slot.TargetPath) { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write($"Launch shortcut slot {index}", ex);
        }
    }

    public void ConfigureSlot(int index)
    {
        if (index < 0 || index >= _slots.Count) return;
        var dlg = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Choose app or file for launcher slot",
            Filter = "Applications & Shortcuts (*.exe;*.lnk;*.url;*.bat)|*.exe;*.lnk;*.url;*.bat|All files (*.*)|*.*"
        };
        if (dlg.ShowDialog() == true)
        {
            string label = Path.GetFileNameWithoutExtension(dlg.FileName);
            _slots[index] = new LauncherSlotConfig(label, dlg.FileName);
            StateChanged?.Invoke(Current);
            SlotsChanged?.Invoke(_slots.ToArray());
        }
    }

    public void ClearSlot(int index)
    {
        if (index < 0 || index >= _slots.Count) return;
        _slots[index] = new LauncherSlotConfig(string.Empty, string.Empty);
        StateChanged?.Invoke(Current);
        SlotsChanged?.Invoke(_slots.ToArray());
    }

    private void RecordScreenLoop(int x, int y, int width, int height, string outputPath, CancellationToken ct)
    {
        const int fps = 30;
        const long frameDurationHns = 10_000_000L / fps;
        uint stride = (uint)(width * 4);
        uint frameBytes = stride * (uint)height;

        bool mfStarted = false;
        IMFAttributes? attrs = null;
        IMFSinkWriter? writer = null;
        IMFMediaType? outType = null;
        IMFMediaType? inType = null;

        nint screenDc = 0;
        nint memDc = 0;
        nint hBmp = 0;
        nint oldBmp = 0;

        try
        {
            if (MFStartup(0x00020070u, 0) != 0)
            {
                throw new InvalidOperationException("MFStartup failed");
            }
            mfStarted = true;

            if (MFCreateAttributes(out attrs, 2) == 0 && attrs is not null)
            {
                Guid hwKey = MfReadWriteEnableHardwareTransforms;
                Guid throttleKey = MfSinkWriterDisableThrottling;
                attrs.SetUINT32(ref hwKey, 1);
                attrs.SetUINT32(ref throttleKey, 1);
            }

            if (MFCreateSinkWriterFromURL(outputPath, 0, attrs, out writer) != 0 || writer is null)
            {
                throw new InvalidOperationException("MFCreateSinkWriterFromURL failed");
            }

            ulong frameSizePacked = ((ulong)(uint)width << 32) | (uint)height;
            ulong frameRatePacked = ((ulong)fps << 32) | 1u;
            ulong aspectPacked = (1UL << 32) | 1u;

            Guid majorKey = MfMtMajorType;
            Guid subKey = MfMtSubtype;
            Guid videoGuid = MfMediaTypeVideo;
            Guid h264Guid = MfVideoFormatH264;
            Guid rgb32Guid = MfVideoFormatRgb32;
            Guid bitrateKey = MfMtAvgBitrate;
            Guid interlaceKey = MfMtInterlaceMode;
            Guid sizeKey = MfMtFrameSize;
            Guid rateKey = MfMtFrameRate;
            Guid parKey = MfMtPixelAspectRatio;

            MFCreateMediaType(out outType);
            var outAttr = (IMFAttributes)outType!;
            outAttr.SetGUID(ref majorKey, ref videoGuid);
            outAttr.SetGUID(ref subKey, ref h264Guid);
            outAttr.SetUINT32(ref bitrateKey, 12_000_000u);
            outAttr.SetUINT32(ref interlaceKey, 2u); // MFVideoInterlace_Progressive
            outAttr.SetUINT64(ref sizeKey, frameSizePacked);
            outAttr.SetUINT64(ref rateKey, frameRatePacked);
            outAttr.SetUINT64(ref parKey, aspectPacked);

            if (writer.AddStream(outType!, out uint streamIndex) != 0)
            {
                throw new InvalidOperationException("AddStream failed");
            }

            MFCreateMediaType(out inType);
            var inAttr = (IMFAttributes)inType!;
            inAttr.SetGUID(ref majorKey, ref videoGuid);
            inAttr.SetGUID(ref subKey, ref rgb32Guid);
            inAttr.SetUINT32(ref interlaceKey, 2u);
            inAttr.SetUINT64(ref sizeKey, frameSizePacked);
            inAttr.SetUINT64(ref rateKey, frameRatePacked);
            inAttr.SetUINT64(ref parKey, aspectPacked);

            if (writer.SetInputMediaType(streamIndex, inType!, 0) != 0 || writer.BeginWriting() != 0)
            {
                throw new InvalidOperationException("BeginWriting failed");
            }

            screenDc = GetDC(0);
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = width,
                    biHeight = height, // Bottom-up DIB matches MFVideoFormat_RGB32 default orientation
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            hBmp = CreateDIBSection(screenDc, ref bmi, 0, out nint dibBits, 0, 0);
            if (hBmp == 0 || dibBits == 0)
            {
                throw new InvalidOperationException("CreateDIBSection failed");
            }
            oldBmp = SelectObject(memDc, hBmp);

            var sw = Stopwatch.StartNew();
            long frameIndex = 0;

            while (!ct.IsCancellationRequested)
            {
                long targetMs = (frameIndex * 1000L) / fps;
                long waitMs = targetMs - sw.ElapsedMilliseconds;
                if (waitMs > 1)
                {
                    Thread.Sleep((int)Math.Min(waitMs, 33));
                    if (ct.IsCancellationRequested) break;
                }

                BitBlt(memDc, 0, 0, width, height, screenDc, x, y, 0x00CC0020);

                if (MFCreateMemoryBuffer(frameBytes, out IMFMediaBuffer? buffer) == 0 && buffer is not null)
                {
                    try
                    {
                        if (buffer.Lock(out nint dstPtr, out _, out _) == 0 && dstPtr != 0)
                        {
                            try
                            {
                                unsafe
                                {
                                    Buffer.MemoryCopy((void*)dibBits, (void*)dstPtr, frameBytes, frameBytes);
                                }
                            }
                            finally
                            {
                                buffer.Unlock();
                            }
                            buffer.SetCurrentLength(frameBytes);

                            if (MFCreateSample(out IMFSample? sample) == 0 && sample is not null)
                            {
                                try
                                {
                                    sample.AddBuffer(buffer);
                                    sample.SetSampleTime(frameIndex * frameDurationHns);
                                    sample.SetSampleDuration(frameDurationHns);
                                    writer.WriteSample(streamIndex, sample);
                                }
                                finally
                                {
                                    Marshal.FinalReleaseComObject(sample);
                                }
                            }
                        }
                    }
                    finally
                    {
                        Marshal.FinalReleaseComObject(buffer);
                    }
                }

                frameIndex++;
            }

            writer.Finalize();
        }
        catch (Exception ex)
        {
            AppLog.Write("Screen recording loop", ex);
            _ = _dispatcher.BeginInvoke(() =>
            {
                if (_isRecording)
                {
                    _isRecording = false;
                    _recTimer.Stop();
                    StateChanged?.Invoke(Current);
                }
            });
        }
        finally
        {
            if (oldBmp != 0 && memDc != 0) SelectObject(memDc, oldBmp);
            if (hBmp != 0) DeleteObject(hBmp);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) ReleaseDC(0, screenDc);

            if (inType is not null) { try { Marshal.FinalReleaseComObject(inType); } catch { } }
            if (outType is not null) { try { Marshal.FinalReleaseComObject(outType); } catch { } }
            if (writer is not null) { try { Marshal.FinalReleaseComObject(writer); } catch { } }
            if (attrs is not null) { try { Marshal.FinalReleaseComObject(attrs); } catch { } }
            if (mfStarted) { try { MFShutdown(); } catch { } }
        }
    }

    private static SKBitmap? CaptureRegionToSkBitmap(int x, int y, int width, int height)
    {
        nint screenDc = GetDC(0);
        nint memDc = CreateCompatibleDC(screenDc);
        nint hBmp = 0;
        nint oldBmp = 0;

        try
        {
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

            hBmp = CreateDIBSection(screenDc, ref bmi, 0, out nint bits, 0, 0);
            if (hBmp == 0 || bits == 0) return null;

            oldBmp = SelectObject(memDc, hBmp);
            BitBlt(memDc, 0, 0, width, height, screenDc, x, y, 0x00CC0020); // SRCCOPY

            var bmp = new SKBitmap(new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque));
            unsafe
            {
                uint* src = (uint*)bits;
                uint* dst = (uint*)bmp.GetPixels();
                int count = width * height;
                for (int i = 0; i < count; i++)
                {
                    dst[i] = src[i] | 0xFF000000u;
                }
            }
            return bmp;
        }
        finally
        {
            if (oldBmp != 0) SelectObject(memDc, oldBmp);
            if (hBmp != 0) DeleteObject(hBmp);
            if (memDc != 0) DeleteDC(memDc);
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        StopScreenRecording(revealFile: false);
        _recTimer.Stop();
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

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

    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] private static extern uint GetPixel(nint hdc, int x, int y);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int w, int h, nint hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    private static readonly Guid MfReadWriteEnableHardwareTransforms = new("a634a91c-822b-41b9-a494-4de4643612b0");
    private static readonly Guid MfSinkWriterDisableThrottling = new("08b845d8-2b74-4afe-9d53-be16d2d5ae4f");
    private static readonly Guid MfMtMajorType = new("48eba18e-f8c9-4687-bf11-0a74c9f96a8f");
    private static readonly Guid MfMtSubtype = new("f7e34c9a-42e8-4714-b74b-cb29d72c35e5");
    private static readonly Guid MfMtAvgBitrate = new("20332624-fb0d-4d9e-bd0d-cbf6786c102e");
    private static readonly Guid MfMtInterlaceMode = new("e2724bb8-e676-4806-b4b2-a8d6efb44ccd");
    private static readonly Guid MfMtFrameSize = new("1652c33d-d6b2-4012-b834-72030849a37d");
    private static readonly Guid MfMtFrameRate = new("c459a2e8-3d2c-4e44-b132-fee5156c7bb0");
    private static readonly Guid MfMtPixelAspectRatio = new("c6376a1e-8d0a-4027-be45-6d9a0ad39bb6");
    private static readonly Guid MfMediaTypeVideo = new("73646976-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatH264 = new("34363248-0000-0010-8000-00AA00389B71");
    private static readonly Guid MfVideoFormatRgb32 = new("00000016-0000-0010-8000-00AA00389B71");

    [ComImport, Guid("2cd2d921-c447-44a7-a13c-4adabfc247e3"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFAttributes
    {
        [PreserveSig] int GetItem(ref Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, nint Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out nint ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
    }

    [ComImport, Guid("44ae0fa8-ea31-4109-8d2e-4cae4997c555"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaType { }

    [ComImport, Guid("045FA593-8799-42b8-BC8D-8968C6453507"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFMediaBuffer
    {
        [PreserveSig] int Lock(out nint ppbBuffer, out uint pcbMaxLength, out uint pcbCurrentLength);
        [PreserveSig] int Unlock();
        [PreserveSig] int GetCurrentLength(out uint pcbCurrentLength);
        [PreserveSig] int SetCurrentLength(uint cbCurrentLength);
        [PreserveSig] int GetMaxLength(out uint pcbMaxLength);
    }

    [ComImport, Guid("c40a00f2-b93a-4d80-ae8c-5a1c634f58e4"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSample
    {
        [PreserveSig] int GetItem(ref Guid guidKey, nint pValue);
        [PreserveSig] int GetItemType(ref Guid guidKey, out int pType);
        [PreserveSig] int CompareItem(ref Guid guidKey, nint Value, out bool pbResult);
        [PreserveSig] int Compare(IMFAttributes pTheirs, int MatchType, out bool pbResult);
        [PreserveSig] int GetUINT32(ref Guid guidKey, out uint punValue);
        [PreserveSig] int GetUINT64(ref Guid guidKey, out ulong punValue);
        [PreserveSig] int GetDouble(ref Guid guidKey, out double pfValue);
        [PreserveSig] int GetGUID(ref Guid guidKey, out Guid pguidValue);
        [PreserveSig] int GetStringLength(ref Guid guidKey, out uint pcchLength);
        [PreserveSig] int GetString(ref Guid guidKey, nint pwszValue, uint cchBufSize, out uint pcchLength);
        [PreserveSig] int GetAllocatedString(ref Guid guidKey, out nint ppwszValue, out uint pcchLength);
        [PreserveSig] int GetBlobSize(ref Guid guidKey, out uint pcbBlobSize);
        [PreserveSig] int GetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize, out uint pcbBlobSize);
        [PreserveSig] int GetAllocatedBlob(ref Guid guidKey, out nint ppBuf, out uint pcbSize);
        [PreserveSig] int GetUnknown(ref Guid guidKey, ref Guid riid, out nint ppv);
        [PreserveSig] int SetItem(ref Guid guidKey, nint Value);
        [PreserveSig] int DeleteItem(ref Guid guidKey);
        [PreserveSig] int DeleteAllItems();
        [PreserveSig] int SetUINT32(ref Guid guidKey, uint unValue);
        [PreserveSig] int SetUINT64(ref Guid guidKey, ulong unValue);
        [PreserveSig] int SetDouble(ref Guid guidKey, double fValue);
        [PreserveSig] int SetGUID(ref Guid guidKey, ref Guid guidValue);
        [PreserveSig] int SetString(ref Guid guidKey, [MarshalAs(UnmanagedType.LPWStr)] string wszValue);
        [PreserveSig] int SetBlob(ref Guid guidKey, nint pBuf, uint cbBufSize);
        [PreserveSig] int SetUnknown(ref Guid guidKey, nint pUnknown);
        [PreserveSig] int LockStore();
        [PreserveSig] int UnlockStore();
        [PreserveSig] int GetCount(out uint pcItems);
        [PreserveSig] int GetItemByIndex(uint unIndex, out Guid pguidKey, nint pValue);
        [PreserveSig] int CopyAllItems(IMFAttributes pDest);
        [PreserveSig] int GetSampleFlags(out uint pdwSampleFlags);
        [PreserveSig] int SetSampleFlags(uint dwSampleFlags);
        [PreserveSig] int GetSampleTime(out long phnsSampleTime);
        [PreserveSig] int SetSampleTime(long hnsSampleTime);
        [PreserveSig] int GetSampleDuration(out long phnsSampleDuration);
        [PreserveSig] int SetSampleDuration(long hnsSampleDuration);
        [PreserveSig] int GetBufferCount(out uint pdwBufferCount);
        [PreserveSig] int GetBufferByIndex(uint dwIndex, out IMFMediaBuffer ppBuffer);
        [PreserveSig] int ConvertToContiguousBuffer(out IMFMediaBuffer ppBuffer);
        [PreserveSig] int AddBuffer(IMFMediaBuffer pBuffer);
    }

    [ComImport, Guid("3137f1cd-fe5e-4805-a5d8-fb477448cb3d"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMFSinkWriter
    {
        [PreserveSig] int AddStream(IMFMediaType pTargetMediaType, out uint pdwStreamIndex);
        [PreserveSig] int SetInputMediaType(uint dwStreamIndex, IMFMediaType pInputMediaType, nint pEncodingParameters);
        [PreserveSig] int BeginWriting();
        [PreserveSig] int WriteSample(uint dwStreamIndex, IMFSample pSample);
        [PreserveSig] int SendStreamTick(uint dwStreamIndex, long llTimestamp);
        [PreserveSig] int PlaceMarker(int dwStreamIndex, nint pvContext);
        [PreserveSig] int NotifyEndOfSegment(uint dwStreamIndex);
        [PreserveSig] int Flush(uint dwStreamIndex);
        [PreserveSig] int Finalize();
    }

    [DllImport("mfplat.dll")] private static extern int MFStartup(uint version, uint dwFlags);
    [DllImport("mfplat.dll")] private static extern int MFShutdown();
    [DllImport("mfplat.dll")] private static extern int MFCreateAttributes(out IMFAttributes? ppMFAttributes, uint cInitialSize);
    [DllImport("mfplat.dll")] private static extern int MFCreateMediaType(out IMFMediaType? ppMFType);
    [DllImport("mfplat.dll")] private static extern int MFCreateSample(out IMFSample? ppIMFSample);
    [DllImport("mfplat.dll")] private static extern int MFCreateMemoryBuffer(uint cbMaxLength, out IMFMediaBuffer? ppBuffer);
    [DllImport("mfreadwrite.dll", CharSet = CharSet.Unicode)] private static extern int MFCreateSinkWriterFromURL(string pwszOutputURL, nint pByteStream, IMFAttributes? pAttributes, out IMFSinkWriter? ppSinkWriter);
}