using System.Runtime.InteropServices;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class DisplayService : IDisplayService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DM_BITSPERPEL = 0x00040000;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint DM_INTERLACED = 0x00000002;
    private const uint CDS_TEST = 0x00000002;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const int ERROR_SUCCESS = 0;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    private readonly IAppLogger _logger;

    public DisplayService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public DisplayCapabilities GetPrimaryDisplayCapabilities()
    {
        string deviceName = GetPrimaryDisplayDeviceName();
        string? targetDevice = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName;

        DEVMODEW currentMode = CreateDevMode();
        if (!EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref currentMode))
        {
            _logger.Warn("Display", $"EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS) failed for '{deviceName}' (win32={Marshal.GetLastWin32Error()}).");
            return new DisplayCapabilities
            {
                DeviceName = deviceName,
                SupportedRefreshRatesHz = []
            };
        }

        int width = (int)currentMode.dmPelsWidth;
        int height = (int)currentMode.dmPelsHeight;
        int bpp = (int)currentMode.dmBitsPerPel;
        int currentHz = (int)currentMode.dmDisplayFrequency;

        var supportedRates = new SortedSet<int>();
        if (currentHz > 0)
        {
            supportedRates.Add(currentHz);
        }

        int modeIndex = 0;
        DEVMODEW enumeratedMode = CreateDevMode();
        while (EnumDisplaySettingsW(targetDevice, modeIndex, ref enumeratedMode))
        {
            if (enumeratedMode.dmPelsWidth == currentMode.dmPelsWidth &&
                enumeratedMode.dmPelsHeight == currentMode.dmPelsHeight &&
                enumeratedMode.dmBitsPerPel == currentMode.dmBitsPerPel &&
                (enumeratedMode.dmDisplayFlags & DM_INTERLACED) == 0 &&
                enumeratedMode.dmDisplayFrequency > 0)
            {
                supportedRates.Add((int)enumeratedMode.dmDisplayFrequency);
            }

            modeIndex++;
            enumeratedMode = CreateDevMode();
        }

        double? exactHz = TryGetExactRefreshRateHz(deviceName);
        var exactMap = new Dictionary<int, double>();
        if (exactHz is > 0 && currentHz > 0)
        {
            exactMap[currentHz] = exactHz.Value;
        }

        return new DisplayCapabilities
        {
            DeviceName = deviceName,
            Width = width,
            Height = height,
            BitsPerPel = bpp,
            CurrentRefreshRateHz = currentHz,
            ExactRefreshRateHz = exactHz,
            SupportedRefreshRatesHz = supportedRates.ToList(),
            ExactRefreshRatesByNominalHz = exactMap
        };
    }

    public bool SetRefreshRate(int refreshRateHz)
    {
        if (refreshRateHz <= 0)
        {
            _logger.Warn("Display", $"Rejected invalid refresh rate request: {refreshRateHz}Hz.");
            return false;
        }

        string deviceName = GetPrimaryDisplayDeviceName();
        string? targetDevice = string.IsNullOrWhiteSpace(deviceName) ? null : deviceName;

        DEVMODEW mode = CreateDevMode();
        if (!EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref mode))
        {
            _logger.Error("Display", $"EnumDisplaySettingsW failed before switching to {refreshRateHz}Hz (win32={Marshal.GetLastWin32Error()}).");
            return false;
        }

        int previousHz = (int)mode.dmDisplayFrequency;
        if (previousHz == refreshRateHz)
        {
            _logger.Info("Display", $"Display already at {refreshRateHz}Hz; no mode change needed.");
            return true;
        }

        mode.dmDriverExtra = 0;
        mode.dmFields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
        mode.dmDisplayFrequency = (uint)refreshRateHz;
        mode.dmDisplayFlags &= ~DM_INTERLACED;

        int testResult = ChangeDisplaySettingsExW(targetDevice, ref mode, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (testResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Warn("Display", $"CDS_TEST failed for {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(testResult)}.");
            return false;
        }

        int applyResult = ChangeDisplaySettingsExW(targetDevice, ref mode, IntPtr.Zero, 0, IntPtr.Zero);
        if (applyResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Error("Display", $"ChangeDisplaySettingsExW apply failed for {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(applyResult)}.");
            return false;
        }

        DEVMODEW verifiedMode = CreateDevMode();
        if (EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref verifiedMode))
        {
            int verifiedHz = (int)verifiedMode.dmDisplayFrequency;
            if (!IsMatchingOrNtscAliasHz(refreshRateHz, verifiedHz))
            {
                _logger.Warn("Display", $"Requested {refreshRateHz}Hz, Win32 returned SUCCESS, but live display reports {verifiedHz}Hz.");
                return false;
            }
            else
            {
                _logger.Info("Display", $"Switched display refresh rate from {previousHz}Hz to {verifiedHz}Hz (requested {refreshRateHz}Hz).");
            }
        }
        else
        {
            _logger.Info("Display", $"Switched display refresh rate from {previousHz}Hz to {refreshRateHz}Hz.");
        }

        return true;
    }

    internal static bool IsMatchingOrNtscAliasHz(int requestedHz, int verifiedHz)
    {
        if (requestedHz == verifiedHz)
        {
            return true;
        }

        return (requestedHz, verifiedHz) is
            (60, 59) or (59, 60) or
            (120, 119) or (119, 120) or
            (240, 239) or (239, 240);
    }

    private double? TryGetExactRefreshRateHz(string deviceName)
    {
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int sizeResult = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
                if (sizeResult != ERROR_SUCCESS || pathCount == 0)
                {
                    return null;
                }

                var paths = new DISPLAYCONFIG_PATH_INFO[pathCount];
                var modes = new DISPLAYCONFIG_MODE_INFO[Math.Max(1u, modeCount)];
                uint activeModeCount = modeCount;

                int queryResult = QueryDisplayConfig(
                    QDC_ONLY_ACTIVE_PATHS,
                    ref pathCount,
                    paths,
                    ref activeModeCount,
                    modes,
                    IntPtr.Zero);

                if (queryResult == ERROR_INSUFFICIENT_BUFFER)
                {
                    continue;
                }

                if (queryResult != ERROR_SUCCESS)
                {
                    return null;
                }

                for (int i = 0; i < pathCount; i++)
                {
                    DISPLAYCONFIG_PATH_INFO path = paths[i];
                    var sourceName = new DISPLAYCONFIG_SOURCE_DEVICE_NAME
                    {
                        header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                        {
                            type = DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME,
                            size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SOURCE_DEVICE_NAME>(),
                            adapterId = path.sourceInfo.adapterId,
                            id = path.sourceInfo.id
                        }
                    };

                    if (DisplayConfigGetDeviceInfo(ref sourceName) != ERROR_SUCCESS)
                    {
                        continue;
                    }

                    if (!string.Equals(sourceName.viewGdiDeviceName, deviceName, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    uint num = path.targetInfo.refreshRate.Numerator;
                    uint den = path.targetInfo.refreshRate.Denominator;
                    if (num > 0 && den > 0)
                    {
                        return num / (double)den;
                    }
                }

                return null;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Display", $"QueryDisplayConfig rational refresh lookup failed for '{deviceName}': {ex.Message}");
        }

        return null;
    }

    private static string DescribeDispChangeResult(int code) => code switch
    {
        0 => "DISP_CHANGE_SUCCESSFUL (0)",
        1 => "DISP_CHANGE_RESTART (1)",
        -1 => "DISP_CHANGE_FAILED (-1)",
        -2 => "DISP_CHANGE_BADMODE (-2)",
        -3 => "DISP_CHANGE_NOTUPDATED (-3)",
        -4 => "DISP_CHANGE_BADFLAGS (-4)",
        -5 => "DISP_CHANGE_BADPARAM (-5)",
        -6 => "DISP_CHANGE_BADDUALVIEW (-6)",
        _ => $"DISP_CHANGE_UNKNOWN ({code})"
    };

    private static string GetPrimaryDisplayDeviceName()
    {
        uint deviceIndex = 0;
        var displayDevice = new DISPLAY_DEVICEW
        {
            cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>()
        };

        while (EnumDisplayDevicesW(null, deviceIndex, ref displayDevice, 0))
        {
            if ((displayDevice.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 &&
                (displayDevice.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0)
            {
                return displayDevice.DeviceName;
            }

            deviceIndex++;
            displayDevice = new DISPLAY_DEVICEW
            {
                cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>()
            };
        }

        return string.Empty;
    }

    private static DEVMODEW CreateDevMode() => new()
    {
        dmSize = (ushort)Marshal.SizeOf<DEVMODEW>()
    };

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplaySettingsW(
        string? lpszDeviceName,
        int iModeNum,
        ref DEVMODEW lpDevMode);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName,
        ref DEVMODEW lpDevMode,
        IntPtr hwnd,
        uint dwflags,
        IntPtr lParam);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DISPLAY_DEVICEW lpDisplayDevice,
        uint dwFlags);

    [DllImport("user32.dll")]
    private static extern int GetDisplayConfigBufferSizes(
        uint flags,
        out uint numPathArrayElements,
        out uint numModeInfoArrayElements);

    [DllImport("user32.dll")]
    private static extern int QueryDisplayConfig(
        uint flags,
        ref uint numPathArrayElements,
        [Out] DISPLAYCONFIG_PATH_INFO[] pathArray,
        ref uint numModeInfoArrayElements,
        [Out] DISPLAYCONFIG_MODE_INFO[] modeInfoArray,
        IntPtr currentTopologyId);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DISPLAYCONFIG_SOURCE_DEVICE_NAME requestPacket);

    [StructLayout(LayoutKind.Sequential)]
    private struct LUID
    {
        public uint LowPart;
        public int HighPart;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_RATIONAL
    {
        public uint Numerator;
        public uint Denominator;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_SOURCE_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_TARGET_INFO
    {
        public LUID adapterId;
        public uint id;
        public uint modeInfoIdx;
        public uint outputTechnology;
        public uint rotation;
        public uint scaling;
        public DISPLAYCONFIG_RATIONAL refreshRate;
        public uint scanLineOrdering;

        [MarshalAs(UnmanagedType.Bool)]
        public bool targetAvailable;

        public uint statusFlags;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_PATH_INFO
    {
        public DISPLAYCONFIG_PATH_SOURCE_INFO sourceInfo;
        public DISPLAYCONFIG_PATH_TARGET_INFO targetInfo;
        public uint flags;
    }

    [StructLayout(LayoutKind.Explicit, Size = 64)]
    private struct DISPLAYCONFIG_MODE_INFO
    {
        [FieldOffset(0)]
        public uint infoType;

        [FieldOffset(4)]
        public uint id;

        [FieldOffset(8)]
        public LUID adapterId;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_DEVICE_INFO_HEADER
    {
        public uint type;
        public uint size;
        public LUID adapterId;
        public uint id;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_SOURCE_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string viewGdiDeviceName;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAY_DEVICEW
    {
        public uint cb;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string DeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceString;

        public uint StateFlags;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceID;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string DeviceKey;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DEVMODEW
    {
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmDeviceName;

        public ushort dmSpecVersion;
        public ushort dmDriverVersion;
        public ushort dmSize;
        public ushort dmDriverExtra;
        public uint dmFields;

        public int dmPositionX;
        public int dmPositionY;
        public uint dmDisplayOrientation;
        public uint dmDisplayFixedOutput;

        public short dmColor;
        public short dmDuplex;
        public short dmYResolution;
        public short dmTTOption;
        public short dmCollate;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 32)]
        public string dmFormName;

        public ushort dmLogPixels;
        public uint dmBitsPerPel;
        public uint dmPelsWidth;
        public uint dmPelsHeight;
        public uint dmDisplayFlags;
        public uint dmDisplayFrequency;
        public uint dmICMMethod;
        public uint dmICMIntent;
        public uint dmMediaType;
        public uint dmDitherType;
        public uint dmReserved1;
        public uint dmReserved2;
        public uint dmPanningWidth;
        public uint dmPanningHeight;
    }
}
