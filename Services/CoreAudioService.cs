using System.Runtime.InteropServices;
using System.Windows.Threading;
using MyNotch.Models;

namespace MyNotch.Services;

/// <summary>
/// Wraps Windows Core Audio COM APIs (IMMDeviceEnumerator + IAudioEndpointVolume + IPolicyConfig)
/// for master volume, mute toggle, playback device switching, and instant hardware volume HUD callbacks.
/// </summary>
public sealed class CoreAudioService : IDisposable
{
    private const int eRender = 0;
    private const int eMultimedia = 1;
    private const int DEVICE_STATE_ACTIVE = 0x00000001;
    private const int STGM_READ = 0;
    private const int CLSCTX_ALL = 23;

    private static readonly Guid ClsidMmDeviceEnumerator = new("BCDE0395-E52F-467C-8E3D-C4579291692E");
    private static readonly Guid IidIAudioEndpointVolume = new("5CDF2C82-841E-4546-9722-0CF74078229A");
    private static readonly PropertyKey PkeyDeviceFriendlyName = new(new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);
    private static readonly Guid SelfEventContext = new("7E2A9B11-8B4D-42B6-9C10-5B2F1D0E4C3A");

    private readonly Dispatcher _dispatcher;
    private IMMDeviceEnumerator? _enumerator;
    private IMMDevice? _defaultDevice;
    private IAudioEndpointVolume? _endpointVolume;
    private VolumeCallback? _callback;
    private NotificationClient? _deviceClient;
    private nint _callbackPtr;
    private bool _disposed;

    public float VolumePercent { get; private set; } = 50f;
    public bool IsMuted { get; private set; }
    public string DefaultDeviceName { get; private set; } = "Default Speakers";
    public string DefaultDeviceId { get; private set; } = string.Empty;
    public IReadOnlyList<AudioEndpointInfo> OutputDevices { get; private set; } = Array.Empty<AudioEndpointInfo>();

    public event Action<bool>? AudioChanged; // true = external/hardware change (show HUD), false = silent refresh

    public CoreAudioService(Dispatcher dispatcher)
    {
        _dispatcher = dispatcher;
        Initialize();
    }

    private void Initialize()
    {
        try
        {
            Type? type = Type.GetTypeFromCLSID(ClsidMmDeviceEnumerator);
            if (type is null) return;
            _enumerator = Activator.CreateInstance(type) as IMMDeviceEnumerator;
            if (_enumerator is null) return;

            _deviceClient = new NotificationClient(this);
            _enumerator.RegisterEndpointNotificationCallback(_deviceClient);

            BindDefaultEndpoint();
            RefreshDevices();
        }
        catch (Exception ex)
        {
            AppLog.Write("CoreAudioService init", ex);
        }
    }

    private void BindDefaultEndpoint()
    {
        UnbindEndpoint();
        if (_enumerator is null) return;

        try
        {
            int hr = _enumerator.GetDefaultAudioEndpoint(eRender, eMultimedia, out IMMDevice? dev);
            if (hr != 0 || dev is null) return;

            _defaultDevice = dev;
            DefaultDeviceId = ReadDeviceId(dev);
            DefaultDeviceName = ReadFriendlyName(dev);

            Guid iid = IidIAudioEndpointVolume;
            hr = dev.Activate(ref iid, CLSCTX_ALL, 0, out nint volPtr);
            if (hr == 0 && volPtr != 0)
            {
                try
                {
                    _endpointVolume = (IAudioEndpointVolume)Marshal.GetObjectForIUnknown(volPtr);
                    _callback = new VolumeCallback(this);
                    _callbackPtr = Marshal.GetComInterfaceForObject(_callback, typeof(IAudioEndpointVolumeCallback));
                    _endpointVolume.RegisterControlChangeNotify(_callbackPtr);
                    ReadCurrentVolumeState();
                }
                finally
                {
                    Marshal.Release(volPtr);
                }
            }
        }
        catch (Exception ex)
        {
            AppLog.Write("CoreAudioService bind endpoint", ex);
        }
    }

