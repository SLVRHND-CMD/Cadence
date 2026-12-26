using System.Diagnostics;
using System.IO;
using System.IO.MemoryMappedFiles;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Security.Principal;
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
    void WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0, uint overlayChordPreset = 0, uint overlayKeyboardHotkey = 0);
    void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload);
}

internal delegate bool InjectDllDelegate(uint pid, string fullDllPath, out string error);

public sealed class NativeEngineService : INativeEngineService
{
    public const string HookDllFileName = "ConsoleModePro.Hook.x64.dll";

    private const NativeFeatureFlags KnownFeatureFlagsMask =
        NativeFeatureFlags.ForceFlipModel |
        NativeFeatureFlags.AllowTearing |
        NativeFeatureFlags.EnableOverlay |
        NativeFeatureFlags.FlagGpuFencePacing |
        NativeFeatureFlags.FlagVrrMode |
        NativeFeatureFlags.OverlayStartHidden |
        NativeFeatureFlags.OverlayGraphMode |
        NativeFeatureFlags.FlagFrameGenAware |
        NativeFeatureFlags.FlagPlayStationGlyphs;

    private static readonly HashSet<string> ProtectedExecutables = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "Global",
        "ConsoleModePro.exe",
        "ConsoleMode.exe",
        "Cadence.exe",
        "explorer.exe",
        "dwm.exe",
        "csrss.exe",
        "lsass.exe",
        "winlogon.exe",
        "services.exe",
        "LosslessScaling.exe"
    };

    private static readonly HashSet<string> ProtectedExecutableStems = new(StringComparer.OrdinalIgnoreCase)
    {
        "",
        "Global",
        "ConsoleModePro",
        "ConsoleMode",
        "Cadence",
        "explorer",
        "dwm",
        "csrss",
        "lsass",
        "winlogon",
        "services",
        "LosslessScaling"
    };

    private readonly IAppLogger _logger;
    private readonly string _hookDllPath;
    private readonly INativeIpcStore _ipcStore;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, string?, (uint Pid, long StartTimeUtcTicks)?> _findProcessIdentity;
    private readonly InjectDllDelegate? _customInjectDll;
    private readonly Func<uint, long, bool> _isProcessAlive;
    private readonly Func<string, bool> _isReparsePoint;
    private readonly Func<string, string?> _computeFileSha256;
    private readonly bool _useCustomHashProvider;
    private readonly HashSet<(uint Pid, long StartTimeUtcTicks)> _injectedProcesses = [];
    private readonly object _sync = new();

    private string? _verifiedHookDllSha256;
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
            isProcessAlive: null,
            isReparsePoint: null,
            computeFileSha256: null,
            findProcessIdentityWithPath: null)
    {
    }

    internal NativeEngineService(
        IAppLogger? logger,
        string? hookDllPath,
        INativeIpcStore? ipcStore,
        Func<string, bool>? fileExists = null,
        Func<string, (uint Pid, long StartTimeUtcTicks)?>? findProcessIdentity = null,
        InjectDllDelegate? injectDll = null,
        Func<uint, long, bool>? isProcessAlive = null,
        Func<string, bool>? isReparsePoint = null,
        Func<string, string?>? computeFileSha256 = null,
        Func<string, string?, (uint Pid, long StartTimeUtcTicks)?>? findProcessIdentityWithPath = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        string rawHookPath = hookDllPath ?? Path.Combine(AppContext.BaseDirectory, HookDllFileName);
        _hookDllPath = CanonicalizeIfRooted(rawHookPath);
        _ipcStore = ipcStore ?? new MemoryMappedIpcStore();
        _fileExists = fileExists ?? File.Exists;
        if (findProcessIdentityWithPath is not null)
        {
            _findProcessIdentity = findProcessIdentityWithPath;
        }
        else if (findProcessIdentity is not null)
        {
            _findProcessIdentity = (exe, _) => findProcessIdentity(exe);
        }
        else
        {
            _findProcessIdentity = FindRunningProcessIdentity;
        }

        _customInjectDll = injectDll;
        _isProcessAlive = isProcessAlive ?? IsProcessAlive;
        _isReparsePoint = isReparsePoint ?? IsReparsePointPath;
        _useCustomHashProvider = computeFileSha256 is not null;
        _computeFileSha256 = computeFileSha256 ?? ComputeFileSha256;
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
        string fileName = lastSep >= 0 ? trimmed[(lastSep + 1)..] : trimmed;
        return fileName.TrimEnd(' ', '.');
    }

    public static bool CheckProtectedExecutable(string? exeName)
    {
        string normalized = NormalizeExeName(exeName);
        if (string.IsNullOrWhiteSpace(normalized) || normalized.Contains(':'))
        {
            return true;
        }

        if (ProtectedExecutables.Contains(normalized))
        {
            return true;
        }

        string stem = Path.GetFileNameWithoutExtension(normalized).TrimEnd(' ', '.');
        return string.IsNullOrWhiteSpace(stem) || ProtectedExecutableStems.Contains(stem);
    }

    public bool IsProtectedExecutable(string? exeName) => CheckProtectedExecutable(exeName);

    public NativeEngineStatus GetStatus()
    {
        lock (_sync)
        {
            bool dllPresent = _fileExists(_hookDllPath);
            if (_disposed || !_ipcStore.IsInitialized)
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
            bool isKnownHookedPid = block.HookedPid != 0 && _injectedProcesses.Any(p => p.Pid == block.HookedPid);
            if (!isKnownHookedPid)
            {
                return new NativeEngineStatus(
                    dllPresent,
                    _hookDllPath,
                    true,
                    0,
                    NativeGraphicsApi.Unknown,
                    0,
                    0,
                    false,
                    NativeFeatureFlags.None);
            }

            bool receiving = block.HeartbeatMs != 0 &&
                             nowMs >= block.HeartbeatMs &&
                             (nowMs - block.HeartbeatMs) < 5000;

            NativePacingMode overlayPacingMode = Enum.IsDefined(typeof(NativePacingMode), block.OverlayPacingMode)
                ? (NativePacingMode)block.OverlayPacingMode
                : NativePacingMode.HybridWait;
            NativeOverlayHudMode overlayHudMode = Enum.IsDefined(typeof(NativeOverlayHudMode), block.OverlayHudMode)
                ? (NativeOverlayHudMode)block.OverlayHudMode
                : NativeOverlayHudMode.Mini;
            NativeGraphicsApi graphicsApi = Enum.IsDefined(typeof(NativeGraphicsApi), block.GraphicsApi)
                ? (NativeGraphicsApi)block.GraphicsApi
                : NativeGraphicsApi.Unknown;
            NativeFeatureFlags activeFlags = (NativeFeatureFlags)block.ActiveFlags & KnownFeatureFlagsMask;

            OverlayOverrideSnapshot? overlayOverride = block.OverlayCommandSequence > 0
                ? new OverlayOverrideSnapshot(
                    block.OverlayCommandSequence,
                    new RationalFps(block.OverlayTargetFpsNum, block.OverlayTargetFpsDen == 0 ? 1u : block.OverlayTargetFpsDen),
                    overlayPacingMode,
                    overlayHudMode,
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
                    block.FrametimeJitterUs / 1000.0,
                    block.ScanoutJudderCount,
                    block.ScanoutJitterUs / 1000.0,
                    block.GpuWaitTimeUs / 1000.0,
                    block.ActiveSyncInterval)
                : null;

            return new NativeEngineStatus(
                dllPresent,
                _hookDllPath,
                true,
                block.HookedPid,
                graphicsApi,
                block.AvgFpsX100 / 100.0,
                block.LastFrameTimeUs / 1000.0,
                receiving,
                activeFlags,
                overlayOverride,
                stabilityTelemetry);
        }
    }

    public NativeAttachResult AttachAndConfigure(
        string exeName,
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags,
        string? expectedExePath = null,
        uint targetSyncInterval = 0,
        OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default,
        OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
    {
        string normalized = NormalizeExeName(exeName);
        if (IsProtectedExecutable(normalized) ||
            (!string.IsNullOrWhiteSpace(expectedExePath) && IsProtectedExecutable(expectedExePath)))
        {
            return new NativeAttachResult(false, 0, $"'{normalized}' is protected and cannot be hooked.");
        }

        lock (_sync)
        {
            if (_disposed)
            {
                return new NativeAttachResult(false, 0, "Native engine service has been disposed.");
            }

            PruneExitedProcesses();

            if (!_ipcStore.IsInitialized && !TryInitializeIpc())
            {
                return new NativeAttachResult(false, 0, "Failed to initialize shared-memory IPC.");
            }

            (uint Pid, long StartTimeUtcTicks)? procIdentity = _findProcessIdentity(normalized, expectedExePath);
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

            if (_isReparsePoint(_hookDllPath))
            {
                _logger.Warn("NativeEngine", $"Refusing to inject hook DLL through symlink or reparse point: '{_hookDllPath}'.");
                return new NativeAttachResult(
                    false,
                    pid,
                    "Refusing to inject hook DLL through a symlink or reparse point.");
            }

            using FileStream? hookLockStream = _useCustomHashProvider
                ? null
                : TryOpenHookReadLockStream(_hookDllPath);

            string? currentHash = _useCustomHashProvider
                ? _computeFileSha256(_hookDllPath)
                : (hookLockStream is not null ? ComputeStreamSha256(hookLockStream) : null);
            if (string.IsNullOrWhiteSpace(currentHash))
            {
                return new NativeAttachResult(
                    false,
                    pid,
                    "Could not verify hook DLL integrity hash before injection.");
            }

            if (_verifiedHookDllSha256 is null)
            {
                _verifiedHookDllSha256 = currentHash;
            }
            else if (!string.Equals(_verifiedHookDllSha256, currentHash, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Error("NativeEngine", $"Hook DLL hash changed on disk since first attach for '{_hookDllPath}'; refusing to inject.");
                return new NativeAttachResult(
                    false,
                    pid,
                    "Hook DLL hash changed on disk since first attach; refusing to inject.");
            }

            WriteIpcConfig(pid, targetFps, pacingMode, flags, resetOverlayOverrides: true, targetSyncInterval: targetSyncInterval, overlayChordPreset: (uint)overlayChordPreset, overlayKeyboardHotkey: (uint)overlayKeyboardHotkey);

            if (!_injectedProcesses.Contains((pid, startTicks)))
            {
                bool injected = false;
                try
                {
                    bool ok = _customInjectDll is not null
                        ? _customInjectDll(pid, _hookDllPath, out string error)
                        : TryInjectDll(pid, startTicks, normalized, expectedExePath, _hookDllPath, out error);
                    if (!ok)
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
                            resetOverlayOverrides: true,
                            targetSyncInterval: 0,
                            overlayChordPreset: 0);
                    }
                }
            }

            _logger.Info("NativeEngine",
                $"Attached to '{normalized}' (PID {pid}) -> {targetFps.Numerator}/{targetFps.Denominator} FPS, mode={pacingMode}, sync={targetSyncInterval}, chord={overlayChordPreset}, flags={flags}.");
            return new NativeAttachResult(true, pid, $"Hook active on {normalized} (PID {pid}).");
        }
    }

    public bool UpdateActiveConfig(
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags,
        uint targetSyncInterval = 0,
        OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default,
        OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
    {
        lock (_sync)
        {
            if (_disposed || !_ipcStore.IsInitialized)
            {
                return false;
            }

            NativeIpcBlock block = _ipcStore.Read();
            if (block.TargetPid == 0)
            {
                return false;
            }

            WriteIpcConfig(block.TargetPid, targetFps, pacingMode, flags, resetOverlayOverrides: false, targetSyncInterval: targetSyncInterval, overlayChordPreset: (uint)overlayChordPreset, overlayKeyboardHotkey: (uint)overlayKeyboardHotkey);
            _logger.Info("NativeEngine",
                $"Updated active config for PID {block.TargetPid} -> {targetFps.Numerator}/{targetFps.Denominator} FPS, mode={pacingMode}, sync={targetSyncInterval}, chord={overlayChordPreset}, hotkey={overlayKeyboardHotkey}, flags={flags}.");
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
            if (_disposed || !_ipcStore.IsInitialized)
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
            if (_disposed || !_ipcStore.IsInitialized)
            {
                return;
            }

            ClearActiveConfigLocked();
        }
    }

    private void ClearActiveConfigLocked()
    {
        WriteIpcConfig(0, new RationalFps(0, 1), NativePacingMode.HybridWait, NativeFeatureFlags.None, resetOverlayOverrides: true, targetSyncInterval: 0);
        _ipcStore.WriteStabilitySnapshot(default);
        PruneExitedProcesses();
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

        _configSequence += 2;
        NativeIpcBlock initBlock = new()
        {
            Magic = NativeIpcBlock.IpcMagic,
            Version = NativeIpcBlock.IpcVersion,
            ConfigSequence = _configSequence,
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
        bool resetOverlayOverrides,
        uint targetSyncInterval = 0,
        uint overlayChordPreset = 0,
        uint overlayKeyboardHotkey = 0)
    {
        if (!_ipcStore.IsInitialized)
        {
            return;
        }

        _configSequence += 2;
        if (_configSequence == 0)
        {
            _configSequence = 2;
        }

        NativeHostConfigPayload payload = new()
        {
            TargetPid = targetPid,
            TargetFpsNum = targetFps.Numerator,
            TargetFpsDen = targetFps.Denominator == 0 ? 1u : targetFps.Denominator,
            PacingMode = (uint)pacingMode,
            Flags = (uint)flags
        };
        _ipcStore.WriteHostConfig(_configSequence, in payload, resetOverlayOverrides, targetSyncInterval, overlayChordPreset, overlayKeyboardHotkey);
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

    private static string CanonicalizeIfRooted(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return path;
        }

        try
        {
            return Path.IsPathRooted(path) ? Path.GetFullPath(path) : path;
        }
        catch
        {
            return path;
        }
    }

    internal static bool IsReparsePointPath(string path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return false;
        }

        try
        {
            string? current = CanonicalizeIfRooted(path);
            while (!string.IsNullOrWhiteSpace(current))
            {
                FileAttributes attrs = File.GetAttributes(current);
                if ((attrs & FileAttributes.ReparsePoint) != 0)
                {
                    return true;
                }

                DirectoryInfo? parent = Directory.GetParent(current);
                if (parent is null || string.Equals(parent.FullName, current, StringComparison.OrdinalIgnoreCase))
                {
                    break;
                }

                current = parent.FullName;
            }

            return false;
        }
        catch
        {
            return true;
        }
    }

    private static FileStream? TryOpenHookReadLockStream(string path)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return null;
        }

        try
        {
            return new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeStreamSha256(FileStream stream)
    {
        try
        {
            stream.Position = 0;
            byte[] hash = SHA256.HashData(stream);
            return Convert.ToHexString(hash);
        }
        catch
        {
            return null;
        }
    }

    private static string? ComputeFileSha256(string path)
    {
        using FileStream? stream = TryOpenHookReadLockStream(path);
        return stream is not null ? ComputeStreamSha256(stream) : null;
    }

    private static string? TryGetProcessImagePathFromHandle(nint hProcess)
    {
        if (!OperatingSystem.IsWindows() || hProcess == 0)
        {
            return null;
        }

        try
        {
            var sb = new StringBuilder(1024);
            uint size = (uint)sb.Capacity;
            if (QueryFullProcessImageNameW(hProcess, 0, sb, ref size) && size > 0)
            {
                return CanonicalizeIfRooted(sb.ToString(0, (int)Math.Min(size, (uint)sb.Length)));
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static long? TryGetProcessStartTimeUtcTicksFromHandle(nint hProcess)
    {
        if (!OperatingSystem.IsWindows() || hProcess == 0)
        {
            return null;
        }

        try
        {
            if (GetProcessTimes(hProcess, out long creationFileTime, out _, out _, out _) && creationFileTime > 0)
            {
                return DateTime.FromFileTimeUtc(creationFileTime).Ticks;
            }

            return null;
        }
        catch
        {
            return null;
        }
    }

    private static string? TryGetProcessImagePath(uint pid)
    {
        if (!OperatingSystem.IsWindows() || pid == 0)
        {
            return null;
        }

        nint hProcess = OpenProcess(ProcessQueryLimitedInformation, false, pid);
        if (hProcess == 0)
        {
            return null;
        }

        try
        {
            return TryGetProcessImagePathFromHandle(hProcess);
        }
        finally
        {
            CloseHandle(hProcess);
        }
    }

    internal static bool VerifyOpenedProcessIdentity(
        long expectedStartTimeUtcTicks,
        long? actualStartTimeUtcTicks,
        string expectedExeName,
        string? expectedExePath,
        string? actualImagePath,
        out string error)
    {
        error = string.Empty;

        if (expectedStartTimeUtcTicks != 0 &&
            (!actualStartTimeUtcTicks.HasValue || actualStartTimeUtcTicks.Value != expectedStartTimeUtcTicks))
        {
            error = "Target process start time changed before injection (possible PID reuse); aborting.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(actualImagePath))
        {
            error = "Could not verify target process image path on the opened handle; aborting injection.";
            return false;
        }

        if (CheckProtectedExecutable(actualImagePath))
        {
            error = $"Target process '{NormalizeExeName(actualImagePath)}' is protected and cannot be hooked.";
            return false;
        }

        string expectedNormalized = NormalizeExeName(expectedExeName);
        string actualNormalized = NormalizeExeName(actualImagePath);
        if (!string.Equals(actualNormalized, expectedNormalized, StringComparison.OrdinalIgnoreCase))
        {
            error = $"Target process executable changed from '{expectedNormalized}' to '{actualNormalized}'; aborting injection.";
            return false;
        }

        if (!string.IsNullOrWhiteSpace(expectedExePath) && Path.IsPathRooted(expectedExePath))
        {
            string canonicalExpected = CanonicalizeIfRooted(expectedExePath);
            string canonicalActual = CanonicalizeIfRooted(actualImagePath);
            if (!string.Equals(canonicalActual, canonicalExpected, StringComparison.OrdinalIgnoreCase))
            {
                error = $"Target process path '{canonicalActual}' does not match expected path '{canonicalExpected}'; aborting injection.";
                return false;
            }
        }

        return true;
    }

    private static (uint Pid, long StartTimeUtcTicks)? FindRunningProcessIdentity(string normalizedExe, string? expectedExePath)
    {
        string targetNoExt = Path.GetFileNameWithoutExtension(normalizedExe);
        string? canonicalExpected = null;
        if (!string.IsNullOrWhiteSpace(expectedExePath) && Path.IsPathRooted(expectedExePath))
        {
            canonicalExpected = CanonicalizeIfRooted(expectedExePath);
        }

        (uint Pid, long StartTimeUtcTicks)? exactFallback = null;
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

                    uint pid = (uint)proc.Id;
                    var identity = (pid, TryGetStartTimeUtcTicks(proc));
                    bool hasWindow = proc.MainWindowHandle != 0;

                    if (canonicalExpected is not null)
                    {
                        string? actualImagePath = TryGetProcessImagePath(pid);
                        if (string.IsNullOrWhiteSpace(actualImagePath) ||
                            !string.Equals(actualImagePath, canonicalExpected, StringComparison.OrdinalIgnoreCase))
                        {
                            // Fail closed when an explicit expectedExePath is configured.
                            continue;
                        }

                        if (hasWindow)
                        {
                            return identity;
                        }

                        exactFallback ??= identity;
                        continue;
                    }

                    if (hasWindow)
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

        return canonicalExpected is not null ? exactFallback : fallback;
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

    private bool TryInjectDll(
        uint pid,
        long expectedStartTimeUtcTicks,
        string expectedExeName,
        string? expectedExePath,
        string fullDllPath,
        out string error)
    {
        error = string.Empty;
        if (!OperatingSystem.IsWindows())
        {
            error = "Native DLL injection is only supported on Windows.";
            return false;
        }

        string dllFileName = Path.GetFileName(fullDllPath);
        if (IsModuleLoadedInProcess(pid, fullDllPath))
        {
            _logger.Info("NativeEngine", $"Hook DLL '{fullDllPath}' is already loaded in PID {pid}; skipping re-injection.");
            return true;
        }

        nint hProcess = OpenProcess(
            ProcessCreateThread | ProcessQueryInformation | ProcessVmOperation | ProcessVmWrite,
            false,
            pid);
        if (hProcess == 0)
        {
            int winErr = Marshal.GetLastWin32Error();
            error = $"OpenProcess failed for PID {pid} (Win32 error {winErr}). Try running Cadence as Administrator if the game is elevated.";
            return false;
        }

        nint remoteMem = 0;
        nint hThread = 0;
        bool shouldFreeRemoteMem = true;
        try
        {
            string? actualImagePath = TryGetProcessImagePathFromHandle(hProcess);
            long? actualStartTicks = TryGetProcessStartTimeUtcTicksFromHandle(hProcess);
            if (!VerifyOpenedProcessIdentity(
                expectedStartTimeUtcTicks,
                actualStartTicks,
                expectedExeName,
                expectedExePath,
                actualImagePath,
                out error))
            {
                _logger.Warn("NativeEngine", error);
                return false;
            }

            if (!IsTargetX64Process(hProcess, out string archError))
            {
                error = $"Target process (PID {pid}) is {archError}. Cadence supports x64 games only.";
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
                error = $"Remote LoadLibraryW thread for PID {pid} timed out or returned status {waitResult}.";
                _logger.Warn("NativeEngine", error);
                return false;
            }

            // On x64, GetExitCodeThread truncates 64-bit HMODULEs to 32 bits, so verify module presence
            // via Toolhelp32 snapshot when available (falling back to exit code != 0 only if snapshot fails).
            if (!IsModuleLoadedInProcess(pid, fullDllPath, out bool snapshotSucceeded))
            {
                if (snapshotSucceeded || !GetExitCodeThread(hThread, out uint exitCode) || exitCode == 0)
                {
                    error = $"Target process (PID {pid}) failed to load '{dllFileName}'. Check antivirus quarantine or anti-cheat restrictions.";
                    _logger.Warn("NativeEngine", error);
                    return false;
                }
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

    private static bool IsTargetX64Process(nint hProcess, out string archDescription)
    {
        archDescription = "not x64";
        try
        {
            if (IsWow64Process2(hProcess, out ushort processMachine, out ushort nativeMachine))
            {
                if (processMachine == ImageFileMachineUnknown)
                {
                    if (nativeMachine == ImageFileMachineAmd64)
                    {
                        return true;
                    }

                    archDescription = $"native architecture 0x{nativeMachine:X4}";
                    return false;
                }

                if (processMachine == ImageFileMachineAmd64)
                {
                    return true;
                }

                archDescription = processMachine == ImageFileMachineI386 ? "32-bit (x86)" : $"machine 0x{processMachine:X4}";
                return false;
            }
        }
        catch (EntryPointNotFoundException)
        {
            // Fall back to IsWow64Process on older Windows builds.
        }

        if (IsWow64Process(hProcess, out bool isWow64) && isWow64)
        {
            archDescription = "32-bit (x86)";
            return false;
        }

        return true;
    }

    private static bool IsModuleLoadedInProcess(uint pid, string expectedFullDllPath) =>
        IsModuleLoadedInProcess(pid, expectedFullDllPath, out _);

    private static bool IsModuleLoadedInProcess(uint pid, string expectedFullDllPath, out bool snapshotSucceeded)
    {
        snapshotSucceeded = false;
        if (string.IsNullOrWhiteSpace(expectedFullDllPath))
        {
            return false;
        }

        string canonicalExpected = CanonicalizeIfRooted(expectedFullDllPath);
        nint snapshot = CreateToolhelp32Snapshot(Th32csSnapModule, pid);
        if (snapshot == 0 || snapshot == InvalidHandleValue)
        {
            return false;
        }

        try
        {
            snapshotSucceeded = true;
            var entry = new ModuleEntry32W
            {
                dwSize = (uint)Marshal.SizeOf<ModuleEntry32W>()
            };

            if (!Module32FirstW(snapshot, ref entry))
            {
                return false;
            }

            do
            {
                if (!string.IsNullOrWhiteSpace(entry.szExePath) &&
                    string.Equals(CanonicalizeIfRooted(entry.szExePath), canonicalExpected, StringComparison.OrdinalIgnoreCase))
                {
                    return true;
                }
            } while (Module32NextW(snapshot, ref entry));

            return false;
        }
        finally
        {
            CloseHandle(snapshot);
        }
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
            if (_ipcStore.IsInitialized)
            {
                ClearActiveConfigLocked();
            }
            _ipcStore.Dispose();
        }
    }

    private sealed unsafe class MemoryMappedIpcStore : INativeIpcStore
    {
        private nint _mappingHandle;
        private byte* _viewPtr;
        private uint _stabilitySequence;

        public bool IsInitialized => _viewPtr != null;

        public bool TryInitialize(IAppLogger logger)
        {
            if (_viewPtr != null)
            {
                return true;
            }

            if (!OperatingSystem.IsWindows())
            {
                return false;
            }

            nint securityDescriptor = 0;
            try
            {
                string? userSid = null;
                using (WindowsIdentity current = WindowsIdentity.GetCurrent())
                {
                    userSid = current.User?.Value;
                }

                if (string.IsNullOrWhiteSpace(userSid))
                {
                    logger.Error("NativeEngine", "Could not resolve current Windows user SID for shared-memory IPC ACL; failing closed.");
                    return false;
                }

                // Grant full mapping access strictly to SYSTEM, Administrators, and the current user SID,
                // with a Medium Mandatory Integrity Label so standard-user (Medium IL) games owned by this
                // user can connect even when ConsoleMode Pro runs elevated (High IL).
                string sddl = $"D:(A;;GA;;;SY)(A;;GA;;;BA)(A;;GA;;;{userSid})S:(ML;;NW;;;ME)";
                if (!ConvertStringSecurityDescriptorToSecurityDescriptorW(
                        sddl,
                        SddlRevision1,
                        out securityDescriptor,
                        out _))
                {
                    logger.Error("NativeEngine", $"Failed to build shared-memory IPC security descriptor (Win32 error {Marshal.GetLastWin32Error()}); failing closed.");
                    return false;
                }

                uint size = (uint)sizeof(NativeIpcBlock);
                var sa = new SecurityAttributes
                {
                    nLength = (uint)Marshal.SizeOf<SecurityAttributes>(),
                    lpSecurityDescriptor = securityDescriptor,
                    bInheritHandle = false
                };
                nint hMap = CreateFileMappingW(
                    InvalidHandleValue,
                    ref sa,
                    PageReadWrite,
                    0,
                    size,
                    NativeIpcBlock.SharedMemoryName);
                int createErr = Marshal.GetLastWin32Error();

                if (hMap == 0)
                {
                    logger.Error("NativeEngine", $"CreateFileMappingW failed (Win32 error {createErr}).");
                    return false;
                }

                if (createErr == ErrorAlreadyExists)
                {
                    CloseHandle(hMap);
                    logger.Error("NativeEngine", "Shared-memory IPC section already exists (possible squatting or another instance); refusing to attach.");
                    return false;
                }

                nint view = MapViewOfFile(hMap, FileMapAllAccess, 0, 0, size);
                if (view == 0)
                {
                    int err = Marshal.GetLastWin32Error();
                    CloseHandle(hMap);
                    logger.Error("NativeEngine", $"MapViewOfFile failed (Win32 error {err}).");
                    return false;
                }

                _mappingHandle = hMap;
                _viewPtr = (byte*)view;
                return true;
            }
            catch (Exception ex)
            {
                logger.Error("NativeEngine", "Failed to create shared-memory IPC mapping.", ex);
                Dispose();
                return false;
            }
            finally
            {
                if (securityDescriptor != 0)
                {
                    LocalFree(securityDescriptor);
                }
            }
        }

        public NativeIpcBlock Read()
        {
            if (_viewPtr == null)
            {
                return default;
            }

            Thread.MemoryBarrier();
            NativeIpcBlock snapshot = *(NativeIpcBlock*)_viewPtr;
            Thread.MemoryBarrier();
            return snapshot;
        }

        public void Write(in NativeIpcBlock block)
        {
            if (_viewPtr == null)
            {
                return;
            }

            *(NativeIpcBlock*)_viewPtr = block;
            Thread.MemoryBarrier();
        }

        public void WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0, uint overlayChordPreset = 0, uint overlayKeyboardHotkey = 0)
        {
            if (_viewPtr == null)
            {
                return;
            }

            // Odd/even seqlock: publish odd sequence before mutating bytes 12..31, 184..187, and 204..211,
            // then publish even sequence afterward so C++ never latches torn rational FPS pairs
            // and host writes never overwrite hook-owned telemetry (bytes 32..71, 96..139, 188..203).
            uint oddSeq = publishEvenSequence - 1u;
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.ConfigSequenceOffset), oddSeq);
            Thread.MemoryBarrier();

            *(NativeHostConfigPayload*)(_viewPtr + NativeIpcBlock.HostConfigPayloadOffset) = payload;
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.TargetSyncIntervalOffset), targetSyncInterval);
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayChordPresetOffset), overlayChordPreset);
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayKeyboardHotkeyOffset), overlayKeyboardHotkey);
            if (resetOverlayOverrides)
            {
                Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayCommandSequenceOffset), 0u);
                Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.OverlayVisibleOffset), 0u);
            }

            Thread.MemoryBarrier();
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.ConfigSequenceOffset), publishEvenSequence);
        }

        public void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload)
        {
            if (_viewPtr == null)
            {
                return;
            }

            _stabilitySequence += 2u;
            uint oddSeq = _stabilitySequence - 1u;
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.StabilitySequenceOffset), oddSeq);
            Thread.MemoryBarrier();

            *(NativeStabilityIpcPayload*)(_viewPtr + NativeIpcBlock.StabilityPayloadOffset) = payload;

            Thread.MemoryBarrier();
            Volatile.Write(ref *(uint*)(_viewPtr + NativeIpcBlock.StabilitySequenceOffset), _stabilitySequence);
        }

        public void Dispose()
        {
            if (_viewPtr != null)
            {
                UnmapViewOfFile((nint)_viewPtr);
                _viewPtr = null;
            }

            if (_mappingHandle != 0)
            {
                CloseHandle(_mappingHandle);
                _mappingHandle = 0;
            }
        }
    }

    private const uint ProcessCreateThread = 0x0002;
    private const uint ProcessVmOperation = 0x0008;
    private const uint ProcessVmWrite = 0x0020;
    private const uint ProcessQueryInformation = 0x0400;
    private const uint ProcessQueryLimitedInformation = 0x1000;
    private const uint MemCommit = 0x1000;
    private const uint MemReserve = 0x2000;
    private const uint MemRelease = 0x8000;
    private const uint PageReadWrite = 0x04;
    private const uint FileMapAllAccess = 0x000F001F;
    private const uint SddlRevision1 = 1;
    private const int ErrorAlreadyExists = 183;
    private const uint WaitObject0 = 0x00000000;
    private const uint Th32csSnapModule = 0x00000008;
    private const ushort ImageFileMachineUnknown = 0x0000;
    private const ushort ImageFileMachineI386 = 0x014C;
    private const ushort ImageFileMachineAmd64 = 0x8664;
    private static readonly nint InvalidHandleValue = new(-1);

    [StructLayout(LayoutKind.Sequential)]
    private struct SecurityAttributes
    {
        public uint nLength;
        public nint lpSecurityDescriptor;
        [MarshalAs(UnmanagedType.Bool)]
        public bool bInheritHandle;
    }

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    private struct ModuleEntry32W
    {
        public uint dwSize;
        public uint th32ModuleID;
        public uint th32ProcessID;
        public uint GlblcntUsage;
        public uint ProccntUsage;
        public nint modBaseAddr;
        public uint modBaseSize;
        public nint hModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 256)]
        public string szModule;
        [MarshalAs(UnmanagedType.ByValTStr, SizeConst = 260)]
        public string szExePath;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint OpenProcess(uint desiredAccess, bool inheritHandle, uint processId);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool QueryFullProcessImageNameW(nint hProcess, uint dwFlags, StringBuilder lpExeName, ref uint lpdwSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process(nint hProcess, [MarshalAs(UnmanagedType.Bool)] out bool wow64Process);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWow64Process2(nint hProcess, out ushort pProcessMachine, out ushort pNativeMachine);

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
    private static extern bool GetExitCodeThread(nint hThread, out uint lpExitCode);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint CreateToolhelp32Snapshot(uint dwFlags, uint th32ProcessID);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32FirstW(nint hSnapshot, ref ModuleEntry32W lpme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool Module32NextW(nint hSnapshot, ref ModuleEntry32W lpme);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern nint CreateFileMappingW(
        nint hFile,
        ref SecurityAttributes lpFileMappingAttributes,
        uint flProtect,
        uint dwMaximumSizeHigh,
        uint dwMaximumSizeLow,
        string lpName);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint MapViewOfFile(
        nint hFileMappingObject,
        uint dwDesiredAccess,
        uint dwFileOffsetHigh,
        uint dwFileOffsetLow,
        nuint dwNumberOfBytesToMap);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnmapViewOfFile(nint lpBaseAddress);

    [DllImport("advapi32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ConvertStringSecurityDescriptorToSecurityDescriptorW(
        string stringSecurityDescriptor,
        uint stringSDRevision,
        out nint securityDescriptor,
        out uint securityDescriptorSize);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint LocalFree(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetProcessTimes(
        nint hProcess,
        out long lpCreationTime,
        out long lpExitTime,
        out long lpKernelTime,
        out long lpUserTime);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseHandle(nint hObject);
}
