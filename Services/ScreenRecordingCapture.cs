using System.Runtime.InteropServices;
using Vortice;
using Vortice.Direct3D;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MyNotch.Services;

/// <summary>
/// Supplies one NV12 frame per call at the recording's output size.
/// </summary>
internal interface IScreenFrameSource : IDisposable
{
    string Name { get; }

    /// <summary>True after sustained capture failures, so the recorder should switch to the GDI source.</summary>
    bool ShouldFallback { get; }

    /// <summary>Writes a complete NV12 frame (width * height * 3 / 2 bytes) to <paramref name="destination"/>.</summary>
    /// <returns>False when the frame could not be refreshed and the previous frame was repeated.</returns>
    bool CaptureNv12(nint destination);
}

internal static class Nv12Frame
{
    public static int ByteCount(int width, int height) => width * height * 3 / 2;

    public static unsafe void FillBlack(nint destination, int width, int height)
    {
        int luma = width * height;
        new Span<byte>((void*)destination, luma).Fill(16);
        new Span<byte>((byte*)destination + luma, luma / 2).Fill(128);
    }

    /// <summary>BT.709 limited-range BGRA to NV12 with 2x2 box-averaged chroma, parallelized across row pairs.</summary>
    /// <remarks>Coefficients are the BT.709 matrix scaled by 256.</remarks>
    public static void FromBgra(nint source, int sourceStride, int width, int height, nint destination)
    {
        int pairRows = height >> 1;
        int evenWidth = width & ~1;
        long uvOffset = (long)width * height;
        Parallel.For(0, pairRows, pairY =>
        {
            unsafe
            {
                int y0 = pairY << 1;
                int y1 = y0 + 1;
                uint* src0 = (uint*)((byte*)source + (long)y0 * sourceStride);
                uint* src1 = (uint*)((byte*)source + (long)y1 * sourceStride);
                byte* dstY = (byte*)destination;
                byte* yRow0 = dstY + (long)y0 * width;
                byte* yRow1 = dstY + (long)y1 * width;
                byte* uvRow = dstY + uvOffset + (long)pairY * width;

                for (int x = 0; x < evenWidth; x += 2)
                {
                    uint p00 = src0[x];
                    int b00 = (int)(p00 & 0xFF);
                    int g00 = (int)((p00 >> 8) & 0xFF);
                    int r00 = (int)((p00 >> 16) & 0xFF);
                    yRow0[x] = (byte)(((47 * r00 + 157 * g00 + 16 * b00 + 128) >> 8) + 16);

                    uint p01 = src0[x + 1];
                    int b01 = (int)(p01 & 0xFF);
                    int g01 = (int)((p01 >> 8) & 0xFF);
                    int r01 = (int)((p01 >> 16) & 0xFF);
                    yRow0[x + 1] = (byte)(((47 * r01 + 157 * g01 + 16 * b01 + 128) >> 8) + 16);

                    uint p10 = src1[x];
                    int b10 = (int)(p10 & 0xFF);
                    int g10 = (int)((p10 >> 8) & 0xFF);
                    int r10 = (int)((p10 >> 16) & 0xFF);
                    yRow1[x] = (byte)(((47 * r10 + 157 * g10 + 16 * b10 + 128) >> 8) + 16);

                    uint p11 = src1[x + 1];
                    int b11 = (int)(p11 & 0xFF);
                    int g11 = (int)((p11 >> 8) & 0xFF);
                    int r11 = (int)((p11 >> 16) & 0xFF);
                    yRow1[x + 1] = (byte)(((47 * r11 + 157 * g11 + 16 * b11 + 128) >> 8) + 16);

                    int r = (r00 + r01 + r10 + r11 + 2) >> 2;
                    int g = (g00 + g01 + g10 + g11 + 2) >> 2;
                    int b = (b00 + b01 + b10 + b11 + 2) >> 2;
                    uvRow[x] = (byte)(((-29 * r - 99 * g + 128 * b + 128) >> 8) + 128);
                    uvRow[x + 1] = (byte)(((128 * r - 116 * g - 12 * b + 128) >> 8) + 128);
                }
            }
        });
    }
}