    private void UnbindEndpoint()
    {
        if (_endpointVolume is not null && _callbackPtr != 0)
        {
            try { _endpointVolume.UnregisterControlChangeNotify(_callbackPtr); } catch { }
            Marshal.Release(_callbackPtr);
            _callbackPtr = 0;
        }
        _callback = null;

        if (_endpointVolume is not null)
        {
            try { Marshal.FinalReleaseComObject(_endpointVolume); } catch { }
            _endpointVolume = null;
        }

        if (_defaultDevice is not null)
        {
            try { Marshal.FinalReleaseComObject(_defaultDevice); } catch { }
            _defaultDevice = null;
        }
    }

    private void ReadCurrentVolumeState()
    {
        if (_endpointVolume is null) return;
        if (_endpointVolume.GetMasterVolumeLevelScalar(out float scalar) == 0)
        {
            VolumePercent = Math.Clamp(scalar * 100f, 0f, 100f);
        }
        if (_endpointVolume.GetMute(out bool muted) == 0)
        {
            IsMuted = muted;
        }
    }

    public void RefreshDevices()
    {
        if (_disposed || _enumerator is null) return;
        try
        {
            var list = new List<AudioEndpointInfo>();
            if (_enumerator.EnumAudioEndpoints(eRender, DEVICE_STATE_ACTIVE, out IMMDeviceCollection? coll) == 0 && coll is not null)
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
                                    string id = ReadDeviceId(dev);
                                    string name = ReadFriendlyName(dev);
                                    if (!string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(name))
                                    {
                                        list.Add(new AudioEndpointInfo(id, name, string.Equals(id, DefaultDeviceId, StringComparison.OrdinalIgnoreCase)));
                                    }
                                }
                                finally
                                {
                                    try { Marshal.FinalReleaseComObject(dev); } catch { }
                                }
                            }
                        }
                    }
                }
                finally
                {
                    try { Marshal.FinalReleaseComObject(coll); } catch { }
                }
            }
            OutputDevices = list;
        }
        catch (Exception ex)
        {
            AppLog.Write("CoreAudioService refresh devices", ex);
        }
    }

    public void SetVolumePercent(float percent)
    {
        if (_disposed || _endpointVolume is null) return;
        float clamped = Math.Clamp(percent, 0f, 100f);
        Guid ctx = SelfEventContext;
        if (_endpointVolume.SetMasterVolumeLevelScalar(clamped / 100f, ref ctx) == 0)
        {
            VolumePercent = clamped;
            if (clamped > 0.5f && IsMuted)
            {
                _endpointVolume.SetMute(false, ref ctx);
                IsMuted = false;
            }
            AudioChanged?.Invoke(false);
        }
    }

    public void ToggleMute()
    {
        if (_disposed || _endpointVolume is null) return;
        bool nextMute = !IsMuted;
        Guid ctx = SelfEventContext;
        if (_endpointVolume.SetMute(nextMute, ref ctx) == 0)
        {
            IsMuted = nextMute;
            AudioChanged?.Invoke(false);
        }
    }

    public void CycleOutputDevice()
    {
        if (_disposed) return;
        RefreshDevices();
        if (OutputDevices.Count <= 1) return;

        int curIdx = -1;
        for (int i = 0; i < OutputDevices.Count; i++)
        {
            if (OutputDevices[i].IsDefault)
            {
                curIdx = i;
                break;
            }
        }

        AudioEndpointInfo next = OutputDevices[(curIdx + 1) % OutputDevices.Count];
        try
        {
            var policy = (IPolicyConfig)new CPolicyConfigClient();
            try
            {
                policy.SetDefaultEndpoint(next.Id, ERole.eConsole);
                policy.SetDefaultEndpoint(next.Id, ERole.eMultimedia);
                policy.SetDefaultEndpoint(next.Id, ERole.eCommunications);
            }
            finally
            {
                try { Marshal.FinalReleaseComObject(policy); } catch { }
            }
            BindDefaultEndpoint();
            RefreshDevices();
            AudioChanged?.Invoke(true);
        }
        catch (Exception ex)
        {
            AppLog.Write("Cycle output audio device", ex);
        }
    }

    private void OnHardwareVolumeNotified(float volumeScalar, bool muted, Guid eventContext)
    {
        if (_disposed) return;
        bool isExternal = eventContext != SelfEventContext;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            VolumePercent = Math.Clamp(volumeScalar * 100f, 0f, 100f);
            IsMuted = muted;
            AudioChanged?.Invoke(isExternal);
        });
    }

    private void OnDefaultDeviceChanged()
    {
        if (_disposed) return;
        _dispatcher.BeginInvoke(() =>
        {
            if (_disposed) return;
            BindDefaultEndpoint();
            RefreshDevices();
            AudioChanged?.Invoke(false);
        });
    }

    private static string ReadDeviceId(IMMDevice dev)
    {
        if (dev.GetId(out nint idPtr) == 0 && idPtr != 0)
        {
            try
            {
                return Marshal.PtrToStringUni(idPtr) ?? string.Empty;
            }
            finally
            {
                Marshal.FreeCoTaskMem(idPtr);
            }
        }
        return string.Empty;
    }

    private static string ReadFriendlyName(IMMDevice dev)
    {
        if (dev.OpenPropertyStore(STGM_READ, out IPropertyStore? store) == 0 && store is not null)
        {
            try
            {
                PropertyKey key = PkeyDeviceFriendlyName;
                if (store.GetValue(ref key, out PropVariant pv) == 0)
                {
                    try
                    {
                        if (pv.vt == 31 && pv.ptrVal != 0) // VT_LPWSTR
                        {
                            return Marshal.PtrToStringUni(pv.ptrVal) ?? "Audio Output";
                        }
                    }
                    finally
                    {
                        PropVariantClear(ref pv);
                    }
                }
            }
            finally
            {
                try { Marshal.FinalReleaseComObject(store); } catch { }
            }
        }
        return "Audio Output";
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        UnbindEndpoint();
        if (_enumerator is not null)
        {
            if (_deviceClient is not null)
            {
                try { _enumerator.UnregisterEndpointNotificationCallback(_deviceClient); } catch { }
            }
            try { Marshal.FinalReleaseComObject(_enumerator); } catch { }
            _enumerator = null;
        }
        _deviceClient = null;
    }

    [ComVisible(true)]
    private sealed class VolumeCallback(CoreAudioService owner) : IAudioEndpointVolumeCallback
    {
        public int OnNotify(nint pNotifyData)
        {
            if (pNotifyData != 0)
            {
                var data = Marshal.PtrToStructure<AudioVolumeNotificationData>(pNotifyData);
                owner.OnHardwareVolumeNotified(data.MasterVolume, data.Muted != 0, data.EventContext);
            }
            return 0;
        }
    }

    [ComVisible(true)]
    private sealed class NotificationClient(CoreAudioService owner) : IMMNotificationClient
    {
        public int OnDeviceStateChanged(string pwstrDeviceId, int dwNewState) { owner.OnDefaultDeviceChanged(); return 0; }
        public int OnDeviceAdded(string pwstrDeviceId) { owner.OnDefaultDeviceChanged(); return 0; }
        public int OnDeviceRemoved(string pwstrDeviceId) { owner.OnDefaultDeviceChanged(); return 0; }
        public int OnDefaultDeviceChanged(int flow, int role, string pwstrDefaultDeviceId)
        {
            if (flow == eRender && role == eMultimedia) owner.OnDefaultDeviceChanged();
            return 0;
        }
        public int OnPropertyValueChanged(string pwstrDeviceId, PropertyKey key) => 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct AudioVolumeNotificationData
    {
        public Guid EventContext;
        public int Muted;
        public float MasterVolume;
        public uint Channels;
        public float ChannelVolume0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private readonly struct PropertyKey(Guid fmtid, uint pid)
    {
        public readonly Guid FmtId = fmtid;
        public readonly uint Pid = pid;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PropVariant
    {
        public ushort vt;
        public ushort r1, r2, r3;
        public nint ptrVal;
        public nint extra;
    }

    private enum ERole : uint { eConsole = 0, eMultimedia = 1, eCommunications = 2 }

    [ComImport, Guid("A95664D2-9614-4F35-A746-DE8DB63617E6"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig] int EnumAudioEndpoints(int dataFlow, int dwStateMask, out IMMDeviceCollection? ppDevices);
        [PreserveSig] int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? ppEndpoint);
        [PreserveSig] int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? ppDevice);
        [PreserveSig] int RegisterEndpointNotificationCallback(IMMNotificationClient pClient);
        [PreserveSig] int UnregisterEndpointNotificationCallback(IMMNotificationClient pClient);
    }

    [ComImport, Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig] int GetCount(out uint pcDevices);
        [PreserveSig] int Item(uint nDevice, out IMMDevice? ppDevice);
    }

    [ComImport, Guid("D666063F-1587-4E43-81F1-B948E807363F"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig] int Activate(ref Guid iid, int dwClsCtx, nint pActivationParams, out nint ppInterface);
        [PreserveSig] int OpenPropertyStore(int stgmAccess, out IPropertyStore? ppProperties);
        [PreserveSig] int GetId(out nint ppstrId);
        [PreserveSig] int GetState(out int pdwState);
    }

    [ComImport, Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig] int GetCount(out uint cProps);
        [PreserveSig] int GetAt(uint iProp, out PropertyKey pkey);
        [PreserveSig] int GetValue(ref PropertyKey key, out PropVariant pv);
    }

    [ComImport, Guid("5CDF2C82-841E-4546-9722-0CF74078229A"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolume
    {
        [PreserveSig] int RegisterControlChangeNotify(nint pNotify);
        [PreserveSig] int UnregisterControlChangeNotify(nint pNotify);
        [PreserveSig] int GetChannelCount(out uint pnChannelCount);
        [PreserveSig] int SetMasterVolumeLevel(float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetMasterVolumeLevelScalar(float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetMasterVolumeLevel(out float pfLevelDB);
        [PreserveSig] int GetMasterVolumeLevelScalar(out float pfLevel);
        [PreserveSig] int SetChannelVolumeLevel(uint nChannel, float fLevelDB, ref Guid pguidEventContext);
        [PreserveSig] int SetChannelVolumeLevelScalar(uint nChannel, float fLevel, ref Guid pguidEventContext);
        [PreserveSig] int GetChannelVolumeLevel(uint nChannel, out float pfLevelDB);
        [PreserveSig] int GetChannelVolumeLevelScalar(uint nChannel, out float pfLevel);
        [PreserveSig] int SetMute([MarshalAs(UnmanagedType.Bool)] bool bMute, ref Guid pguidEventContext);
        [PreserveSig] int GetMute([MarshalAs(UnmanagedType.Bool)] out bool pbMute);
    }

    [ComImport, Guid("657804FA-D6AD-4496-8A60-352752AF4F89"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IAudioEndpointVolumeCallback
    {
        [PreserveSig] int OnNotify(nint pNotifyData);
    }

    [ComImport, Guid("7991EEC9-7E89-4D85-8390-6C703CEC60C0"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMNotificationClient
    {
        [PreserveSig] int OnDeviceStateChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, int dwNewState);
        [PreserveSig] int OnDeviceAdded([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDeviceRemoved([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId);
        [PreserveSig] int OnDefaultDeviceChanged(int flow, int role, [MarshalAs(UnmanagedType.LPWStr)] string pwstrDefaultDeviceId);
        [PreserveSig] int OnPropertyValueChanged([MarshalAs(UnmanagedType.LPWStr)] string pwstrDeviceId, PropertyKey key);
    }

    [ComImport, Guid("f8679f50-850a-41cf-9c72-430f290290c8"), InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string d, out nint f);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d, [MarshalAs(UnmanagedType.Bool)] bool b, out nint f);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string d, nint a, nint b);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string d, [MarshalAs(UnmanagedType.Bool)] bool b, out nint x, out nint y);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string d, nint x);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string d, nint m);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string d, nint m);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string d, nint k, nint p);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string d, nint k, nint p);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string wszDeviceId, ERole eRole);
    }

    [ComImport, Guid("870af99c-171d-4f9e-af0d-e63df40c2bc9")]
    private class CPolicyConfigClient { }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);
}
