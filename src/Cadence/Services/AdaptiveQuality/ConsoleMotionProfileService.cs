using Cadence.Models;

namespace Cadence.Services.AdaptiveQuality;

public sealed class ConsoleMotionProfileService
{
    public const string DefaultExternalUpscalerNote =
        "External upscalers (DLSS, FSR, XeSS, OptiScaler) are managed independently outside Cadence.";

    public const string FrameGenEnabledNote =
        "Manual Frame Generation Coordination enabled (pacing-only; Cadence does not generate frames or infer in-game FG state from DLL filenames).";

    public const string FrameGenDisabledNote =
        "Manual Frame Generation Coordination is off.";

    public ConsoleMotionProfilePreview BuildPreview(
        GameProfile profile,
        ConsoleMotionPreset preset,
        IntegrationCapabilityReport capabilityReport,
        MotionBlurPreference? userMotionBlurOverride = null,
        double? userMinScalePercent = null,
        double? userMaxScalePercent = null)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(capabilityReport);

        var (targetFpsMode, effectiveTargetFps, defaultBlur, usedUncappedFallback) =
            ResolvePresetTarget(profile, preset);

        MotionBlurPreference proposedBlur = userMotionBlurOverride ?? defaultBlur;

        bool usableAdapter = capabilityReport.Match.IsUsableMatch;
        IntegrationCapability? drsCap = usableAdapter
            ? capabilityReport.Capabilities.FirstOrDefault(
                c => c.Kind == IntegrationCapabilityKind.DynamicInternalResolution &&
                     c.IsSupported &&
                     c.ApplicationMode == SettingApplicationMode.Live)
            : null;
        IntegrationCapability? blurCap = usableAdapter
            ? capabilityReport.Capabilities.FirstOrDefault(
                c => c.Kind == IntegrationCapabilityKind.NativeMotionBlur &&
                     c.IsSupported)
            : null;

        bool isAdaptiveQualitySupported = drsCap is not null;
        bool nativeMotionBlurSupported = blurCap is not null;

        var proposedChanges = new List<GameSettingChange>();
        var skippedUnsupported = new List<string>();

        if (proposedBlur != MotionBlurPreference.GameDefault)
        {
            if (blurCap is not null)
            {
                proposedChanges.Add(new GameSettingChange(
                    SettingKey: "MotionBlur",
                    ProposedValue: proposedBlur.ToString(),
                    Capability: IntegrationCapabilityKind.NativeMotionBlur));
            }
            else
            {
                skippedUnsupported.Add(
                    "Native motion blur is unsupported by the game's adapter; Cadence does not apply synthetic post-Present motion blur.");
            }
        }

        if (preset == ConsoleMotionPreset.Adaptive)
        {
            if (drsCap is not null)
            {
                double adapterMin = Math.Clamp(drsCap.MinValue ?? 50.0, 25.0, 100.0);
                double adapterMax = Math.Clamp(drsCap.MaxValue ?? 100.0, adapterMin, 100.0);

                double requestedMin = userMinScalePercent ?? 67.0;
                double requestedMax = userMaxScalePercent ?? 100.0;

                double minScale = Math.Clamp(requestedMin, adapterMin, adapterMax);
                double maxScale = Math.Clamp(requestedMax, adapterMin, adapterMax);
                if (minScale > maxScale)
                {
                    (minScale, maxScale) = (maxScale, minScale);
                }

                proposedChanges.Add(new GameSettingChange(
                    SettingKey: "DynamicInternalResolution",
                    ProposedValue: $"{minScale:0.#}-{maxScale:0.#}%",
                    Capability: IntegrationCapabilityKind.DynamicInternalResolution,
                    NumericValue: minScale));
            }
            else
            {
                skippedUnsupported.Add(
                    capabilityReport.UnsupportedReason ??
                    "Verified live dynamic internal resolution is unavailable for this game.");
            }
        }

