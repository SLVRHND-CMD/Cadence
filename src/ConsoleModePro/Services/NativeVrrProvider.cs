using System.IO;
using System.Runtime.InteropServices;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class NativeVrrProvider : IVrrProvider
{
    public const string DriversDllFileName = "ConsoleModePro.Drivers.x64.dll";

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool InitializeFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate void ShutdownFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    private delegate uint GetVendorFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool BoolQueryFn();

    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    [return: MarshalAs(UnmanagedType.I1)]
    private delegate bool SetEnabledFn([MarshalAs(UnmanagedType.I1)] bool enabled);

    private readonly IAppLogger _logger;
    private readonly Func<string, bool> _fileExists;
    private readonly object _sync = new();

    private nint _libraryHandle;
    private InitializeFn? _initFn;
    private ShutdownFn? _shutdownFn;
    private GetVendorFn? _getVendorFn;
    private BoolQueryFn? _isSupportedFn;
    private BoolQueryFn? _isEnabledFn;
    private SetEnabledFn? _setEnabledFn;
    private bool _initialized;
    private bool _disposed;

    public NativeVrrProvider(IAppLogger? logger = null, string? driversDllPath = null)
        : this(logger, driversDllPath, fileExists: null)
    {
    }

    internal NativeVrrProvider(IAppLogger? logger, string? driversDllPath, Func<string, bool>? fileExists)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _fileExists = fileExists ?? File.Exists;
        string path = driversDllPath ?? Path.Combine(AppContext.BaseDirectory, DriversDllFileName);
        TryLoadAndInitialize(path);
    }

    public GpuVrrVendor Vendor
    {
        get
        {
            lock (_sync)
            {
                if (!_initialized || _getVendorFn is null)
                {
                    return GpuVrrVendor.None;
                }

                return (GpuVrrVendor)_getVendorFn();
            }
        }
    }

    public bool IsSupported
    {
        get
        {
            lock (_sync)
            {
                return _initialized && _isSupportedFn is not null && _isSupportedFn();
            }
        }
    }

    public string ProviderSummary
    {
        get
        {
            GpuVrrVendor vendor = Vendor;
            bool supported = IsSupported;
            if (!supported)
            {
                return vendor switch
                {
                    GpuVrrVendor.Nvidia => "NVIDIA driver detected (VRR unsupported on display)",
                    GpuVrrVendor.Amd => "AMD driver detected (FreeSync unsupported on display)",
                    _ => "Hardware VRR unavailable"
                };
            }

            return vendor switch
            {
                GpuVrrVendor.Nvidia => "NVIDIA G-Sync (NVAPI)",
                GpuVrrVendor.Amd => "AMD FreeSync (ADLX)",
                GpuVrrVendor.Intel => "Intel Adaptive Sync",
                _ => "Hardware VRR"
            };
        }
    }

    public bool IsVrrEnabled()
    {
        lock (_sync)
        {
            if (!_initialized || _isEnabledFn is null || !IsSupported)
            {
                return false;
            }

            return _isEnabledFn();
        }
    }

    public bool TrySetVrrEnabled(bool enabled)
    {
        lock (_sync)
        {
            if (!_initialized || _setEnabledFn is null || !IsSupported)
            {
                return false;
            }

            bool ok = _setEnabledFn(enabled);
            _logger.Info("VRR", $"Set hardware VRR ({ProviderSummary}) -> {(enabled ? "Enabled" : "Disabled")}: {(ok ? "OK" : "Failed")}.");
            return ok;
        }
    }

    private void TryLoadAndInitialize(string path)
    {
        if (!OperatingSystem.IsWindows() || !_fileExists(path))
        {
            return;
        }

        if (!NativeLibrary.TryLoad(path, out nint handle))
        {
            _logger.Warn("VRR", $"Could not load '{path}'. Falling back to no-op VRR.");
            return;
        }

        try
        {
            if (!TryBindExport(handle, "cm_vrr_initialize", out _initFn) ||
                !TryBindExport(handle, "cm_vrr_shutdown", out _shutdownFn) ||
                !TryBindExport(handle, "cm_vrr_get_vendor", out _getVendorFn) ||
                !TryBindExport(handle, "cm_vrr_is_supported", out _isSupportedFn) ||
                !TryBindExport(handle, "cm_vrr_is_enabled", out _isEnabledFn) ||
                !TryBindExport(handle, "cm_vrr_set_enabled", out _setEnabledFn))
            {
                NativeLibrary.Free(handle);
                return;
            }

            _libraryHandle = handle;
            _initialized = _initFn!();
            _logger.Info("VRR", $"Native VRR initialized: {ProviderSummary} (supported={IsSupported}).");
        }
        catch (Exception ex)
        {
            _logger.Warn("VRR", $"Failed to initialize NativeVrrProvider: {ex.Message}");
            if (_libraryHandle != 0)
            {
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = 0;
            }
        }
    }

    private static bool TryBindExport<TDelegate>(nint handle, string name, out TDelegate? del)
        where TDelegate : Delegate
    {
        if (NativeLibrary.TryGetExport(handle, name, out nint addr))
        {
            del = Marshal.GetDelegateForFunctionPointer<TDelegate>(addr);
            return true;
        }

        del = null;
        return false;
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_initialized)
            {
                try
                {
                    _shutdownFn?.Invoke();
                }
                catch
                {
                    // Ignore shutdown errors on teardown
                }
                _initialized = false;
            }

            if (_libraryHandle != 0)
            {
                NativeLibrary.Free(_libraryHandle);
                _libraryHandle = 0;
            }
        }
    }
}
