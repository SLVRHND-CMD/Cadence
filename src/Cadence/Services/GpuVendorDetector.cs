using System.Runtime.InteropServices;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

/// <summary>
/// Detects the primary GPU vendor so GPU-specific panels (e.g. AMD FSR 4 / OptiScaler)
/// are only surfaced automatically on matching hardware.
/// </summary>
public static class GpuVendorDetector
{
    private const uint DisplayDeviceAttachedToDesktop = 0x00000001u;
    private const uint DisplayDevicePrimaryDevice = 0x00000004u;

    public static GpuVrrVendor ClassifyDeviceString(string? deviceString)
    {
        if (string.IsNullOrWhiteSpace(deviceString))
        {
            return GpuVrrVendor.None;
        }

        string text = deviceString.Trim();
        if (text.Contains("AMD", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Radeon", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("ATI Technologies", StringComparison.OrdinalIgnoreCase) ||
            HasToken(text, "ATI"))
        {
            return GpuVrrVendor.Amd;
        }

        if (text.Contains("NVIDIA", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("GeForce", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Quadro", StringComparison.OrdinalIgnoreCase) ||
            HasToken(text, "RTX") ||
            HasToken(text, "GTX"))
        {
            return GpuVrrVendor.Nvidia;
        }

        if (text.Contains("Intel", StringComparison.OrdinalIgnoreCase) ||
            text.Contains("Iris", StringComparison.OrdinalIgnoreCase) ||
            HasToken(text, "Arc") ||
            HasToken(text, "UHD"))
        {
            return GpuVrrVendor.Intel;
        }

        return GpuVrrVendor.None;
    }

    public static GpuVrrVendor DetectPrimaryVendor(
        IVrrProvider vrrProvider,
        Func<bool>? amdFsr4DriverProbe = null)
    {
        if (vrrProvider.Vendor != GpuVrrVendor.None)
        {
            return vrrProvider.Vendor;
        }

        if (OperatingSystem.IsWindows())
        {
            GpuVrrVendor fallbackActive = GpuVrrVendor.None;
            GpuVrrVendor fallbackAny = GpuVrrVendor.None;

            try
            {
                var dev = new DisplayDeviceW { cb = (uint)Marshal.SizeOf<DisplayDeviceW>() };
                for (uint i = 0; EnumDisplayDevicesW(null, i, ref dev, 0u); ++i)
                {
                    GpuVrrVendor classified = ClassifyDeviceString(dev.DeviceString);
                    if (classified != GpuVrrVendor.None)
                    {
                        bool isActive = (dev.StateFlags & DisplayDeviceAttachedToDesktop) != 0u;
                        bool isPrimary = (dev.StateFlags & DisplayDevicePrimaryDevice) != 0u;
                        if (isActive && isPrimary)
                        {
                            return classified;
                        }

                        if (isActive && fallbackActive == GpuVrrVendor.None)
                        {
                            fallbackActive = classified;
                        }
                        else if (fallbackAny == GpuVrrVendor.None)
                        {
                            fallbackAny = classified;
                        }
                    }

                    dev = new DisplayDeviceW { cb = (uint)Marshal.SizeOf<DisplayDeviceW>() };
                }
            }
            catch
            {
                // Ignore display adapter enumeration failures.
            }

            if (fallbackActive != GpuVrrVendor.None)
            {
                return fallbackActive;
            }

            if (fallbackAny != GpuVrrVendor.None)
            {
                return fallbackAny;
            }
        }

        if (amdFsr4DriverProbe?.Invoke() == true)
        {
            return GpuVrrVendor.Amd;
        }

        return GpuVrrVendor.None;
    }

    private static bool HasToken(string text, string token)
    {
        string[] parts = text.Split([' ', '\t', '(', ')', '[', ']', '/', '-', ',', '_'], StringSplitOptions.RemoveEmptyEntries);
        return parts.Any(p => string.Equals(p, token, StringComparison.OrdinalIgnoreCase));
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct DisplayDeviceW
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

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EnumDisplayDevicesW(
        string? lpDevice,
        uint iDevNum,
        ref DisplayDeviceW lpDisplayDevice,
        uint dwFlags);
}
