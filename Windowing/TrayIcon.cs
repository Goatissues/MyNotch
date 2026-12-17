using System.Runtime.InteropServices;
using SkiaSharp;
using MyNotch.Services;

namespace MyNotch.Windowing;

/// <summary>
/// Lightweight Win32 Shell_NotifyIcon tray icon with a SkiaSharp-rendered HICON and native popup menu.
/// </summary>
public sealed class TrayIcon : IDisposable
{
    private const uint WM_USER = 0x0400;
    private const uint WM_TRAYICON = WM_USER + 1;
    private const uint WM_COMMAND = 0x0111;
    private const uint WM_LBUTTONUP = 0x0202;
    private const uint WM_LBUTTONDBLCLK = 0x0203;
    private const uint WM_RBUTTONUP = 0x0205;

    private const uint NIM_ADD = 0x00000000;
    private const uint NIM_DELETE = 0x00000002;
    private const uint NIF_MESSAGE = 0x00000001;
    private const uint NIF_ICON = 0x00000002;
    private const uint NIF_TIP = 0x00000004;

    private const uint MF_STRING = 0x00000000;
    private const uint MF_SEPARATOR = 0x00000800;
    private const uint TPM_RIGHTBUTTON = 0x0002;
    private const uint TPM_RETURNCMD = 0x0100;

    private const uint CMD_OPEN_SETTINGS = 1001;
    private const uint CMD_TOGGLE_MODE = 1002;
    private const uint CMD_TOGGLE_HIDE = 1003;
    private const uint CMD_TOGGLE_TASKBAR = 1004;
    private const uint CMD_EXIT = 1005;

    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly WndProcDelegate _wndProc;
    private readonly nint _hwnd;
    private readonly nint _hIcon;
    private bool _disposed;

    public event Action? OpenSettingsRequested;
    public event Action? ToggleModeRequested;
    public event Action? ToggleHideRequested;
    public event Action? ToggleTaskbarRequested;
    public event Action? ExitRequested;

    public TrayIcon(string tooltip = "MyNotch")
    {
        _wndProc = WndProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "MyNotchTrayHostClass"
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            0,
            wc.lpszClassName,
            "MyNotchTrayHost",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE, 0, wc.hInstance, 0);

