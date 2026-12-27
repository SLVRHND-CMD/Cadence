using System.IO;
using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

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
    public const string HookDllFileName = "Cadence.Hook.x64.dll";

    private const NativeFeatureFlags KnownFeatureFlagsMask =
        NativeFeatureFlags.ForceFlipModel |
        NativeFeatureFlags.AllowTearing |
        NativeFeatureFlags.EnableOverlay |
        NativeFeatureFlags.FlagGpuFencePacing |
        NativeFeatureFlags.FlagVrrMode |
        NativeFeatureFlags.OverlayStartHidden |
        NativeFeatureFlags.OverlayGraphMode |
        NativeFeatureFlags.FlagFrameGenAware |
        NativeFeatureFlags.FlagPlayStationGlyphs |
        NativeFeatureFlags.FlagEnableResourceInspector |
        NativeFeatureFlags.FlagEnableGpuTimestamps;

    private const NativePresentDiagFlags KnownPresentDiagFlagsMask =
        NativePresentDiagFlags.HasSample |
        NativePresentDiagFlags.SwapChainIntercepted |
        NativePresentDiagFlags.SwapChainAllowTearing |
        NativePresentDiagFlags.PresentAllowTearing |
        NativePresentDiagFlags.ExclusiveFullscreen |
        NativePresentDiagFlags.WaitableSwapChainActive |
        NativePresentDiagFlags.ScanoutHardwareStats |
        NativePresentDiagFlags.FlipUpgraded;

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
        _hookDllPath = NativeDllInjector.CanonicalizeIfRooted(rawHookPath);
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
            _findProcessIdentity = NativeDllInjector.FindRunningProcessIdentity;
        }

        _customInjectDll = injectDll;
        _isProcessAlive = isProcessAlive ?? NativeDllInjector.IsProcessAlive;
        _isReparsePoint = isReparsePoint ?? NativeDllInjector.IsReparsePointPath;
        _useCustomHashProvider = computeFileSha256 is not null;
        _computeFileSha256 = computeFileSha256 ?? NativeDllInjector.ComputeFileSha256;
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

            InstrumentationStatus gpuExecStatus = Enum.IsDefined(typeof(InstrumentationStatus), (int)block.GpuExecStatus)
                ? (InstrumentationStatus)block.GpuExecStatus
                : InstrumentationStatus.InvalidSample;
            if (gpuExecStatus == InstrumentationStatus.NotInstrumented &&
                graphicsApi is not (NativeGraphicsApi.DirectX11 or NativeGraphicsApi.DirectX12))
            {
                gpuExecStatus = InstrumentationStatus.Unsupported;
            }
            double? gpuExecMs = gpuExecStatus == InstrumentationStatus.Available && block.GpuExecTimeUs > 0
                ? block.GpuExecTimeUs / 1000.0
                : null;
            if (gpuExecStatus == InstrumentationStatus.Available && !gpuExecMs.HasValue)
            {
                gpuExecStatus = InstrumentationStatus.InvalidSample;
            }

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
                    block.ActiveSyncInterval,
                    GpuExecutionTimeMs: gpuExecMs,
                    GpuExecutionStatus: gpuExecStatus,
                    GpuWaitStatus: activeFlags.HasFlag(NativeFeatureFlags.FlagGpuFencePacing) || block.GpuWaitTimeUs > 0
                        ? InstrumentationStatus.Available
                        : InstrumentationStatus.NotInstrumented,
                    ScanoutStatus: graphicsApi is NativeGraphicsApi.DirectX11 or NativeGraphicsApi.DirectX12
                        ? (block.ScanoutJitterUs > 0 || block.ScanoutJudderCount > 0
                            ? InstrumentationStatus.Available
                            : InstrumentationStatus.Unavailable)
                        : InstrumentationStatus.Unsupported,
                    SampledAtUtc: DateTimeOffset.UtcNow,
                    PresentDiagFlags: (NativePresentDiagFlags)block.PresentDiagFlags & KnownPresentDiagFlagsMask,
                    RawSyncInterval: block.RawSyncInterval,
                    AvgScanoutIntervalMs: block.AvgScanoutIntervalUs / 1000.0)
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
                    $"Native hook DLL not found at '{_hookDllPath}'. Build Cadence.Hook first.");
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
                : NativeDllInjector.TryOpenHookReadLockStream(_hookDllPath);

            string? currentHash = _useCustomHashProvider
                ? _computeFileSha256(_hookDllPath)
                : (hookLockStream is not null ? NativeDllInjector.ComputeStreamSha256(hookLockStream) : null);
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
                        : NativeDllInjector.TryInjectDll(_logger, pid, startTicks, normalized, expectedExePath, _hookDllPath, out error);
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

    internal static bool IsReparsePointPath(string path) =>
        NativeDllInjector.IsReparsePointPath(path);

    internal static bool VerifyOpenedProcessIdentity(
        long expectedStartTimeUtcTicks,
        long? actualStartTimeUtcTicks,
        string expectedExeName,
        string? expectedExePath,
        string? actualImagePath,
        out string error) =>
        NativeDllInjector.VerifyOpenedProcessIdentity(
            expectedStartTimeUtcTicks,
            actualStartTimeUtcTicks,
            expectedExeName,
            expectedExePath,
            actualImagePath,
            out error);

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
}