/// <summary>
/// GPU path: DXGI Desktop Duplication on the monitor's own adapter, scaled and converted to NV12 by the
/// D3D11 video processor, then read back through a staging texture. Works on NVIDIA, AMD, Intel and Optimus
/// hybrids without vendor SDKs. Any setup failure returns null so the caller uses <see cref="GdiNv12Source"/>.
/// </summary>
internal sealed class DxgiDesktopNv12Source : IScreenFrameSource
{
    private const int FallbackFailureStreak = 90;
    private const long RetryIntervalMs = 250;

    private readonly DisplayMonitorInfo _monitor;
    private readonly int _width;
    private readonly int _height;
    private readonly int _fps;
    private int _sourceWidth;
    private int _sourceHeight;
    private ID3D11Device? _device;
    private ID3D11DeviceContext? _context;
    private ID3D11VideoDevice? _videoDevice;
    private ID3D11VideoContext? _videoContext;
    private ID3D11VideoProcessorEnumerator? _enumerator;
    private ID3D11VideoProcessor? _processor;
    private ID3D11VideoProcessorOutputView? _outputView;
    private ID3D11Texture2D? _nv12;
    private ID3D11Texture2D? _staging;
    private IDXGIOutput1? _output;
    private IDXGIOutputDuplication? _duplication;
    private bool _hasFrame;
    private byte[]? _seedFrame;
    private int _failureStreak;
    private long _nextRetryTick;
    private bool _disposed;

    private DxgiDesktopNv12Source(DisplayMonitorInfo monitor, int width, int height, int fps)
    {
        _monitor = monitor;
        _width = width;
        _height = height;
        _fps = fps;
    }

    public string Name => "DXGI Desktop Duplication";

    public bool ShouldFallback => _failureStreak >= FallbackFailureStreak;

