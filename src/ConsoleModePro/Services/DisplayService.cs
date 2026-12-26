using System.Runtime.InteropServices;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public readonly record struct DisplayPosition(string DeviceName, int X, int Y);

public static class DisplayPositionPlanner
{
    public static IReadOnlyList<DisplayPosition>? ComputePrimaryShift(
        IReadOnlyList<DisplayPosition> displays,
        string targetDeviceName)
    {
        if (displays.Count == 0 || string.IsNullOrWhiteSpace(targetDeviceName))
        {
            return null;
        }

        int targetIdx = -1;
        for (int i = 0; i < displays.Count; i++)
        {
            if (string.Equals(displays[i].DeviceName, targetDeviceName, StringComparison.OrdinalIgnoreCase))
            {
                targetIdx = i;
                break;
            }
        }

        if (targetIdx < 0)
        {
            return null;
        }

        DisplayPosition target = displays[targetIdx];
        if (target.X == 0 && target.Y == 0)
        {
            return null;
        }

        int dx = -target.X;
        int dy = -target.Y;
        var shifted = new List<DisplayPosition>(displays.Count);
        for (int i = 0; i < displays.Count; i++)
        {
            DisplayPosition d = displays[i];
            shifted.Add(new DisplayPosition(d.DeviceName, d.X + dx, d.Y + dy));
        }

        return shifted;
    }
}

public sealed class DisplayService : IDisplayService
{
    private const int ENUM_CURRENT_SETTINGS = -1;
    private const uint DM_POSITION = 0x00000020;
    private const uint DM_BITSPERPEL = 0x00040000;
    private const uint DM_PELSWIDTH = 0x00080000;
    private const uint DM_PELSHEIGHT = 0x00100000;
    private const uint DM_DISPLAYFREQUENCY = 0x00400000;
    private const uint DM_INTERLACED = 0x00000002;
    private const uint CDS_UPDATEREGISTRY = 0x00000001;
    private const uint CDS_TEST = 0x00000002;
    private const uint CDS_SET_PRIMARY = 0x00000010;
    private const uint CDS_NORESET = 0x10000000;
    private const int DISP_CHANGE_SUCCESSFUL = 0;
    private const uint DISPLAY_DEVICE_ACTIVE = 0x00000001;
    private const uint DISPLAY_DEVICE_PRIMARY_DEVICE = 0x00000004;
    private const uint QDC_ONLY_ACTIVE_PATHS = 0x00000002;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_SOURCE_NAME = 1;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME = 2;
    private const uint DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO = 9;
    private const uint DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE = 10;
    private const uint AdvancedColorSupportedBit = 0x1u;
    private const uint AdvancedColorEnabledBit = 0x2u;
    private const int ERROR_SUCCESS = 0;
    private const int ERROR_INSUFFICIENT_BUFFER = 122;

    private readonly IAppLogger _logger;

    public DisplayService(IAppLogger? logger = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
    }

    public DisplayCapabilities GetPrimaryDisplayCapabilities() =>
        GetDisplayCapabilities(deviceName: null);

