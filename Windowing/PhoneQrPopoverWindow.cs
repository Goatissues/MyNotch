using System.Runtime.InteropServices;
using MyNotch.Models;
using MyNotch.Rendering;
using SkiaSharp;

namespace MyNotch.Windowing;

/// <summary>
/// Vertical floating "Send to your phone" QR card anchored beneath the Shelf's
/// Send to phone button, extending cleanly below the notch so phone cameras scan effortlessly.
/// </summary>
public sealed class PhoneQrPopoverWindow : IDisposable
{
    private const float CardWidth = 232f;
    private const float BaseCardHeight = 388f;
    private const float FirewallBannerExtraH = 32f;
    private const float CardRadius = 18f;
    private const float ShadowPad = 24f;

    private static readonly nint HWND_TOPMOST = -1;
    private const int GWLP_HWNDPARENT = -8;
    private const uint SWP_NOSIZE = 0x0001;
    private const uint SWP_NOMOVE = 0x0002;

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    private readonly WndProcDelegate _wndProcDelegate;
    private readonly SKPaint _fillPaint = new() { IsAntialias = true, Style = SKPaintStyle.Fill };
    private readonly SKPaint _strokePaint = new() { IsAntialias = true, Style = SKPaintStyle.Stroke, StrokeWidth = 1f };
    private readonly SKPaint _textPaint = new() { IsAntialias = true };
    private readonly SKImageFilter _dropShadow = SKImageFilter.CreateDropShadowOnly(0f, 6f, 9f, 9f, new SKColor(0, 0, 0, 145));

    private string _fontFamilyName = string.Empty;
    private SKTypeface? _regularTf;
    private SKTypeface? _semiboldTf;
    private SKFont _titleFont = null!;
    private SKFont _bodyFont = null!;
    private SKFont _smallFont = null!;
    private SKFont _tinyFont = null!;

    private NotchConfig _config;
    private FileShelfState _shelf = FileShelfState.Empty;
    private nint _hwnd;
    private bool _visible;
    private float _dpiScale = 1f;
    private int _winX;
    private int _winY;
    private int _winW;
    private int _winH;
    private bool _captureExcluded;

    private nint _memDc;
    private nint _dibBitmap;
    private nint _oldBitmap;
    private nint _dibBits;
    private int _bufW;
    private int _bufH;

    private bool _trackingMouse;
    private float _mouseX = -1f;
    private float _mouseY = -1f;
    private SKRect _closeBtnRect;
    private SKRect _doneBtnRect;
    private SKRect _copyUrlRect;
    private SKRect _firewallBtnRect;
    private long _copiedUrlUntilTick;
    private bool _disposed;

    private float CurrentCardHeight => _shelf.IsFirewallBlocking ? BaseCardHeight + FirewallBannerExtraH : BaseCardHeight;

    public bool IsVisible => _visible;
    public event Action? CloseRequested;
    public event Action? OpenFirewallSettingsRequested;

    public PhoneQrPopoverWindow(NotchConfig config)
    {
        _config = config.Clone();
        _wndProcDelegate = WndProc;
        EnsureFonts(_config.FontFamily);
        CreateHostWindow();
    }

    public void AttachOwner(nint ownerHwnd)
    {
        if (_disposed || _hwnd == 0 || ownerHwnd == 0) return;
        try { SetWindowLongPtr(_hwnd, GWLP_HWNDPARENT, ownerHwnd); } catch { }
    }

    public void EnsureAboveNotch()
    {
        if (_disposed || !_visible || _hwnd == 0) return;
        SetWindowPos(_hwnd, HWND_TOPMOST, 0, 0, 0, 0, SWP_NOMOVE | SWP_NOSIZE | SWP_NOACTIVATE);
    }

    public void UpdateConfig(NotchConfig config)
    {
        _config = config.Clone();
        EnsureFonts(_config.FontFamily);
        SyncCaptureExclusion();
        if (_visible) Render();
    }

