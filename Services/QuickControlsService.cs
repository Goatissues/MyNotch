using System.Runtime.InteropServices;
using System.Windows.Threading;
using Microsoft.Win32;
using MyNotch.Models;
using Windows.Devices.Radios;

namespace MyNotch.Services;

/// <summary>
/// Manages Quick Controls (Core Audio master volume/mute/output switching, DXVA2 monitor brightness,
/// WinRT Wi-Fi / Bluetooth radios, Windows Power Plan cycling, Do Not Disturb) and event-driven
/// Status HUD Pop-ups (Volume, Brightness, Caps/Num/Scroll Lock, Power/Charger).
/// </summary>
public sealed class QuickControlsService : IDisposable
{
    private const int WH_KEYBOARD_LL = 13;
    private const int WM_KEYDOWN = 0x0100;
    private const int WM_KEYUP = 0x0101;
    private const int WM_SYSKEYDOWN = 0x0104;
    private const int WM_SYSKEYUP = 0x0105;
    private const int VK_SHIFT = 0x10;
    private const int VK_SNAPSHOT = 0x2C;
    private const int VK_S = 0x53;
    private const int VK_LWIN = 0x5B;
    private const int VK_RWIN = 0x5C;
    private const int VK_NUMLOCK = 0x90;
    private const int VK_SCROLL = 0x91;
    private const int VK_VOLUME_MUTE = 0xAD;
    private const int VK_VOLUME_DOWN = 0xAE;
    private const int VK_VOLUME_UP = 0xAF;
    private const uint MONITOR_DEFAULTTONEAREST = 2;
    private static readonly string[] BluetoothOutputNameHints =
    [
        "Bluetooth", "Headphones", "Earbuds", "Buds", "AirPods", "Pods",
        "Headset", "Hands-Free", "A2DP"
    ];

    private static readonly Guid PowerSaverScheme = new("a1841308-3541-4fab-bc81-f71556f20b4a");
    private static readonly Guid BalancedScheme = new("381b4222-f694-41f0-9685-ff5bb260df2e");
    private static readonly Guid HighPerformanceScheme = new("8c5e7fda-e8bf-4a96-9a85-a6e23a8c635c");

    private readonly Dispatcher _dispatcher;
    private readonly CoreAudioService _audio;
    private readonly DispatcherTimer _hudHideTimer;
    private readonly LowLevelKeyboardProc _kbProc;

    private Radio? _wifiRadio;
    private Radio? _bluetoothRadio;
    private nint _kbHook;
    private string _monitorDeviceName = string.Empty;
    private volatile bool _enableHudPopups = true;
    private int _hudDurationMs = 1500;
    private bool _lastAcPower;
    private bool _hasAcBaseline;
    private string _lastAudioOutputDeviceName = string.Empty;
    private string _lastAudioOutputDeviceId = string.Empty;
    private bool _hasAudioOutputBaseline;
    private bool _numOn;
    private bool _scrollOn;
    private bool _disposed;

    public QuickControlsState Current { get; private set; } = QuickControlsState.Empty;
    public HudPopupState CurrentHud { get; private set; } = HudPopupState.Empty;

    public event Action<QuickControlsState>? StateChanged;
    public event Action<HudPopupState>? HudChanged;
    public event Action? ScreenshotTriggerDetected;

    public QuickControlsService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        _audio = new CoreAudioService(dispatcher);
        _audio.AudioChanged += OnAudioChanged;

        _hudHideTimer = new DispatcherTimer(DispatcherPriority.Background, dispatcher)
        {
            Interval = TimeSpan.FromMilliseconds(_hudDurationMs)
        };
        _hudHideTimer.Tick += (_, _) => HideHud();

        _numOn = IsKeyToggled(VK_NUMLOCK);
        _scrollOn = IsKeyToggled(VK_SCROLL);

        _kbProc = OnLowLevelKeyboard;
        _kbHook = SetWindowsHookEx(WH_KEYBOARD_LL, _kbProc, GetModuleHandle(null), 0);