    public DisplayCapabilities GetDisplayCapabilities(string? deviceName)
    {
        string resolvedName = string.IsNullOrWhiteSpace(deviceName)
            ? GetPrimaryDisplayDeviceName()
            : deviceName.Trim();
        string? targetDevice = string.IsNullOrWhiteSpace(resolvedName) ? null : resolvedName;

        DEVMODEW currentMode = CreateDevMode();
        if (!EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref currentMode))
        {
            _logger.Warn("Display", $"EnumDisplaySettingsW(ENUM_CURRENT_SETTINGS) failed for '{resolvedName}' (win32={Marshal.GetLastWin32Error()}).");
            return new DisplayCapabilities
            {
                DeviceName = resolvedName,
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

        double? exactHz = TryGetExactRefreshRateHz(resolvedName);
        var exactMap = new Dictionary<int, double>();
        if (exactHz is > 0 && currentHz > 0)
        {
            exactMap[currentHz] = exactHz.Value;
        }

        return new DisplayCapabilities
        {
            DeviceName = resolvedName,
            Width = width,
            Height = height,
            BitsPerPel = bpp,
            CurrentRefreshRateHz = currentHz,
            ExactRefreshRateHz = exactHz,
            SupportedRefreshRatesHz = supportedRates.ToList(),
            ExactRefreshRatesByNominalHz = exactMap
        };
    }

    public IReadOnlyList<DisplayInfo> GetAvailableDisplays()
    {
        var results = new List<DisplayInfo>();
        uint deviceIndex = 0;
        var displayDevice = new DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>() };
        Dictionary<string, DISPLAYCONFIG_PATH_INFO> pathsByGdi = QueryActiveDisplayPathsByGdiName();

        while (EnumDisplayDevicesW(null, deviceIndex, ref displayDevice, 0))
        {
            if ((displayDevice.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 &&
                !string.IsNullOrWhiteSpace(displayDevice.DeviceName))
            {
                string devName = displayDevice.DeviceName;
                bool isPrimary = (displayDevice.StateFlags & DISPLAY_DEVICE_PRIMARY_DEVICE) != 0;
                DEVMODEW mode = CreateDevMode();
                int width = 0;
                int height = 0;
                int hz = 0;
                if (EnumDisplaySettingsW(devName, ENUM_CURRENT_SETTINGS, ref mode))
                {
                    width = (int)mode.dmPelsWidth;
                    height = (int)mode.dmPelsHeight;
                    hz = (int)mode.dmDisplayFrequency;
                }

                string friendly = string.IsNullOrWhiteSpace(displayDevice.DeviceString)
                    ? devName
                    : displayDevice.DeviceString;
                bool hdrSupported = false;
                bool hdrEnabled = false;
                if (pathsByGdi.TryGetValue(devName, out DISPLAYCONFIG_PATH_INFO path))
                {
                    string? monitorName = TryGetTargetFriendlyName(path);
                    if (!string.IsNullOrWhiteSpace(monitorName))
                    {
                        friendly = monitorName;
                    }

                    (hdrSupported, hdrEnabled) = QueryAdvancedColorState(path);
                }

                results.Add(new DisplayInfo(devName, friendly, isPrimary, width, height, hz, hdrSupported, hdrEnabled));
            }

            deviceIndex++;
            displayDevice = new DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>() };
        }

        return results;
    }

    public bool SetRefreshRate(int refreshRateHz) =>
        SetRefreshRate(deviceName: null, refreshRateHz);

    public bool SetRefreshRate(string? deviceName, int refreshRateHz)
    {
        if (refreshRateHz <= 0)
        {
            _logger.Warn("Display", $"Rejected invalid refresh rate request: {refreshRateHz}Hz.");
            return false;
        }

        string resolvedName = string.IsNullOrWhiteSpace(deviceName)
            ? GetPrimaryDisplayDeviceName()
            : deviceName.Trim();
        string? targetDevice = string.IsNullOrWhiteSpace(resolvedName) ? null : resolvedName;

        DEVMODEW mode = CreateDevMode();
        if (!EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref mode))
        {
            _logger.Error("Display", $"EnumDisplaySettingsW failed before switching '{resolvedName}' to {refreshRateHz}Hz (win32={Marshal.GetLastWin32Error()}).");
            return false;
        }

        int previousHz = (int)mode.dmDisplayFrequency;
        if (previousHz == refreshRateHz)
        {
            _logger.Info("Display", $"Display '{resolvedName}' already at {refreshRateHz}Hz; no mode change needed.");
            return true;
        }

        mode.dmDriverExtra = 0;
        mode.dmFields = DM_DISPLAYFREQUENCY | DM_PELSWIDTH | DM_PELSHEIGHT | DM_BITSPERPEL;
        mode.dmDisplayFrequency = (uint)refreshRateHz;
        mode.dmDisplayFlags &= ~DM_INTERLACED;

        int testResult = ChangeDisplaySettingsExW(targetDevice, ref mode, IntPtr.Zero, CDS_TEST, IntPtr.Zero);
        if (testResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Warn("Display", $"CDS_TEST failed for '{resolvedName}' {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(testResult)}.");
            return false;
        }

        int applyResult = ChangeDisplaySettingsExW(targetDevice, ref mode, IntPtr.Zero, 0, IntPtr.Zero);
        if (applyResult != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Error("Display", $"ChangeDisplaySettingsExW apply failed for '{resolvedName}' {refreshRateHz}Hz (from {previousHz}Hz): {DescribeDispChangeResult(applyResult)}.");
            return false;
        }