    public void UpdateState(FileShelfState shelf, bool shouldShow, int anchorRightScreenX, int anchorTopScreenY, float dpiScale)
    {
        if (_disposed || _hwnd == 0) return;

        _shelf = shelf;
        _dpiScale = Math.Max(1f, dpiScale);

        if (!shouldShow || !shelf.IsPhoneTransferActive || string.IsNullOrWhiteSpace(shelf.TransferUrl))
        {
            Hide();
            return;
        }

        float cardH = CurrentCardHeight;
        int logW = (int)MathF.Ceiling(CardWidth + ShadowPad * 2f);
        int logH = (int)MathF.Ceiling(cardH + ShadowPad * 2f);
        _winW = Math.Max(1, (int)MathF.Round(logW * _dpiScale));
        _winH = Math.Max(1, (int)MathF.Round(logH * _dpiScale));

        int shadowPx = (int)MathF.Round(ShadowPad * _dpiScale);
        int cardWpx = (int)MathF.Round(CardWidth * _dpiScale);
        _winX = anchorRightScreenX - cardWpx - shadowPx;
        _winY = anchorTopScreenY - shadowPx;

        // Keep horizontally and vertically within virtual screen bounds
        int vsLeft = GetSystemMetrics(76);  // SM_XVIRTUALSCREEN
        int vsTop = GetSystemMetrics(77);   // SM_YVIRTUALSCREEN
        int vsW = GetSystemMetrics(78);     // SM_CXVIRTUALSCREEN
        int vsH = GetSystemMetrics(79);     // SM_CYVIRTUALSCREEN
        if (vsW > 0)
        {
            _winX = Math.Clamp(_winX, vsLeft + 4, vsLeft + vsW - _winW - 4);
        }
        if (vsH > 0)
        {
            _winY = Math.Clamp(_winY, vsTop + 4, vsTop + vsH - _winH - 4);
        }

        _visible = true;
        SyncCaptureExclusion();
        Render();
        SetWindowPos(_hwnd, HWND_TOPMOST, _winX, _winY, _winW, _winH, SWP_NOACTIVATE | SWP_SHOWWINDOW);
    }

    public void Hide()
    {
        if (_disposed || !_visible) return;
        _visible = false;
        _trackingMouse = false;
        _mouseX = -1f;
        _mouseY = -1f;
        if (_hwnd != 0)
        {
            ShowWindow(_hwnd, SW_HIDE);
        }
    }

    private void Render()
    {
        if (_disposed || _hwnd == 0 || !EnsureOutputBuffer(_winW, _winH)) return;

        var info = new SKImageInfo(_winW, _winH, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info, _dibBits, _winW * 4);
        if (surface is null) return;

        SKCanvas canvas = surface.Canvas;
        canvas.Clear(SKColors.Transparent);
        canvas.Save();
        canvas.Scale(_dpiScale, _dpiScale);

        DrawCard(canvas);

        canvas.Restore();
        canvas.Flush();
        PresentLayeredBuffer();
    }

    /// <summary>
    /// Renders the standalone pure-black vertical scanning card for off-screen verification tools.
    /// </summary>
    public SKImage RenderPreviewSnapshot(FileShelfState shelf, float dpiScale = 1f)
    {
        _shelf = shelf;
        _dpiScale = Math.Max(1f, dpiScale);
        float cardH = CurrentCardHeight;
        int w = (int)MathF.Ceiling((CardWidth + ShadowPad * 2f) * _dpiScale);
        int h = (int)MathF.Ceiling((cardH + ShadowPad * 2f) * _dpiScale);

        var info = new SKImageInfo(w, h, SKColorType.Bgra8888, SKAlphaType.Premul);
        using var surface = SKSurface.Create(info);
        SKCanvas canvas = surface.Canvas;
        canvas.Clear(new SKColor(18, 22, 30, 255));
        canvas.Save();
        canvas.Scale(_dpiScale, _dpiScale);
        DrawCard(canvas);
        canvas.Restore();
        return surface.Snapshot();
    }

