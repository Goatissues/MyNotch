using System.Runtime.InteropServices;

namespace MyNotch.Services;

/// <summary>
/// Registers system-wide Win32 hotkeys (RegisterHotKey) on a lightweight message-only window.
/// </summary>
public sealed class GlobalHotkeyService : IDisposable
{
    private const uint WM_HOTKEY = 0x0312;
    private const uint MOD_ALT = 0x0001;
    private const uint MOD_CONTROL = 0x0002;
    private const uint MOD_SHIFT = 0x0004;
    private const uint MOD_WIN = 0x0008;
    private const uint MOD_NOREPEAT = 0x4000;

    private const int ID_TOGGLE_ISLAND = 1;
    private const int ID_HIDE_ISLAND = 2;
    private const int ID_PLAY_PAUSE = 3;
    private const int ID_MUTE_MIC = 4;

    private static readonly nint HWND_MESSAGE = new(-3);

    private readonly WndProcDelegate _wndProc;
    private readonly nint _hwnd;
    private readonly HashSet<string> _loggedFailedKeys = new(StringComparer.OrdinalIgnoreCase);
    private bool _disposed;
    private bool _hasApplied;
    private bool _lastEnabled;
    private string? _lastToggleCombo;
    private string? _lastHideCombo;
    private string? _lastPlayPauseCombo;
    private string? _lastMuteMicCombo;

    public string LastRegistrationSummary { get; private set; } = "Active";

    public event Action? ToggleIslandPressed;
    public event Action? HideIslandPressed;
    public event Action? PlayPausePressed;
    public event Action? MuteMicPressed;

    public GlobalHotkeyService()
    {
        _wndProc = WndProc;

        var wc = new WNDCLASSEX
        {
            cbSize = (uint)Marshal.SizeOf<WNDCLASSEX>(),
            lpfnWndProc = Marshal.GetFunctionPointerForDelegate(_wndProc),
            hInstance = GetModuleHandle(null),
            lpszClassName = "MyNotchHotkeyHostClass"
        };
        RegisterClassEx(ref wc);

        _hwnd = CreateWindowEx(
            0,
            wc.lpszClassName,
            "MyNotchHotkeyHost",
            0,
            0, 0, 0, 0,
            HWND_MESSAGE, 0, wc.hInstance, 0);
    }