        DEVMODEW verifiedMode = CreateDevMode();
        if (EnumDisplaySettingsW(targetDevice, ENUM_CURRENT_SETTINGS, ref verifiedMode))
        {
            int verifiedHz = (int)verifiedMode.dmDisplayFrequency;
            if (!IsMatchingOrNtscAliasHz(refreshRateHz, verifiedHz))
            {
                _logger.Warn("Display", $"Requested {refreshRateHz}Hz on '{resolvedName}', Win32 returned SUCCESS, but live display reports {verifiedHz}Hz.");
                if (previousHz > 0 && !IsMatchingOrNtscAliasHz(previousHz, verifiedHz))
                {
                    mode.dmDisplayFrequency = (uint)previousHz;
                    int revertResult = ChangeDisplaySettingsExW(targetDevice, ref mode, IntPtr.Zero, 0, IntPtr.Zero);
                    if (revertResult != DISP_CHANGE_SUCCESSFUL)
                    {
                        _logger.Error("Display", $"Failed reverting '{resolvedName}' from mismatched {verifiedHz}Hz back to {previousHz}Hz: {DescribeDispChangeResult(revertResult)}.");
                    }
                    else
                    {
                        _logger.Info("Display", $"Reverted '{resolvedName}' back to {previousHz}Hz after readback mismatch ({verifiedHz}Hz).");
                    }
                }
                return false;
            }
            else
            {
                _logger.Info("Display", $"Switched '{resolvedName}' refresh rate from {previousHz}Hz to {verifiedHz}Hz (requested {refreshRateHz}Hz).");
            }
        }
        else
        {
            _logger.Info("Display", $"Switched '{resolvedName}' refresh rate from {previousHz}Hz to {refreshRateHz}Hz.");
        }

