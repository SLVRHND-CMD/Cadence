namespace Cadence.Services.AdaptiveQuality;

public sealed record AdaptiveArbitrationOutcome(
    AdaptiveResolutionDecision ResolutionDecision,
    bool AllowAutoTierStepDown,
    bool AllowAutoTierStepUp,
    string ArbitrationReason);

public static class AdaptiveOptimizationArbitrator
{
    public static AdaptiveArbitrationOutcome Arbitrate(
        AdaptiveResolutionDecision drsDecision,
        bool drsEnabled)
    {
        ArgumentNullException.ThrowIfNull(drsDecision);

        bool allowStepUp = drsDecision.Action != AdaptiveResolutionAction.StepDown;

        if (!drsEnabled)
        {
            return new AdaptiveArbitrationOutcome(
                drsDecision,
                AllowAutoTierStepDown: true,
                AllowAutoTierStepUp: allowStepUp,
                ArbitrationReason: "Adaptive resolution disabled; Auto-Tier retains full FPS control.");
        }

        if (drsDecision.Action is AdaptiveResolutionAction.Unsupported
            or AdaptiveResolutionAction.PausedManualOverride
            or AdaptiveResolutionAction.HaltedIneffective)
        {
            return new AdaptiveArbitrationOutcome(
                drsDecision,
                AllowAutoTierStepDown: true,
                AllowAutoTierStepUp: allowStepUp,
                ArbitrationReason: $"Adaptive resolution is {drsDecision.Action}; Auto-Tier fallback permitted.");
        }

        if (drsDecision.AtMinimumScale)
        {
            return new AdaptiveArbitrationOutcome(
                drsDecision,
                AllowAutoTierStepDown: true,
                AllowAutoTierStepUp: allowStepUp,
                ArbitrationReason: "Adaptive resolution reached its minimum scale floor; Auto-Tier fallback permitted.");
        }

        return new AdaptiveArbitrationOutcome(
            drsDecision,
            AllowAutoTierStepDown: false,
            AllowAutoTierStepUp: allowStepUp,
            ArbitrationReason: "Adaptive resolution has remaining headroom; deferring Auto-Tier FPS step-down.");
    }
}