    public void Apply(bool enabled, string toggleCombo, string hideCombo, string playPauseCombo, string muteMicCombo = "Ctrl+Alt+M")
    {
        if (_disposed || _hwnd == 0)
        {
            return;
        }

        string normToggle = (toggleCombo ?? string.Empty).Trim();
        string normHide = (hideCombo ?? string.Empty).Trim();
        string normPlayPause = (playPauseCombo ?? string.Empty).Trim();
        string normMuteMic = (muteMicCombo ?? string.Empty).Trim();

        if (_hasApplied &&
            _lastEnabled == enabled &&
            string.Equals(_lastToggleCombo, normToggle, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_lastHideCombo, normHide, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_lastPlayPauseCombo, normPlayPause, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_lastMuteMicCombo, normMuteMic, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        _hasApplied = true;
        _lastEnabled = enabled;
        _lastToggleCombo = normToggle;
        _lastHideCombo = normHide;
        _lastPlayPauseCombo = normPlayPause;
        _lastMuteMicCombo = normMuteMic;

        UnregisterAll();

        if (!enabled)
        {
            LastRegistrationSummary = "Disabled";
            return;
        }

        var failures = new List<string>();
        if (!TryRegister(ID_TOGGLE_ISLAND, normToggle)) failures.Add($"Toggle ({normToggle})");
        if (!TryRegister(ID_HIDE_ISLAND, normHide)) failures.Add($"Hide ({normHide})");
        if (!TryRegister(ID_PLAY_PAUSE, normPlayPause)) failures.Add($"Play/Pause ({normPlayPause})");
        if (!TryRegister(ID_MUTE_MIC, normMuteMic)) failures.Add($"Mic Mute ({normMuteMic})");

        LastRegistrationSummary = failures.Count == 0
            ? "All shortcuts active"
            : $"Unavailable or reserved by Windows: {string.Join(", ", failures)}";
    }

    private bool TryRegister(int id, string combo)
    {
        if (!TryParseCombo(combo, out uint mods, out uint vk))
        {
            return false;
        }

        // Never intercept or override the native Windows Snipping Tool shortcut (Win+Shift+S).
        if ((mods & (MOD_WIN | MOD_SHIFT)) == (MOD_WIN | MOD_SHIFT) && vk == 'S')
        {
            return false;
        }

        bool ok = RegisterHotKey(_hwnd, id, mods | MOD_NOREPEAT, vk);
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            string logKey = $"{id}|{combo}|{err}";
            if (_loggedFailedKeys.Add(logKey))
            {
                AppLog.Write($"RegisterHotKey failed for {combo}", err);
            }
        }
        else
        {
            _loggedFailedKeys.RemoveWhere(k => k.StartsWith($"{id}|", StringComparison.OrdinalIgnoreCase));
        }

        return ok;
    }

    private void UnregisterAll()
    {
        UnregisterHotKey(_hwnd, ID_TOGGLE_ISLAND);
        UnregisterHotKey(_hwnd, ID_HIDE_ISLAND);
        UnregisterHotKey(_hwnd, ID_PLAY_PAUSE);
        UnregisterHotKey(_hwnd, ID_MUTE_MIC);
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        try
        {
            if (msg == WM_HOTKEY)
            {
                int id = (int)wParam.ToUInt64();
                switch (id)
                {
                    case ID_TOGGLE_ISLAND:
                        ToggleIslandPressed?.Invoke();
                        break;
                    case ID_HIDE_ISLAND:
                        HideIslandPressed?.Invoke();
                        break;
                    case ID_PLAY_PAUSE:
                        PlayPausePressed?.Invoke();
                        break;
                    case ID_MUTE_MIC:
                        MuteMicPressed?.Invoke();
                        break;
                }
                return 0;
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Hotkey window procedure", ex);
            return 0;
        }

        return DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static bool TryParseCombo(string combo, out uint modifiers, out uint virtualKey)
    {
        modifiers = 0;
        virtualKey = 0;
        if (string.IsNullOrWhiteSpace(combo))
        {
            return false;
        }

        string[] parts = combo.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        foreach (string raw in parts)
        {
            string token = raw.ToUpperInvariant();
            switch (token)
            {
                case "CTRL":
                case "CONTROL":
                    modifiers |= MOD_CONTROL;
                    break;
                case "ALT":
                    modifiers |= MOD_ALT;
                    break;
                case "SHIFT":
                    modifiers |= MOD_SHIFT;
                    break;
                case "WIN":
                case "WINDOWS":
                    modifiers |= MOD_WIN;
                    break;
                default:
                    if (token.Length == 1 && token[0] is >= 'A' and <= 'Z')
                    {
                        virtualKey = token[0];
                    }
                    else if (token.Length == 1 && token[0] is >= '0' and <= '9')
                    {
                        virtualKey = token[0];
                    }
                    else if (token.StartsWith('F') && int.TryParse(token[1..], out int fNum) && fNum is >= 1 and <= 24)
                    {
                        virtualKey = (uint)(0x70 + (fNum - 1));
                    }
                    else
                    {
                        virtualKey = token switch
                        {
                            "SPACE" => 0x20,
                            "UP" => 0x26,
                            "DOWN" => 0x28,
                            "LEFT" => 0x25,
                            "RIGHT" => 0x27,
                            _ => 0
                        };
                    }
                    break;
            }
        }

        return modifiers != 0 && virtualKey != 0;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_hwnd != 0)
        {
            UnregisterAll();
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

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern ushort RegisterClassEx(ref WNDCLASSEX wc);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint CreateWindowEx(uint exStyle, string? cls, string? title, uint style, int x, int y, int w, int h, nint parent, nint menu, nint inst, nint param);
    [DllImport("user32.dll")] private static extern bool DestroyWindow(nint hwnd);
    [DllImport("user32.dll", CharSet = CharSet.Unicode)] private static extern nint DefWindowProc(nint hwnd, uint msg, nuint wParam, nint lParam);
    [DllImport("user32.dll", SetLastError = true)] private static extern bool RegisterHotKey(nint hWnd, int id, uint fsModifiers, uint vk);
    [DllImport("user32.dll")] private static extern bool UnregisterHotKey(nint hWnd, int id);
}