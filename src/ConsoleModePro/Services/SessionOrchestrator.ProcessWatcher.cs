using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class SessionOrchestrator
{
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
}