        bool frameGenEnabled = profile.EnableFrameGenCoordination;
        string frameGenNote = frameGenEnabled ? FrameGenEnabledNote : FrameGenDisabledNote;

        string summary = BuildSummary(
            preset,
            effectiveTargetFps,
            usableAdapter,
            capabilityReport.AdapterDisplayName,
            proposedChanges.Count,
            skippedUnsupported.Count,
            usedUncappedFallback);

        return new ConsoleMotionProfilePreview(
            Preset: preset,
            TargetFpsMode: targetFpsMode,
            EffectiveTargetFps: effectiveTargetFps,
            AdapterId: capabilityReport.AdapterId,
            AdapterDisplayName: capabilityReport.AdapterDisplayName,
            IsAdaptiveQualitySupported: isAdaptiveQualitySupported,
            NativeMotionBlurSupported: nativeMotionBlurSupported,
            ProposedMotionBlurPreference: proposedBlur,
            FrameGenCoordinationEnabled: frameGenEnabled,
            FrameGenCoordinationNote: frameGenNote,
            ExternalUpscalerNote: DefaultExternalUpscalerNote,
            ProposedChanges: proposedChanges,
            SkippedUnsupportedItems: skippedUnsupported,
            PlainLanguageSummary: summary);
    }

    public AdaptiveQualityStatusPresentation ResolveStatus(
        bool adaptiveQualityEnabled,
        IntegrationCapabilityReport capabilityReport,
        AdaptiveResolutionDecision? latestDecision = null,
        StabilityDiagnosis? latestDiagnosis = null,
        RestoreSettingsResult? lastRestore = null)
    {
        ArgumentNullException.ThrowIfNull(capabilityReport);

        bool canEnable = capabilityReport.Match.IsUsableMatch &&
                         capabilityReport.Capabilities.Any(
                             c => c.Kind == IntegrationCapabilityKind.DynamicInternalResolution &&
                                  c.IsSupported &&
                                  c.ApplicationMode == SettingApplicationMode.Live);

        if (lastRestore is { Status: RestoreStatus.Failed })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.RestorationNeeded,
                BadgeText: "Restoration needed",
                PlainLanguageMessage: "Restoration needed — original setting could not be restored.",
                CanEnableAdaptiveQuality: canEnable);
        }

        if (!canEnable)
        {
            string message = latestDiagnosis is { Verdict: StabilityVerdict.GpuBound }
                ? "GPU-bound — no compatible quality adapter"
                : (capabilityReport.UnsupportedReason ?? "Unsupported for this game");

            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.UnsupportedForGame,
                BadgeText: "Unsupported",
                PlainLanguageMessage: message,
                CanEnableAdaptiveQuality: false);
        }

        if (!adaptiveQualityEnabled)
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.Disabled,
                BadgeText: "Off",
                PlainLanguageMessage: "Adaptive quality is disabled.",
                CanEnableAdaptiveQuality: true);
        }

        if (latestDecision is { IsPausedByManualOverride: true } ||
            latestDecision is { Action: AdaptiveResolutionAction.PausedManualOverride })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.PausedManualSettingsChanged,
                BadgeText: "Paused",
                PlainLanguageMessage: "Paused — user changed graphics settings",
                CanEnableAdaptiveQuality: true);
        }

        if (latestDecision is { IsHaltedIneffective: true } ||
            latestDecision is { Action: AdaptiveResolutionAction.HaltedIneffective })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.Monitoring,
                BadgeText: "Monitoring",
                PlainLanguageMessage: latestDecision.StatusMessage,
                CanEnableAdaptiveQuality: true);
        }

        if (latestDecision is { Action: AdaptiveResolutionAction.StepDown or AdaptiveResolutionAction.StepUp })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.Active,
                BadgeText: "Active",
                PlainLanguageMessage: latestDecision.StatusMessage,
                CanEnableAdaptiveQuality: true);
        }

        if (latestDiagnosis is { Verdict: StabilityVerdict.CpuBound })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.Monitoring,
                BadgeText: "Monitoring",
                PlainLanguageMessage: "CPU-bound — resolution reduction would not help",
                CanEnableAdaptiveQuality: true);
        }

        if (latestDiagnosis is { Verdict: StabilityVerdict.GpuBound })
        {
            return new AdaptiveQualityStatusPresentation(
                Status: AdaptiveQualityUiStatus.Active,
                BadgeText: "Active",
                PlainLanguageMessage: "GPU-bound — adaptive resolution available",
                CanEnableAdaptiveQuality: true);
        }

        return new AdaptiveQualityStatusPresentation(
            Status: AdaptiveQualityUiStatus.Monitoring,
            BadgeText: "Monitoring",
            PlainLanguageMessage: "Monitoring — collecting a baseline",
            CanEnableAdaptiveQuality: true);
    }

    private static (TargetFpsMode Mode, int EffectiveFps, MotionBlurPreference DefaultBlur, bool UsedFallback)
        ResolvePresetTarget(GameProfile profile, ConsoleMotionPreset preset) =>
        preset switch
        {
            ConsoleMotionPreset.Performance => (TargetFpsMode.Performance60, 60, MotionBlurPreference.Off, false),
            ConsoleMotionPreset.Balanced => (TargetFpsMode.Balanced40, 40, MotionBlurPreference.Low, false),
            ConsoleMotionPreset.Cinematic => (TargetFpsMode.Cinematic30, 30, MotionBlurPreference.Cinematic, false),
            ConsoleMotionPreset.Adaptive => ResolveAdaptiveTarget(profile),
            _ => (TargetFpsMode.Balanced40, 40, MotionBlurPreference.Low, false)
        };

    private static (TargetFpsMode Mode, int EffectiveFps, MotionBlurPreference DefaultBlur, bool UsedFallback)
        ResolveAdaptiveTarget(GameProfile profile) =>
        profile.TargetFpsMode switch
        {
            TargetFpsMode.Performance60 => (TargetFpsMode.Performance60, 60, MotionBlurPreference.Balanced, false),
            TargetFpsMode.Balanced40 => (TargetFpsMode.Balanced40, 40, MotionBlurPreference.Balanced, false),
            TargetFpsMode.Cinematic30 => (TargetFpsMode.Cinematic30, 30, MotionBlurPreference.Balanced, false),
            TargetFpsMode.Custom => (TargetFpsMode.Custom, Math.Clamp(profile.CustomTargetFps, 15, 240), MotionBlurPreference.Balanced, false),
            TargetFpsMode.Off => (TargetFpsMode.Performance60, 60, MotionBlurPreference.Balanced, true),
            _ => (TargetFpsMode.Performance60, 60, MotionBlurPreference.Balanced, true)
        };

    private static string BuildSummary(
        ConsoleMotionPreset preset,
        int effectiveTargetFps,
        bool usableAdapter,
        string adapterDisplayName,
        int proposedChangeCount,
        int skippedCount,
        bool usedUncappedFallback)
    {
        string targetPhrase = usedUncappedFallback
            ? $"{effectiveTargetFps} FPS (fallback from uncapped profile)"
            : $"{effectiveTargetFps} FPS";

        if (!usableAdapter)
        {
            return $"{preset} preset targets {targetPhrase} in pacing-only mode (no verified game integration adapter matched).";
        }

        if (proposedChangeCount > 0 && skippedCount == 0)
        {
            return $"{preset} preset targets {targetPhrase} with {proposedChangeCount} verified setting change(s) via {adapterDisplayName}.";
        }

        if (proposedChangeCount > 0)
        {
            return $"{preset} preset targets {targetPhrase} with {proposedChangeCount} verified setting change(s) via {adapterDisplayName} ({skippedCount} unsupported item(s) skipped).";
        }

        return $"{preset} preset targets {targetPhrase} via {adapterDisplayName} with no game-setting changes proposed ({skippedCount} unsupported item(s) skipped).";
    }
}
