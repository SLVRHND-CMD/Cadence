using ConsoleModePro.Models;

namespace ConsoleModePro.Services;

public enum AutoTierAction
{
    None,
    StepDown,
    StepUp
}

public sealed record AutoTierDecision(
    AutoTierAction Action,
    TargetFpsMode NewMode,
    bool IsSteppedDown,
    string Reason)
{
    public static AutoTierDecision NoChange(TargetFpsMode currentMode, bool isSteppedDown) =>
        new(AutoTierAction.None, currentMode, isSteppedDown, string.Empty);
}

public sealed class AutoTierController
{
    private const int OverloadRequiredConsecutiveSeconds = 6;
    private const int CleanRecoveryRequiredConsecutiveSeconds = 20;
    private static readonly TimeSpan TransitionCooldown = TimeSpan.FromSeconds(15);

    private TargetFpsMode _initialMode = TargetFpsMode.Balanced40;
    private int _initialCustomFps = 45;
    private TargetFpsMode _currentMode = TargetFpsMode.Balanced40;
    private int _overloadStreak;
    private int _cleanStreak;
    private DateTimeOffset? _lastTransitionAtUtc;
    private bool _manualOverrideLocked;

    public TargetFpsMode CurrentMode => _currentMode;
    public bool IsManualOverrideLocked => _manualOverrideLocked;
    public bool IsSteppedDown => _currentMode != _initialMode;

    public void Reset(TargetFpsMode initialMode, int customTargetFps)
    {
        _initialMode = initialMode;
        _initialCustomFps = Math.Clamp(customTargetFps, 15, 360);
        _currentMode = initialMode;
        _overloadStreak = 0;
        _cleanStreak = 0;
        _lastTransitionAtUtc = null;
        _manualOverrideLocked = false;
    }

    public void NotifyManualOverride()
    {
        _manualOverrideLocked = true;
        _overloadStreak = 0;
        _cleanStreak = 0;
    }

    public AutoTierDecision Evaluate(
        DateTimeOffset nowUtc,
        FrameStabilitySnapshot frame,
        double overrunRatio,
        uint deltaHitches,
        DisplayCapabilities caps,
        SyncStrategy syncStrategy,
        bool enabled,
        bool isShaderSpike = false)
    {
        if (!enabled || _manualOverrideLocked || _initialMode is TargetFpsMode.Off or TargetFpsMode.Cinematic30)
        {
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        if (isShaderSpike)
        {
            // Freeze _overloadStreak so isolated shader/traversal spikes neither step down nor erase sustained overload.
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        List<TargetFpsMode> ladder = BuildSeamlessLadder(_initialMode, _initialCustomFps, caps, syncStrategy);
        if (ladder.Count <= 1)
        {
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        if (_lastTransitionAtUtc.HasValue && (nowUtc - _lastTransitionAtUtc.Value) < TransitionCooldown)
        {
            _overloadStreak = 0;
            _cleanStreak = 0;
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        int currentIndex = ladder.IndexOf(_currentMode);
        if (currentIndex < 0)
        {
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        int currentFps = DisplayCapabilities.GetTargetFps(_currentMode, _initialCustomFps);
        if (currentFps <= 0)
        {
            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        double currentBudgetMs = 1000.0 / currentFps;
        double workMs = frame.AvgWorkTimeMs > 0 ? frame.AvgWorkTimeMs : frame.LastWorkTimeMs;
        bool overloaded = workMs > currentBudgetMs * 1.04 || overrunRatio >= 0.35;

        if (overloaded)
        {
            _overloadStreak++;
            _cleanStreak = 0;

            if (_overloadStreak >= OverloadRequiredConsecutiveSeconds && currentIndex + 1 < ladder.Count)
            {
                TargetFpsMode nextDown = ladder[currentIndex + 1];
                int nextFps = DisplayCapabilities.GetTargetFps(nextDown, _initialCustomFps);
                _currentMode = nextDown;
                _overloadStreak = 0;
                _cleanStreak = 0;
                _lastTransitionAtUtc = nowUtc;
                return new AutoTierDecision(
                    AutoTierAction.StepDown,
                    nextDown,
                    IsSteppedDown,
                    $"Render work ({workMs:0.0} ms) exceeded {currentFps} FPS budget ({currentBudgetMs:0.0} ms); stepped to {nextFps} FPS.");
            }

            return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
        }

        _overloadStreak = 0;

        if (IsSteppedDown && currentIndex - 1 >= 0)
        {
            TargetFpsMode nextUp = ladder[currentIndex - 1];
            int higherFps = DisplayCapabilities.GetTargetFps(nextUp, _initialCustomFps);
            double higherBudgetMs = 1000.0 / higherFps;

            bool cleanForStepUp = workMs > 0 &&
                                  workMs <= higherBudgetMs * 0.75 &&
                                  deltaHitches == 0 &&
                                  overrunRatio < 0.05;
            if (cleanForStepUp)
            {
                _cleanStreak++;
                if (_cleanStreak >= CleanRecoveryRequiredConsecutiveSeconds)
                {
                    _currentMode = nextUp;
                    _overloadStreak = 0;
                    _cleanStreak = 0;
                    _lastTransitionAtUtc = nowUtc;
                    return new AutoTierDecision(
                        AutoTierAction.StepUp,
                        nextUp,
                        IsSteppedDown,
                        $"Headroom recovered ({workMs:0.0} ms <= 75% of {higherFps} FPS budget); restored {higherFps} FPS.");
                }
            }
            else
            {
                _cleanStreak = 0;
            }
        }
        else
        {
            _cleanStreak = 0;
        }

        return AutoTierDecision.NoChange(_currentMode, IsSteppedDown);
    }

    public static List<TargetFpsMode> BuildSeamlessLadder(
        TargetFpsMode initialMode,
        int customTargetFps,
        DisplayCapabilities caps,
        SyncStrategy syncStrategy)
    {
        if (initialMode is TargetFpsMode.Off or TargetFpsMode.Cinematic30)
        {
            return [];
        }

        int initialFps = DisplayCapabilities.GetTargetFps(initialMode, customTargetFps);
        if (initialFps <= 30)
        {
            return [];
        }

        bool supports40;
        bool supports30;

        if (syncStrategy == SyncStrategy.Vrr)
        {
            supports40 = caps.MaxRefreshRateHz >= 119;
            supports30 = caps.MaxRefreshRateHz >= 59;
        }
        else
        {
            // FixedIntegerRefresh: only allow targets evenly dividing the CURRENT active refresh rate
            // so Smart Auto-Tier never causes a monitor blanking mode switch mid-gameplay.
            int hz = caps.CurrentRefreshRateHz;
            supports40 = DisplayCapabilities.Is40Multiple(hz);
            supports30 = DisplayCapabilities.Is30Multiple(hz);
        }

        List<TargetFpsMode> ladder = [initialMode];
        if (initialFps > 40 && supports40 && !ladder.Contains(TargetFpsMode.Balanced40))
        {
            ladder.Add(TargetFpsMode.Balanced40);
        }

        if (supports30 && !ladder.Contains(TargetFpsMode.Cinematic30))
        {
            ladder.Add(TargetFpsMode.Cinematic30);
        }

        return ladder;
    }
}