        SystemEvents.PowerModeChanged += OnPowerModeChanged;

        ApplyDefaultPerformanceModeSilently();
        RefreshAll();
        _ = InitRadiosAsync();
    }

    public void UpdateConfig(NotchConfig config)
    {
        _enableHudPopups = config.EnableStatusHudPopups;
        _hudDurationMs = Math.Clamp(config.HudPopupDurationMs, 700, 4000);
        _hudHideTimer.Interval = TimeSpan.FromMilliseconds(_hudDurationMs);
        _monitorDeviceName = config.MonitorDeviceName ?? string.Empty;

        if (!_enableHudPopups && CurrentHud.IsActive)
        {
            HideHud();
        }
    }

    public void RefreshAll()
    {
        if (_disposed) return;

        _audio.RefreshDevices();
        HudPopupState? outputHud = TrackAudioOutputTransition();
        var (hasBri, briPct) = ReadMonitorBrightness();
        PowerProfileKind power = ReadPowerScheme();
        bool nightLight = ReadNightLightEnabled() ?? Current.NightLightEnabled;

        Current = Current with
        {
            VolumePercent = _audio.VolumePercent,
            IsMuted = _audio.IsMuted,
            OutputDeviceName = _audio.DefaultDeviceName,
            OutputDevices = _audio.OutputDevices,
            HasBrightnessControl = hasBri,
            BrightnessPercent = briPct,
            WifiEnabled = _wifiRadio is not null ? _wifiRadio.State == RadioState.On : Current.WifiEnabled,
            BluetoothEnabled = _bluetoothRadio is not null ? _bluetoothRadio.State == RadioState.On : Current.BluetoothEnabled,
            PowerMode = power,
            NightLightEnabled = nightLight
        };
        StateChanged?.Invoke(Current);
        if (outputHud is HudPopupState hud)
        {
            TriggerHud(hud);
        }
    }

    public void SetVolumePercent(float percent, bool triggerHud = false)
    {
        _audio.SetVolumePercent(percent);
        PublishState();
        if (triggerHud)
        {
            ShowVolumeHud();
        }
    }

    public void ToggleMute(bool triggerHud = false)
    {
        _audio.ToggleMute();
        PublishState();
        if (triggerHud)
        {
            ShowVolumeHud();
        }
    }

    public void CycleOutputDevice() => _audio.CycleOutputDevice();

    public void SetBrightnessPercent(int percent, bool triggerHud = false)
    {
        int clamped = Math.Clamp(percent, 0, 100);
        if (TryWriteMonitorBrightness(clamped))
        {
            Current = Current with { HasBrightnessControl = true, BrightnessPercent = clamped };
            StateChanged?.Invoke(Current);
            if (triggerHud)
            {
                TriggerHud(new HudPopupState(
                    HudPopupKind.Brightness,
                    "Brightness",
                    $"{clamped}%",
                    clamped,
                    IsWarning: false,
                    IsActive: true));
            }
        }
    }

    public async Task ToggleWifiAsync()
    {
        if (_wifiRadio is null)
        {
            await InitRadiosAsync();
        }
        if (_wifiRadio is null) return;

        try
        {
            RadioState next = _wifiRadio.State == RadioState.On ? RadioState.Off : RadioState.On;
            RadioAccessStatus status = await _wifiRadio.SetStateAsync(next);
            if (status == RadioAccessStatus.Allowed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    Current = Current with { WifiEnabled = next == RadioState.On };
                    StateChanged?.Invoke(Current);
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle Wi-Fi radio", ex);
        }
    }

    public async Task ToggleBluetoothAsync()
    {
        if (_bluetoothRadio is null)
        {
            await InitRadiosAsync();
        }
        if (_bluetoothRadio is null) return;

        try
        {
            RadioState next = _bluetoothRadio.State == RadioState.On ? RadioState.Off : RadioState.On;
            RadioAccessStatus status = await _bluetoothRadio.SetStateAsync(next);
            if (status == RadioAccessStatus.Allowed)
            {
                await _dispatcher.InvokeAsync(() =>
                {
                    Current = Current with { BluetoothEnabled = next == RadioState.On };
                    StateChanged?.Invoke(Current);
                });
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle Bluetooth radio", ex);
        }
    }

    public void ToggleDoNotDisturb()
    {
        Current = Current with { DoNotDisturb = !Current.DoNotDisturb };
        StateChanged?.Invoke(Current);
    }

    public void ToggleNightLight()
    {
        bool next = !Current.NightLightEnabled;
        TryWriteNightLightRegistry(next);
        Current = Current with { NightLightEnabled = next };
        StateChanged?.Invoke(Current);
    }

    public void CyclePowerMode()
    {
        PowerProfileKind next = Current.PowerMode switch
        {
            PowerProfileKind.Balanced => PowerProfileKind.HighPerformance,
            PowerProfileKind.HighPerformance => PowerProfileKind.PowerSaver,
            _ => PowerProfileKind.Balanced
        };
        SetPowerMode(next);
    }

    public void SetPowerMode(PowerProfileKind next)
    {
        Guid target = next switch
        {
            PowerProfileKind.PowerSaver => PowerSaverScheme,
            PowerProfileKind.HighPerformance => HighPerformanceScheme,
            _ => BalancedScheme
        };

        uint result = PowerSetActiveScheme(0, ref target);
        PowerProfileKind resolved = result == 0 ? ReadPowerScheme() : next;
        Current = Current with { PowerMode = resolved };
        StateChanged?.Invoke(Current);

        if (result == 0)
        {
            string label = Current.PowerMode switch
            {
                PowerProfileKind.PowerSaver => "Battery",
                PowerProfileKind.HighPerformance => "Performance",
                _ => "Balanced"
            };
            TriggerHud(new HudPopupState(HudPopupKind.Power, "Power Mode", label, null, false, true));
        }
    }

    public void TriggerHud(HudPopupState hud)
    {
        if (_disposed || !_enableHudPopups) return;

        CurrentHud = hud with { IsActive = true };
        _hudHideTimer.Stop();
        _hudHideTimer.Interval = TimeSpan.FromMilliseconds(_hudDurationMs);
        _hudHideTimer.Start();
        HudChanged?.Invoke(CurrentHud);
    }

    public void HideHud()
    {
        _hudHideTimer.Stop();
        if (!CurrentHud.IsActive) return;
        CurrentHud = HudPopupState.Empty;
        HudChanged?.Invoke(CurrentHud);
    }

    private void OnAudioChanged(bool externalChange)
    {
        HudPopupState? outputHud = TrackAudioOutputTransition();
        PublishState();
        if (externalChange)
        {
            ShowVolumeHud();
        }
        if (outputHud is HudPopupState hud)
        {
            TriggerHud(hud);
        }
    }

    private HudPopupState? TrackAudioOutputTransition()
    {
        string currentName = _audio.DefaultDeviceName;
        string currentId = _audio.DefaultDeviceId;
        if (!_hasAudioOutputBaseline)
        {
            _lastAudioOutputDeviceName = currentName;
            _lastAudioOutputDeviceId = currentId;
            _hasAudioOutputBaseline = true;
            return null;
        }

        if (string.Equals(_lastAudioOutputDeviceName, currentName, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(_lastAudioOutputDeviceId, currentId, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        bool previousWasBluetooth = IsBluetoothAudioOutput(_lastAudioOutputDeviceName, _lastAudioOutputDeviceId);
        bool currentIsBluetooth = IsBluetoothAudioOutput(currentName, currentId);
        string previousName = _lastAudioOutputDeviceName;
        _lastAudioOutputDeviceName = currentName;
        _lastAudioOutputDeviceId = currentId;

        if (!previousWasBluetooth && currentIsBluetooth)
        {
            return new HudPopupState(
                HudPopupKind.Bluetooth,
                GetShortAudioDeviceName(currentName),
                "Connected",
                null,
                IsWarning: false,
                IsActive: true);
        }

        if (previousWasBluetooth && !currentIsBluetooth)
        {
            return new HudPopupState(
                HudPopupKind.Bluetooth,
                GetShortAudioDeviceName(previousName),
                "Disconnected",
                null,
                IsWarning: true,
                IsActive: true);
        }

        return null;
    }

    private static bool IsBluetoothAudioOutput(string deviceName, string deviceId)
    {
        foreach (string hint in BluetoothOutputNameHints)
        {
            if (deviceName.Contains(hint, StringComparison.OrdinalIgnoreCase) ||
                deviceId.Contains(hint, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return deviceId.Contains("BTHENUM", StringComparison.OrdinalIgnoreCase) ||
               deviceId.Contains("BTHHFENUM", StringComparison.OrdinalIgnoreCase) ||
               deviceId.Contains("BTHA2DP", StringComparison.OrdinalIgnoreCase) ||
               deviceId.Contains("BTHLE", StringComparison.OrdinalIgnoreCase);
    }

    private static string GetShortAudioDeviceName(string deviceName)
    {
        string name = string.IsNullOrWhiteSpace(deviceName) ? "Bluetooth audio" : deviceName.Trim();
        return name.Length <= 22 ? name : name[..21].TrimEnd() + "…";
    }

    private void ShowVolumeHud()
    {
        string sub = _audio.IsMuted ? "Muted" : $"{MathF.Round(_audio.VolumePercent):0}%";
        TriggerHud(new HudPopupState(
            HudPopupKind.Volume,
            _audio.IsMuted ? "Muted" : "Volume",
            sub,
            _audio.IsMuted ? 0f : _audio.VolumePercent,
            IsWarning: _audio.IsMuted,
            IsActive: true));
    }

    private void PublishState()
    {
        Current = Current with
        {
            VolumePercent = _audio.VolumePercent,
            IsMuted = _audio.IsMuted,
            OutputDeviceName = _audio.DefaultDeviceName,
            OutputDevices = _audio.OutputDevices
        };
        StateChanged?.Invoke(Current);
    }

    private async Task InitRadiosAsync()
    {
        try
        {
            RadioAccessStatus access = await Radio.RequestAccessAsync();
            if (access != RadioAccessStatus.Allowed)
            {
                return;
            }

            IReadOnlyList<Radio> radios = await Radio.GetRadiosAsync();
            _wifiRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.WiFi);
            _bluetoothRadio = radios.FirstOrDefault(r => r.Kind == RadioKind.Bluetooth);

            if (_wifiRadio is not null)
            {
                _wifiRadio.StateChanged += (_, _) => _dispatcher.BeginInvoke(RefreshRadiosSnapshot);
            }
            if (_bluetoothRadio is not null)
            {
                _bluetoothRadio.StateChanged += (_, _) => _dispatcher.BeginInvoke(RefreshRadiosSnapshot);
            }

            await _dispatcher.InvokeAsync(RefreshRadiosSnapshot);
        }
        catch (Exception ex)
        {
            AppLog.Write("Init WinRT radios", ex);
        }
    }

    private void RefreshRadiosSnapshot()
    {
        if (_disposed) return;
        Current = Current with
        {
            WifiEnabled = _wifiRadio is not null ? _wifiRadio.State == RadioState.On : null,
            BluetoothEnabled = _bluetoothRadio is not null ? _bluetoothRadio.State == RadioState.On : null
        };
        StateChanged?.Invoke(Current);
    }

    private nint OnLowLevelKeyboard(int nCode, nuint wParam, nint lParam)
    {
        if (nCode >= 0 && !_disposed)
        {
            int msg = (int)wParam;
            bool isKeyDown = msg == WM_KEYDOWN || msg == WM_SYSKEYDOWN;
            bool isKeyUp = msg == WM_KEYUP || msg == WM_SYSKEYUP;

            if (isKeyDown || isKeyUp)
            {
                int vkCode = Marshal.ReadInt32(lParam);

                // Intercept hardware/media volume keys while MyNotch HUD pop-ups are enabled so
                // Windows' native bottom-center volume flyout is suppressed; releasing or exiting
                // MyNotch immediately restores the native Windows volume bar.
                if (_enableHudPopups && vkCode is VK_VOLUME_MUTE or VK_VOLUME_DOWN or VK_VOLUME_UP)
                {
                    if (isKeyDown)
                    {
                        _dispatcher.BeginInvoke(DispatcherPriority.Send, () => HandleVolumeKey(vkCode));
                    }
                    return (nint)1;
                }

                if (isKeyDown)
                {
                    if (vkCode is VK_NUMLOCK or VK_SCROLL)
                    {
                        _dispatcher.BeginInvoke(() => CheckLockKeyTransitions(vkCode));
                    }
                    else if (vkCode == VK_SNAPSHOT ||
                             (vkCode == VK_S && IsKeyPressed(VK_SHIFT) && (IsKeyPressed(VK_LWIN) || IsKeyPressed(VK_RWIN))))
                    {
                        _dispatcher.BeginInvoke(DispatcherPriority.Send, () => ScreenshotTriggerDetected?.Invoke());
                    }
                }
            }
        }
        return CallNextHookEx(_kbHook, nCode, wParam, lParam);
    }

    private void HandleVolumeKey(int vkCode)
    {
        if (_disposed) return;

        switch (vkCode)
        {
            case VK_VOLUME_MUTE:
                ToggleMute(triggerHud: true);
                break;

            case VK_VOLUME_UP:
            {
                if (_audio.IsMuted)
                {
                    _audio.ToggleMute();
                }
                float next = Math.Clamp(MathF.Floor(_audio.VolumePercent / 2f) * 2f + 2f, 0f, 100f);
                SetVolumePercent(next, triggerHud: true);
                break;
            }

            case VK_VOLUME_DOWN:
            {
                float next = Math.Clamp(MathF.Ceiling(_audio.VolumePercent / 2f) * 2f - 2f, 0f, 100f);
                SetVolumePercent(next, triggerHud: true);
                break;
            }
        }
    }

    private static bool IsKeyPressed(int vk) => (GetAsyncKeyState(vk) & 0x8000) != 0;

    private void CheckLockKeyTransitions(int vkCode)
    {
        if (_disposed) return;

        bool num = IsKeyToggled(VK_NUMLOCK);
        bool scroll = IsKeyToggled(VK_SCROLL);

        if (vkCode == VK_NUMLOCK && num != _numOn)
        {
            _numOn = num;
            TriggerHud(new HudPopupState(HudPopupKind.NumLock, "Num Lock", num ? "ON" : "OFF", null, false, true));
        }
        else if (vkCode == VK_SCROLL && scroll != _scrollOn)
        {
            _scrollOn = scroll;
            TriggerHud(new HudPopupState(HudPopupKind.ScrollLock, "Scroll Lock", scroll ? "ON" : "OFF", null, false, true));
        }
    }

    private void OnPowerModeChanged(object? sender, PowerModeChangedEventArgs e)
    {
        if (_disposed || e.Mode != PowerModes.StatusChange) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (!GetSystemPowerStatus(out SYSTEM_POWER_STATUS pwr)) return;
            bool ac = pwr.ACLineStatus == 1;
            int pct = pwr.BatteryLifePercent <= 100 ? pwr.BatteryLifePercent : 100;
            bool hasBat = (pwr.BatteryFlag & 128) == 0 && pwr.BatteryLifePercent != 255;

            if (!_hasAcBaseline)
            {
                _hasAcBaseline = true;
                _lastAcPower = ac;
                return;
            }

            if (ac != _lastAcPower && hasBat)
            {
                _lastAcPower = ac;
                TriggerHud(new HudPopupState(
                    HudPopupKind.Power,
                    ac ? "Charging" : "On Battery",
                    $"{pct}%",
                    pct,
                    IsWarning: !ac && pct <= 20,
                    IsActive: true));
            }
        });
    }

    private (bool Supported, int Percent) ReadMonitorBrightness()
    {
        nint hMon = ResolveTargetMonitorHandle();
        if (hMon == 0) return (false, 50);

        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
        {
            return (false, 50);
        }

        var arr = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
        {
            return (false, 50);
        }

        try
        {
            if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out uint cur, out uint max) && max > min)
            {
                int pct = (int)MathF.Round((cur - min) * 100f / (max - min));
                return (true, Math.Clamp(pct, 0, 100));
            }
            return (false, 50);
        }
        finally
        {
            DestroyPhysicalMonitors(count, arr);
        }
    }

    private bool TryWriteMonitorBrightness(int percent)
    {
        nint hMon = ResolveTargetMonitorHandle();
        if (hMon == 0) return false;

        if (!GetNumberOfPhysicalMonitorsFromHMONITOR(hMon, out uint count) || count == 0)
        {
            return false;
        }

        var arr = new PHYSICAL_MONITOR[count];
        if (!GetPhysicalMonitorsFromHMONITOR(hMon, count, arr))
        {
            return false;
        }

        try
        {
            if (GetMonitorBrightness(arr[0].hPhysicalMonitor, out uint min, out _, out uint max) && max > min)
            {
                uint raw = min + (uint)MathF.Round((percent / 100f) * (max - min));
                return SetMonitorBrightness(arr[0].hPhysicalMonitor, raw);
            }
            return false;
        }
        finally
        {
            DestroyPhysicalMonitors(count, arr);
        }
    }

    private nint ResolveTargetMonitorHandle()
    {
        DisplayMonitorInfo mon = MonitorService.GetTargetMonitor(_monitorDeviceName);
        return MonitorFromPoint(new POINT { X = mon.Left + 8, Y = mon.Top + 8 }, MONITOR_DEFAULTTONEAREST);
    }

    private static void ApplyDefaultPerformanceModeSilently()
    {
        try
        {
            Guid target = HighPerformanceScheme;
            PowerSetActiveScheme(0, ref target);
        }
        catch
        {
        }
    }

    private static PowerProfileKind ReadPowerScheme()
    {
        if (PowerGetActiveScheme(0, out nint guidPtr) == 0 && guidPtr != 0)
        {
            try
            {
                Guid active = Marshal.PtrToStructure<Guid>(guidPtr);
                if (active == PowerSaverScheme) return PowerProfileKind.PowerSaver;
                if (active == BalancedScheme) return PowerProfileKind.Balanced;
                if (active == HighPerformanceScheme) return PowerProfileKind.HighPerformance;
            }
            finally
            {
                LocalFree(guidPtr);
            }
        }
        return PowerProfileKind.HighPerformance;
    }

    private const string NightLightRegPath =
        @"SOFTWARE\Microsoft\Windows\CurrentVersion\CloudStore\Store\DefaultAccount\Current\default$windows.data.bluelightreduction.bluelightreductionstate\windows.data.bluelightreduction.bluelightreductionstate";

    private static bool? ReadNightLightEnabled()
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightRegPath, writable: false);
            if (key?.GetValue("Data") is not byte[] data || data.Length < 25)
            {
                return null;
            }
            return data.Length > 24 && data[23] == 0x10 && data[24] == 0x00;
        }
        catch
        {
            return null;
        }
    }

    private static bool TryWriteNightLightRegistry(bool enable)
    {
        try
        {
            using RegistryKey? key = Registry.CurrentUser.OpenSubKey(NightLightRegPath, writable: true);
            if (key?.GetValue("Data") is not byte[] raw || raw.Length < 25)
            {
                return false;
            }

            bool isCurrentlyOn = raw[23] == 0x10 && raw[24] == 0x00;
            if (isCurrentlyOn == enable)
            {
                return true;
            }

            byte[] updated;
            if (enable)
            {
                updated = new byte[raw.Length + 2];
                Array.Copy(raw, 0, updated, 0, 23);
                updated[18] = 0x15;
                updated[23] = 0x10;
                updated[24] = 0x00;
                Array.Copy(raw, 23, updated, 25, raw.Length - 23);
            }
            else
            {
                updated = new byte[raw.Length - 2];
                Array.Copy(raw, 0, updated, 0, 23);
                updated[18] = 0x13;
                Array.Copy(raw, 25, updated, 23, raw.Length - 25);
            }

            // Bump CloudStore timestamp/counter bytes (indices 10..14) so shell monitors notice update
            for (int i = 10; i <= 14; i++)
            {
                if (updated[i] != 0xFF)
                {
                    updated[i]++;
                    break;
                }
                updated[i] = 0x00;
            }

            key.SetValue("Data", updated, RegistryValueKind.Binary);
            return true;
        }
        catch (Exception ex)
        {
            AppLog.Write("Toggle Night Light registry", ex);
            return false;
        }
    }

    private static bool IsKeyToggled(int vkCode) => (GetKeyState(vkCode) & 0x0001) != 0;

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _hudHideTimer.Stop();
        SystemEvents.PowerModeChanged -= OnPowerModeChanged;
        if (_kbHook != 0)
        {
            UnhookWindowsHookEx(_kbHook);
            _kbHook = 0;
        }
        _audio.Dispose();
    }

    private delegate nint LowLevelKeyboardProc(int nCode, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential)]
    private struct POINT { public int X, Y; }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct PHYSICAL_MONITOR
    {
        public nint hPhysicalMonitor;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string szPhysicalMonitorDescription;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct SYSTEM_POWER_STATUS
    {
        public byte ACLineStatus;
        public byte BatteryFlag;
        public byte BatteryLifePercent;
        public byte SystemStatusFlag;
        public uint BatteryLifeTime;
        public uint BatteryFullLifeTime;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode)] private static extern nint GetModuleHandle(string? name);
    [DllImport("kernel32.dll")] private static extern nint LocalFree(nint hMem);
    [DllImport("kernel32.dll")] private static extern bool GetSystemPowerStatus(out SYSTEM_POWER_STATUS status);
    [DllImport("user32.dll")] private static extern nint SetWindowsHookEx(int idHook, LowLevelKeyboardProc lpfn, nint hMod, uint dwThreadId);
    [DllImport("user32.dll")] private static extern bool UnhookWindowsHookEx(nint hhk);
    [DllImport("user32.dll")] private static extern nint CallNextHookEx(nint hhk, int nCode, nuint wParam, nint lParam);
    [DllImport("user32.dll")] private static extern short GetKeyState(int nVirtKey);
    [DllImport("user32.dll")] private static extern short GetAsyncKeyState(int vKey);
    [DllImport("user32.dll")] private static extern nint MonitorFromPoint(POINT pt, uint flags);
    [DllImport("dxva2.dll")] private static extern bool GetNumberOfPhysicalMonitorsFromHMONITOR(nint hMonitor, out uint pdwNumberOfPhysicalMonitors);
    [DllImport("dxva2.dll")] private static extern bool GetPhysicalMonitorsFromHMONITOR(nint hMonitor, uint dwPhysicalMonitorArraySize, [Out] PHYSICAL_MONITOR[] pPhysicalMonitorArray);
    [DllImport("dxva2.dll")] private static extern bool GetMonitorBrightness(nint hMonitor, out uint min, out uint cur, out uint max);
    [DllImport("dxva2.dll")] private static extern bool SetMonitorBrightness(nint hMonitor, uint newBrightness);
    [DllImport("dxva2.dll")] private static extern bool DestroyPhysicalMonitors(uint dwPhysicalMonitorArraySize, [In] PHYSICAL_MONITOR[] pPhysicalMonitorArray);
    [DllImport("powrprof.dll")] private static extern uint PowerGetActiveScheme(nint userRootPowerKey, out nint activePolicyGuid);
    [DllImport("powrprof.dll")] private static extern uint PowerSetActiveScheme(nint userRootPowerKey, ref Guid schemeGuid);
}