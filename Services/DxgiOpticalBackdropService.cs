using System.Runtime.InteropServices;
using SkiaSharp;
using Vortice;
using Vortice.Direct3D11;
using Vortice.DXGI;
using Vortice.Mathematics;

namespace MyNotch.Services;

public sealed class OpticalBackdropSnapshot : IDisposable
{
    public OpticalBackdropSnapshot(SKImage image, int padLeft, int padTop, int padRight, int padBottom)
    {
        Image = image;
        PadLeft = padLeft;
        PadTop = padTop;
        PadRight = padRight;
        PadBottom = padBottom;
    }

    public SKImage Image { get; }
    public int PadLeft { get; }
    public int PadTop { get; }
    public int PadRight { get; }
    public int PadBottom { get; }

    public void Dispose() => Image.Dispose();
}

/// <summary>
/// Event-driven GPU desktop sampler using DXGI Desktop Duplication (IDXGIOutputDuplication).
/// Copies only the small notch crop into a reusable D3D11 staging texture when DWM produces a new
/// desktop frame, consuming ~0% CPU/GPU while the desktop behind the notch is still.
/// Requires WDA_EXCLUDEFROMCAPTURE on the notch HWND while active so the notch never captures itself.
/// </summary>
public sealed class DxgiOpticalBackdropService : IDisposable
{
    public const int CapturePaddingPx = 28;

    private readonly ID3D11Device _d3dDevice;
    private readonly ID3D11DeviceContext _d3dContext;

    private IDXGIOutputDuplication? _duplication;
    private RawRect _outputBounds;
    private string _activeOutputKey = string.Empty;

    private ID3D11Texture2D? _stagingTex;
    private int _stagingW;
    private int _stagingH;

    private OpticalBackdropSnapshot? _latest;
    private (int X, int Y, int W, int H) _lastQueryRect;
    private long _nextRetryTick;
    private bool _disposed;