    public static DxgiDesktopNv12Source? TryCreate(DisplayMonitorInfo monitor, int width, int height, int fps)
    {
        var source = new DxgiDesktopNv12Source(monitor, width, height, fps);
        try
        {
            if (source.Initialize())
            {
                return source;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Screen recording DXGI setup", ex);
        }

        source.Dispose();
        return null;
    }

    private bool Initialize()
    {
        using IDXGIFactory1 factory = DXGI.CreateDXGIFactory1<IDXGIFactory1>();
        for (uint a = 0; factory.EnumAdapters1(a, out IDXGIAdapter1? adapter).Success && adapter is not null; a++)
        {
            using (adapter)
            {
                if (TryBindOutput(adapter))
                {
                    return CreateProcessor() && TryDuplicate(force: true);
                }
            }
        }

        AppLog.Write("Screen recording DXGI setup", $"No DXGI output matched monitor {_monitor.Width}x{_monitor.Height} at ({_monitor.Left},{_monitor.Top}).");
        return false;
    }

    private bool TryBindOutput(IDXGIAdapter1 adapter)
    {
        int centerX = _monitor.Left + _monitor.Width / 2;
        int centerY = _monitor.Top + _monitor.Height / 2;
        for (uint o = 0; adapter.EnumOutputs(o, out IDXGIOutput? output).Success && output is not null; o++)
        {
            using (output)
            {
                RawRect r = output.Description.DesktopCoordinates;
                if (centerX < r.Left || centerX >= r.Right || centerY < r.Top || centerY >= r.Bottom)
                {
                    continue;
                }

                _sourceWidth = r.Right - r.Left;
                _sourceHeight = r.Bottom - r.Top;
                _output = output.QueryInterface<IDXGIOutput1>();
            }

            FeatureLevel[] levels = { FeatureLevel.Level_11_1, FeatureLevel.Level_11_0 };
            var hr = D3D11.D3D11CreateDevice(
                adapter,
                DriverType.Unknown,
                DeviceCreationFlags.BgraSupport | DeviceCreationFlags.VideoSupport,
                levels,
                out ID3D11Device? device,
                out ID3D11DeviceContext? context);
            if (hr.Failure || device is null || context is null)
            {
                AppLog.Write("Screen recording DXGI setup", $"D3D11CreateDevice failed (0x{hr.Code:X8}).");
                return false;
            }

            _device = device;
            _context = context;
            _videoDevice = device.QueryInterface<ID3D11VideoDevice>();
            _videoContext = context.QueryInterface<ID3D11VideoContext>();
            return true;
        }

        return false;
    }

    private bool CreateProcessor()
    {
        if (_device is null || _videoDevice is null || _videoContext is null || _output is null)
        {
            return false;
        }

        var content = new VideoProcessorContentDescription
        {
            InputFrameFormat = VideoFrameFormat.Progressive,
            InputFrameRate = new Rational((uint)_fps, 1),
            InputWidth = (uint)_sourceWidth,
            InputHeight = (uint)_sourceHeight,
            OutputFrameRate = new Rational((uint)_fps, 1),
            OutputWidth = (uint)_width,
            OutputHeight = (uint)_height,
            Usage = VideoUsage.PlaybackNormal
        };
        var enumHr = _videoDevice.CreateVideoProcessorEnumerator(ref content, out _enumerator);
        if (enumHr.Failure || _enumerator is null)
        {
            AppLog.Write("Screen recording DXGI setup", $"CreateVideoProcessorEnumerator failed (0x{enumHr.Code:X8}).");
            return false;
        }

        var fmtHr = _enumerator.CheckVideoProcessorFormat(Format.NV12, out VideoProcessorFormatSupport outputSupport);
        if (fmtHr.Failure || (outputSupport & VideoProcessorFormatSupport.Output) == 0)
        {
            AppLog.Write("Screen recording DXGI setup", $"NV12 video processor output unsupported (hr=0x{fmtHr.Code:X8}, support={outputSupport}).");
            return false;
        }

        var procHr = _videoDevice.CreateVideoProcessor(_enumerator, 0, out _processor);
        if (procHr.Failure || _processor is null)
        {
            AppLog.Write("Screen recording DXGI setup", $"CreateVideoProcessor failed (0x{procHr.Code:X8}).");
            return false;
        }

        try
        {
            using ID3D11VideoContext1 videoContext1 = _videoContext.QueryInterface<ID3D11VideoContext1>();
            videoContext1.VideoProcessorSetStreamColorSpace1(_processor, 0, ColorSpaceType.RgbFullG22NoneP709);
            videoContext1.VideoProcessorSetOutputColorSpace1(_processor, ColorSpaceType.YcbcrStudioG22LeftP709);
        }
        catch
        {
            // Older WDDM 1.x drivers without ID3D11VideoContext1 keep default processor color space.
        }

        _nv12 = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Default,
            BindFlags = BindFlags.RenderTarget,
            CPUAccessFlags = CpuAccessFlags.None,
            MiscFlags = ResourceOptionFlags.None
        });
        _staging = _device.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)_width,
            Height = (uint)_height,
            MipLevels = 1,
            ArraySize = 1,
            Format = Format.NV12,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });

        var outputDesc = new VideoProcessorOutputViewDescription
        {
            ViewDimension = VideoProcessorOutputViewDimension.Texture2D,
            Texture2D = new()
        };
        var viewHr = _videoDevice.CreateVideoProcessorOutputView(_nv12, _enumerator, outputDesc, out _outputView);
        if (viewHr.Failure || _outputView is null)
        {
            AppLog.Write("Screen recording DXGI setup", $"CreateVideoProcessorOutputView failed (0x{viewHr.Code:X8}).");
            return false;
        }

        return true;
    }

    private bool TryDuplicate(bool force = false)
    {
        if (_duplication is not null)
        {
            return true;
        }

        if (_output is null || _device is null)
        {
            return false;
        }

        long now = Environment.TickCount64;
        if (!force && now < _nextRetryTick)
        {
            return false;
        }

        try
        {
            _duplication = _output.DuplicateOutput(_device);
            return true;
        }
        catch (Exception ex)
        {
            if (force)
            {
                AppLog.Write("Screen recording DXGI duplicate", ex);
            }

            _nextRetryTick = now + RetryIntervalMs;
            return false;
        }
    }

    private void DropDuplication()
    {
        _duplication?.Dispose();
        _duplication = null;
        _nextRetryTick = Environment.TickCount64 + RetryIntervalMs;
    }

    public bool CaptureNv12(nint destination)
    {
        if (_disposed)
        {
            return false;
        }

        bool healthy = true;
        if (!TryDuplicate())
        {
            healthy = false;
        }
        else
        {
            var hr = _duplication!.AcquireNextFrame(0, out OutduplFrameInfo _, out IDXGIResource? resource);
            if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
            {
                // Desktop unchanged: the staging texture still holds the last converted frame.
            }
            else if (hr.Failure)
            {
                DropDuplication();
                healthy = false;
            }
            else if (resource is null)
            {
                // Pointer-only update with no desktop image. Release the frame and keep the last image.
                try { _duplication.ReleaseFrame(); } catch { }
            }
            else
            {
                bool converted;
                try
                {
                    converted = BlitToNv12(resource);
                }
                catch (Exception)
                {
                    converted = false;
                }
                finally
                {
                    resource.Dispose();
                    try { _duplication.ReleaseFrame(); } catch { }
                }

                if (converted)
                {
                    _hasFrame = true;
                    _seedFrame = null;
                }
                else
                {
                    DropDuplication();
                    healthy = false;
                }
            }
        }

        try
        {
            CopyLastFrame(destination);
        }
        catch (Exception)
        {
            Nv12Frame.FillBlack(destination, _width, _height);
            healthy = false;
        }

        _failureStreak = healthy ? 0 : _failureStreak + 1;
        return healthy;
    }

    private bool BlitToNv12(IDXGIResource resource)
    {
        using ID3D11Texture2D desktop = resource.QueryInterface<ID3D11Texture2D>();
        if (desktop.Description.Width != (uint)_sourceWidth || desktop.Description.Height != (uint)_sourceHeight)
        {
            return false;
        }

        if (_videoDevice is null || _enumerator is null || _videoContext is null || _processor is null ||
            _outputView is null || _context is null || _staging is null || _nv12 is null)
        {
            return false;
        }

        var inputDesc = new VideoProcessorInputViewDescription
        {
            FourCC = 0,
            ViewDimension = VideoProcessorInputViewDimension.Texture2D,
            Texture2D = new()
        };
        if (_videoDevice.CreateVideoProcessorInputView(desktop, _enumerator, inputDesc, out ID3D11VideoProcessorInputView? inputView).Failure ||
            inputView is null)
        {
            return false;
        }

        using (inputView)
        {
            var streams = new[]
            {
                new VideoProcessorStream
                {
                    Enable = true,
                    OutputIndex = 0,
                    InputFrameOrField = 0,
                    InputSurface = inputView
                }
            };
            if (_videoContext.VideoProcessorBlt(_processor, _outputView, 0, 1, streams).Failure)
            {
                return false;
            }
        }

        _context.CopyResource(_staging, _nv12);
        return true;
    }

    private void CopyLastFrame(nint destination)
    {
        if (!_hasFrame || _context is null || _staging is null)
        {
            CopySeedOrBlack(destination);
            return;
        }

        MappedSubresource mapped = _context.Map(_staging, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
        try
        {
            unsafe
            {
                byte* src = (byte*)mapped.DataPointer;
                byte* dst = (byte*)destination;
                int pitch = (int)mapped.RowPitch;
                for (int y = 0; y < _height; y++)
                {
                    Buffer.MemoryCopy(src + (long)y * pitch, dst + (long)y * _width, _width, _width);
                }

                byte* srcUv = src + (long)pitch * _height;
                byte* dstUv = dst + (long)_width * _height;
                for (int y = 0; y < _height / 2; y++)
                {
                    Buffer.MemoryCopy(srcUv + (long)y * pitch, dstUv + (long)y * _width, _width, _width);
                }
            }
        }
        finally
        {
            _context.Unmap(_staging, 0);
        }
    }

    private void CopySeedOrBlack(nint destination)
    {
        if (_seedFrame is null)
        {
            try
            {
                byte[] seed = new byte[Nv12Frame.ByteCount(_width, _height)];
                unsafe
                {
                    fixed (byte* ptr = seed)
                    {
                        using var gdi = new GdiNv12Source(_monitor, _width, _height);
                        gdi.CaptureNv12((nint)ptr);
                    }
                }
                _seedFrame = seed;
            }
            catch
            {
                Nv12Frame.FillBlack(destination, _width, _height);
                return;
            }
        }

        Marshal.Copy(_seedFrame, 0, destination, _seedFrame.Length);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _seedFrame = null;
        _duplication?.Dispose();
        _duplication = null;
        _outputView?.Dispose();
        _processor?.Dispose();
        _enumerator?.Dispose();
        _staging?.Dispose();
        _nv12?.Dispose();
        _videoContext?.Dispose();
        _videoDevice?.Dispose();
        _output?.Dispose();
        _context?.Dispose();
        _device?.Dispose();
    }
}