    private void DrawCard(SKCanvas canvas)
    {
        float cardH = CurrentCardHeight;
        var card = new SKRect(ShadowPad, ShadowPad, ShadowPad + CardWidth, ShadowPad + cardH);

        // Soft drop shadow outside the card
        _fillPaint.ImageFilter = _dropShadow;
        _fillPaint.Color = SKColors.Black;
        canvas.DrawRoundRect(card, CardRadius, CardRadius, _fillPaint);
        _fillPaint.ImageFilter = null;

        // Strictly pure opaque black vertical card regardless of notch surface theme
        SKColor cardBg = new(5, 5, 7, 255);
        _fillPaint.Color = cardBg;
        canvas.DrawRoundRect(card, CardRadius, CardRadius, _fillPaint);

        // Crisp subtle edge rim
        using var rimGrad = SKShader.CreateLinearGradient(
            new SKPoint(card.MidX, card.Top),
            new SKPoint(card.MidX, card.Bottom),
            new[] { new SKColor(255, 255, 255, 62), new SKColor(255, 255, 255, 24), new SKColor(255, 255, 255, 40) },
            new[] { 0f, 0.45f, 1f },
            SKShaderTileMode.Clamp);
        _strokePaint.Shader = rimGrad;
        _strokePaint.StrokeWidth = 1f;
        canvas.DrawRoundRect(card, CardRadius, CardRadius, _strokePaint);
        _strokePaint.Shader = null;

        float pad = 15f;

        // Header: "Send to your phone" + circular X close button
        _textPaint.Color = new SKColor(248, 250, 252);
        canvas.DrawText("Send to your phone", card.Left + pad, card.Top + 25f, SKTextAlign.Left, _titleFont, _textPaint);

        _closeBtnRect = new SKRect(card.Right - 31f, card.Top + 9f, card.Right - 11f, card.Top + 29f);
        bool closeHover = _closeBtnRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = new SKColor(255, 255, 255, closeHover ? (byte)46 : (byte)24);
        canvas.DrawCircle(_closeBtnRect.MidX, _closeBtnRect.MidY, 9.5f, _fillPaint);
        _strokePaint.Color = new SKColor(240, 244, 250, closeHover ? (byte)255 : (byte)205);
        _strokePaint.StrokeWidth = 1.45f;
        float rX = 3.5f;
        canvas.DrawLine(_closeBtnRect.MidX - rX, _closeBtnRect.MidY - rX, _closeBtnRect.MidX + rX, _closeBtnRect.MidY + rX, _strokePaint);
        canvas.DrawLine(_closeBtnRect.MidX + rX, _closeBtnRect.MidY - rX, _closeBtnRect.MidX - rX, _closeBtnRect.MidY + rX, _strokePaint);

        // Extra-large vertical crisp QR square framed with 4 scanner viewfinder brackets
        float qrSize = 186f;
        float qrTop = card.Top + 44f;
        var qrBox = new SKRect(card.MidX - qrSize * 0.5f, qrTop, card.MidX + qrSize * 0.5f, qrTop + qrSize);

        // Viewfinder corner brackets around QR card
        var frameBox = new SKRect(qrBox.Left - 6f, qrBox.Top - 6f, qrBox.Right + 6f, qrBox.Bottom + 6f);
        const float leg = 13f;
        _strokePaint.Color = new SKColor(255, 255, 255, 215);
        _strokePaint.StrokeWidth = 1.5f;
        // Top-Left
        canvas.DrawLine(frameBox.Left, frameBox.Top + leg, frameBox.Left, frameBox.Top, _strokePaint);
        canvas.DrawLine(frameBox.Left, frameBox.Top, frameBox.Left + leg, frameBox.Top, _strokePaint);
        // Top-Right
        canvas.DrawLine(frameBox.Right - leg, frameBox.Top, frameBox.Right, frameBox.Top, _strokePaint);
        canvas.DrawLine(frameBox.Right, frameBox.Top, frameBox.Right, frameBox.Top + leg, _strokePaint);
        // Bottom-Left
        canvas.DrawLine(frameBox.Left, frameBox.Bottom - leg, frameBox.Left, frameBox.Bottom, _strokePaint);
        canvas.DrawLine(frameBox.Left, frameBox.Bottom, frameBox.Left + leg, frameBox.Bottom, _strokePaint);
        // Bottom-Right
        canvas.DrawLine(frameBox.Right - leg, frameBox.Bottom, frameBox.Right, frameBox.Bottom, _strokePaint);
        canvas.DrawLine(frameBox.Right, frameBox.Bottom, frameBox.Right, frameBox.Bottom - leg, _strokePaint);

        if (!string.IsNullOrWhiteSpace(_shelf.TransferUrl))
        {
            QrCodeEncoder.DrawOnCanvas(canvas, _shelf.TransferUrl, qrBox, 10f, 255, quietZone: 2);
        }

        // Caption & live file summary directly matching NotchPixel's vertical card copy
        float y = frameBox.Bottom + 18f;
        float textW = CardWidth - pad * 2f;

        _textPaint.Color = new SKColor(246, 248, 252);
        canvas.DrawText("Scan with your phone's camera.", card.Left + pad, y, SKTextAlign.Left, _bodyFont, _textPaint);
        y += 16f;

        _textPaint.Color = new SKColor(156, 163, 175);
        if (_shelf.Files.Count > 0)
        {
            canvas.DrawText("Your phone gets the shelf files:", card.Left + pad, y, SKTextAlign.Left, _smallFont, _textPaint);
            y += 14f;

            int showMax = Math.Min(3, _shelf.Files.Count);
            _textPaint.Color = new SKColor(228, 234, 242);
            for (int i = 0; i < showMax; i++)
            {
                string line = "• " + _shelf.Files[i].FileName;
                if (i == showMax - 1 && _shelf.Files.Count > showMax)
                {
                    line = $"• {_shelf.Files[i].FileName} (+{_shelf.Files.Count - showMax})";
                }
                canvas.DrawText(FitTextWithEllipsis(line, _smallFont, textW), card.Left + pad, y, SKTextAlign.Left, _smallFont, _textPaint);
                y += 13f;
            }
            _textPaint.Color = new SKColor(148, 156, 170);
            canvas.DrawText("Drop more to add · phone sends back.", card.Left + pad, y + 3f, SKTextAlign.Left, _tinyFont, _textPaint);
        }
        else
        {
            canvas.DrawText("Drop files on notch to send them.", card.Left + pad, y, SKTextAlign.Left, _smallFont, _textPaint);
            y += 14f;
            canvas.DrawText("Phone can send photos & text back.", card.Left + pad, y, SKTextAlign.Left, _smallFont, _textPaint);
            y += 14f;
            canvas.DrawText("Same Wi-Fi · Turn off when done.", card.Left + pad, y, SKTextAlign.Left, _tinyFont, _textPaint);
        }

        // Optional Windows Defender Firewall warning pill when Public profile blocks inbound traffic
        float urlBottomOffset = 44f;
        if (_shelf.IsFirewallBlocking)
        {
            _firewallBtnRect = new SKRect(card.Left + pad, card.Bottom - 88f, card.Right - pad, card.Bottom - 65f);
            bool fwHover = _firewallBtnRect.Contains(_mouseX, _mouseY);
            _fillPaint.Color = new SKColor(245, 158, 11, fwHover ? (byte)54 : (byte)34);
            canvas.DrawRoundRect(_firewallBtnRect, 8f, 8f, _fillPaint);
            _strokePaint.Color = new SKColor(251, 191, 36, fwHover ? (byte)220 : (byte)150);
            _strokePaint.StrokeWidth = 1f;
            canvas.DrawRoundRect(_firewallBtnRect, 8f, 8f, _strokePaint);
            _textPaint.Color = new SKColor(253, 224, 71);
            canvas.DrawText("Firewall blocks Public Wi-Fi · Allow", _firewallBtnRect.MidX, _firewallBtnRect.MidY + 3.4f, SKTextAlign.Center, _tinyFont, _textPaint);
            urlBottomOffset = 44f;
        }
        else
        {
            _firewallBtnRect = SKRect.Empty;
        }

        float urlRowBottom = card.Bottom - urlBottomOffset;
        _copyUrlRect = new SKRect(card.Left + pad, urlRowBottom - 16f, card.Right - pad, urlRowBottom);
        bool copyHover = _copyUrlRect.Contains(_mouseX, _mouseY);
        bool copiedNow = Environment.TickCount64 < _copiedUrlUntilTick;
        _textPaint.Color = copiedNow
            ? new SKColor(74, 222, 128)
            : (copyHover ? new SKColor(147, 197, 253) : new SKColor(142, 150, 165));
        string urlHint = copiedNow
            ? "Copied Wi-Fi link to clipboard!"
            : (_shelf.TransferUrl ?? string.Empty).Replace("http://", string.Empty, StringComparison.Ordinal);
        canvas.DrawText(FitTextWithEllipsis(urlHint, _tinyFont, textW), _copyUrlRect.Left, _copyUrlRect.Bottom - 3f, SKTextAlign.Left, _tinyFont, _textPaint);

        // Full-width white "Done" button at the bottom
        _doneBtnRect = new SKRect(card.Left + pad, card.Bottom - 40f, card.Right - pad, card.Bottom - 12f);
        bool doneHover = _doneBtnRect.Contains(_mouseX, _mouseY);
        _fillPaint.Color = doneHover ? SKColors.White : new SKColor(244, 246, 249);
        canvas.DrawRoundRect(_doneBtnRect, 14f, 14f, _fillPaint);
        _textPaint.Color = new SKColor(10, 12, 16);
        canvas.DrawText("Done", _doneBtnRect.MidX, _doneBtnRect.MidY + 4.1f, SKTextAlign.Center, _titleFont, _textPaint);
    }

