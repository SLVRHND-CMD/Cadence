using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public enum SessionState
{
    Idle,
    ActiveAuto,
    ActiveManual
}

public sealed partial class SessionOrchestrator : IDisposable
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
    private readonly IAudioEndpointService? _audioService;
    private readonly object _sync = new();
    private readonly Queue<(SessionState State, string Message)> _pendingStateNotifications = new();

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
    private string? _environmentPreparedForExe;
    private string _preparedTargetDisplay = string.Empty;
    private int? _preparedTargetHz;
    private int _preparedActiveHz;
    private DisplayCapabilities? _preparedDisplayCaps;
    private readonly int _autoApplyRetryCount;
    private readonly TimeSpan _autoApplyRetryDelay;
    private CancellationTokenSource? _autoApplyRetryCts;
    private string? _autoApplyRetryExe;
    private string? _lastBlockedExeName;
    private string? _lastAttachFailureReason;
    private string _activeTargetDisplayLabel = "Primary Display";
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
        IUpscalerManager? upscalerManager = null,
        IAudioEndpointService? audioService = null,
        int autoApplyRetryCount = 5,
        TimeSpan? autoApplyRetryDelay = null)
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
        _audioService = audioService;
        _autoApplyRetryCount = Math.Max(0, autoApplyRetryCount);
        _autoApplyRetryDelay = autoApplyRetryDelay ?? TimeSpan.FromMilliseconds(1500);

        _processWatcher.ProfileProcessStarted += OnWatchedProcessStarted;
        _processWatcher.ProfileProcessExited += OnWatchedProcessExited;
        _processWatcher.ProfileProcessInstanceChanged += OnWatchedProcessInstanceChanged;
    }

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

    public string? LastBlockedExeName
    {
        get { lock (_sync) return _lastBlockedExeName; }
    }

    public string? LastAttachFailureReason
    {
        get { lock (_sync) return _lastAttachFailureReason; }
    }

    public string ActiveTargetDisplayLabel
    {
        get { lock (_sync) return _activeTargetDisplayLabel; }
    }

    public bool IsVrrProviderSupported
    {
        get { return _vrrProvider.IsSupported; }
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

    public bool ActivateProfile(GameProfile profile, bool isManual)
    {
        if (profile is null)
        {
            return false;
        }

        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (_nativeEngine.IsProtectedExecutable(exeName) ||
            (!string.IsNullOrWhiteSpace(profile.ExePath) && _nativeEngine.IsProtectedExecutable(profile.ExePath)))
        {
            lock (_sync)
            {
                _lastBlockedExeName = string.IsNullOrWhiteSpace(exeName) ? "(empty)" : exeName;
                _lastAttachFailureReason = null;
            }
            SetIdleMessage($"Blocked protected executable '{exeName}'.");
            return false;
        }

        if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SetIdleMessage($"Profile '{profile.DisplayName}' is set to Off.");
            return false;
        }

        bool activated;
        lock (_sync)
        {
            activated = ActivateProfileLocked(profile, exeName, isManual, restoreEnvironmentOnAttachFailure: true);
        }

        FlushStateNotifications();
        return activated;
    }

    private bool ActivateProfileLocked(
        GameProfile profile,
        string exeName,
        bool isManual,
        bool restoreEnvironmentOnAttachFailure)
    {
        bool reusedStaged = string.Equals(_environmentPreparedForExe, exeName, StringComparison.OrdinalIgnoreCase);
        if (!reusedStaged && _environmentPreparedForExe is not null)
        {
            RestoreSessionEnvironmentLocked(restoreRefreshRate: true);
        }

        if (!reusedStaged && !ApplySessionEnvironmentLocked(profile, exeName, out string? envError))
        {
            SetState(SessionState.Idle, null, envError ?? "Display does not support requested mode.");
            return false;
        }

        DisplayCapabilities caps = _preparedDisplayCaps ?? _displayService.GetPrimaryDisplayCapabilities();
        int? targetHz = _preparedTargetHz;
        int activeHz = _preparedActiveHz > 0
            ? _preparedActiveHz
            : (targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz));
        RationalFps rationalFps = ApplyVrrSafeCapIfEnabled(
            profile,
            activeHz,
            caps.GetTargetRationalFps(profile.TargetFpsMode, profile.CustomTargetFps, activeHz > 0 ? activeHz : targetHz));
        uint targetSyncInterval = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh
            ? DisplayCapabilities.ComputeFixedSyncInterval(profile.TargetFpsMode, activeHz, profile.CustomTargetFps)
            : 0u;

        AppConfig config = _configStore.LoadConfig();
        bool managedFg = _upscalerManager?.InspectGame(profile).HasManagedFrameGenDll == true;
        NativeFeatureFlags flags = BuildFeatureFlags(profile, config.Global, managedFg);

        RecoveryState? recovery = _configStore.LoadRecoveryState();
        if (recovery is not null)
        {
            recovery.NativeEngineWasActive = true;
            _configStore.SaveRecoveryStateAtomic(recovery);
        }

        NativeAttachResult attachResult = _nativeEngine.AttachAndConfigure(
            exeName,
            rationalFps,
            profile.PacingMode,
            flags,
            expectedExePath: profile.ExePath,
            targetSyncInterval: targetSyncInterval,
            overlayChordPreset: config.Global.OverlayChordPreset,
            overlayKeyboardHotkey: config.Global.OverlayKeyboardHotkey);

        if (!attachResult.Succeeded)
        {
            _lastAttachFailureReason = string.IsNullOrWhiteSpace(attachResult.Message)
                ? "Native hook attachment failed."
                : attachResult.Message;
            _lastBlockedExeName = null;
            _logger.Warn("Orchestrator", $"Attach failed for '{exeName}': {attachResult.Message}");
            _nativeEngine.ClearActiveConfig();
            if (restoreEnvironmentOnAttachFailure)
            {
                RestoreSessionEnvironmentLocked(restoreRefreshRate: true);
                SetState(SessionState.Idle, null, $"Native Engine Warning: {attachResult.Message}");
            }
            return false;
        }

        CancelAutoApplyRetryLocked();
        _lastBlockedExeName = null;
        _lastAttachFailureReason = null;
        _activeTargetDisplayLabel = FormatDisplayLabel(caps, activeHz);
        _environmentPreparedForExe = null;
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

    /// <summary>
    /// Stages display/HDR/audio, launches the profile's game via <paramref name="launcher"/>, waits for its
    /// process to appear, then injects the native hook. Rolls back staged environment on failure/timeout/cancel.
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
        if (_nativeEngine.IsProtectedExecutable(exeName) ||
            (!string.IsNullOrWhiteSpace(profile.ExePath) && _nativeEngine.IsProtectedExecutable(profile.ExePath)))
        {
            SetIdleMessage($"Blocked protected executable '{exeName}'.");
            return false;
        }

        if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            SetIdleMessage($"Profile '{profile.DisplayName}' is set to Off.");
            return false;
        }

        bool staged = false;
        bool envFailed = false;
        lock (_sync)
        {
            if (_state != SessionState.Idle)
            {
                _logger.Warn("Launcher", "A session is already active; deactivate it before launching another game.");
                return false;
            }

            if (!ApplySessionEnvironmentLocked(profile, exeName, out string? envError))
            {
                SetState(SessionState.Idle, null, envError ?? "Display does not support requested mode.");
                envFailed = true;
            }
            else
            {
                staged = true;
            }
        }

        if (envFailed)
        {
            FlushStateNotifications();
            return false;
        }

        bool activated = false;
        try
        {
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
                        activated = sameGame;
                        return sameGame;
                    }
                }

                if (launcher.IsProcessRunning(exeName))
                {
                    firstSeenUtc ??= DateTime.UtcNow;
                    if (DateTime.UtcNow - firstSeenUtc.Value >= grace)
                    {
                        bool attachedNow = false;
                        bool skipDelay = false;
                        lock (_sync)
                        {
                            if (_state != SessionState.Idle)
                            {
                                skipDelay = true;
                            }
                            else
                            {
                                _logger.Info("Launcher", $"{exeName} detected — injecting native hook.");
                                if (ActivateProfileLocked(profile, exeName, isManual: !profile.AutoApply, restoreEnvironmentOnAttachFailure: false))
                                {
                                    activated = true;
                                    attachedNow = true;
                                }
                            }
                        }

                        if (!skipDelay)
                        {
                            FlushStateNotifications();
                        }

                        if (attachedNow)
                        {
                            return true;
                        }

                        if (skipDelay)
                        {
                            continue;
                        }

                        TimeSpan retryDelay = pollInterval ?? TimeSpan.FromMilliseconds(500);
                        await Task.Delay(retryDelay, cancellationToken).ConfigureAwait(false);
                        continue;
                    }
                }

                await Task.Delay(poll, cancellationToken).ConfigureAwait(false);
            }

            SetIdleMessage($"Timed out waiting for {exeName} to start.");
            return false;
        }
        finally
        {
            if (staged && !activated)
            {
                lock (_sync)
                {
                    if (_state == SessionState.Idle && _environmentPreparedForExe is not null)
                    {
                        RestoreSessionEnvironmentLocked(restoreRefreshRate: true);
                    }
                }
            }
            FlushStateNotifications();
        }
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

        FlushStateNotifications();
    }

    public void Deactivate()
    {
        lock (_sync)
        {
            DeactivateLocked();
        }

        FlushStateNotifications();
    }

    private void DeactivateLocked()
    {
        CancelAutoApplyRetryLocked();
        if (_activeTargetPid != 0 && _processOptimizer is not null)
        {
            _processOptimizer.Restore(_activeTargetPid);
        }

        _nativeEngine.ClearActiveConfig();

        AppConfig config = _configStore.LoadConfig();
        RestoreSessionEnvironmentLocked(config.Global.RestoreRefreshRateOnExit);
        _lastProcessedOverlaySeq = 0;
        _activeTargetPid = 0;
        _activeOptimizationFlags = StabilityOptimizationFlags.None;
        _effectiveRuntimeFpsMode = null;
        _hasActiveOverlayOverride = false;
        _activeHzLabel = string.Empty;
        SetState(SessionState.Idle, null, "Idle — desktop restored.");
        SyncWatchedProcessesLocked();
    }

    private void SetState(SessionState state, GameProfile? activeProfile, string message)
    {
        _state = state;
        _activeProfile = activeProfile;
        _statusMessage = message;
        _pendingStateNotifications.Enqueue((state, message));
    }

    private void FlushStateNotifications()
    {
        while (true)
        {
            (SessionState State, string Message) next;
            lock (_sync)
            {
                if (_pendingStateNotifications.Count == 0)
                {
                    return;
                }

                next = _pendingStateNotifications.Dequeue();
            }

            StateChanged?.Invoke(next.State, next.Message);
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
            CancelAutoApplyRetryLocked();
        }

        _processWatcher.ProfileProcessStarted -= OnWatchedProcessStarted;
        _processWatcher.ProfileProcessExited -= OnWatchedProcessExited;
        _processWatcher.ProfileProcessInstanceChanged -= OnWatchedProcessInstanceChanged;
    }
}