/// <summary>
/// Universal fallback: GDI BitBlt (or HALFTONE StretchBlt when scaling) into a top-down BGRA section, converted to
/// NV12 on the CPU. Runs on any Windows PC with no GPU requirements.
/// </summary>
internal sealed class GdiNv12Source : IScreenFrameSource
{
    private const uint SrcCopy = 0x00CC0020;
    private const int HalfTone = 4;

    private readonly int _left;
    private readonly int _top;
    private readonly int _monitorWidth;
    private readonly int _monitorHeight;
    private readonly int _width;
    private readonly int _height;
    private readonly bool _stretch;
    private nint _screenDc;
    private nint _memDc;
    private nint _bitmap;
    private nint _oldBitmap;
    private nint _bits;
    private bool _disposed;

    public GdiNv12Source(DisplayMonitorInfo monitor, int width, int height)
    {
        _left = monitor.Left;
        _top = monitor.Top;
        _monitorWidth = monitor.Width;
        _monitorHeight = monitor.Height;
        _width = width;
        _height = height;
        _stretch = width != monitor.Width || height != monitor.Height;

        try
        {
            _screenDc = GetDC(0);
            if (_screenDc == 0)
            {
                throw new InvalidOperationException("GetDC failed");
            }

            _memDc = CreateCompatibleDC(_screenDc);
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
            _bitmap = CreateDIBSection(_memDc, ref bmi, 0, out _bits, 0, 0);
            if (_bitmap == 0 || _bits == 0)
            {
                throw new InvalidOperationException("CreateDIBSection failed");
            }

            _oldBitmap = SelectObject(_memDc, _bitmap);
            if (_stretch)
            {
                SetStretchBltMode(_memDc, HalfTone);
                SetBrushOrgEx(_memDc, 0, 0, 0);
            }
        }
        catch
        {
            Dispose();
            throw;
        }
    }

