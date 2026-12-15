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
    private bool _disposed;

    public SessionOrchestrator(
        IDisplayService displayService,
        INativeEngineService nativeEngine,
        IProcessWatcher processWatcher,
        IVrrProvider vrrProvider,
        IConfigStore configStore,
        IAppLogger? logger = null,
        Func<DateTime>? bootTimestampProvider = null,
        IProcessOptimizer? processOptimizer = null)
    {
        _displayService = displayService;
        _nativeEngine = nativeEngine;
        _processWatcher = processWatcher;
        _vrrProvider = vrrProvider;
        _configStore = configStore;
        _logger = logger ?? NullAppLogger.Instance;
        _bootTimestampProvider = bootTimestampProvider ?? GetDefaultBootTimestampUtc;
        _processOptimizer = processOptimizer;

        _processWatcher.ProfileProcessStarted += OnWatchedProcessStarted;
        _processWatcher.ProfileProcessExited += OnWatchedProcessExited;
    }

    private static DateTime GetDefaultBootTimestampUtc() =>
        DateTime.UtcNow - TimeSpan.FromMilliseconds(Environment.TickCount64);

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
        AppConfig config = _configStore.LoadConfig();
        var exes = config.Profiles
            .Where(p => p.AutoApply && p.TargetFpsMode != TargetFpsMode.Off && !_nativeEngine.IsProtectedExecutable(p.ExeName))
            .Select(p => NativeEngineService.NormalizeExeName(p.ExeName))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();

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

        if (recovery.BootTimestampUtc.HasValue)
        {
            DateTime currentBootUtc = _bootTimestampProvider();
            if (Math.Abs((currentBootUtc - recovery.BootTimestampUtc.Value).TotalSeconds) > 60.0)
            {
                _logger.Warn(
                    "Orchestrator",
                    $"Skipping hardware recovery for '{recovery.ActiveExeName}': recovery state is from a previous OS boot (saved={recovery.BootTimestampUtc.Value:O}, current={currentBootUtc:O}). Clearing stale recovery file.");
                _configStore.ClearRecoveryState();
                return;
            }
        }

        bool displayRestored = true;
        if (recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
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
            else if (!recovery.AppliedRefreshRateHz.HasValue || caps.CurrentRefreshRateHz == recovery.AppliedRefreshRateHz.Value)
            {
                displayRestored = _displayService.SetRefreshRate(recovery.OriginalRefreshRateHz);
            }
        }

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
            SetState(SessionState.Idle, null, $"Blocked protected executable '{exeName}'.");
            return false;
        }

        if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SetState(SessionState.Idle, null, $"Profile '{profile.DisplayName}' is set to Off.");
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

            int? targetHz = caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);
            RationalFps rationalFps = caps.GetTargetRationalFps(profile.TargetFpsMode, profile.CustomTargetFps, targetHz);

            AppConfig config = _configStore.LoadConfig();
            NativeFeatureFlags flags = BuildFeatureFlags(profile, config.Global);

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
                flags);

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
            _activeHzLabel = string.Empty;
            SetState(SessionState.Idle, null, "Idle — desktop restored.");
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

            bool targetChanged = updatedProfile.TargetFpsMode != _activeProfile.TargetFpsMode ||
                                 updatedProfile.CustomTargetFps != _activeProfile.CustomTargetFps ||
                                 updatedProfile.SyncStrategy != _activeProfile.SyncStrategy;
            bool autoTierDisabled = !updatedProfile.EnableSmartAutoTier &&
                                    _effectiveRuntimeFpsMode.HasValue &&
                                    _effectiveRuntimeFpsMode.Value != updatedProfile.TargetFpsMode;

            TargetFpsMode effectiveMode = (targetChanged || autoTierDisabled)
                ? updatedProfile.TargetFpsMode
                : (_effectiveRuntimeFpsMode ?? updatedProfile.TargetFpsMode);

            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            if (!caps.IsModeSupported(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy))
            {
                return false;
            }

            int? targetHz = (targetChanged || autoTierDisabled)
                ? caps.GetBestRefreshRateHz(updatedProfile.TargetFpsMode, updatedProfile.SyncStrategy)
                : (updatedProfile.SyncStrategy == SyncStrategy.Vrr
                    ? null
                    : (DisplayCapabilities.Is30Multiple(caps.CurrentRefreshRateHz) || DisplayCapabilities.Is40Multiple(caps.CurrentRefreshRateHz)
                        ? caps.CurrentRefreshRateHz
                        : caps.GetBestRefreshRateHz(effectiveMode, updatedProfile.SyncStrategy)));

            RationalFps rationalFps = caps.GetTargetRationalFps(
                effectiveMode,
                updatedProfile.CustomTargetFps,
                targetHz);

            GlobalSettings global = _configStore.LoadConfig().Global;
            NativeFeatureFlags flags = BuildFeatureFlags(updatedProfile, global);

            if (!_nativeEngine.UpdateActiveConfig(
                    rationalFps,
                    updatedProfile.PacingMode,
                    flags))
            {
                return false;
            }

            if (_processOptimizer is not null && _activeTargetPid != 0)
            {
                if (updatedProfile.OptimizeCpuScheduling && _activeOptimizationFlags == StabilityOptimizationFlags.None)
                {
                    ProcessOptimizationResult opt = _processOptimizer.Apply(_activeTargetPid, updatedExe);
                    _activeOptimizationFlags = opt.Flags;
                }
                else if (!updatedProfile.OptimizeCpuScheduling && _activeOptimizationFlags != StabilityOptimizationFlags.None)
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
                bool desiredVrr = (updatedProfile.SyncStrategy == SyncStrategy.Vrr);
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
            string fpsLabel = rationalFps.Denominator == 1
                ? $"{rationalFps.Numerator} FPS"
                : $"{rationalFps.EffectiveFps:0.00} FPS";

            string prefix = effectiveMode == updatedProfile.TargetFpsMode ? "Active" : "Active (Auto-Tier)";
            SetState(_state, updatedProfile.Clone(), $"{prefix}: {updatedProfile.DisplayName} ({fpsLabel} @ {_activeHzLabel})");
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

            RationalFps rationalFps = caps.GetTargetRationalFps(newTier, _activeProfile.CustomTargetFps, activeHz);
            GlobalSettings global = _configStore.LoadConfig().Global;
            NativeFeatureFlags flags = BuildFeatureFlags(_activeProfile, global);

            if (!_nativeEngine.UpdateActiveConfig(rationalFps, _activeProfile.PacingMode, flags))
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
            int? targetHz = caps.GetBestRefreshRateHz(effectiveMode, _activeProfile.SyncStrategy);
            RationalFps rationalFps = caps.GetTargetRationalFps(
                effectiveMode,
                _activeProfile.CustomTargetFps,
                targetHz);

            NativeFeatureFlags flags = BuildFeatureFlags(_activeProfile, global);
            return _nativeEngine.UpdateActiveConfig(
                rationalFps,
                _activeProfile.PacingMode,
                flags);
        }
    }

    public static NativeFeatureFlags BuildFeatureFlags(GameProfile profile, GlobalSettings global)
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
            if (_state != SessionState.ActiveAuto || _activeProfile is null)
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
    }
}