    private static string FitTextWithEllipsis(string text, SKFont font, float maxWidth)
    {
        if (string.IsNullOrEmpty(text) || font.MeasureText(text) <= maxWidth) return text;
        int len = text.Length - 1;
        while (len > 1 && font.MeasureText(text[..len] + "…") > maxWidth) len--;
        return text[..len] + "…";
    }

    private void EnsureFonts(string familyName)
    {
        string target = string.IsNullOrWhiteSpace(familyName) ? "Segoe UI" : familyName.Trim();
        if (string.Equals(target, _fontFamilyName, StringComparison.OrdinalIgnoreCase)) return;
        _fontFamilyName = target;

        _titleFont?.Dispose();
        _bodyFont?.Dispose();
        _smallFont?.Dispose();
        _tinyFont?.Dispose();
        _regularTf?.Dispose();
        _semiboldTf?.Dispose();

        _semiboldTf = SKTypeface.FromFamilyName(target, new SKFontStyle(SKFontStyleWeight.SemiBold, SKFontStyleWidth.Normal, SKFontStyleSlant.Upright));
        _regularTf = SKTypeface.FromFamilyName(target, SKFontStyle.Normal);

        _titleFont = new SKFont(_semiboldTf, 12.2f);
        _bodyFont = new SKFont(_semiboldTf, 11.0f);
        _smallFont = new SKFont(_regularTf, 10.0f);
        _tinyFont = new SKFont(_regularTf, 9.4f);
    }