        _hIcon = CreatePillIcon(32);

        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1,
            uFlags = NIF_MESSAGE | NIF_ICON | NIF_TIP,
            uCallbackMessage = WM_TRAYICON,
            hIcon = _hIcon,
            szTip = tooltip
        };

        Shell_NotifyIcon(NIM_ADD, ref nid);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            return WndProcCore(hwnd, msg, wParam, lParam);
        }
        catch (Exception ex)
        {
            AppLog.Write("Tray window procedure", ex);
            return 0;
        }
    }

    private nint WndProcCore(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == WM_TRAYICON)
        {
            uint mouseMsg = (uint)(lParam.ToInt64() & 0xFFFF);
            if (mouseMsg == WM_LBUTTONUP || mouseMsg == WM_LBUTTONDBLCLK)
            {
                OpenSettingsRequested?.Invoke();
            }
            else if (mouseMsg == WM_RBUTTONUP)
            {
                ShowContextMenu();
            }
            return 0;
        }

        if (msg == WM_COMMAND)
        {
            uint cmd = (uint)(wParam.ToUInt64() & 0xFFFF);
            HandleCommand(cmd);
            return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private void ShowContextMenu()
    {
        nint menu = CreatePopupMenu();
        if (menu == 0)
        {
            return;
        }

        try
        {
            AppendMenu(menu, MF_STRING, CMD_OPEN_SETTINGS, "Settings...");
            AppendMenu(menu, MF_STRING, CMD_TOGGLE_MODE, "Toggle Notch / Island Mode");
            AppendMenu(menu, MF_STRING, CMD_TOGGLE_HIDE, "Hide / Show Island");
            AppendMenu(menu, MF_STRING, CMD_TOGGLE_TASKBAR, "Restore / Toggle Windows Taskbar");
            AppendMenu(menu, MF_SEPARATOR, 0, null);
            AppendMenu(menu, MF_STRING, CMD_EXIT, "Exit");

            GetCursorPos(out var pt);
            SetForegroundWindow(_hwnd);
            uint cmd = TrackPopupMenuEx(menu, TPM_RIGHTBUTTON | TPM_RETURNCMD, pt.X, pt.Y, _hwnd, 0);
            PostMessage(_hwnd, 0, 0, 0);
            if (cmd != 0)
            {
                HandleCommand(cmd);
            }
        }
        finally
        {
            DestroyMenu(menu);
        }
    }

    private void HandleCommand(uint cmd)
    {
        switch (cmd)
        {
            case CMD_OPEN_SETTINGS:
                OpenSettingsRequested?.Invoke();
                break;
            case CMD_TOGGLE_MODE:
                ToggleModeRequested?.Invoke();
                break;
            case CMD_TOGGLE_HIDE:
                ToggleHideRequested?.Invoke();
                break;
            case CMD_TOGGLE_TASKBAR:
                ToggleTaskbarRequested?.Invoke();
                break;
            case CMD_EXIT:
                ExitRequested?.Invoke();
                break;
        }
    }

    private static nint CreatePillIcon(int size)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(size, size, SKColorType.Bgra8888, SKAlphaType.Premul));
        using (var canvas = new SKCanvas(bitmap))
        {
            canvas.Clear(SKColors.Transparent);

            using var bgPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(22, 24, 30, 255),
                Style = SKPaintStyle.Fill
            };
            using var borderPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(255, 255, 255, 80),
                Style = SKPaintStyle.Stroke,
                StrokeWidth = 1.5f
            };
            using var dotPaint = new SKPaint
            {
                IsAntialias = true,
                Color = new SKColor(79, 140, 255, 255),
                Style = SKPaintStyle.Fill
            };

            var pillRect = new SKRect(2, 7, size - 2, size - 7);
            canvas.DrawRoundRect(pillRect, 9f, 9f, bgPaint);
            canvas.DrawRoundRect(pillRect, 9f, 9f, borderPaint);
            canvas.DrawCircle(10f, size / 2f, 3.2f, dotPaint);
        }

        var bmi = new BITMAPV5HEADER
        {
            bV5Size = (uint)Marshal.SizeOf<BITMAPV5HEADER>(),
            bV5Width = size,
            bV5Height = -size, // top-down DIB
            bV5Planes = 1,
            bV5BitCount = 32,
            bV5Compression = 3, // BI_BITFIELDS
            bV5RedMask = 0x00FF0000,
            bV5GreenMask = 0x0000FF00,
            bV5BlueMask = 0x000000FF,
            bV5AlphaMask = 0xFF000000
        };

        nint hdc = GetDC(0);
        nint colorBmp = CreateDIBSection(hdc, ref bmi, 0, out nint bitsPtr, 0, 0);
        ReleaseDC(0, hdc);

        if (colorBmp == 0 || bitsPtr == 0)
        {
            if (colorBmp != 0) DeleteObject(colorBmp);
            return 0;
        }

        byte[] bytes = bitmap.Bytes;
        Marshal.Copy(bytes, 0, bitsPtr, bytes.Length);
        nint maskBmp = CreateBitmap(size, size, 1, 1, 0);

        var iconInfo = new ICONINFO
        {
            fIcon = true,
            hbmMask = maskBmp,
            hbmColor = colorBmp
        };

        nint hIcon = CreateIconIndirect(ref iconInfo);
        DeleteObject(colorBmp);
        if (maskBmp != 0) DeleteObject(maskBmp);
        return hIcon;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var nid = new NOTIFYICONDATA
        {
            cbSize = (uint)Marshal.SizeOf<NOTIFYICONDATA>(),
            hWnd = _hwnd,
            uID = 1
        };
        Shell_NotifyIcon(NIM_DELETE, ref nid);

        if (_hIcon != 0)
        {
            DestroyIcon(_hIcon);
        }

        if (_hwnd != 0)
        {
            DestroyWindow(_hwnd);
        }
    }

    private delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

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

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct NOTIFYICONDATA
    {
        public uint cbSize;
        public nint hWnd;
        public uint uID;
        public uint uFlags;
        public uint uCallbackMessage;
        public nint hIcon;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szTip;
        public uint dwState;
        public uint dwStateMask;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szInfo;
        public uint uTimeoutOrVersion;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string szInfoTitle;
        public uint dwInfoFlags;
        public Guid guidItem;
        public nint hBalloonIcon;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential)]
    private struct BITMAPV5HEADER
    {
        public uint bV5Size;
        public int bV5Width, bV5Height;
        public ushort bV5Planes, bV5BitCount;
        public uint bV5Compression, bV5SizeImage;
        public int bV5XPelsPerMeter, bV5YPelsPerMeter;
        public uint bV5ClrUsed, bV5ClrImportant;
        public uint bV5RedMask, bV5GreenMask, bV5BlueMask, bV5AlphaMask;
        public uint bV5CSType;
        public int bV5EndpointsR_X, bV5EndpointsR_Y, bV5EndpointsR_Z;
        public int bV5EndpointsG_X, bV5EndpointsG_Y, bV5EndpointsG_Z;
        public int bV5EndpointsB_X, bV5EndpointsB_Y, bV5EndpointsB_Z;
        public uint bV5GammaRed, bV5GammaGreen, bV5GammaBlue, bV5Intent, bV5ProfileData, bV5ProfileSize, bV5Reserved;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ICONINFO
    {
        public bool fIcon;
        public uint xHotspot, yHotspot;
        public nint hbmMask, hbmColor;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string? cls, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("shell32.dll", CharSet = CharSet.Unicode)] private static extern bool Shell_NotifyIcon(uint dwMessage, ref NOTIFYICONDATA lpData);
    [DllImport("user32.dll")] private static extern nint CreatePopupMenu();
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern bool AppendMenu(nint hMenu, uint uFlags, nuint uIDNewItem, string? lpNewItem);
    [DllImport("user32.dll")] private static extern bool DestroyMenu(nint hMenu);
    [DllImport("user32.dll")] private static extern uint TrackPopupMenuEx(nint hmenu, uint fuFlags, int x, int y, nint hwnd, nint lptpm);
    [DllImport("user32.dll")] private static extern bool GetCursorPos(out POINT lpPoint);
    [DllImport("user32.dll")] private static extern bool SetForegroundWindow(nint hWnd);
    [DllImport("user32.dll")] private static extern bool PostMessage(nint hWnd, uint Msg, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern nint GetDC(nint hWnd);
    [DllImport("user32.dll")] private static extern int ReleaseDC(nint hWnd, nint hDC);
    [DllImport("gdi32.dll")] private static extern nint CreateDIBSection(nint hdc, ref BITMAPV5HEADER pbmi, uint usage, out nint ppvBits, nint hSection, uint offset);
    [DllImport("gdi32.dll")] private static extern nint CreateBitmap(int nWidth, int nHeight, uint nPlanes, uint nBitCount, nint lpBits);
    [DllImport("gdi32.dll")] private static extern bool DeleteObject(nint ho);
    [DllImport("user32.dll")] private static extern nint CreateIconIndirect(ref ICONINFO piconinfo);
    [DllImport("user32.dll")] private static extern bool DestroyIcon(nint hIcon);
}
