using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Text;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

internal interface INativeIpcStore : IDisposable
{
    bool IsInitialized { get; }
    bool TryInitialize(IAppLogger logger);
    NativeIpcBlock Read();
    void Write(in NativeIpcBlock block);
    void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload);
}

internal delegate bool InjectDllDelegate(uint pid, string fullDllPath, out string error);

public sealed class NativeEngineService : INativeEngineService
{
    public const string HookDllFileName = "ConsoleModePro.Hook.x64.dll";

    private static readonly HashSet<string> ProtectedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "Global",
        "ConsoleModePro.exe",
        "ConsoleMode.exe",
        "explorer.exe",
        "dwm.exe",
        "csrss.exe",
        "lsass.exe",
        "winlogon.exe",
        "services.exe",
        "LosslessScaling.exe"
    };

    private readonly IAppLogger _logger;
    private readonly string _hookDllPath;
    private readonly INativeIpcStore _ipcStore;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, (uint Pid, long StartTimeUtcTicks)?> _findProcessIdentity;
    private readonly InjectDllDelegate _injectDll;
    private readonly Func<uint, long, bool> _isProcessAlive;
    private readonly HashSet<(uint Pid, long StartTimeUtcTicks)> _injectedProcesses = [];
    private readonly object _sync = new();

    private uint _configSequence;
    private bool _disposed;

    public NativeEngineService(IAppLogger? logger = null, string? hookDllPath = null)
        : this(
            logger,
            hookDllPath,
            ipcStore: null,
            fileExists: null,
            findProcessIdentity: null,
            injectDll: null,
            isProcessAlive: null)
    {
    }

    internal NativeEngineService(
        IAppLogger? logger,
        string? hookDllPath,
        INativeIpcStore? ipcStore,
        Func<string, bool>? fileExists = null,
        Func<string, (uint Pid, long StartTimeUtcTicks)?>? findProcessIdentity = null,
        InjectDllDelegate? injectDll = null,
        Func<uint, long, bool>? isProcessAlive = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _hookDllPath = hookDllPath ?? Path.Combine(AppContext.BaseDirectory, HookDllFileName);
        _ipcStore = ipcStore ?? new MemoryMappedIpcStore();
        _fileExists = fileExists ?? File.Exists;
        _findProcessIdentity = findProcessIdentity ?? FindRunningProcessIdentity;
        _injectDll = injectDll ?? TryInjectDll;
        _isProcessAlive = isProcessAlive ?? IsProcessAlive;
        TryInitializeIpc();
    }

    public static string NormalizeExeName(string? exeName)
    {
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return string.Empty;
        }

        string trimmed = exeName.Trim().Trim('"');
        int lastSep = trimmed.LastIndexOfAny(['\\', '/']);
        return lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
    }

    public static bool CheckProtectedExecutable(string? exeName)
    {
        string normalized = NormalizeExeName(exeName);
        return string.IsNullOrWhiteSpace(normalized) || ProtectedExecutables.Contains(normalized);
    }

    public bool IsProtectedExecutable(string? exeName) => CheckProtectedExecutable(exeName);

    public NativeEngineStatus GetStatus()
    {
        lock (_sync)
        {
            bool dllPresent = _fileExists(_hookDllPath);
            if (!_ipcStore.IsInitialized)
            {
                return new NativeEngineStatus(
                    dllPresent,
                    _hookDllPath,
                    false,
                    0,
                    NativeGraphicsApi.Unknown,
                    0,
                    0,
                    false,
                    NativeFeatureFlags.None);
            }

            NativeIpcBlock block = _ipcStore.Read();
            ulong nowMs = unchecked((ulong)Environment.TickCount64);
            bool receiving = block.HookedPid != 0 &&
                             block.HeartbeatMs != 0 &&
                             nowMs >= block.HeartbeatMs &&
                             (nowMs - block.HeartbeatMs) < 5000;

            OverlayOverrideSnapshot? overlayOverride = block.OverlayCommandSequence > 0
                ? new OverlayOverrideSnapshot(
                    block.OverlayCommandSequence,
                    new RationalFps(block.OverlayTargetFpsNum, block.OverlayTargetFpsDen == 0 ? 1u : block.OverlayTargetFpsDen),
                    (NativePacingMode)block.OverlayPacingMode,
                    (NativeOverlayHudMode)block.OverlayHudMode,
                    block.OverlayVisible != 0)
                : null;

            FrameStabilitySnapshot? stabilityTelemetry = receiving
                ? new FrameStabilitySnapshot(
                    block.FrameCount,
                    block.LastWorkTimeUs / 1000.0,
                    block.AvgWorkTimeUs / 1000.0,
                    block.P99FrameTimeUs / 1000.0,
                    block.OnePercentLowX100 / 100.0,
                    block.HitchCount,
                    block.BudgetOverrunCount,
                    block.HeadroomPercentX10 / 10.0,
                    block.FrametimeJitterUs / 1000.0)
                : null;

            return new NativeEngineStatus(
                dllPresent,
                _hookDllPath,
                true,
                block.HookedPid,
                (NativeGraphicsApi)block.GraphicsApi,
                block.AvgFpsX100 / 100.0,
                block.LastFrameTimeUs / 1000.0,
                receiving,
                (NativeFeatureFlags)block.ActiveFlags,
                overlayOverride,
                stabilityTelemetry);
        }
    }

    public NativeAttachResult AttachAndConfigure(
        string exeName,
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags)
    {
        string normalized = NormalizeExeName(exeName);
        if (IsProtectedExecutable(normalized))
        {
            return new NativeAttachResult(false, 0, $"'{normalized}' is protected and cannot be hooked.");
        }

        lock (_sync)
        {
            PruneExitedProcesses();

            if (!_ipcStore.IsInitialized && !TryInitializeIpc())
            {
                return new NativeAttachResult(false, 0, "Failed to initialize shared-memory IPC.");
            }

            (uint Pid, long StartTimeUtcTicks)? procIdentity = _findProcessIdentity(normalized);
            if (!procIdentity.HasValue)
            {
                return new NativeAttachResult(false, 0, $"Process '{normalized}' is not currently running.");
            }

            (uint pid, long startTicks) = procIdentity.Value;

            if (!_fileExists(_hookDllPath))
            {
                return new NativeAttachResult(
                    false,
                    pid,
                    $"Native hook DLL not found at '{_hookDllPath}'. Build ConsoleModePro.Hook first.");
            }

            WriteIpcConfig(pid, targetFps, pacingMode, flags, resetOverlayOverrides: true);

            if (!_injectedProcesses.Contains((pid, startTicks)))
            {
                bool injected = false;
                try
                {
                    if (!_injectDll(pid, _hookDllPath, out string error))
                    {
                        return new NativeAttachResult(false, pid, error);
                    }

                    injected = true;
                    _injectedProcesses.Add((pid, startTicks));
                }
                finally
                {
                    if (!injected)
                    {
                        WriteIpcConfig(
                            0,
                            new RationalFps(0, 1),
                            NativePacingMode.HybridWait,
                            NativeFeatureFlags.None,
                            resetOverlayOverrides: true);
                    }
                }
            }

            _logger.Info("NativeEngine",
                $"Attached to '{normalized}' (PID {pid}) -> {targetFps.Numerator}/{targetFps.Denominator} FPS, mode={pacingMode}, flags={flags}.");
            return new NativeAttachResult(true, pid, $"Hook active on {normalized} (PID {pid}).");
        }
    }

    public bool UpdateActiveConfig(
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags)
    {
        lock (_sync)
        {
            if (!_ipcStore.IsInitialized)
            {
                return false;
            }

            NativeIpcBlock block = _ipcStore.Read();
            if (block.TargetPid == 0)
            {
                return false;
            }

            WriteIpcConfig(block.TargetPid, targetFps, pacingMode, flags, resetOverlayOverrides: false);
            _logger.Info("NativeEngine",
                $"Updated active config for PID {block.TargetPid} -> {targetFps.Numerator}/{targetFps.Denominator} FPS, mode={pacingMode}, flags={flags}.");
            return true;
        }
    }

    public bool UpdateStabilityStatus(
        StabilityVerdict verdict,
        StabilityOptimizationFlags flags,
        uint recommendedFps,
        string? culpritProcessName)
    {
        lock (_sync)
        {
            if (!_ipcStore.IsInitialized)
            {
                return false;
            }

            NativeStabilityIpcPayload payload = NativeStabilityIpcPayload.Create(
                verdict,
                flags,
                recommendedFps,
                culpritProcessName);
            _ipcStore.WriteStabilitySnapshot(in payload);
            return true;
        }
    }

    public void ClearActiveConfig()
    {
        lock (_sync)
        {
            if (!_ipcStore.IsInitialized)
            {
                return;
            }

            WriteIpcConfig(0, new RationalFps(0, 1), NativePacingMode.HybridWait, NativeFeatureFlags.None, resetOverlayOverrides: true);
            _ipcStore.WriteStabilitySnapshot(default);
            PruneExitedProcesses();
        }
    }

    private bool TryInitializeIpc()
    {
        if (_ipcStore.IsInitialized)
        {
            return true;
        }

        if (!_ipcStore.TryInitialize(_logger))
        {
            return false;
        }

        NativeIpcBlock initBlock = new()
        {
            Magic = NativeIpcBlock.IpcMagic,
            Version = NativeIpcBlock.IpcVersion,
            ConfigSequence = ++_configSequence,
            TargetFpsDen = 1
        };
        _ipcStore.Write(in initBlock);
        return true;
    }

    private void WriteIpcConfig(
        uint targetPid,
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags,
        bool resetOverlayOverrides)
    {
        if (!_ipcStore.IsInitialized)
        {
            return;
        }

        NativeIpcBlock block = _ipcStore.Read();
        block.Magic = NativeIpcBlock.IpcMagic;
        block.Version = NativeIpcBlock.IpcVersion;
        block.TargetPid = targetPid;
        block.TargetFpsNum = targetFps.Numerator;
        block.TargetFpsDen = targetFps.Denominator == 0 ? 1u : targetFps.Denominator;
        block.PacingMode = (uint)pacingMode;
        block.Flags = (uint)flags;
        if (resetOverlayOverrides)
        {
            block.OverlayCommandSequence = 0;
            block.OverlayVisible = 0;
        }
        block.ConfigSequence = ++_configSequence;
        _ipcStore.Write(in block);
    }

    private static long TryGetStartTimeUtcTicks(Process proc)
    {
        try
        {
            return proc.StartTime.ToUniversalTime().Ticks;
        }
        catch
        {
            return 0L;
        }
    }

    private static (uint Pid, long StartTimeUtcTicks)? FindRunningProcessIdentity(string normalizedExe)
    {
        string targetNoExt = Path.GetFileNameWithoutExtension(normalizedExe);
        (uint Pid, long StartTimeUtcTicks)? fallback = null;

        try
        {
            foreach (Process proc in Process.GetProcessesByName(targetNoExt))
            {
                try
                {
                    if (proc.HasExited)
                    {
                        continue;
                    }

                    var identity = ((uint)proc.Id, TryGetStartTimeUtcTicks(proc));
                    if (proc.MainWindowHandle != 0)
                    {
                        return identity;
                    }

                    fallback ??= identity;
                }
                catch
                {
                    // Ignore inaccessible processes
                }
                finally
                {
                    proc.Dispose();
                }
            }
        }
        catch
        {
            // Ignore enumeration failure
        }

        return fallback;
    }

    private static bool IsProcessAlive(uint pid, long startTimeUtcTicks)
    {
        try
        {
            using Process proc = Process.GetProcessById((int)pid);
            return !proc.HasExited && TryGetStartTimeUtcTicks(proc) == startTimeUtcTicks;
        }
        catch
        {
            return false;
        }
    }

    private void PruneExitedProcesses()
    {
        List<(uint Pid, long StartTimeUtcTicks)> stale = [];
        foreach ((uint Pid, long StartTimeUtcTicks) entry in _injectedProcesses)
        {
            if (!_isProcessAlive(entry.Pid, entry.StartTimeUtcTicks))
            {
                stale.Add(entry);
            }
        }

        foreach ((uint Pid, long StartTimeUtcTicks) entry in stale)
        {
            _injectedProcesses.Remove(entry);
        }
    }

    private bool TryInjectDll(uint pid, string fullDllPath, out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Native DLL injection is only supported on Windows.";
            return false;
        }

        nint hProcess = OpenProcess(
            ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation | ProcessVmWrite | ProcessVmRead,
            false,
            pid);
        if (hProcess == 0)
        {
            int winErr = Marshal.GetLastWin32Error();
            error = $"OpenProcess failed for PID {pid} (Win32 error {winErr}). Try running ConsoleMode Pro as Administrator if the game is elevated.";
            return false;
        }

        nint remoteMem = 0;
        nint hThread = 0;
        bool shouldFreeRemoteMem = true;
        try
        {
            if (IsWow64Process(hProcess, out bool isWow64) && isWow64)
            {
                error = $"Target process (PID {pid}) is 32-bit (x86). Milestone 1 supports x64 games only.";
                return false;
            }

            byte[] pathBytes = Encoding.Unicode.GetBytes(fullDllPath + "\0");
            remoteMem = VirtualAllocEx(hProcess, 0, (nuint)pathBytes.Length, MemCommit | MemReserve, PageReadWrite);
            if (remoteMem == 0)
            {
                error = $"VirtualAllocEx failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            if (!WriteProcessMemory(hProcess, remoteMem, pathBytes, (nuint)pathBytes.Length, out _))
            {
                error = $"WriteProcessMemory failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            nint hKernel32 = GetModuleHandleW("kernel32.dll");
            nint loadLibraryAddr = GetProcAddress(hKernel32, "LoadLibraryW");
            if (loadLibraryAddr == 0)
            {
                error = "Could not resolve kernel32!LoadLibraryW.";
                return false;
            }

            hThread = CreateRemoteThread(hProcess, 0, 0, loadLibraryAddr, remoteMem, 0, out _);
            if (hThread == 0)
            {
                error = $"CreateRemoteThread failed (Win32 error {Marshal.GetLastWin32Error()}).";
                return false;
            }

            uint waitResult = WaitForSingleObject(hThread, 3000);
            if (waitResult != WaitObject0)
            {
                shouldFreeRemoteMem = false;
                _logger.Warn("NativeEngine",
                    $"Remote LoadLibraryW thread for PID {pid} timed out or returned status {waitResult}.");
            }

            return true;
        }
        finally
        {
            if (hThread != 0) CloseHandle(hThread);
            if (remoteMem != 0 && shouldFreeRemoteMem) VirtualFreeEx(hProcess, remoteMem, 0, MemRelease);
            CloseHandle(hProcess);
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClearActiveConfig();
        _ipcStore.Dispose();
    }

    private sealed class MemoryMappedIpcStore : INativeIpcStore
    {
        private MemoryMappedFile? _mmf;
        private MemoryMappedViewAccessor? _accessor;

        public bool IsInitialized => _accessor is not null;

        public bool TryInitialize(IAppLogger logger)
        {
            if (_accessor is not null)
            {
                return true;
            }

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            try
            {
                _mmf = MemoryMappedFile.CreateOrOpen(
                    NativeIpcBlock.SharedMemoryName,
                    Marshal.SizeOf<NativeIpcBlock>(),
                    MemoryMappedFileAccess.ReadWrite);
                _accessor = _mmf.CreateViewAccessor(0, Marshal.SizeOf<NativeIpcBlock>(), MemoryMappedFileAccess.ReadWrite);
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("NativeEngine", "Failed to create shared-memory IPC mapping.", ex);
                _accessor?.Dispose();
                _accessor = null;
                _mmf?.Dispose();
                _mmf = null;
                return false;
            }
        }

        public NativeIpcBlock Read()
        {
            if (_accessor is null)
            {
                return default;
            }

            _accessor.Read(0, out NativeIpcBlock block);
            return block;
        }

        public void Write(in NativeIpcBlock block)
        {
            if (_accessor is null)
            {
                return;
            }

            NativeIpcBlock copy = block;
            _accessor.Write(0, ref copy);
        }

        public void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload)
        {
            if (_accessor is null)
            {
                return;
            }

            NativeStabilityIpcPayload copy = payload;
            _accessor.Write(NativeIpcBlock.StabilityPayloadOffset, ref copy);
        }

        public void Dispose()
        {
            _accessor?.Dispose();
            _accessor = null;
            _mmf?.Dispose();
            _mmf = null;
        }
    }

    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmRead = 0x0010;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint WaitObject0 = 0x00000000;

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(nint hProcess, [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint VirtualAllocEx(nint hProcess, nint lpAddress, nuint dwSize, uint flAllocationType, uint flProtect);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool VirtualFreeEx(nint hProcess, nint lpAddress, nuint dwSize, uint dwFreeType);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool WriteProcessMemory(nint hProcess, nint lpBaseAddress, byte[] lpBuffer, nuint nSize, out nuint lpNumberOfBytesWritten);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint GetModuleHandleW(string lpModuleName);

    [DllImport("kernel32.dll", CharSet = CharSet.Ansi, SetLastError = true)]
    private static extern nint GetProcAddress(nint hModule, string procName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateRemoteThread(nint hProcess, nint lpThreadAttributes, nuint dwStackSize, nint lpStartAddress, nint lpParameter, uint dwCreationFlags, out uint lpThreadId);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern uint WaitForSingleObject(nint hHandle, uint dwMilliseconds);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