    private void SyncCaptureExclusion()
    {
        if (_hwnd == 0) return;
        bool wantExclude = _config.ExcludeFromCaptures;
        if (_captureExcluded == wantExclude) return;
        _captureExcluded = wantExclude;
        try { SetWindowDisplayAffinity(_hwnd, wantExclude ? WDA_EXCLUDEFROMCAPTURE : WDA_NONE); } catch { }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        switch (msg)
        {
            case WM_MOUSEACTIVATE:
                return (nint)MA_NOACTIVATE;

            case WM_MOUSEMOVE:
            {
                EnsureMouseTracking();
                int xPx = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                int yPx = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                _mouseX = xPx / _dpiScale;
                _mouseY = yPx / _dpiScale;
                Render();
                return 0;
            }

            case WM_MOUSELEAVE:
                _trackingMouse = false;
                _mouseX = -1f;
                _mouseY = -1f;
                if (_visible) Render();
                return 0;

            case WM_LBUTTONUP:
            {
                int xPx = unchecked((short)(lParam.ToInt64() & 0xFFFF));
                int yPx = unchecked((short)((lParam.ToInt64() >> 16) & 0xFFFF));
                float lx = xPx / _dpiScale;
                float ly = yPx / _dpiScale;

                if (_closeBtnRect.Contains(lx, ly) || _doneBtnRect.Contains(lx, ly))
                {
                    CloseRequested?.Invoke();
                    return 0;
                }

                if (_firewallBtnRect != SKRect.Empty && _firewallBtnRect.Contains(lx, ly))
                {
                    OpenFirewallSettingsRequested?.Invoke();
                    return 0;
                }

                if (_copyUrlRect.Contains(lx, ly) && !string.IsNullOrWhiteSpace(_shelf.TransferUrl))
                {
                    try { System.Windows.Clipboard.SetText(_shelf.TransferUrl); } catch { }
                    _copiedUrlUntilTick = Environment.TickCount64 + 1800;
                    Render();
                    return 0;
                }
                return 0;
            }
        }
        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void EnsureMouseTracking()
    {
        if (!_trackingMouse && _hwnd != 0)
        {
            var tme = new TRACKMOUSEEVENT
            {
                cbSize = (uint)Marshal.SizeOf<TRACKMOUSEEVENT>(),
                dwFlags = TME_LEAVE,
                hwndTrack = _hwnd
            };
            if (TrackMouseEvent(ref tme)) _trackingMouse = true;
        }
    }

    private void CreateHostWindow()
    {
        var wndClass = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate),
            hInstance = GetModuleHandle(null),
            hCursor = LoadCursor(0, IDC_ARROW),
            lpszClassName = "MyNotchPhoneQrPopover"
        };
        RegisterClassEx(ref wndClass);

