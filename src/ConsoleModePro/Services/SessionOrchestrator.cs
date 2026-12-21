using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public enum SessionState
{
    Idle,
    ActiveAuto,
    ActiveManual
}

public sealed class SessionOrchestrator : IDisposable
{
    private readonly IDisplayService _displayService;
    private readonly INativeEngineService _nativeEngine;
    private readonly IProcessWatcher _processWatcher;
    private readonly IVrrProvider _vrrProvider;
    private readonly IConfigStore _configStore;
    private readonly IAppLogger _logger;
    private readonly Func<DateTime> _bootTimestampProvider;
    private readonly IProcessOptimizer? _processOptimizer;
    private readonly IUpscalerManager? _upscalerManager;
    private readonly object _sync = new();

    private SessionState _state = SessionState.Idle;
    private GameProfile? _activeProfile;
    private string _activeHzLabel = string.Empty;
    private string _statusMessage = "Idle — waiting for a game.";
    private uint _lastProcessedOverlaySeq;
    private uint _activeTargetPid;
    private StabilityOptimizationFlags _activeOptimizationFlags = StabilityOptimizationFlags.None;
    private TargetFpsMode? _effectiveRuntimeFpsMode;
    private uint _manualOverrideSequence;
    private bool _hasActiveOverlayOverride;
    private TargetFpsMode _overlayBaselineFpsMode;
    private int _overlayBaselineCustomFps;
    private NativePacingMode _overlayBaselinePacingMode;
    private bool _disposed;

    public SessionOrchestrator(
        IDisplayService displayService,
        INativeEngineService nativeEngine,
        IProcessWatcher processWatcher,
        IVrrProvider vrrProvider,
        IConfigStore configStore,
        IAppLogger? logger = null,
        Func<DateTime>? bootTimestampProvider = null,
        IProcessOptimizer? processOptimizer = null,
        IUpscalerManager? upscalerManager = null)
    {
        _displayService = displayService;
        _nativeEngine = nativeEngine;
        _processWatcher = processWatcher;
        _vrrProvider = vrrProvider;
        _configStore = configStore;
        _logger = logger ?? NullAppLogger.Instance;
        _bootTimestampProvider = bootTimestampProvider ?? GetDefaultBootTimestampUtc;
        _processOptimizer = processOptimizer;
        _upscalerManager = upscalerManager;

        _processWatcher.ProfileProcessStarted += OnWatchedProcessStarted;
        _processWatcher.ProfileProcessExited += OnWatchedProcessExited;
        _processWatcher.ProfileProcessInstanceChanged += OnWatchedProcessInstanceChanged;
    }