        return true;
    }

    public bool SetPrimaryDisplay(string deviceName)
    {
        if (string.IsNullOrWhiteSpace(deviceName))
        {
            return false;
        }

        var positions = new List<DisplayPosition>();
        uint deviceIndex = 0;
        var dd = new DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>() };
        while (EnumDisplayDevicesW(null, deviceIndex, ref dd, 0))
        {
            if ((dd.StateFlags & DISPLAY_DEVICE_ACTIVE) != 0 && !string.IsNullOrWhiteSpace(dd.DeviceName))
            {
                DEVMODEW dm = CreateDevMode();
                if (EnumDisplaySettingsW(dd.DeviceName, ENUM_CURRENT_SETTINGS, ref dm))
                {
                    positions.Add(new DisplayPosition(dd.DeviceName, dm.dmPositionX, dm.dmPositionY));
                }
            }

            deviceIndex++;
            dd = new DISPLAY_DEVICEW { cb = (uint)Marshal.SizeOf<DISPLAY_DEVICEW>() };
        }

        IReadOnlyList<DisplayPosition>? shifted = DisplayPositionPlanner.ComputePrimaryShift(positions, deviceName.Trim());
        if (shifted is null)
        {
            bool exists = positions.Any(p => string.Equals(p.DeviceName, deviceName.Trim(), StringComparison.OrdinalIgnoreCase));
            return exists;
        }

        for (int i = 0; i < shifted.Count; i++)
        {
            DisplayPosition p = shifted[i];
            DEVMODEW dm = CreateDevMode();
            if (!EnumDisplaySettingsW(p.DeviceName, ENUM_CURRENT_SETTINGS, ref dm))
            {
                _logger.Warn("Display", $"Failed reading current settings for '{p.DeviceName}' during primary display switch.");
                RollbackStagedPrimaryPositions(positions, i);
                return false;
            }

            dm.dmDriverExtra = 0;
            dm.dmPositionX = p.X;
            dm.dmPositionY = p.Y;
            dm.dmFields = DM_POSITION;

            uint flags = CDS_UPDATEREGISTRY | CDS_NORESET;
            if (string.Equals(p.DeviceName, deviceName.Trim(), StringComparison.OrdinalIgnoreCase))
            {
                flags |= CDS_SET_PRIMARY;
            }

            int stageRes = ChangeDisplaySettingsExW(p.DeviceName, ref dm, IntPtr.Zero, flags, IntPtr.Zero);
            if (stageRes != DISP_CHANGE_SUCCESSFUL)
            {
                _logger.Warn("Display", $"Staging primary switch failed on '{p.DeviceName}': {DescribeDispChangeResult(stageRes)}.");
                RollbackStagedPrimaryPositions(positions, i);
                return false;
            }
        }

        int commitRes = ChangeDisplaySettingsExW(null, IntPtr.Zero, IntPtr.Zero, 0, IntPtr.Zero);
        if (commitRes != DISP_CHANGE_SUCCESSFUL)
        {
            _logger.Error("Display", $"Committing primary display switch to '{deviceName}' failed: {DescribeDispChangeResult(commitRes)}.");
            RollbackStagedPrimaryPositions(positions, positions.Count);
            return false;
        }

        _logger.Info("Display", $"Switched primary display to '{deviceName}'.");
        return true;
    }

    private void RollbackStagedPrimaryPositions(IReadOnlyList<DisplayPosition> originals, int stagedCount)
    {
        for (int i = 0; i < stagedCount; i++)
        {
            DisplayPosition orig = originals[i];
            DEVMODEW dm = CreateDevMode();
            if (!EnumDisplaySettingsW(orig.DeviceName, ENUM_CURRENT_SETTINGS, ref dm))
            {
                continue;
            }

            dm.dmDriverExtra = 0;
            dm.dmPositionX = orig.X;
            dm.dmPositionY = orig.Y;
            dm.dmFields = DM_POSITION;

            uint flags = CDS_UPDATEREGISTRY | CDS_NORESET;
            if (orig.X == 0 && orig.Y == 0)
            {
                flags |= CDS_SET_PRIMARY;
            }

            ChangeDisplaySettingsExW(orig.DeviceName, ref dm, IntPtr.Zero, flags, IntPtr.Zero);
        }
    }

    public bool? GetHdrEnabled(string? deviceName)
    {
        string resolvedName = string.IsNullOrWhiteSpace(deviceName)
            ? GetPrimaryDisplayDeviceName()
            : deviceName.Trim();
        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            return null;
        }

        try
        {
            Dictionary<string, DISPLAYCONFIG_PATH_INFO> pathsByGdi = QueryActiveDisplayPathsByGdiName();
            if (!pathsByGdi.TryGetValue(resolvedName, out DISPLAYCONFIG_PATH_INFO path))
            {
                return null;
            }

            (bool supported, bool enabled) = QueryAdvancedColorState(path);
            return supported ? enabled : null;
        }
        catch (Exception ex)
        {
            _logger.Warn("Display", $"Failed to query HDR state for '{resolvedName}': {ex.Message}");
            return null;
        }
    }

    public bool SetHdrEnabled(string? deviceName, bool enabled)
    {
        string resolvedName = string.IsNullOrWhiteSpace(deviceName)
            ? GetPrimaryDisplayDeviceName()
            : deviceName.Trim();
        if (string.IsNullOrWhiteSpace(resolvedName))
        {
            return false;
        }

        try
        {
            Dictionary<string, DISPLAYCONFIG_PATH_INFO> pathsByGdi = QueryActiveDisplayPathsByGdiName();
            if (!pathsByGdi.TryGetValue(resolvedName, out DISPLAYCONFIG_PATH_INFO path))
            {
                return false;
            }

            (bool supported, bool currentEnabled) = QueryAdvancedColorState(path);
            if (!supported)
            {
                return false;
            }

            if (currentEnabled == enabled)
            {
                return true;
            }

            var setState = new DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE
            {
                header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
                {
                    type = DISPLAYCONFIG_DEVICE_INFO_SET_ADVANCED_COLOR_STATE,
                    size = (uint)Marshal.SizeOf<DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE>(),
                    adapterId = path.targetInfo.adapterId,
                    id = path.targetInfo.id
                },
                value = enabled ? 1u : 0u
            };

            int rc = DisplayConfigSetDeviceInfo(ref setState);
            if (rc != ERROR_SUCCESS)
            {
                _logger.Warn("Display", $"DisplayConfigSetDeviceInfo HDR toggle ({enabled}) failed for '{resolvedName}' (rc={rc}).");
                return false;
            }

            // HDMI 2.1 displays can take a few hundred ms to reflect the new Advanced Color state.
            bool verifiedEnabled = currentEnabled;
            for (int attempt = 0; attempt < 8; attempt++)
            {
                (_, verifiedEnabled) = QueryAdvancedColorState(path);
                if (verifiedEnabled == enabled)
                {
                    _logger.Info("Display", $"Set HDR={enabled} on '{resolvedName}'.");
                    return true;
                }

                Thread.Sleep(50);
            }

            // DisplayConfigSetDeviceInfo returned ERROR_SUCCESS; treat the toggle as applied so
            // SessionOrchestrator keeps HdrWasChanged=true and restores HDR cleanly on exit.
            _logger.Warn("Display", $"Requested HDR={enabled} on '{resolvedName}' (ERROR_SUCCESS), but readback still reported {verifiedEnabled} after 400ms.");
            return true;
        }
        catch (Exception ex)
        {
            _logger.Warn("Display", $"Failed to set HDR={enabled} for '{resolvedName}': {ex.Message}");
            return false;
        }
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

    private Dictionary<string, DISPLAYCONFIG_PATH_INFO> QueryActiveDisplayPathsByGdiName()
    {
        var map = new Dictionary<string, DISPLAYCONFIG_PATH_INFO>(StringComparer.OrdinalIgnoreCase);
        try
        {
            for (int attempt = 0; attempt < 2; attempt++)
            {
                int sizeResult = GetDisplayConfigBufferSizes(QDC_ONLY_ACTIVE_PATHS, out uint pathCount, out uint modeCount);
                if (sizeResult != ERROR_SUCCESS || pathCount == 0)
                {
                    return map;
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
                    return map;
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

                    if (DisplayConfigGetDeviceInfo(ref sourceName) == ERROR_SUCCESS &&
                        !string.IsNullOrWhiteSpace(sourceName.viewGdiDeviceName) &&
                        !map.ContainsKey(sourceName.viewGdiDeviceName))
                    {
                        map[sourceName.viewGdiDeviceName] = path;
                    }
                }

                return map;
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Display", $"QueryDisplayConfig active path lookup failed: {ex.Message}");
        }

        return map;
    }

    private static string? TryGetTargetFriendlyName(DISPLAYCONFIG_PATH_INFO path)
    {
        var targetName = new DISPLAYCONFIG_TARGET_DEVICE_NAME
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_TARGET_NAME,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_TARGET_DEVICE_NAME>(),
                adapterId = path.targetInfo.adapterId,
                id = path.targetInfo.id
            }
        };

        return DisplayConfigGetDeviceInfo(ref targetName) == ERROR_SUCCESS &&
               !string.IsNullOrWhiteSpace(targetName.monitorFriendlyDeviceName)
            ? targetName.monitorFriendlyDeviceName
            : null;
    }

    private static (bool Supported, bool Enabled) QueryAdvancedColorState(DISPLAYCONFIG_PATH_INFO path)
    {
        var colorInfo = new DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
        {
            header = new DISPLAYCONFIG_DEVICE_INFO_HEADER
            {
                type = DISPLAYCONFIG_DEVICE_INFO_GET_ADVANCED_COLOR_INFO,
                size = (uint)Marshal.SizeOf<DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO>(),
                adapterId = path.targetInfo.adapterId,
                id = path.targetInfo.id
            }
        };

        if (DisplayConfigGetDeviceInfo(ref colorInfo) != ERROR_SUCCESS)
        {
            return (false, false);
        }

        bool supported = (colorInfo.value & AdvancedColorSupportedBit) != 0u;
        bool enabled = (colorInfo.value & AdvancedColorEnabledBit) != 0u;
        return (supported, enabled);
    }

    private double? TryGetExactRefreshRateHz(string deviceName)
    {
        try
        {
            Dictionary<string, DISPLAYCONFIG_PATH_INFO> pathsByGdi = QueryActiveDisplayPathsByGdiName();
            if (pathsByGdi.TryGetValue(deviceName, out DISPLAYCONFIG_PATH_INFO path))
            {
                uint num = path.targetInfo.refreshRate.Numerator;
                uint den = path.targetInfo.refreshRate.Denominator;
                if (num > 0 && den > 0)
                {
                    return num / (double)den;
                }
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
    private static extern int ChangeDisplaySettingsExW(
        string? lpszDeviceName,
        IntPtr lpDevMode,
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

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DISPLAYCONFIG_TARGET_DEVICE_NAME requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigGetDeviceInfo(
        ref DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO requestPacket);

    [DllImport("user32.dll")]
    private static extern int DisplayConfigSetDeviceInfo(
        ref DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE setPacket);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DISPLAYCONFIG_TARGET_DEVICE_NAME
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint flags;
        public uint outputTechnology;
        public ushort edidManufactureId;
        public ushort edidProductCodeId;
        public uint connectorInstance;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 64)]
        public string monitorFriendlyDeviceName;

        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 128)]
        public string monitorDevicePath;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_GET_ADVANCED_COLOR_INFO
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
        public uint colorEncoding;
        public uint bitsPerColorChannel;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct DISPLAYCONFIG_SET_ADVANCED_COLOR_STATE
    {
        public DISPLAYCONFIG_DEVICE_INFO_HEADER header;
        public uint value;
    }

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
