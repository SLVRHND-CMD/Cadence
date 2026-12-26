using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class SessionOrchestrator
{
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
}