    private static DateTime GetDefaultBootTimestampUtc()
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                // SystemTimeOfDayInformation (class 3) returns the kernel BootTime FILETIME
                // which remains invariant across S3 Sleep and S4 Hibernate (unlike TickCount64).
                var info = new SystemTimeOfDayInformation();
                int status = NtQuerySystemInformation(
                    SystemTimeOfDayInformationClass,
                    ref info,
                    System.Runtime.InteropServices.Marshal.SizeOf<SystemTimeOfDayInformation>(),
                    out _);
                if (status == 0 && info.BootTime > 0)
                {
                    return DateTime.FromFileTimeUtc(info.BootTime);
                }
            }
            catch
            {
                // Fall back to TickCount64 estimate below.
            }
        }

        return DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);
    }

    private const int SystemTimeOfDayInformationClass = 3;

    [System.Runtime.InteropServices.StructLayout(System.Runtime.InteropServices.LayoutKind.Sequential)]
    private struct SystemTimeOfDayInformation
    {
        public long BootTime;
        public long CurrentTime;
        public long TimeZoneBias;
        public uint TimeZoneId;
        public uint Reserved;
        public ulong BootTimeBias;
        public ulong SleepTimeBias;
    }

    [System.Runtime.InteropServices.DllImport("ntdll.dll")]
    private static extern int NtQuerySystemInformation(
        int systemInformationClass,
        ref SystemTimeOfDayInformation systemInformation,
        int systemInformationLength,
        out int returnLength);

    public event Action<SessionState, string>? StateChanged;

    public SessionState State
    {
        get { lock (_sync) return _state; }
    }

    public GameProfile? ActiveProfile
    {
        get { lock (_sync) return _activeProfile?.Clone(); }
    }

    public string StatusMessage
    {
        get { lock (_sync) return _statusMessage; }
    }

    public uint ActiveTargetPid
    {
        get { lock (_sync) return _activeTargetPid; }
    }

    public StabilityOptimizationFlags ActiveOptimizationFlags
    {
        get { lock (_sync) return _activeOptimizationFlags; }
    }

    public TargetFpsMode? EffectiveRuntimeFpsMode
    {
        get { lock (_sync) return _effectiveRuntimeFpsMode; }
    }

    public uint ManualOverrideSequence
    {
        get { lock (_sync) return _manualOverrideSequence; }
    }

    public void SyncWatchedProcesses()
    {
        lock (_sync)
        {
            SyncWatchedProcessesLocked();
        }
    }

    private void SyncWatchedProcessesLocked()
    {
        AppConfig config = _configStore.LoadConfig();
        List<string> exes = config.Profiles
            .Where(p => p.AutoApply && p.TargetFpsMode != TargetFpsMode.Off && !_nativeEngine.IsProtectedExecutable(p.ExeName))
            .Select(p => NativeEngineService.NormalizeExeName(p.ExeName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

        if (_state != SessionState.Idle && _activeProfile is not null)
        {
            string activeExe = NativeEngineService.NormalizeExeName(_activeProfile.ExeName);
            if (!string.IsNullOrWhiteSpace(activeExe) &&
                !_nativeEngine.IsProtectedExecutable(activeExe) &&
                !exes.Contains(activeExe, StringComparer.OrdinalIgnoreCase))
            {
                exes.Add(activeExe);
            }
        }

        _processWatcher.UpdateWatchedExecutables(exes);
    }

    public void RecoverIfNeeded()
    {
        RecoveryState? recovery = _configStore.LoadRecoveryState();
        if (recovery is null)
        {
            return;
        }

        _logger.Warn("Orchestrator", $"Found unclean recovery state for '{recovery.ActiveExeName}'. Restoring...");

        if (recovery.NativeEngineWasActive)
        {
            _nativeEngine.ClearActiveConfig();
        }

        bool isFromPreviousBoot = false;
        if (recovery.BootTimestampUtc.HasValue)
        {
            DateTime currentBootUtc = _bootTimestampProvider();
            if (Math.Abs((currentBootUtc - recovery.BootTimestampUtc.Value).TotalSeconds) > 60.0)
            {
                isFromPreviousBoot = true;
                _logger.Warn(
                    "Orchestrator",
                    $"Recovery state for '{recovery.ActiveExeName}' is from a previous OS boot (saved={recovery.BootTimestampUtc.Value:O}, current={currentBootUtc:O}); skipping refresh-rate switch while still restoring persistent GPU VRR state if needed.");
            }
        }

        bool displayRestored = true;
        if (!isFromPreviousBoot && recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
        {
            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!string.IsNullOrWhiteSpace(recovery.DisplayDeviceName) &&
                !string.IsNullOrWhiteSpace(caps.DeviceName) &&
                !string.Equals(recovery.DisplayDeviceName, caps.DeviceName, StringComparison.OrdinalIgnoreCase))
            {
                _logger.Warn(
                    "Orchestrator",
                    $"Skipping refresh-rate recovery for '{recovery.ActiveExeName}': primary display changed from '{recovery.DisplayDeviceName}' to '{caps.DeviceName}'.");
            }
            else if (!recovery.AppliedRefreshRateHz.HasValue ||
                     DisplayService.IsMatchingOrNtscAliasHz(recovery.AppliedRefreshRateHz.Value, caps.CurrentRefreshRateHz))
            {
                displayRestored = _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
            }
        }

        // Hardware VRR settings (NVAPI / ADLX) persist across OS reboots, so restore them even
        // when the recovery file came from a previous boot session.
        if (recovery.VrrWasChanged && _vrrProvider.IsSupported)
        {
            _vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled);
        }

        if (displayRestored)
        {
            _configStore.ClearRecoveryState();
        }
    }

    public bool ActivateProfile(GameProfile profile, bool isManual)
    {
        if (profile is null)
        {
            return false;
        }

        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (_nativeEngine.IsProtectedExecutable(exeName))
        {
            SetIdleMessage($"Blocked protected executable '{exeName}'.");
            return false;
        }

        if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SetIdleMessage($"Profile '{profile.DisplayName}' is set to Off.");
            return false;
        }

        lock (_sync)
        {
            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
            {
                SetState(SessionState.Idle, null, $"Display does not support {profile.TargetFpsMode} ({profile.SyncStrategy}).");
                return false;
            }

            int? targetHz = profile.SyncStrategy == SyncStrategy.Vrr
                ? caps.GetBestVrrCeilingHz(profile.TargetFpsMode, profile.CustomTargetFps)
                : caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);
            int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
            RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
                profile,
                activeHz,
                caps.GetTargetRationalFps(profile.TargetFpsMode, profile.CustomTargetFps, targetHz));
            uint targetSyncInterval = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                ? DisplayCapabilities.ComputeFixedSyncInterval(profile.TargetFpsMode, activeHz, profile.CustomTargetFps)
                : 0u;

            AppConfig config = _configStore.LoadConfig();
            bool managedFg = _upscalerManager?.InspectGame(profile).HasManagedFrameGenDll == true;
            NativeFeatureFlags flags = BuildFeatureFlags(profile, config.Global, managedFg);

            bool needsHzChange = targetHz.HasValue && targetHz.Value != caps.CurrentRefreshRateHz;
            bool desiredVrr = (profile.SyncStrategy == SyncStrategy.Vrr);
            bool originalVrr = _vrrProvider.IsSupported && _vrrProvider.IsVrrEnabled();
            bool needsVrrChange = _vrrProvider.IsSupported && (originalVrr != desiredVrr);

            var recovery = new RecoveryState
            {
                OriginalRefreshRateHz = caps.CurrentRefreshRateHz,
                AppliedRefreshRateHz = needsHzChange ? targetHz : null,
                ActiveExeName = exeName,
                RefreshRateWasChanged = needsHzChange,
                NativeEngineWasActive = true,
                VrrWasChanged = needsVrrChange,
                OriginalVrrEnabled = originalVrr,
                SavedAtUtc = DateTime.UtcNow,
                BootTimestampUtc = _bootTimestampProvider(),
                DisplayDeviceName = caps.DeviceName
            };
            _configStore.SaveRecoveryStateAtomic(recovery);

            NativeAttachResult attachResult = _nativeEngine.AttachAndConfigure(
                exeName,
                rationalFps,
                profile.PacingMode,
                flags,
                expectedExePath: profile.ExePath,
                targetSyncInterval: targetSyncInterval);

            if (!attachResult.Succeeded)
            {
                _nativeEngine.ClearActiveConfig();
                _configStore.ClearRecoveryState();
                SetState(SessionState.Idle, null, $"Native Engine Warning: {attachResult.Message}");
                return false;
            }

            if (needsHzChange && targetHz.HasValue)
            {
                if (!_displayService.SetRefreshRate(targetHz.Value))
                {
                    recovery.RefreshRateWasChanged = false;
                    recovery.AppliedRefreshRateHz = null;
                    _configStore.SaveRecoveryStateAtomic(recovery);
                    _logger.Warn("Orchestrator", $"Could not switch display to {targetHz.Value}Hz; continuing with native frame pacing.");
                }
                else
                {
                    // Re-query live display timing after switching Hz so NTSC TVs reporting nominal 60/120Hz
                    // but running 59.94/119.88Hz get exact rational pacing (59.94 / 39.96 / 29.97 FPS).
                    DisplayCapabilities postSwitchCaps = _displayService.GetPrimaryDisplayCapabilities();
                    int postHz = postSwitchCaps.CurrentRefreshRateHz > 0 ? postSwitchCaps.CurrentRefreshRateHz : targetHz.Value;
                    RationalFps exactPostFps = ApplyVrrSafeCapIfEnabled(
                        profile,
                        postHz,
                        postSwitchCaps.GetTargetRationalFps(
                            profile.TargetFpsMode,
                            profile.CustomTargetFps,
                            postHz));
                    uint postSyncInterval = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                        ? DisplayCapabilities.ComputeFixedSyncInterval(profile.TargetFpsMode, postHz, profile.CustomTargetFps)
                        : 0u;
                    if (exactPostFps != rationalFps || postSyncInterval != targetSyncInterval)
                    {
                        rationalFps = exactPostFps;
                        targetSyncInterval = postSyncInterval;
                        _nativeEngine.UpdateActiveConfig(rationalFps, profile.PacingMode, flags, targetSyncInterval);
                    }
                }
            }

            if (needsVrrChange && !_vrrProvider.TrySetVrrEnabled(desiredVrr))
            {
                recovery.VrrWasChanged = false;
                _configStore.SaveRecoveryStateAtomic(recovery);
                _logger.Warn("Orchestrator", $"Could not toggle hardware VRR to {desiredVrr}.");
            }

            _activeTargetPid = attachResult.TargetPid;
            _activeOptimizationFlags = StabilityOptimizationFlags.None;
            _effectiveRuntimeFpsMode = profile.TargetFpsMode;
            _hasActiveOverlayOverride = false;
            if (profile.OptimizeCpuScheduling && _processOptimizer is not null && _activeTargetPid != 0)
            {
                ProcessOptimizationResult opt = _processOptimizer.Apply(_activeTargetPid, exeName);
                _activeOptimizationFlags = opt.Flags;
            }

            _lastProcessedOverlaySeq = 0;
            _activeHzLabel = targetHz.HasValue ? $"{targetHz.Value}Hz" : "VRR";
            string fpsLabel = rationalFps.Denominator == 1
                ? $"{rationalFps.Numerator} FPS"
                : $"{rationalFps.EffectiveFps:0.00} FPS";

            SessionState newState = isManual ? SessionState.ActiveManual : SessionState.ActiveAuto;
            SetState(newState, profile.Clone(), $"Active: {profile.DisplayName} ({fpsLabel} @ {_activeHzLabel})");
            SyncWatchedProcessesLocked();
            return true;
        }
    }

    /// <summary>
    /// Launches the profile's game via <paramref name="launcher"/>, waits for its process to appear,
    /// then injects the native hook. If the auto-apply watcher attaches first, that session is reused.
    /// </summary>
    public async Task<bool> LaunchAndActivateAsync(
        GameProfile profile,
        IGameLauncher launcher,
        TimeSpan timeout,
        CancellationToken cancellationToken = default,
        TimeSpan? pollInterval = null,
        TimeSpan? autoApplyGrace = null)
    {
        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (_nativeEngine.IsProtectedExecutable(exeName))
        {
            SetIdleMessage($"Blocked protected executable '{exeName}'.");
            return false;
        }

        if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SetIdleMessage($"Profile '{profile.DisplayName}' is set to Off.");
            return false;
        }

        if (State != SessionState.Idle)
        {
            _logger.Warn("Launcher", "A session is already active; deactivate it before launching another game.");
            return false;
        }

        _logger.Info("Launcher", $"Launching {profile.DisplayName} ({exeName})...");
        GameLaunchResult launch = launcher.Launch(profile);
        if (!launch.Succeeded)
        {
            SetIdleMessage($"Launch failed: {launch.Message}");
            return false;
        }

        TimeSpan poll = pollInterval ?? TimeSpan.FromMilliseconds(75);
        // Attach immediately on launch unless a test/caller supplies a custom grace window.
        TimeSpan grace = autoApplyGrace ?? TimeSpan.Zero;
        DateTime deadline = DateTime.UtcNow + timeout;
        DateTime? firstSeenUtc = null;

        while (DateTime.UtcNow < deadline)
        {
            cancellationToken.ThrowIfCancellationRequested();

            lock (_sync)
            {
                if (_state != SessionState.Idle)
                {
                    bool sameGame = _activeProfile is not null && string.Equals(
                        NativeEngineService.NormalizeExeName(_activeProfile.ExeName), exeName, StringComparison.OrdinalIgnoreCase);
                    _logger.Info("Launcher", sameGame
                        ? $"{exeName} was attached by auto-apply."
                        : "Another session became active while waiting for launch.");
                    return sameGame;
                }
            }

            if (launcher.IsProcessRunning(exeName))
            {
                firstSeenUtc ??= DateTime.UtcNow;
                if (DateTime.UtcNow - firstSeenUtc.Value >= grace)
                {
                    lock (_sync)
                    {
                        if (_state != SessionState.Idle)
                        {
                            continue;
                        }

                        _logger.Info("Launcher", $"{exeName} detected — injecting native hook.");
                        return ActivateProfile(profile, isManual: !profile.AutoApply);
                    }
                }
            }

            await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
        }

        SetIdleMessage($"Timed out waiting for {exeName} to start.");
        return false;
    }

    /// <summary>Publishes an Idle status message without clobbering a session that became active concurrently.</summary>
    private void SetIdleMessage(string message)
    {
        lock (_sync)
        {
            if (_state == SessionState.Idle)
            {
                SetState(SessionState.Idle, null, message);
            }
        }
    }

    public void Deactivate()
    {
        lock (_sync)
        {
            if (_activeTargetPid != 0 && _processOptimizer is not null)
            {
                _processOptimizer.Restore(_activeTargetPid);
            }

            _nativeEngine.ClearActiveConfig();

            RecoveryState? recovery = _configStore.LoadRecoveryState();
            AppConfig config = _configStore.LoadConfig();

            if (recovery is not null &&
                recovery.RefreshRateWasChanged &&
                recovery.OriginalRefreshRateHz > 0 &&
                config.Global.RestoreRefreshRateOnExit)
            {
                _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
            }

            if (recovery is not null && recovery.VrrWasChanged && _vrrProvider.IsSupported)
            {
                _vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled);
            }

            _configStore.ClearRecoveryState();
            _lastProcessedOverlaySeq = 0;
            _activeTargetPid = 0;
            _activeOptimizationFlags = StabilityOptimizationFlags.None;
            _effectiveRuntimeFpsMode = null;
            _hasActiveOverlayOverride = false;
            _activeHzLabel = string.Empty;
            SetState(SessionState.Idle, null, "Idle — desktop restored.");
            SyncWatchedProcessesLocked();
        }
    }

    public bool UpdateActiveProfileIfMatching(GameProfile updatedProfile)
    {
        if (updatedProfile is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return false;
            }

            string activeExe = NativeEngineService.NormalizeExeName(_activeProfile.ExeName);
            string updatedExe = NativeEngineService.NormalizeExeName(updatedProfile.ExeName);
            if (!string.Equals(activeExe, updatedExe, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (updatedProfile.TargetFpsMode == TargetFpsMode.Off)
            {
                Deactivate();
                return true;
            }

            // If the user adjusted FPS/pacing from the in-game overlay (session-only) and later
            // toggled an unrelated UI setting in MainWindow (e.g. CPU scheduling or HUD mode),
            // preserve the active overlay override instead of clobbering it with stale UI values.
            GameProfile effectiveProfile = updatedProfile.Clone();
            bool preserveOverlayOverride = _hasActiveOverlayOverride &&
                                           updatedProfile.TargetFpsMode == _overlayBaselineFpsMode &&
                                           updatedProfile.CustomTargetFps == _overlayBaselineCustomFps &&
                                           updatedProfile.PacingMode == _overlayBaselinePacingMode &&
                                           updatedProfile.SyncStrategy == _activeProfile.SyncStrategy;

            if (preserveOverlayOverride)
            {
                effectiveProfile.TargetFpsMode = _activeProfile.TargetFpsMode;
                effectiveProfile.CustomTargetFps = _activeProfile.CustomTargetFps;
                effectiveProfile.PacingMode = _activeProfile.PacingMode;
            }
            else if (_hasActiveOverlayOverride)
            {
                _hasActiveOverlayOverride = false;
            }

            bool targetChanged = !preserveOverlayOverride &&
                                 (effectiveProfile.TargetFpsMode != _activeProfile.TargetFpsMode ||
                                  effectiveProfile.CustomTargetFps != _activeProfile.CustomTargetFps ||
                                  effectiveProfile.SyncStrategy != _activeProfile.SyncStrategy);
            bool autoTierDisabled = !preserveOverlayOverride &&
                                    !effectiveProfile.EnableSmartAutoTier &&
                                    _effectiveRuntimeFpsMode.HasValue &&
                                    _effectiveRuntimeFpsMode.Value != effectiveProfile.TargetFpsMode;

            TargetFpsMode effectiveMode = (targetChanged || autoTierDisabled)
                ? effectiveProfile.TargetFpsMode
                : (_effectiveRuntimeFpsMode ?? effectiveProfile.TargetFpsMode);

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(effectiveProfile.TargetFpsMode, effectiveProfile.SyncStrategy))
            {
                return false;
            }

            int? targetHz = (targetChanged || autoTierDisabled)
                ? caps.GetBestRefreshRateHz(effectiveProfile.TargetFpsMode, effectiveProfile.SyncStrategy)
                : (effectiveProfile.SyncStrategy == SyncStrategy.Vrr
                    ? null
                    : (DisplayCapabilities.Is30Multiple(caps.CurrentRefreshRateHz) || DisplayCapabilities.Is40Multiple(caps.CurrentRefreshRateHz)
                        ? caps.CurrentRefreshRateHz
                        : caps.GetBestRefreshRateHz(effectiveMode, effectiveProfile.SyncStrategy)));

            int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
            RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
                effectiveProfile,
                activeHz,
                caps.GetTargetRationalFps(
                    effectiveMode,
                    effectiveProfile.CustomTargetFps,
                    targetHz));
            uint targetSyncInterval = effectiveProfile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                ? DisplayCapabilities.ComputeFixedSyncInterval(effectiveMode, activeHz, effectiveProfile.CustomTargetFps)
                : 0u;

            GlobalSettings global = _configStore.LoadConfig().Global;
            bool managedFg = _upscalerManager?.InspectGame(effectiveProfile).HasManagedFrameGenDll == true;
            NativeFeatureFlags flags = BuildFeatureFlags(effectiveProfile, global, managedFg);

            if (!_nativeEngine.UpdateActiveConfig(
                    rationalFps,
                    effectiveProfile.PacingMode,
                    flags,
                    targetSyncInterval))
            {
                return false;
            }

            if (_processOptimizer is not null && _activeTargetPid != 0)
            {
                if (effectiveProfile.OptimizeCpuScheduling && _activeOptimizationFlags == StabilityOptimizationFlags.None)
                {
                    ProcessOptimizationResult opt = _processOptimizer.Apply(_activeTargetPid, updatedExe);
                    _activeOptimizationFlags = opt.Flags;
                }
                else if (!effectiveProfile.OptimizeCpuScheduling && _activeOptimizationFlags != StabilityOptimizationFlags.None)
                {
                    _processOptimizer.Restore(_activeTargetPid);
                    _activeOptimizationFlags = StabilityOptimizationFlags.None;
                }
            }

            _effectiveRuntimeFpsMode = effectiveMode;
            if (targetChanged)
            {
                _manualOverrideSequence++;
            }

            if (_vrrProvider.IsSupported)
            {
                bool desiredVrr = (effectiveProfile.SyncStrategy == SyncStrategy.Vrr);
                bool currentVrr = _vrrProvider.IsVrrEnabled();
                if (currentVrr != desiredVrr)
                {
                    RecoveryState? recovery = _configStore.LoadRecoveryState();
                    if (recovery is not null && !recovery.VrrWasChanged)
                    {
                        recovery.OriginalVrrEnabled = currentVrr;
                        recovery.VrrWasChanged = true;
                        _configStore.SaveRecoveryStateAtomic(recovery);
                    }
                    _vrrProvider.TrySetVrrEnabled(desiredVrr);
                }
            }

            _activeHzLabel = targetHz.HasValue ? $"{targetHz.Value}Hz" : "VRR";
            string fpsLabel = rationalFps.IsUncapped
                ? "Uncapped"
                : rationalFps.Denominator == 1
                    ? $"{rationalFps.Numerator} FPS"
                    : $"{rationalFps.EffectiveFps:0.00} FPS";

            string prefix = preserveOverlayOverride
                ? "Active (Overlay)"
                : (effectiveMode == effectiveProfile.TargetFpsMode ? "Active" : "Active (Auto-Tier)");
            SetState(_state, effectiveProfile, $"{prefix}: {effectiveProfile.DisplayName} ({fpsLabel} @ {_activeHzLabel})");
            return true;
        }
    }

    public bool SyncFromOverlayIfChanged(NativeEngineStatus status)
    {
        OverlayOverrideSnapshot? over = status.LatestOverlayOverride;
        if (over is null)
        {
            return false;
        }

        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return false;
            }

            if (over.CommandSequence <= _lastProcessedOverlaySeq)
            {
                return false;
            }

            if (!_hasActiveOverlayOverride)
            {
                _overlayBaselineFpsMode = _activeProfile.TargetFpsMode;
                _overlayBaselineCustomFps = _activeProfile.CustomTargetFps;
                _overlayBaselinePacingMode = _activeProfile.PacingMode;
                _hasActiveOverlayOverride = true;
            }

            _lastProcessedOverlaySeq = over.CommandSequence;
            _activeProfile.PacingMode = over.PacingMode;

            string fpsLabel;
            if (over.TargetFps.IsUncapped)
            {
                _activeProfile.TargetFpsMode = TargetFpsMode.Off;
                fpsLabel = "Uncapped";
            }
            else
            {
                double eff = over.TargetFps.EffectiveFps;
                if (Math.Abs(eff - 60.0) < 0.15)
                {
                    _activeProfile.TargetFpsMode = TargetFpsMode.Performance60;
                }
                else if (Math.Abs(eff - 40.0) < 0.15)
                {
                    _activeProfile.TargetFpsMode = TargetFpsMode.Balanced40;
                }
                else if (Math.Abs(eff - 30.0) < 0.15)
                {
                    _activeProfile.TargetFpsMode = TargetFpsMode.Cinematic30;
                }
                else
                {
                    _activeProfile.TargetFpsMode = TargetFpsMode.Custom;
                    _activeProfile.CustomTargetFps = Math.Clamp((int)Math.Round(eff), 15, 360);
                }

                fpsLabel = over.TargetFps.Denominator == 1
                    ? $"{over.TargetFps.Numerator} FPS"
                    : $"{eff:0.00} FPS";
            }

            _effectiveRuntimeFpsMode = _activeProfile.TargetFpsMode;
            _manualOverrideSequence++;

            string hzText = string.IsNullOrWhiteSpace(_activeHzLabel) ? "Active" : _activeHzLabel;
            SetState(_state, _activeProfile.Clone(), $"Active (Overlay): {_activeProfile.DisplayName} ({fpsLabel} @ {hzText})");
            return true;
        }
    }

    public bool ApplyRuntimeAutoTier(TargetFpsMode newTier, out string statusLabel)
    {
        statusLabel = string.Empty;
        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return false;
            }

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            int? activeHz = _activeProfile.SyncStrategy == SyncStrategy.Vrr
                ? null
                : (DisplayCapabilities.Is30Multiple(caps.CurrentRefreshRateHz) || DisplayCapabilities.Is40Multiple(caps.CurrentRefreshRateHz)
                    ? caps.CurrentRefreshRateHz
                    : null);
            int resolvedHz = activeHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);

            RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
                _activeProfile,
                resolvedHz,
                caps.GetTargetRationalFps(newTier, _activeProfile.CustomTargetFps, activeHz));
            uint targetSyncInterval = _activeProfile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                ? DisplayCapabilities.ComputeFixedSyncInterval(newTier, resolvedHz, _activeProfile.CustomTargetFps)
                : 0u;
            GlobalSettings global = _configStore.LoadConfig().Global;
            bool managedFg = _upscalerManager?.InspectGame(_activeProfile).HasManagedFrameGenDll == true;
            NativeFeatureFlags flags = BuildFeatureFlags(_activeProfile, global, managedFg);

            if (!_nativeEngine.UpdateActiveConfig(rationalFps, _activeProfile.PacingMode, flags, targetSyncInterval))
            {
                return false;
            }

            _effectiveRuntimeFpsMode = newTier;
            string fpsLabel = rationalFps.Denominator == 1
                ? $"{rationalFps.Numerator} FPS"
                : $"{rationalFps.EffectiveFps:0.00} FPS";
            string hzText = string.IsNullOrWhiteSpace(_activeHzLabel) ? "Active" : _activeHzLabel;
            statusLabel = $"{fpsLabel} @ {hzText}";

            string prefix = newTier == _activeProfile.TargetFpsMode ? "Active" : "Active (Auto-Tier)";
            SetState(_state, _activeProfile.Clone(), $"{prefix}: {_activeProfile.DisplayName} ({statusLabel})");
            return true;
        }
    }

    public bool RefreshActiveGlobalSettings()
    {
        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return false;
            }

            GlobalSettings global = _configStore.LoadConfig().Global;
            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            TargetFpsMode effectiveMode = _effectiveRuntimeFpsMode ?? _activeProfile.TargetFpsMode;
            int? targetHz = _activeProfile.SyncStrategy == SyncStrategy.Vrr
                ? null
                : caps.GetBestRefreshRateHz(effectiveMode, _activeProfile.SyncStrategy);
            int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
            RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
                _activeProfile,
                activeHz,
                caps.GetTargetRationalFps(
                    effectiveMode,
                    _activeProfile.CustomTargetFps,
                    targetHz));
            uint targetSyncInterval = _activeProfile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                ? DisplayCapabilities.ComputeFixedSyncInterval(effectiveMode, activeHz, _activeProfile.CustomTargetFps)
                : 0u;

            bool managedFg = _upscalerManager?.InspectGame(_activeProfile).HasManagedFrameGenDll == true;
            NativeFeatureFlags flags = BuildFeatureFlags(_activeProfile, global, managedFg);
            return _nativeEngine.UpdateActiveConfig(
                rationalFps,
                _activeProfile.PacingMode,
                flags,
                targetSyncInterval);
        }
    }

    private static RationalFps ApplyVrrSafeCapIfEnabled(GameProfile profile, int activeHz, RationalFps rawFps)
    {
        if (!profile.EnableVrrSafeCap || profile.SyncStrategy != SyncStrategy.Vrr || activeHz <= 0 || rawFps.IsUncapped)
        {
            return rawFps;
        }

        int safeCap = DisplayCapabilities.ComputeVrrSafeCapFps(activeHz);
        if (rawFps.EffectiveFps >= safeCap)
        {
            return new RationalFps((uint)safeCap, 1);
        }

        return rawFps;
    }

    public static NativeFeatureFlags BuildFeatureFlags(
        GameProfile profile,
        GlobalSettings global,
        bool managedFrameGenDeployed = false)
    {
        NativeFeatureFlags flags = NativeFeatureFlags.None;
        if (profile.ForceFlipModel)
        {
            flags |= NativeFeatureFlags.ForceFlipModel;
        }

        if (profile.AllowTearing)
        {
            flags |= NativeFeatureFlags.AllowTearing;
        }

        if (profile.EnableGpuFencePacing)
        {
            flags |= NativeFeatureFlags.FlagGpuFencePacing;
        }

        if (profile.SyncStrategy == SyncStrategy.Vrr)
        {
            flags |= NativeFeatureFlags.FlagVrrMode;
        }

        if (profile.EnableFrameGenCoordination || managedFrameGenDeployed)
        {
            flags |= NativeFeatureFlags.FlagFrameGenAware;
        }

        if (global.EnableInGameOverlay && profile.EnableOverlay)
        {
            flags |= NativeFeatureFlags.EnableOverlay;
            switch (profile.DefaultOverlayHudMode)
            {
                case NativeOverlayHudMode.Hidden:
                    flags |= NativeFeatureFlags.OverlayStartHidden;
                    break;
                case NativeOverlayHudMode.Graph:
                    flags |= NativeFeatureFlags.OverlayGraphMode;
                    break;
            }
        }

        return flags;
    }

    private void OnWatchedProcessStarted(object? sender, string exeName)
    {
        lock (_sync)
        {
            if (_state != SessionState.Idle)
            {
                return;
            }

            AppConfig config = _configStore.LoadConfig();
            GameProfile? match = config.Profiles.FirstOrDefault(p =>
                p.AutoApply &&
                string.Equals(
                    NativeEngineService.NormalizeExeName(p.ExeName),
                    NativeEngineService.NormalizeExeName(exeName),
                    StringComparison.OrdinalIgnoreCase));

            if (match is not null)
            {
                ActivateProfile(match, isManual: false);
            }
        }
    }

    private void OnWatchedProcessExited(object? sender, string exeName)
    {
        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return;
            }

            if (string.Equals(
                NativeEngineService.NormalizeExeName(_activeProfile.ExeName),
                NativeEngineService.NormalizeExeName(exeName),
                StringComparison.OrdinalIgnoreCase))
            {
                Deactivate();
            }
        }
    }

    private void OnWatchedProcessInstanceChanged(object? sender, string exeName)
    {
        lock (_sync)
        {
            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return;
            }

            string activeExe = NativeEngineService.NormalizeExeName(_activeProfile.ExeName);
            string changedExe = NativeEngineService.NormalizeExeName(exeName);
            if (!string.Equals(activeExe, changedExe, StringComparison.OrdinalIgnoreCase))
            {
                return;
            }

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            TargetFpsMode effectiveMode = _effectiveRuntimeFpsMode ?? _activeProfile.TargetFpsMode;
            int? targetHz = _activeProfile.SyncStrategy == SyncStrategy.Vrr
                ? null
                : (DisplayCapabilities.Is30Multiple(caps.CurrentRefreshRateHz) || DisplayCapabilities.Is40Multiple(caps.CurrentRefreshRateHz)
                    ? caps.CurrentRefreshRateHz
                    : caps.GetBestRefreshRateHz(effectiveMode, _activeProfile.SyncStrategy));

            int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
            RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
                _activeProfile,
                activeHz,
                caps.GetTargetRationalFps(
                    effectiveMode,
                    _activeProfile.CustomTargetFps,
                    targetHz));
            uint targetSyncInterval = _activeProfile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
                ? DisplayCapabilities.ComputeFixedSyncInterval(effectiveMode, activeHz, _activeProfile.CustomTargetFps)
                : 0u;
            GlobalSettings global = _configStore.LoadConfig().Global;
            bool managedFg = _upscalerManager?.InspectGame(_activeProfile).HasManagedFrameGenDll == true;
            NativeFeatureFlags flags = BuildFeatureFlags(_activeProfile, global, managedFg);

            NativeAttachResult attachResult = _nativeEngine.AttachAndConfigure(
                activeExe,
                rationalFps,
                _activeProfile.PacingMode,
                flags,
                expectedExePath: _activeProfile.ExePath,
                targetSyncInterval: targetSyncInterval);

            if (!attachResult.Succeeded)
            {
                _logger.Warn("Orchestrator", $"Failed to re-attach to new '{activeExe}' PID after handoff: {attachResult.Message}");
                return;
            }

            if (_activeTargetPid != 0 && _activeTargetPid != attachResult.TargetPid && _processOptimizer is not null)
            {
                _processOptimizer.Restore(_activeTargetPid);
            }

            _activeTargetPid = attachResult.TargetPid;
            _activeOptimizationFlags = StabilityOptimizationFlags.None;
            if (_activeProfile.OptimizeCpuScheduling && _processOptimizer is not null && _activeTargetPid != 0)
            {
                ProcessOptimizationResult opt = _processOptimizer.Apply(_activeTargetPid, activeExe);
                _activeOptimizationFlags = opt.Flags;
            }

            _logger.Info("Orchestrator", $"Re-attached native hook to new '{activeExe}' instance (PID {_activeTargetPid}).");
        }
    }

    private void SetState(SessionState state, GameProfile? activeProfile, string message)
    {
        _state = state;
        _activeProfile = activeProfile;
        _statusMessage = message;
        StateChanged?.Invoke(state, message);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _processWatcher.ProfileProcessStarted -= OnWatchedProcessStarted;
        _processWatcher.ProfileProcessExited -= OnWatchedProcessExited;
        _processWatcher.ProfileProcessInstanceChanged -= OnWatchedProcessInstanceChanged;
    }
}