    public DxgiOpticalBackdropService(ID3D11Device d3dDevice, ID3D11DeviceContext d3dContext)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
    }

    public OpticalBackdropSnapshot? Latest => _latest;

    public bool IsAvailable => _duplication is not null && _latest is not null;

    /// <summary>
    /// Acquires the latest desktop frame if DWM has updated the screen (or if forceCapture is true).
    /// Returns true when a fresh frame was captured; false when the desktop is unchanged or unavailable.
    /// </summary>
    public bool TryCapture(int screenX, int screenY, int width, int height, bool forceCapture = false)
    {
        if (_disposed || width <= 0 || height <= 0)
        {
            return false;
        }

        var queryRect = (screenX, screenY, width, height);
        bool rectChanged = queryRect != _lastQueryRect;
        _lastQueryRect = queryRect;

        int centerX = screenX + (width / 2);
        int centerY = screenY + (height / 2);

        if (!EnsureDuplicationForPoint(centerX, centerY))
        {
            return forceCapture && _latest is null && TryBitBltFallback(screenX, screenY, width, height);
        }

        if (_duplication is null)
        {
            return forceCapture && _latest is null && TryBitBltFallback(screenX, screenY, width, height);
        }

        uint timeoutMs = (forceCapture || _latest is null || rectChanged) ? 8u : 0u;
        var hr = _duplication.AcquireNextFrame(timeoutMs, out OutduplFrameInfo frameInfo, out IDXGIResource? desktopResource);

        if (hr == Vortice.DXGI.ResultCode.WaitTimeout)
        {
            // Desktop behind the notch has not changed: keep cached frame at 0% CPU/GPU cost,
            // or seed the initial snapshot via BitBlt if nothing has rendered a frame yet.
            return _latest is null && forceCapture && TryBitBltFallback(screenX, screenY, width, height);
        }

        if (hr == Vortice.DXGI.ResultCode.AccessLost || hr == Vortice.DXGI.ResultCode.InvalidCall || hr.Failure)
        {
            ResetDuplication(backoffMs: 400);
            return _latest is null && forceCapture && TryBitBltFallback(screenX, screenY, width, height);
        }

        bool frameAcquired = true;
        try
        {
            if (desktopResource is null)
            {
                return false;
            }

            // Skip pointer-only updates when we already have a valid backdrop and geometry hasn't moved
            if (!forceCapture && !rectChanged && _latest is not null &&
                frameInfo.AccumulatedFrames == 0 && frameInfo.TotalMetadataBufferSize == 0)
            {
                return false;
            }

            using var desktopTex = desktopResource.QueryInterface<ID3D11Texture2D>();
            var texDesc = desktopTex.Description;

            int outLeft = _outputBounds.Left;
            int outTop = _outputBounds.Top;
            int outRight = outLeft + (int)texDesc.Width;
            int outBottom = outTop + (int)texDesc.Height;

            int capLeft = Math.Clamp(screenX - CapturePaddingPx, outLeft, outRight);
            int capTop = Math.Clamp(screenY - CapturePaddingPx, outTop, outBottom);
            int capRight = Math.Clamp(screenX + width + CapturePaddingPx, outLeft, outRight);
            int capBottom = Math.Clamp(screenY + height + CapturePaddingPx, outTop, outBottom);

            int capW = capRight - capLeft;
            int capH = capBottom - capTop;
            if (capW <= 0 || capH <= 0)
            {
                return false;
            }

            EnsureStagingTexture(capW, capH, texDesc.Format);
            if (_stagingTex is null)
            {
                return false;
            }

            int srcLeft = capLeft - outLeft;
            int srcTop = capTop - outTop;
            var srcBox = new Box(srcLeft, srcTop, 0, srcLeft + capW, srcTop + capH, 1);

            _d3dContext.CopySubresourceRegion(_stagingTex, 0, 0, 0, 0, desktopTex, 0, srcBox);

            // Release DWM desktop lock immediately before reading staging memory
            desktopResource.Dispose();
            desktopResource = null;
            _duplication.ReleaseFrame();
            frameAcquired = false;

            var mapped = _d3dContext.Map(_stagingTex, 0, MapMode.Read, Vortice.Direct3D11.MapFlags.None);
            try
            {
                SKImage? img = CopyStagingToImage(mapped.DataPointer, (int)mapped.RowPitch, capW, capH);
                if (img is null)
                {
                    return false;
                }

                var snapshot = new OpticalBackdropSnapshot(
                    img,
                    padLeft: screenX - capLeft,
                    padTop: screenY - capTop,
                    padRight: capRight - (screenX + width),
                    padBottom: capBottom - (screenY + height));

                _latest?.Dispose();
                _latest = snapshot;
                return true;
            }
            finally
            {
                _d3dContext.Unmap(_stagingTex, 0);
            }
        }
        catch
        {
            ResetDuplication(backoffMs: 500);
            return _latest is null && forceCapture && TryBitBltFallback(screenX, screenY, width, height);
        }
        finally
        {
            desktopResource?.Dispose();
            if (frameAcquired && _duplication is not null)
            {
                try { _duplication.ReleaseFrame(); } catch { }
            }
        }
    }

    public void ClearCachedFrame()
    {
        _latest?.Dispose();
        _latest = null;
    }

    private static unsafe SKImage? CopyStagingToImage(nint srcPtr, int srcRowPitch, int width, int height)
    {
        var info = new SKImageInfo(width, height, SKColorType.Bgra8888, SKAlphaType.Opaque);
        using var bmp = new SKBitmap(info);
        nint dstPtr = bmp.GetPixels();
        int dstRowBytes = bmp.RowBytes;
        if (dstPtr == 0)
        {
            return null;
        }

        for (int y = 0; y < height; y++)
        {
            uint* srcRow = (uint*)((byte*)srcPtr + (y * srcRowPitch));
            uint* dstRow = (uint*)((byte*)dstPtr + (y * dstRowBytes));
            for (int x = 0; x < width; x++)
            {
                dstRow[x] = srcRow[x] | 0xFF000000u;
            }
        }

        return SKImage.FromBitmap(bmp);
    }

    private bool EnsureDuplicationForPoint(int centerX, int centerY)
    {
        if (_duplication is not null &&
            centerX >= _outputBounds.Left && centerX < _outputBounds.Right &&
            centerY >= _outputBounds.Top && centerY < _outputBounds.Bottom)
        {
            return true;
        }

        long nowTick = Environment.TickCount64;
        if (nowTick < _nextRetryTick)
        {
            return false;
        }

        ResetDuplication(backoffMs: 0);

        try
        {
            using var dxgiDevice = _d3dDevice.QueryInterface<IDXGIDevice>();
            using var adapter = dxgiDevice.GetAdapter();

            IDXGIOutput? matched = null;
            RawRect matchedBounds = default;
            string matchedKey = string.Empty;

            for (uint i = 0; ; i++)
            {
                var enumHr = adapter.EnumOutputs(i, out IDXGIOutput? output);
                if (enumHr.Failure || output is null)
                {
                    break;
                }

                var desc = output.Description;
                var r = desc.DesktopCoordinates;
                bool contains = centerX >= r.Left && centerX < r.Right && centerY >= r.Top && centerY < r.Bottom;

                if (contains || matched is null)
                {
                    matched?.Dispose();
                    matched = output;
                    matchedBounds = r;
                    matchedKey = $"{desc.DeviceName}:{r.Left},{r.Top},{r.Right},{r.Bottom}";
                    if (contains)
                    {
                        break;
                    }
                }
                else
                {
                    output.Dispose();
                }
            }

            if (matched is null)
            {
                _nextRetryTick = nowTick + 1000;
                return false;
            }

            try
            {
                using var output1 = matched.QueryInterface<IDXGIOutput1>();
                _duplication = output1.DuplicateOutput(_d3dDevice);
                _outputBounds = matchedBounds;
                _activeOutputKey = matchedKey;
                return true;
            }
            finally
            {
                matched.Dispose();
            }
        }
        catch
        {
            ResetDuplication(backoffMs: 1200);
            return false;
        }
    }

    private void EnsureStagingTexture(int width, int height, Format format)
    {
        if (_stagingTex is not null && _stagingW == width && _stagingH == height)
        {
            return;
        }

        _stagingTex?.Dispose();
        _stagingTex = _d3dDevice.CreateTexture2D(new Texture2DDescription
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format == Format.Unknown ? Format.B8G8R8A8_UNorm : format,
            SampleDescription = new SampleDescription(1, 0),
            Usage = ResourceUsage.Staging,
            BindFlags = BindFlags.None,
            CPUAccessFlags = CpuAccessFlags.Read,
            MiscFlags = ResourceOptionFlags.None
        });
        _stagingW = width;
        _stagingH = height;
    }

    private void ResetDuplication(int backoffMs)
    {
        _duplication?.Dispose();
        _duplication = null;
        _activeOutputKey = string.Empty;
        if (backoffMs > 0)
        {
            _nextRetryTick = Environment.TickCount64 + backoffMs;
        }
    }

    private unsafe bool TryBitBltFallback(int screenX, int screenY, int width, int height)
    {
        int capLeft = screenX - CapturePaddingPx;
        int capTop = screenY - CapturePaddingPx;
        int capW = width + CapturePaddingPx * 2;
        int capH = height + CapturePaddingPx * 2;
        if (capW <= 0 || capH <= 0)
        {
            return false;
        }

        nint screenDc = GetDC(0);
        if (screenDc == 0)
        {
            return false;
        }

        nint memDc = 0;
        nint bmp = 0;
        nint oldBmp = 0;
        try
        {
            memDc = CreateCompatibleDC(screenDc);
            var bmi = new BITMAPINFO
            {
                bmiHeader = new BITMAPINFOHEADER
                {
                    biSize = (uint)Marshal.SizeOf<BITMAPINFOHEADER>(),
                    biWidth = capW,
                    biHeight = -capH,
                    biPlanes = 1,
                    biBitCount = 32,
                    biCompression = 0
                }
            };
            bmp = CreateDIBSection(memDc, ref bmi, 0, out nint bits, 0, 0);
            if (memDc == 0 || bmp == 0 || bits == 0)
            {
                return false;
            }

            oldBmp = SelectObject(memDc, bmp);
            if (!BitBlt(memDc, 0, 0, capW, capH, screenDc, capLeft, capTop, 0x00CC0020))
            {
                return false;
            }

            byte* p = (byte*)bits;
            int totalPx = capW * capH;
            for (int i = 0; i < totalPx; i++)
            {
                p[i * 4 + 3] = 255;
            }

            using var surface = SKSurface.Create(
                new SKImageInfo(capW, capH, SKColorType.Bgra8888, SKAlphaType.Opaque),
                bits,
                capW * 4);
            if (surface is null)
            {
                return false;
            }

            SKImage img = surface.Snapshot();
            _latest?.Dispose();
            _latest = new OpticalBackdropSnapshot(img, CapturePaddingPx, CapturePaddingPx, CapturePaddingPx, CapturePaddingPx);
            return true;
        }
        catch
        {
            return false;
        }
        finally
        {
            if (memDc != 0 && oldBmp != 0) SelectObject(memDc, oldBmp);
            if (bmp != 0) DeleteObject(bmp);
            if (memDc != 0) DeleteDC(memDc);
            ReleaseDC(0, screenDc);
        }
    }

    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFOHEADER { public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount; public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant; }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("gdi32.dll")] private static extern bool BitBlt(nint hdc, int x, int y, int cx, int cy, nint hdcSrc, int x1, int y1, uint rop);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _latest?.Dispose();
        _latest = null;
        _stagingTex?.Dispose();
        _stagingTex = null;
        ResetDuplication(backoffMs: 0);
    }
}
