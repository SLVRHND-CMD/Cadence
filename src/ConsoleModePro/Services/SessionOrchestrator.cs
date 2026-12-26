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

    public void RecoverIfNeeded()
    {
        lock (_sync)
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
                        $"Recovery state for '{recovery.ActiveExeName}' is from a previous OS boot (saved={recovery.BootTimestampUtc.Value:O}, current={currentBootUtc:O}); skipping transient refresh-rate switch while still restoring persistent audio, HDR, GPU VRR, and primary-display state if needed.");
                }
            }

            // Audio, HDR, GPU VRR, and primary-display (CDS_UPDATEREGISTRY) settings persist across OS reboots,
            // so restore them in reverse order even when the recovery file came from a previous boot session.
            if (recovery.AudioDeviceWasChanged &&
                !string.IsNullOrWhiteSpace(recovery.OriginalAudioDeviceId) &&
                _audioService is not null)
            {
                if (!_audioService.SetDefaultOutputDevice(recovery.OriginalAudioDeviceId))
                {
                    _logger.Warn("Orchestrator", $"Skipped audio endpoint recovery for '{recovery.ActiveExeName}' (previous output unavailable).");
                }
            }

            if (recovery.HdrWasChanged && !string.IsNullOrWhiteSpace(recovery.HdrDisplayDeviceName))
            {
                if (!_displayService.SetHdrEnabled(recovery.HdrDisplayDeviceName, recovery.OriginalHdrEnabled))
                {
                    _logger.Warn("Orchestrator", $"Skipped HDR recovery on '{recovery.HdrDisplayDeviceName}' (display unavailable or rejected toggle).");
                }
            }

            if (recovery.VrrWasChanged && _vrrProvider.IsSupported)
            {
                if (!_vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled))
                {
                    _logger.Warn("Orchestrator", $"Skipped hardware VRR recovery for '{recovery.ActiveExeName}' (driver rejected toggle).");
                }
            }

            bool displayRestored = true;
            if (!isFromPreviousBoot && recovery.RefreshRateWasChanged && recovery.OriginalRefreshRateHz > 0)
            {
                string? targetDisplay = string.IsNullOrWhiteSpace(recovery.DisplayDeviceName)
                    ? null
                    : recovery.DisplayDeviceName;
                DisplayCapabilities caps = targetDisplay is null
                    ? _displayService.GetPrimaryDisplayCapabilities()
                    : _displayService.GetDisplayCapabilities(targetDisplay);
                if (!string.IsNullOrWhiteSpace(recovery.DisplayDeviceName) &&
                    !string.IsNullOrWhiteSpace(caps.DeviceName) &&
                    !string.Equals(recovery.DisplayDeviceName, caps.DeviceName, StringComparison.OrdinalIgnoreCase))
                {
                    _logger.Warn(
                        "Orchestrator",
                        $"Skipping refresh-rate recovery for '{recovery.ActiveExeName}': display changed from '{recovery.DisplayDeviceName}' to '{caps.DeviceName}'.");
                }
                else if (!recovery.AppliedRefreshRateHz.HasValue ||
                         DisplayService.IsMatchingOrNtscAliasHz(recovery.AppliedRefreshRateHz.Value, caps.CurrentRefreshRateHz))
                {
                    displayRestored = _displayService.SetRefreshRate(targetDisplay, recovery.OriginalRefreshRateHz);
                }
            }

            if (recovery.PrimaryDisplayWasChanged &&
                !string.IsNullOrWhiteSpace(recovery.OriginalPrimaryDisplayDeviceName))
            {
                if (!_displayService.SetPrimaryDisplay(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    _logger.Warn("Orchestrator", $"Skipped primary-display recovery to '{recovery.OriginalPrimaryDisplayDeviceName}' (display disconnected or rejected switch).");
                    displayRestored = false;
                }
            }

            if (displayRestored)
            {
                _configStore.ClearRecoveryState();
            }
        }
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

    private static string FormatDisplayLabel(DisplayCapabilities caps, int activeHz)
    {
        string name = string.IsNullOrWhiteSpace(caps.DeviceName) ? "Primary Display" : caps.DeviceName.Trim();
        int hz = activeHz > 0 ? activeHz : caps.CurrentRefreshRateHz;
        if (caps.Width > 0 && caps.Height > 0 && hz > 0)
        {
            return $"{name} ({caps.Width}x{caps.Height} @ {hz}Hz)";
        }
        return hz > 0 ? $"{name} ({hz}Hz)" : name;
    }

    private string ResolveTargetDisplayDeviceName(GameProfile profile, DisplayCapabilities primaryCaps)
    {
        if (string.IsNullOrWhiteSpace(profile.TargetDisplayDeviceName))
        {
            return primaryCaps.DeviceName;
        }

        IReadOnlyList<DisplayInfo> available = _displayService.GetAvailableDisplays();
        bool found = available.Any(d =>
            string.Equals(d.DeviceName, profile.TargetDisplayDeviceName, StringComparison.OrdinalIgnoreCase));
        if (found)
        {
            return profile.TargetDisplayDeviceName;
        }

        _logger.Warn("Orchestrator", $"Target display '{profile.TargetDisplayDeviceName}' is disconnected; falling back to primary display.");
        return primaryCaps.DeviceName;
    }

    private DisplayCapabilities GetActiveTargetDisplayCapabilities()
    {
        string target = !string.IsNullOrWhiteSpace(_preparedTargetDisplay)
            ? _preparedTargetDisplay
            : (_activeProfile?.TargetDisplayDeviceName ?? string.Empty);
        return string.IsNullOrWhiteSpace(target)
            ? _displayService.GetPrimaryDisplayCapabilities()
            : _displayService.GetDisplayCapabilities(target);
    }

    private bool ApplySessionEnvironmentLocked(GameProfile profile, string exeName, out string? errorMessage)
    {
        errorMessage = null;
        DisplayCapabilities primaryCaps = _displayService.GetPrimaryDisplayCapabilities();
        string targetDisplay = ResolveTargetDisplayDeviceName(profile, primaryCaps);
        string? targetDeviceArg = string.IsNullOrWhiteSpace(targetDisplay) ? null : targetDisplay;

        DisplayCapabilities caps = targetDeviceArg is null
            ? primaryCaps
            : _displayService.GetDisplayCapabilities(targetDeviceArg);
        if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
        {
            errorMessage = $"Display does not support {profile.TargetFpsMode} ({profile.SyncStrategy}).";
            return false;
        }

        int? targetHz = profile.SyncStrategy == SyncStrategy.Vrr
            ? caps.GetBestVrrCeilingHz(profile.TargetFpsMode, profile.CustomTargetFps)
            : caps.GetBestRefreshRateHz(profile.TargetFpsMode, profile.SyncStrategy);

        bool needsPrimaryChange =
            profile.MakeTargetDisplayPrimary &&
            !string.IsNullOrWhiteSpace(targetDisplay) &&
            !string.IsNullOrWhiteSpace(primaryCaps.DeviceName) &&
            !string.Equals(targetDisplay, primaryCaps.DeviceName, StringComparison.OrdinalIgnoreCase);

        bool needsHzChange = targetHz.HasValue && targetHz.Value != caps.CurrentRefreshRateHz;
        bool desiredVrr = (profile.SyncStrategy == SyncStrategy.Vrr);
        bool originalVrr = _vrrProvider.IsSupported && _vrrProvider.IsVrrEnabled();
        bool needsVrrChange = _vrrProvider.IsSupported && (originalVrr != desiredVrr);

        bool needsHdrChange = false;
        bool originalHdr = false;
        bool desiredHdr = false;
        if (profile.HdrMode is ProfileHdrMode.ForceOn or ProfileHdrMode.ForceOff)
        {
            bool? currentHdr = _displayService.GetHdrEnabled(targetDeviceArg);
            if (currentHdr.HasValue)
            {
                originalHdr = currentHdr.Value;
                desiredHdr = profile.HdrMode == ProfileHdrMode.ForceOn;
                needsHdrChange = originalHdr != desiredHdr;
            }
        }

        bool needsAudioChange = false;
        string? originalAudioId = null;
        if (_audioService is not null && !string.IsNullOrWhiteSpace(profile.TargetAudioDeviceId))
        {
            IReadOnlyList<AudioEndpointInfo> outputs = _audioService.GetOutputDevices();
            bool exists = outputs.Any(o =>
                string.Equals(o.Id, profile.TargetAudioDeviceId, StringComparison.OrdinalIgnoreCase));
            if (exists)
            {
                originalAudioId = _audioService.GetDefaultOutputDeviceId();
                needsAudioChange = !string.Equals(originalAudioId, profile.TargetAudioDeviceId, StringComparison.OrdinalIgnoreCase);
            }
            else
            {
                _logger.Warn("Orchestrator", $"Target audio device '{profile.TargetAudioDeviceId}' not found; keeping system default.");
            }
        }

        var recovery = new RecoveryState
        {
            OriginalRefreshRateHz = caps.CurrentRefreshRateHz,
            AppliedRefreshRateHz = needsHzChange ? targetHz : null,
            ActiveExeName = exeName,
            RefreshRateWasChanged = needsHzChange,
            NativeEngineWasActive = false,
            VrrWasChanged = needsVrrChange,
            OriginalVrrEnabled = originalVrr,
            PrimaryDisplayWasChanged = needsPrimaryChange,
            OriginalPrimaryDisplayDeviceName = needsPrimaryChange ? primaryCaps.DeviceName : null,
            HdrWasChanged = needsHdrChange,
            OriginalHdrEnabled = originalHdr,
            HdrDisplayDeviceName = needsHdrChange ? targetDisplay : null,
            AudioDeviceWasChanged = needsAudioChange,
            OriginalAudioDeviceId = needsAudioChange ? originalAudioId : null,
            SavedAtUtc = DateTime.UtcNow,
            BootTimestampUtc = _bootTimestampProvider(),
            DisplayDeviceName = targetDisplay
        };
        _configStore.SaveRecoveryStateAtomic(recovery);

        // Exact apply order: Primary -> Hz -> VRR -> HDR -> Audio
        if (needsPrimaryChange && !_displayService.SetPrimaryDisplay(targetDisplay))
        {
            recovery.PrimaryDisplayWasChanged = false;
            recovery.OriginalPrimaryDisplayDeviceName = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not switch primary display to '{targetDisplay}'.");
        }

        DisplayCapabilities postCaps = caps;
        int activeHz = targetHz ?? (caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz);
        if (needsHzChange && targetHz.HasValue)
        {
            if (!_displayService.SetRefreshRate(targetDeviceArg, targetHz.Value))
            {
                recovery.RefreshRateWasChanged = false;
                recovery.AppliedRefreshRateHz = null;
                _configStore.SaveRecoveryStateAtomic(recovery);
                _logger.Warn("Orchestrator", $"Could not switch display to {targetHz.Value}Hz; continuing with native frame pacing.");
                activeHz = caps.CurrentRefreshRateHz > 0 ? caps.CurrentRefreshRateHz : caps.MaxRefreshRateHz;
            }
            else
            {
                // Re-query live display timing after switching Hz so NTSC TVs reporting nominal 60/120Hz
                // but running 59.94/119.88Hz get exact rational pacing (59.94 / 39.96 / 29.97 FPS).
                postCaps = targetDeviceArg is null
                    ? _displayService.GetPrimaryDisplayCapabilities()
                    : _displayService.GetDisplayCapabilities(targetDeviceArg);
                activeHz = postCaps.CurrentRefreshRateHz > 0 ? postCaps.CurrentRefreshRateHz : targetHz.Value;
            }
        }

        if (needsVrrChange && !_vrrProvider.TrySetVrrEnabled(desiredVrr))
        {
            recovery.VrrWasChanged = false;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not toggle hardware VRR to {desiredVrr}.");
        }

        if (needsHdrChange && !_displayService.SetHdrEnabled(targetDeviceArg, desiredHdr))
        {
            recovery.HdrWasChanged = false;
            recovery.HdrDisplayDeviceName = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not toggle HDR to {desiredHdr} on '{targetDisplay}'.");
        }

        if (needsAudioChange && _audioService is not null && !_audioService.SetDefaultOutputDevice(profile.TargetAudioDeviceId))
        {
            recovery.AudioDeviceWasChanged = false;
            recovery.OriginalAudioDeviceId = null;
            _configStore.SaveRecoveryStateAtomic(recovery);
            _logger.Warn("Orchestrator", $"Could not switch default audio device to '{profile.TargetAudioDeviceId}'.");
        }

        _environmentPreparedForExe = exeName;
        _preparedTargetDisplay = targetDisplay;
        _preparedTargetHz = targetHz;
        _preparedActiveHz = activeHz;
        _preparedDisplayCaps = postCaps;
        return true;
    }

    private void RestoreSessionEnvironmentLocked(bool restoreRefreshRate)
    {
        bool allRestored = true;
        RecoveryState? recovery = _configStore.LoadRecoveryState();
        if (recovery is not null)
        {
            // Exact reverse restore order: Audio -> HDR -> VRR -> Hz -> Primary
            if (recovery.AudioDeviceWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.OriginalAudioDeviceId) || _audioService is null)
                {
                    recovery.AudioDeviceWasChanged = false;
                    recovery.OriginalAudioDeviceId = null;
                }
                else if (_audioService.SetDefaultOutputDevice(recovery.OriginalAudioDeviceId))
                {
                    recovery.AudioDeviceWasChanged = false;
                    recovery.OriginalAudioDeviceId = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring default audio output '{recovery.OriginalAudioDeviceId}'; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.HdrWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.HdrDisplayDeviceName))
                {
                    recovery.HdrWasChanged = false;
                    recovery.HdrDisplayDeviceName = null;
                }
                else if (_displayService.SetHdrEnabled(recovery.HdrDisplayDeviceName, recovery.OriginalHdrEnabled))
                {
                    recovery.HdrWasChanged = false;
                    recovery.HdrDisplayDeviceName = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring HDR state on '{recovery.HdrDisplayDeviceName}'; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.VrrWasChanged)
            {
                if (!_vrrProvider.IsSupported)
                {
                    recovery.VrrWasChanged = false;
                }
                else if (_vrrProvider.TrySetVrrEnabled(recovery.OriginalVrrEnabled))
                {
                    recovery.VrrWasChanged = false;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring hardware VRR to {recovery.OriginalVrrEnabled}; preserving recovery state.");
                    allRestored = false;
                }
            }

            if (recovery.RefreshRateWasChanged)
            {
                if (recovery.OriginalRefreshRateHz <= 0 || !restoreRefreshRate)
                {
                    recovery.RefreshRateWasChanged = false;
                    recovery.AppliedRefreshRateHz = null;
                }
                else
                {
                    string? targetDisplay = string.IsNullOrWhiteSpace(recovery.DisplayDeviceName)
                        ? null
                        : recovery.DisplayDeviceName;
                    if (_displayService.SetRefreshRate(targetDisplay, recovery.OriginalRefreshRateHz))
                    {
                        recovery.RefreshRateWasChanged = false;
                        recovery.AppliedRefreshRateHz = null;
                    }
                    else
                    {
                        _logger.Warn("Orchestrator", $"Failed restoring refresh rate {recovery.OriginalRefreshRateHz}Hz on '{targetDisplay ?? "primary"}'; preserving recovery state.");
                        allRestored = false;
                    }
                }
            }

            if (recovery.PrimaryDisplayWasChanged)
            {
                if (string.IsNullOrWhiteSpace(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    recovery.PrimaryDisplayWasChanged = false;
                    recovery.OriginalPrimaryDisplayDeviceName = null;
                }
                else if (_displayService.SetPrimaryDisplay(recovery.OriginalPrimaryDisplayDeviceName))
                {
                    recovery.PrimaryDisplayWasChanged = false;
                    recovery.OriginalPrimaryDisplayDeviceName = null;
                }
                else
                {
                    _logger.Warn("Orchestrator", $"Failed restoring primary display to '{recovery.OriginalPrimaryDisplayDeviceName}'; preserving recovery state.");
                    allRestored = false;
                }
            }
        }

        if (recovery is null || allRestored)
        {
            _configStore.ClearRecoveryState();
        }
        else
        {
            _configStore.SaveRecoveryStateAtomic(recovery);
        }

        _environmentPreparedForExe = null;
        _preparedTargetDisplay = string.Empty;
        _preparedTargetHz = null;
        _preparedActiveHz = 0;
        _preparedDisplayCaps = null;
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

            DisplayCapabilities caps = GetActiveTargetDisplayCapabilities();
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
                    targetSyncInterval,
                    overlayChordPreset: global.OverlayChordPreset,
                overlayKeyboardHotkey: global.OverlayKeyboardHotkey))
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
        }

        FlushStateNotifications();
        return true;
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
                    double clampedEff = double.IsFinite(eff) ? Math.Clamp(eff, 15.0, 360.0) : 60.0;
                    _activeProfile.CustomTargetFps = (int)Math.Round(clampedEff);
                    fpsLabel = $"{_activeProfile.CustomTargetFps} FPS";
                    goto DoneFpsLabel;
                }

                fpsLabel = over.TargetFps.Denominator == 1
                    ? $"{over.TargetFps.Numerator} FPS"
                    : $"{eff:0.00} FPS";
                DoneFpsLabel: ;
            }

            _effectiveRuntimeFpsMode = _activeProfile.TargetFpsMode;
            _manualOverrideSequence++;

            string hzText = string.IsNullOrWhiteSpace(_activeHzLabel) ? "Active" : _activeHzLabel;
            SetState(_state, _activeProfile.Clone(), $"Active (Overlay): {_activeProfile.DisplayName} ({fpsLabel} @ {hzText})");
        }

        FlushStateNotifications();
        return true;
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

            DisplayCapabilities caps = GetActiveTargetDisplayCapabilities();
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

            if (!_nativeEngine.UpdateActiveConfig(
                    rationalFps,
                    _activeProfile.PacingMode,
                    flags,
                    targetSyncInterval,
                    overlayChordPreset: global.OverlayChordPreset,
                overlayKeyboardHotkey: global.OverlayKeyboardHotkey))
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
        }

        FlushStateNotifications();
        return true;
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
            DisplayCapabilities caps = GetActiveTargetDisplayCapabilities();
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
                targetSyncInterval,
                overlayChordPreset: global.OverlayChordPreset,
                overlayKeyboardHotkey: global.OverlayKeyboardHotkey);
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

        if (global.ControllerGlyphs == ControllerGlyphStyle.PlayStation)
        {
            flags |= NativeFeatureFlags.FlagPlayStationGlyphs;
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
        string normalizedExe = NativeEngineService.NormalizeExeName(exeName);
        lock (_sync)
        {
            if (_state != SessionState.Idle)
            {
                return;
            }

            AppConfig config = _configStore.LoadConfig();
            GameProfile? match = config.Profiles.FirstOrDefault(p =>
                p.AutoApply &&
                p.TargetFpsMode != TargetFpsMode.Off &&
                string.Equals(
                    NativeEngineService.NormalizeExeName(p.ExeName),
                    normalizedExe,
                    StringComparison.OrdinalIgnoreCase));

            if (match is not null && !ActivateProfileLocked(match, normalizedExe, isManual: false, restoreEnvironmentOnAttachFailure: true))
            {
                ScheduleAutoApplyRetryLocked(normalizedExe);
            }
        }

        FlushStateNotifications();
    }

    private void ScheduleAutoApplyRetryLocked(string normalizedExe)
    {
        if (_disposed || _autoApplyRetryCount <= 0 || string.IsNullOrWhiteSpace(normalizedExe))
        {
            return;
        }

        CancelAutoApplyRetryLocked();
        var cts = new CancellationTokenSource();
        _autoApplyRetryCts = cts;
        _autoApplyRetryExe = normalizedExe;
        CancellationToken token = cts.Token;
        _ = Task.Run(() => RunAutoApplyRetryLoopAsync(normalizedExe, cts, token));
    }

    private void CancelAutoApplyRetryLocked()
    {
        if (_autoApplyRetryCts is null)
        {
            _autoApplyRetryExe = null;
            return;
        }

        CancellationTokenSource cts = _autoApplyRetryCts;
        _autoApplyRetryCts = null;
        _autoApplyRetryExe = null;
        try
        {
            cts.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Already disposed by loop completion.
        }
    }

    private async Task RunAutoApplyRetryLoopAsync(string normalizedExe, CancellationTokenSource cts, CancellationToken token)
    {
        try
        {
            for (int attempt = 1; attempt <= _autoApplyRetryCount; attempt++)
            {
                try
                {
                    await Task.Delay(_autoApplyRetryDelay, token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                bool succeeded = false;
                bool shouldExit = false;
                lock (_sync)
                {
                    if (_disposed || token.IsCancellationRequested || _state != SessionState.Idle)
                    {
                        return;
                    }

                    AppConfig config = _configStore.LoadConfig();
                    GameProfile? match = config.Profiles.FirstOrDefault(p =>
                        p.AutoApply &&
                        p.TargetFpsMode != TargetFpsMode.Off &&
                        string.Equals(
                            NativeEngineService.NormalizeExeName(p.ExeName),
                            normalizedExe,
                            StringComparison.OrdinalIgnoreCase));
                    if (match is null)
                    {
                        shouldExit = true;
                    }
                    else if (ActivateProfileLocked(match, normalizedExe, isManual: false, restoreEnvironmentOnAttachFailure: true))
                    {
                        _logger.Info("Orchestrator", $"Auto-apply succeeded for '{normalizedExe}' on retry {attempt}/{_autoApplyRetryCount}.");
                        succeeded = true;
                    }
                }

                FlushStateNotifications();
                if (succeeded || shouldExit)
                {
                    return;
                }
            }

            lock (_sync)
            {
                if (!_disposed && !token.IsCancellationRequested && _state == SessionState.Idle)
                {
                    _logger.Warn("Orchestrator", $"Auto-apply exhausted {_autoApplyRetryCount} retries for '{normalizedExe}'. Click 'Apply Now' once the game finishes loading.");
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Orchestrator", $"Auto-apply retry loop failed for '{normalizedExe}': {ex.Message}");
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_autoApplyRetryCts, cts))
                {
                    _autoApplyRetryCts = null;
                    _autoApplyRetryExe = null;
                }
            }

            cts.Dispose();
        }
    }

    private void OnWatchedProcessExited(object? sender, string exeName)
    {
        string normalizedExe = NativeEngineService.NormalizeExeName(exeName);
        lock (_sync)
        {
            if (_autoApplyRetryExe is not null &&
                string.Equals(_autoApplyRetryExe, normalizedExe, StringComparison.OrdinalIgnoreCase))
            {
                CancelAutoApplyRetryLocked();
            }

            if (_state == SessionState.Idle || _activeProfile is null)
            {
                return;
            }

            if (string.Equals(
                NativeEngineService.NormalizeExeName(_activeProfile.ExeName),
                normalizedExe,
                StringComparison.OrdinalIgnoreCase))
            {
                DeactivateLocked();
            }
        }

        FlushStateNotifications();
    }

    private void OnWatchedProcessInstanceChanged(object? sender, string exeName)
    {
        string changedExe = NativeEngineService.NormalizeExeName(exeName);
        bool flushNeeded = false;
        lock (_sync)
        {
            if (_state == SessionState.Idle)
            {
                AppConfig config = _configStore.LoadConfig();
                GameProfile? match = config.Profiles.FirstOrDefault(p =>
                    p.AutoApply &&
                    p.TargetFpsMode != TargetFpsMode.Off &&
                    string.Equals(
                        NativeEngineService.NormalizeExeName(p.ExeName),
                        changedExe,
                        StringComparison.OrdinalIgnoreCase));

                if (match is not null)
                {
                    flushNeeded = true;
                    if (!ActivateProfileLocked(match, changedExe, isManual: false, restoreEnvironmentOnAttachFailure: true))
                    {
                        ScheduleAutoApplyRetryLocked(changedExe);
                    }
                }
            }
            else if (_activeProfile is not null)
            {
                string activeExe = NativeEngineService.NormalizeExeName(_activeProfile.ExeName);
                if (string.Equals(activeExe, changedExe, StringComparison.OrdinalIgnoreCase))
                {
                    DisplayCapabilities caps = GetActiveTargetDisplayCapabilities();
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
                        targetSyncInterval: targetSyncInterval,
                        overlayChordPreset: global.OverlayChordPreset,
                        overlayKeyboardHotkey: global.OverlayKeyboardHotkey);

                    if (!attachResult.Succeeded)
                    {
                        _logger.Warn("Orchestrator", $"Failed to re-attach to new '{activeExe}' PID after handoff: {attachResult.Message}");
                    }
                    else
                    {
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
            }
        }

        if (flushNeeded)
        {
            FlushStateNotifications();
        }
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
