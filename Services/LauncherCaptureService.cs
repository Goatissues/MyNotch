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
    private bool _isStoppingRecording;
    private bool _openFolderOnEnd;
    private ScreenRecorder? _recorder;
    private RecordingQualityPreset _recordingQuality = RecordingQualityPreset.Auto60;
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

    public void ToggleRecording(string? monitorDeviceName = null)
    {
        if (_disposed || _isStoppingRecording) return;

        if (_recorder is null)
        {
            StartScreenRecording(monitorDeviceName);
        }
        else
        {
            StopScreenRecordingAndOpenFolder();
        }
        StateChanged?.Invoke(Current);
    }

    public void UpdateRecordingQuality(RecordingQualityPreset preset)
    {
        _recordingQuality = preset;
    }

    private void StartScreenRecording(string? monitorDeviceName)
    {
        try
        {
            string videosDir = GetRecordingsDirectory();
            Directory.CreateDirectory(videosDir);
            string outputPath = Path.Combine(videosDir, $"MyNotch_{DateTime.Now:yyyyMMdd_HHmmss}.mp4");

            DisplayMonitorInfo mon = MonitorService.GetTargetMonitor(monitorDeviceName);
            var recorder = new ScreenRecorder(mon, _recordingQuality, outputPath, OnRecorderEnded);
            _openFolderOnEnd = false;
            _recorder = recorder;
            _isRecording = true;
            _recStartedAt = DateTimeOffset.Now;
            _recTimer.Start();
            recorder.Start();
        }
        catch (Exception ex)
        {
            _recorder = null;
            _isRecording = false;
            _openFolderOnEnd = false;
            _recTimer.Stop();
            AppLog.Write("Start screen recording", ex);
        }
    }

    /// <summary>
    /// Shared stop for the Recording tab, the collapsed pill and the top-edge bar. The MP4 is finalized on the
    /// recorder thread, the guard blocks re-entry until it is done, and the recordings folder opens once finalized.
    /// </summary>
    public void StopScreenRecordingAndOpenFolder()
    {
        if (_disposed || _isStoppingRecording || _recorder is null) return;

        ScreenRecorder recorder = _recorder;
        _isStoppingRecording = true;
        _isRecording = false;
        _openFolderOnEnd = true;
        _recTimer.Stop();
        recorder.RequestStop();
        StateChanged?.Invoke(Current);
    }

    private void OnRecorderEnded(ScreenRecorder recorder)
    {
        _ = _dispatcher.BeginInvoke(() =>
        {
            if (!ReferenceEquals(_recorder, recorder)) return;
            bool openFolder = _openFolderOnEnd;
            _openFolderOnEnd = false;
            _recorder = null;
            _isRecording = false;
            _isStoppingRecording = false;
            _recTimer.Stop();
            StateChanged?.Invoke(Current);
            if (openFolder && !_disposed)
            {
                OpenRecordingsFolder();
            }
        }, DispatcherPriority.Background);
    }

    private static string GetRecordingsDirectory() =>
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.MyVideos), "MyNotch");

    private static void OpenRecordingsFolder()
    {
        try
        {
            Process.Start(new ProcessStartInfo("explorer.exe", $"\"{GetRecordingsDirectory()}\"") { UseShellExecute = true });
        }
        catch (Exception ex)
        {
            AppLog.Write("Open recordings folder", ex);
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
        ScreenRecorder? recorder = _recorder;
        _recorder = null;
        _isRecording = false;
        _isStoppingRecording = false;
        _openFolderOnEnd = false;
        _recTimer.Stop();
        if (recorder is not null)
        {
            recorder.RequestStop();
            recorder.Join(10_000);
        }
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
}