        _hwnd = CreateWindowEx(
            WS_EX_LAYERED | WS_EX_TOOLWINDOW | WS_EX_TOPMOST | WS_EX_NOACTIVATE,
            "MyNotchPhoneQrPopover",
            "MyNotch Send to Phone",
            WS_POPUP,
            0, 0, 220, 340,
            0, 0, wndClass.hInstance, 0);
    }

    private bool EnsureOutputBuffer(int width, int height)
    {
        if (_memDc != 0 && _dibBitmap != 0 && width == _bufW && height == _bufH) return true;
        ReleaseOutputBuffer();

        nint screenDc = GetDC(0);
        try
        {
            _memDc = CreateCompatibleDC(screenDc);
            if (_memDc == 0) return false;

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
            _dibBitmap = CreateDIBSection(_memDc, ref bmi, 0, out _dibBits, 0, 0);
            if (_dibBitmap == 0 || _dibBits == 0)
            {
                ReleaseOutputBuffer();
                return false;
            }
            _oldBitmap = SelectObject(_memDc, _dibBitmap);
            _bufW = width;
            _bufH = height;
            return true;
        }
        finally
        {
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    private void ReleaseOutputBuffer()
    {
        if (_memDc != 0 && _oldBitmap != 0) { SelectObject(_memDc, _oldBitmap); _oldBitmap = 0; }
        if (_dibBitmap != 0) { DeleteObject(_dibBitmap); _dibBitmap = 0; }
        if (_memDc != 0) { DeleteDC(_memDc); _memDc = 0; }
        _dibBits = 0;
        _bufW = 0;
        _bufH = 0;
    }

    private void PresentLayeredBuffer()
    {
        nint screenDc = GetDC(0);
        try
        {
            var ptDst = new POINT { X = _winX, Y = _winY };
            var size = new SIZE { cx = _winW, cy = _winH };
            var ptSrc = new POINT { X = 0, Y = 0 };
            var blend = new BLENDFUNCTION { BlendOp = 0, BlendFlags = 0, SourceConstantAlpha = 255, AlphaFormat = 1 };
            UpdateLayeredWindow(_hwnd, screenDc, ref ptDst, ref size, _memDc, ref ptSrc, 0, ref blend, ULW_ALPHA);
        }
        finally
        {
            if (screenDc != 0) ReleaseDC(0, screenDc);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Hide();
        if (_hwnd != 0) { DestroyWindow(_hwnd); _hwnd = 0; }
        ReleaseOutputBuffer();
        _dropShadow.Dispose();
        _fillPaint.Dispose();
        _strokePaint.Dispose();
        _textPaint.Dispose();
        _titleFont.Dispose();
        _bodyFont.Dispose();
        _smallFont.Dispose();
        _tinyFont.Dispose();
        _regularTf?.Dispose();
        _semiboldTf?.Dispose();
    }

    private const uint WS_POPUP = 0x80000000;
    private const uint WS_EX_LAYERED = 0x00080000;
    private const uint WS_EX_TOOLWINDOW = 0x00000080;
    private const uint WS_EX_TOPMOST = 0x00000008;
    private const uint WS_EX_NOACTIVATE = 0x08000000;
    private const uint SWP_NOACTIVATE = 0x0010;
    private const uint SWP_SHOWWINDOW = 0x0040;
    private const int SW_HIDE = 0;
    private const uint ULW_ALPHA = 2;
    private const uint TME_LEAVE = 2;
    private const uint WM_MOUSEMOVE = 0x0200;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_MOUSELEAVE = 0x02A3;
    private const uint WM_MOUSEACTIVATE = 0x0021;
    private const int MA_NOACTIVATE = 3;
    private const int IDC_ARROW = 32512;
    private const uint WDA_NONE = 0;
    private const uint WDA_EXCLUDEFROMCAPTURE = 0x11;

    [StructLayout(LayoutKind.Sequential)] private struct POINT { public int X, Y; }
    [StructLayout(LayoutKind.Sequential)] private struct SIZE { public int cx, cy; }
    [StructLayout(LayoutKind.Sequential)] private struct BLENDFUNCTION { public byte BlendOp, BlendFlags, SourceConstantAlpha, AlphaFormat; }
    [StructLayout(LayoutKind.Sequential)] private struct TRACKMOUSEEVENT { public uint cbSize, dwFlags; public nint hwndTrack; public uint dwHoverTime; }
    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct WNDCLASSEX
    {
        public uint cbSize, style;
        public nint lpfnWndProc;
        public int cbClsExtra, cbWndExtra;
        public nint hInstance, hIcon, hCursor, hbrBackground;
        public string? lpszMenuName, lpszClassName;
        public nint hIconSm;
    }
    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPINFOHEADER
    {
        public uint biSize; public int biWidth, biHeight; public ushort biPlanes, biBitCount;
        public uint biCompression, biSizeImage; public int biXPelsPerMeter, biYPelsPerMeter; public uint biClrUsed, biClrImportant;
    }
    [StructLayout(LayoutKind.Sequential)] private struct BITMAPINFO { public BITMAPINFOHEADER bmiHeader; public uint bmiColors; }

    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string cls, string title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll")] private static extern bool ShowWindow(nint hwnd, int cmd);
    [DllImport("user32.dll")] private static extern bool SetWindowPos(nint hwnd, nint after, int x, int y, int cx, int cy, uint flags);
    [DllImport("user32.dll", EntryPoint = "SetWindowLongPtrW")] private static extern nint SetWindowLongPtr(nint hwnd, int index, nint newLong);
    [DllImport("user32.dll")] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint LoadCursor(nint inst, int id);
    [DllImport("user32.dll")] private static extern bool TrackMouseEvent(ref TRACKMOUSEEVENT tme);
    [DllImport("user32.dll")] private static extern int GetSystemMetrics(int nIndex);
    [DllImport("user32.dll")] private static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hwnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hwnd, nint dc);
    [DllImport("user32.dll")] private static extern bool UpdateLayeredWindow(nint hwnd, nint hdcDst, ref POINT pptDst, ref SIZE psize, nint hdcSrc, ref POINT pptSrc, uint crKey, ref BLENDFUNCTION pblend, uint dwFlags);
    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? mod);
    [DllImport("gdi32.dll")] private static extern nint CreateCompatibleDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern bool DeleteDC(nint hdc);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPINFO pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint SelectObject(nint hdc, nint h);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
}