    public string Name => "GDI BitBlt";

    public bool ShouldFallback => false;

    public bool CaptureNv12(nint destination)
    {
        if (_disposed)
        {
            return false;
        }

        if (_stretch)
        {
            StretchBlt(_memDc, 0, 0, _width, _height, _screenDc, _left, _top, _monitorWidth, _monitorHeight, SrcCopy);
        }
        else
        {
            BitBlt(_memDc, 0, 0, _width, _height, _screenDc, _left, _top, SrcCopy);
        }

        Nv12Frame.FromBgra(_bits, _width * 4, _width, _height, destination);
        return true;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_memDc != 0 && _oldBitmap != 0) SelectObject(_memDc, _oldBitmap);
        if (_bitmap != 0) DeleteObject(_bitmap);
        if (_memDc != 0) DeleteDC(_memDc);
        if (_screenDc != 0) ReleaseDC(0, _screenDc);
    }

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

    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint hgdiobj);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdcDest, int xDest, int yDest, int w, int h, nint hdcSrc, int xSrc, int ySrc, uint rop);
    [DllImport("gdi32.dll")] private static extern bool StretchBlt(nint hdcDest, int xDest, int yDest, int wDest, int hDest, nint hdcSrc, int xSrc, int ySrc, int wSrc, int hSrc, uint rop);
    [DllImport("gdi32.dll")] private static extern int SetStretchBltMode(nint hdc, int mode);
    [DllImport("gdi32.dll")] private static extern bool SetBrushOrgEx(nint hdc, int x, int y, nint lppt);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
}
