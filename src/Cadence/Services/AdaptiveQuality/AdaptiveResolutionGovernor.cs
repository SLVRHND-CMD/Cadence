using Cadence.Models;

namespace Cadence.Services.AdaptiveQuality;

public enum AdaptiveResolutionAction
{
    None = 0,
    StepDown = 1,
    StepUp = 2,
    PausedManualOverride = 3,
    HaltedIneffective = 4,
    Unsupported = 5
}

public sealed record AdaptiveResolutionGovernorOptions
{
    public double DownStepPercent { get; init; } = 5.0;
    public double UpStepPercent { get; init; } = 2.5;
    public int OverloadRequiredConsecutiveTicks { get; init; } = 2;
    public int RecoveryRequiredConsecutiveTicks { get; init; } = 12;
    public TimeSpan TransitionCooldown { get; init; } = TimeSpan.FromSeconds(6);
    public int MaxChangesPerMinute { get; init; } = 6;
    public double OverloadBudgetFraction { get; init; } = 0.92;
    public double RecoveryBudgetFraction { get; init; } = 0.78;
    public double MinImprovementFraction { get; init; } = 0.03;
    public bool RequireValidGpuExecutionTime { get; init; } = true;
}

public sealed record AdaptiveResolutionDecision(
    AdaptiveResolutionAction Action,
    double CurrentScalePercent,
    double ProposedScalePercent,
    bool AtMinimumScale,
    bool IsHaltedIneffective,
    bool IsPausedByManualOverride,
    string StatusMessage);

public sealed class AdaptiveResolutionGovernor
{
    private readonly AdaptiveResolutionGovernorOptions _options;
    private readonly Queue<DateTimeOffset> _recentChanges = new();

    private double _currentScalePercent = 100.0;
    private double _userMinScalePercent = 50.0;
    private double _userMaxScalePercent = 100.0;
    private int _overloadStreak;
    private int _recoveryStreak;
    private DateTimeOffset? _lastTransitionAtUtc;
    private double? _lastPreStepGpuMs;
    private bool _awaitingEffectivenessCheck;
    private bool _haltedIneffective;
    private bool _pausedByManualOverride;

    public AdaptiveResolutionGovernor(AdaptiveResolutionGovernorOptions? options = null)
    {
        _options = options ?? new AdaptiveResolutionGovernorOptions();
    }

    public double CurrentScalePercent => _currentScalePercent;
    public bool IsPausedByManualOverride => _pausedByManualOverride;
    public bool IsHaltedIneffective => _haltedIneffective;

    public void Reset(
        double initialScalePercent = 100.0,
        double userMinScalePercent = 50.0,
        double userMaxScalePercent = 100.0)
    {
        double min = Math.Clamp(userMinScalePercent, 25.0, 100.0);
        double max = Math.Clamp(userMaxScalePercent, min, 100.0);
        _userMinScalePercent = min;
        _userMaxScalePercent = max;
        _currentScalePercent = Math.Clamp(initialScalePercent, min, max);
        _overloadStreak = 0;
        _recoveryStreak = 0;
        _lastTransitionAtUtc = null;
        _lastPreStepGpuMs = null;
        _awaitingEffectivenessCheck = false;
        _haltedIneffective = false;
        _pausedByManualOverride = false;
        _recentChanges.Clear();
    }

    public void NotifyManualSettingsChange()
    {
        _pausedByManualOverride = true;
        _overloadStreak = 0;
        _recoveryStreak = 0;
    }

    public void ResumeFromManualPause(double currentScalePercent)
    {
        _pausedByManualOverride = false;
        _currentScalePercent = Math.Clamp(currentScalePercent, _userMinScalePercent, _userMaxScalePercent);
        _overloadStreak = 0;
        _recoveryStreak = 0;
        _awaitingEffectivenessCheck = false;
        _lastPreStepGpuMs = null;
        _haltedIneffective = false;
    }

