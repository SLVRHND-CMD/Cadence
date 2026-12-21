using System.Runtime.InteropServices;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class WindowsAudioEndpointService : IAudioEndpointService
{
    private const int EDataFlowRender = 0; // eRender
    private const int ERoleConsole = 0;
    private const int ERoleMultimedia = 1;
    private const int ERoleCommunications = 2;
    private const uint DeviceStateActive = 0x00000001;
    private const int StgmRead = 0;

    private static readonly PropertyKey PkeyDeviceFriendlyName = new(
        new Guid("A45C254E-DF1C-4EFD-8020-67D146A850E0"), 14);

    private readonly IAppLogger _logger;

    public WindowsAudioEndpointService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public IReadOnlyList<AudioEndpointInfo> GetOutputDevices()
    {
        var results = new List<AudioEndpointInfo>();
        IMMDeviceEnumerator? enumerator = null;
        IMMDeviceCollection? collection = null;
        try
        {
            enumerator = CreateDeviceEnumerator();
            if (enumerator is null)
            {
                return results;
            }

            string? defaultId = GetDefaultOutputDeviceIdInternal(enumerator);
            if (enumerator.EnumAudioEndpoints(EDataFlowRender, DeviceStateActive, out collection) != 0 ||
                collection is null)
            {
                return results;
            }

            if (collection.GetCount(out uint count) != 0)
            {
                return results;
            }

            for (uint i = 0; i < count; i++)
            {
                IMMDevice? device = null;
                IPropertyStore? store = null;
                try
                {
                    if (collection.Item(i, out device) != 0 || device is null)
                    {
                        continue;
                    }

                    if (device.GetId(out string? id) != 0 || string.IsNullOrWhiteSpace(id))
                    {
                        continue;
                    }

                    string friendly = id;
                    if (device.OpenPropertyStore(StgmRead, out store) == 0 && store is not null)
                    {
                        PropertyKey key = PkeyDeviceFriendlyName;
                        if (store.GetValue(ref key, out PropVariant prop) == 0)
                        {
                            try
                            {
                                string? name = prop.GetStringValue();
                                if (!string.IsNullOrWhiteSpace(name))
                                {
                                    friendly = name;
                                }
                            }
                            finally
                            {
                                _ = PropVariantClear(ref prop);
                            }
                        }
                    }

                    bool isDefault = defaultId is not null &&
                                     string.Equals(id, defaultId, StringComparison.OrdinalIgnoreCase);
                    results.Add(new AudioEndpointInfo(id, friendly, isDefault));
                }
                finally
                {
                    ReleaseCom(store);
                    ReleaseCom(device);
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Audio", $"Failed to enumerate audio output devices: {ex.Message}");
        }
        finally
        {
            ReleaseCom(collection);
            ReleaseCom(enumerator);
        }

        return results;
    }

    public string? GetDefaultOutputDeviceId()
    {
        IMMDeviceEnumerator? enumerator = null;
        try
        {
            enumerator = CreateDeviceEnumerator();
            return enumerator is null ? null : GetDefaultOutputDeviceIdInternal(enumerator);
        }
        catch (Exception ex)
        {
            _logger.Warn("Audio", $"Failed to query default audio output device: {ex.Message}");
            return null;
        }
        finally
        {
            ReleaseCom(enumerator);
        }
    }

    public bool SetDefaultOutputDevice(string deviceId)
    {
        if (string.IsNullOrWhiteSpace(deviceId))
        {
            return false;
        }

        IPolicyConfig? policy = null;
        try
        {
            var clsid = new Guid("870AF99C-171D-4F9E-AF0D-E63DF40C2BC9");
            Type? policyType = Type.GetTypeFromCLSID(clsid, throwOnError: false);
            if (policyType is null)
            {
                _logger.Warn("Audio", "IPolicyConfig COM class unavailable on this system.");
                return false;
            }

            policy = Activator.CreateInstance(policyType) as IPolicyConfig;
            if (policy is null)
            {
                _logger.Warn("Audio", "Failed to instantiate IPolicyConfig COM interface.");
                return false;
            }

            int hrConsole = policy.SetDefaultEndpoint(deviceId, ERoleConsole);
            int hrMedia = policy.SetDefaultEndpoint(deviceId, ERoleMultimedia);
            int hrComm = policy.SetDefaultEndpoint(deviceId, ERoleCommunications);
            if (hrConsole != 0 && hrMedia != 0 && hrComm != 0)
            {
                _logger.Warn("Audio", $"IPolicyConfig.SetDefaultEndpoint failed for '{deviceId}' (hr=0x{hrConsole:X8}).");
                return false;
            }

            _logger.Info("Audio", $"Switched default audio output device to '{deviceId}'.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Audio", $"Failed to switch default audio output device: {ex.Message}");
            return false;
        }
        finally
        {
            ReleaseCom(policy);
        }
    }

    private static string? GetDefaultOutputDeviceIdInternal(IMMDeviceEnumerator enumerator)
    {
        IMMDevice? device = null;
        try
        {
            if (enumerator.GetDefaultAudioEndpoint(EDataFlowRender, ERoleConsole, out device) != 0 ||
                device is null)
            {
                return null;
            }

            return device.GetId(out string? id) == 0 ? id : null;
        }
        finally
        {
            ReleaseCom(device);
        }
    }

    private static IMMDeviceEnumerator? CreateDeviceEnumerator()
    {
        var clsid = new Guid("BCDE0395-E52F-467C-8E3D-C4579291692E");
        Type? type = Type.GetTypeFromCLSID(clsid, throwOnError: false);
        return type is null ? null : Activator.CreateInstance(type) as IMMDeviceEnumerator;
    }

    private static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                Marshal.ReleaseComObject(obj);
            }
            catch
            {
                // Ignore COM release errors during teardown.
            }
        }
    }

    [DllImport("ole32.dll")]
    private static extern int PropVariantClear(ref PropVariant pvar);

    [StructLayout(LayoutKind.Sequential)]
    private struct PropertyKey
    {
        public Guid fmtid;
        public uint pid;

        public PropertyKey(Guid fmtid, uint pid)
        {
            this.fmtid = fmtid;
            this.pid = pid;
        }
    }

    [StructLayout(LayoutKind.Explicit, Size = 24)]
    private struct PropVariant
    {
        [FieldOffset(0)] public ushort vt;
        [FieldOffset(8)] public IntPtr ptrValue;

        public string? GetStringValue()
        {
            const ushort VT_LPWSTR = 31;
            return vt == VT_LPWSTR && ptrValue != IntPtr.Zero
                ? Marshal.PtrToStringUni(ptrValue)
                : null;
        }
    }

    [ComImport]
    [Guid("A95664D2-9614-4F35-A746-DE8DB63617E6")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceEnumerator
    {
        [PreserveSig]
        int EnumAudioEndpoints(int dataFlow, uint stateMask, out IMMDeviceCollection? devices);

        [PreserveSig]
        int GetDefaultAudioEndpoint(int dataFlow, int role, out IMMDevice? endpoint);

        [PreserveSig]
        int GetDevice([MarshalAs(UnmanagedType.LPWStr)] string pwstrId, out IMMDevice? device);

        [PreserveSig]
        int RegisterEndpointNotificationCallback(IntPtr pClient);

        [PreserveSig]
        int UnregisterEndpointNotificationCallback(IntPtr pClient);
    }

    [ComImport]
    [Guid("0BD7A1BE-7A1A-44DB-8397-CC5392387B5E")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDeviceCollection
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int Item(uint index, out IMMDevice? device);
    }

    [ComImport]
    [Guid("D666063F-1587-4E43-81F1-B948E807363F")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMMDevice
    {
        [PreserveSig]
        int Activate(ref Guid iid, uint clsCtx, IntPtr activationParams, [MarshalAs(UnmanagedType.IUnknown)] out object? interfacePtr);

        [PreserveSig]
        int OpenPropertyStore(int access, out IPropertyStore? properties);

        [PreserveSig]
        int GetId([MarshalAs(UnmanagedType.LPWStr)] out string? id);

        [PreserveSig]
        int GetState(out uint state);
    }

    [ComImport]
    [Guid("886D8EEB-8CF2-4446-8D02-CDBA1DBDCF99")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPropertyStore
    {
        [PreserveSig]
        int GetCount(out uint count);

        [PreserveSig]
        int GetAt(uint index, out PropertyKey key);

        [PreserveSig]
        int GetValue(ref PropertyKey key, out PropVariant value);

        [PreserveSig]
        int SetValue(ref PropertyKey key, ref PropVariant value);

        [PreserveSig]
        int Commit();
    }

    // Exact Windows 10/11 IPolicyConfig vtable layout (10 stubs precede SetDefaultEndpoint at slot 13).
    [ComImport]
    [Guid("F8679F50-850A-41CF-9C72-430F290290C8")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IPolicyConfig
    {
        [PreserveSig] int GetMixFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr ppFormat);
        [PreserveSig] int GetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr ppFormat);
        [PreserveSig] int ResetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName);
        [PreserveSig] int SetDeviceFormat([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pEndpointFormat, IntPtr mixFormat);
        [PreserveSig] int GetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bDefault, IntPtr pmftDefaultPeriod, IntPtr pmftMinimumPeriod);
        [PreserveSig] int SetProcessingPeriod([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pmftPeriod);
        [PreserveSig] int GetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr pMode);
        [PreserveSig] int SetShareMode([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, IntPtr mode);
        [PreserveSig] int GetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetPropertyValue([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bFxStore, IntPtr key, IntPtr pv);
        [PreserveSig] int SetDefaultEndpoint([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int role);
        [PreserveSig] int SetEndpointVisibility([MarshalAs(UnmanagedType.LPWStr)] string pszDeviceName, int bVisible);
    }
}