    public AdaptiveResolutionDecision Evaluate(
        DateTimeOffset nowUtc,
        StabilityDiagnosis diagnosis,
        IntegrationCapabilityReport capabilityReport,
        int targetFps,
        bool enabled,
        bool isShaderSpike = false)
    {
        ArgumentNullException.ThrowIfNull(diagnosis);
        ArgumentNullException.ThrowIfNull(capabilityReport);

        IntegrationCapability? drsCap = capabilityReport.Capabilities.FirstOrDefault(
            c => c.Kind == IntegrationCapabilityKind.DynamicInternalResolution &&
                 c.IsSupported &&
                 c.ApplicationMode == SettingApplicationMode.Live);

        if (!capabilityReport.Match.IsUsableMatch || drsCap is null)
        {
            return new AdaptiveResolutionDecision(
                Action: AdaptiveResolutionAction.Unsupported,
                CurrentScalePercent: _currentScalePercent,
                ProposedScalePercent: _currentScalePercent,
                AtMinimumScale: false,
                IsHaltedIneffective: false,
                IsPausedByManualOverride: _pausedByManualOverride,
                StatusMessage: capabilityReport.UnsupportedReason ?? "Game does not expose verified live dynamic internal resolution.");
        }

        double effectiveMin = Math.Max(drsCap.MinValue ?? 50.0, _userMinScalePercent);
        double effectiveMax = Math.Min(drsCap.MaxValue ?? 100.0, _userMaxScalePercent);
        if (effectiveMin > effectiveMax)
        {
            return new AdaptiveResolutionDecision(
                Action: AdaptiveResolutionAction.Unsupported,
                CurrentScalePercent: _currentScalePercent,
                ProposedScalePercent: _currentScalePercent,
                AtMinimumScale: false,
                IsHaltedIneffective: false,
                IsPausedByManualOverride: _pausedByManualOverride,
                StatusMessage: "Configured render-scale bounds do not overlap with adapter limits.");
        }

        _currentScalePercent = Math.Clamp(_currentScalePercent, effectiveMin, effectiveMax);
        bool atMin = _currentScalePercent <= effectiveMin + 0.001;

        if (!enabled)
        {
            return NoChange(atMin, "Adaptive resolution is disabled.");
        }

        if (_pausedByManualOverride)
        {
            return new AdaptiveResolutionDecision(
                Action: AdaptiveResolutionAction.PausedManualOverride,
                CurrentScalePercent: _currentScalePercent,
                ProposedScalePercent: _currentScalePercent,
                AtMinimumScale: atMin,
                IsHaltedIneffective: _haltedIneffective,
                IsPausedByManualOverride: true,
                StatusMessage: "Paused — user changed graphics settings.");
        }

        if (_haltedIneffective)
        {
            return new AdaptiveResolutionDecision(
                Action: AdaptiveResolutionAction.HaltedIneffective,
                CurrentScalePercent: _currentScalePercent,
                ProposedScalePercent: _currentScalePercent,
                AtMinimumScale: atMin,
                IsHaltedIneffective: true,
                IsPausedByManualOverride: false,
                StatusMessage: "Halted — prior internal resolution step did not materially improve GPU time.");
        }

        if (targetFps <= 0)
        {
            _overloadStreak = 0;
            _recoveryStreak = 0;
            return NoChange(atMin, "Target FPS is uncapped or invalid.");
        }

        if (isShaderSpike)
        {
            // Freeze overload streak so isolated shader/traversal spikes never trigger DRS reductions.
            _recoveryStreak = 0;
            return NoChange(atMin, "Transient shader/traversal spike ignored.");
        }

        if (diagnosis.SystemTelemetryFreshness == MeasurementFreshness.Stale)
        {
            _overloadStreak = 0;
            _recoveryStreak = 0;
            return NoChange(atMin, "Monitoring — waiting for fresh system telemetry.");
        }

        MetricMeasurement? gpuExecMetric = diagnosis.Instrumentation?.GpuExecutionTime;
        bool hasValidGpuExec = gpuExecMetric is { HasValidValue: true, Value: double gVal } && gVal > 0.0;
        if (_options.RequireValidGpuExecutionTime && !hasValidGpuExec)
        {
            _overloadStreak = 0;
            _recoveryStreak = 0;
            return NoChange(atMin, "Monitoring — valid per-frame GPU execution timing unavailable.");
        }

        if (_lastTransitionAtUtc.HasValue && (nowUtc - _lastTransitionAtUtc.Value) < _options.TransitionCooldown)
        {
            return NoChange(atMin, "Evaluating previous render-scale adjustment.");
        }

        double budgetMs = 1000.0 / targetFps;
        double metricMs = hasValidGpuExec
            ? gpuExecMetric!.Value!.Value
            : (diagnosis.LatestFrame.AvgWorkTimeMs > 0
                ? diagnosis.LatestFrame.AvgWorkTimeMs
                : diagnosis.LatestFrame.LastWorkTimeMs);

        if (_awaitingEffectivenessCheck && _lastPreStepGpuMs is double preStepMs && preStepMs > 0.0)
        {
            double improvementFraction = (preStepMs - metricMs) / preStepMs;
            _awaitingEffectivenessCheck = false;
            if (metricMs > budgetMs * _options.OverloadBudgetFraction &&
                improvementFraction < _options.MinImprovementFraction)
            {
                _haltedIneffective = true;
                _overloadStreak = 0;
                _recoveryStreak = 0;
                return new AdaptiveResolutionDecision(
                    Action: AdaptiveResolutionAction.HaltedIneffective,
                    CurrentScalePercent: _currentScalePercent,
                    ProposedScalePercent: _currentScalePercent,
                    AtMinimumScale: atMin,
                    IsHaltedIneffective: true,
                    IsPausedByManualOverride: false,
                    StatusMessage: $"Halted — GPU time changed by {improvementFraction * 100.0:0.0}% after resolution step (below {_options.MinImprovementFraction * 100.0:0.0}% minimum).");
            }
        }

        PruneRateLimitWindow(nowUtc);

        DiagnosisConfidence confidence = diagnosis.Details?.Confidence ?? DiagnosisConfidence.Unknown;
        bool isEligibleGpuOverload =
            diagnosis.Verdict == StabilityVerdict.GpuBound &&
            confidence >= DiagnosisConfidence.Medium &&
            metricMs > budgetMs * _options.OverloadBudgetFraction;

        if (isEligibleGpuOverload)
        {
            _recoveryStreak = 0;
            if (atMin)
            {
                _overloadStreak = 0;
                return NoChange(true, $"At minimum render scale ({_currentScalePercent:0.0}%); Auto-Tier may step down.");
            }

            _overloadStreak++;
            if (_overloadStreak >= _options.OverloadRequiredConsecutiveTicks)
            {
                if (_recentChanges.Count >= _options.MaxChangesPerMinute)
                {
                    return NoChange(atMin, "Rate limit reached; waiting before another render-scale change.");
                }

                double proposed = Math.Max(effectiveMin, Math.Round(_currentScalePercent - _options.DownStepPercent, 1));
                if (proposed < _currentScalePercent)
                {
                    double previous = _currentScalePercent;
                    _currentScalePercent = proposed;
                    _lastPreStepGpuMs = metricMs;
                    _awaitingEffectivenessCheck = true;
                    _lastTransitionAtUtc = nowUtc;
                    _overloadStreak = 0;
                    _recentChanges.Enqueue(nowUtc);

                    bool nowAtMin = _currentScalePercent <= effectiveMin + 0.001;
                    return new AdaptiveResolutionDecision(
                        Action: AdaptiveResolutionAction.StepDown,
                        CurrentScalePercent: previous,
                        ProposedScalePercent: proposed,
                        AtMinimumScale: nowAtMin,
                        IsHaltedIneffective: false,
                        IsPausedByManualOverride: false,
                        StatusMessage: $"GPU-bound ({metricMs:0.0} ms vs {budgetMs:0.0} ms budget) — stepped render scale {previous:0.0}% → {proposed:0.0}%.");
                }
            }

            return NoChange(atMin, "Sustained GPU pressure detected; confirming before adjusting render scale.");
        }

        _overloadStreak = 0;

        bool atMax = _currentScalePercent >= effectiveMax - 0.001;
        bool isStableWithHeadroom =
            !atMax &&
            diagnosis.Verdict == StabilityVerdict.Stable &&
            metricMs > 0.0 &&
            metricMs <= budgetMs * _options.RecoveryBudgetFraction;

        if (isStableWithHeadroom)
        {
            _recoveryStreak++;
            if (_recoveryStreak >= _options.RecoveryRequiredConsecutiveTicks)
            {
                if (_recentChanges.Count >= _options.MaxChangesPerMinute)
                {
                    return NoChange(atMin, "Rate limit reached; delaying render-scale recovery.");
                }

                double proposed = Math.Min(effectiveMax, Math.Round(_currentScalePercent + _options.UpStepPercent, 1));
                if (proposed > _currentScalePercent)
                {
                    double previous = _currentScalePercent;
                    _currentScalePercent = proposed;
                    _lastPreStepGpuMs = null;
                    _awaitingEffectivenessCheck = false;
                    _lastTransitionAtUtc = nowUtc;
                    _recoveryStreak = 0;
                    _recentChanges.Enqueue(nowUtc);

                    return new AdaptiveResolutionDecision(
                        Action: AdaptiveResolutionAction.StepUp,
                        CurrentScalePercent: previous,
                        ProposedScalePercent: proposed,
                        AtMinimumScale: false,
                        IsHaltedIneffective: false,
                        IsPausedByManualOverride: false,
                        StatusMessage: $"Sustained GPU headroom ({metricMs:0.0} ms) — recovered render scale {previous:0.0}% → {proposed:0.0}%.");
                }
            }

            return NoChange(atMin, "Sustained headroom detected; waiting to recover render scale.");
        }

        _recoveryStreak = 0;
        return NoChange(atMin, diagnosis.Verdict == StabilityVerdict.CpuBound
            ? "CPU-bound — resolution reduction would not help."
            : "Monitoring frame stability.");
    }

    private void PruneRateLimitWindow(DateTimeOffset nowUtc)
    {
        TimeSpan window = TimeSpan.FromMinutes(1);
        while (_recentChanges.Count > 0 && (nowUtc - _recentChanges.Peek()) >= window)
        {
            _recentChanges.Dequeue();
        }
    }

    private AdaptiveResolutionDecision NoChange(bool atMin, string message) =>
        new(
            Action: AdaptiveResolutionAction.None,
            CurrentScalePercent: _currentScalePercent,
            ProposedScalePercent: _currentScalePercent,
            AtMinimumScale: atMin,
            IsHaltedIneffective: _haltedIneffective,
            IsPausedByManualOverride: _pausedByManualOverride,
            StatusMessage: message);
}
