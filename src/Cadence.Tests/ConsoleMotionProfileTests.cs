using System.IO;
using Cadence.Models;
using Cadence.Services;
using Cadence.Services.AdaptiveQuality;
using Xunit;

namespace Cadence.Tests;

public sealed class ConsoleMotionProfileTests
{
    private static IntegrationCapabilityReport CreateNoOpReport(string? unsupportedReason = null) =>
        new(
            AdapterId: "noop",
            AdapterDisplayName: "No-Op Adapter",
            AdapterVersion: "1.0.0",
            Match: new IntegrationMatchResult(
                AdapterId: "noop",
                Confidence: IntegrationMatchConfidence.None,
                Reason: "No verified adapter matched."),
            Capabilities: [],
            UnsupportedReason: unsupportedReason);

    private static IntegrationCapabilityReport CreateVerifiedReport(
        bool supportsLiveDrs = false,
        double drsMin = 50.0,
        double drsMax = 100.0,
        bool supportsNativeMotionBlur = false,
        SettingApplicationMode drsMode = SettingApplicationMode.Live)
    {
        var capabilities = new List<IntegrationCapability>();
        if (supportsLiveDrs)
        {
            capabilities.Add(new IntegrationCapability(
                Kind: IntegrationCapabilityKind.DynamicInternalResolution,
                IsSupported: true,
                ApplicationMode: drsMode,
                MinValue: drsMin,
                MaxValue: drsMax));
        }

        if (supportsNativeMotionBlur)
        {
            capabilities.Add(new IntegrationCapability(
                Kind: IntegrationCapabilityKind.NativeMotionBlur,
                IsSupported: true,
                ApplicationMode: SettingApplicationMode.StagedForNextLaunch));
        }

        return new IntegrationCapabilityReport(
            AdapterId: "test-ue-adapter",
            AdapterDisplayName: "Test UE Adapter",
            AdapterVersion: "0.1.0",
            Match: new IntegrationMatchResult(
                AdapterId: "test-ue-adapter",
                Confidence: IntegrationMatchConfidence.Verified,
                Reason: "Exact title and build match."),
            Capabilities: capabilities);
    }

    private static StabilityDiagnosis CreateDiagnosis(StabilityVerdict verdict) =>
        new(
            Verdict: verdict,
            Headline: verdict.ToString(),
            Detail: string.Empty,
            Recommendation: string.Empty,
            RecommendedTargetFps: null,
            CulpritProcessName: null,
            ActiveOptimizations: StabilityOptimizationFlags.None,
            OnBudgetPercent: 95.0,
            SessionHitchCount: 0,
            LatestFrame: new FrameStabilitySnapshot(
                FrameCount: 600,
                LastWorkTimeMs: 16.0,
                AvgWorkTimeMs: 16.0,
                P99FrameTimeMs: 17.5,
                OnePercentLowFps: 57.0,
                HitchCount: 0,
                BudgetOverrunCount: 0,
                HeadroomPercent: 5.0,
                JitterMs: 0.4),
            LatestSystem: null,
            EvaluatedAtUtc: DateTimeOffset.UtcNow);

    [Fact]
    public void BuildPreview_NoOpAdapter_EmitsZeroChangesAndExplainsUnsupportedItems()
    {
        var service = new ConsoleMotionProfileService();
        var profile = new GameProfile { DisplayName = "Sample Game", TargetFpsMode = TargetFpsMode.Balanced40 };
        var report = CreateNoOpReport("No compatible quality adapter for this game.");

        ConsoleMotionProfilePreview cinematic = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Cinematic,
            report);

        Assert.Equal(TargetFpsMode.Cinematic30, cinematic.TargetFpsMode);
        Assert.Equal(30, cinematic.EffectiveTargetFps);
        Assert.False(cinematic.IsAdaptiveQualitySupported);
        Assert.False(cinematic.NativeMotionBlurSupported);
        Assert.Empty(cinematic.ProposedChanges);
        Assert.Contains(cinematic.SkippedUnsupportedItems, item => item.Contains("synthetic post-Present motion blur", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("pacing-only", cinematic.PlainLanguageSummary, StringComparison.OrdinalIgnoreCase);

        ConsoleMotionProfilePreview adaptive = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Adaptive,
            report);

        Assert.Equal(TargetFpsMode.Balanced40, adaptive.TargetFpsMode);
        Assert.Equal(40, adaptive.EffectiveTargetFps);
        Assert.False(adaptive.IsAdaptiveQualitySupported);
        Assert.Empty(adaptive.ProposedChanges);
        Assert.Equal(2, adaptive.SkippedUnsupportedItems.Count);
        Assert.Contains(adaptive.SkippedUnsupportedItems, item => item.Contains("No compatible quality adapter", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void BuildPreview_VerifiedAdapterWithNativeMotionBlur_EmitsChangeAndRespectsUserOverride()
    {
        var service = new ConsoleMotionProfileService();
        var profile = new GameProfile { DisplayName = "UE Sandbox" };
        var report = CreateVerifiedReport(supportsNativeMotionBlur: true);

        ConsoleMotionProfilePreview defaultCinematic = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Cinematic,
            report);

        Assert.True(defaultCinematic.NativeMotionBlurSupported);
        Assert.Equal(MotionBlurPreference.Cinematic, defaultCinematic.ProposedMotionBlurPreference);
        GameSettingChange blurChange = Assert.Single(defaultCinematic.ProposedChanges);
        Assert.Equal("MotionBlur", blurChange.SettingKey);
        Assert.Equal("Cinematic", blurChange.ProposedValue);
        Assert.Equal(IntegrationCapabilityKind.NativeMotionBlur, blurChange.Capability);
        Assert.Empty(defaultCinematic.SkippedUnsupportedItems);

        ConsoleMotionProfilePreview overrideOff = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Cinematic,
            report,
            userMotionBlurOverride: MotionBlurPreference.Off);

        Assert.Equal(MotionBlurPreference.Off, overrideOff.ProposedMotionBlurPreference);
        GameSettingChange offChange = Assert.Single(overrideOff.ProposedChanges);
        Assert.Equal("Off", offChange.ProposedValue);

        ConsoleMotionProfilePreview gameDefault = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Cinematic,
            report,
            userMotionBlurOverride: MotionBlurPreference.GameDefault);

        Assert.Equal(MotionBlurPreference.GameDefault, gameDefault.ProposedMotionBlurPreference);
        Assert.Empty(gameDefault.ProposedChanges);
        Assert.Empty(gameDefault.SkippedUnsupportedItems);
    }

    [Fact]
    public void BuildPreview_AdaptivePresetWithLiveDrs_EmitsClampedBounds()
    {
        var service = new ConsoleMotionProfileService();
        var profile = new GameProfile { DisplayName = "UE Sandbox", TargetFpsMode = TargetFpsMode.Custom, CustomTargetFps = 48 };
        var report = CreateVerifiedReport(supportsLiveDrs: true, drsMin: 60.0, drsMax: 95.0, supportsNativeMotionBlur: false);

        ConsoleMotionProfilePreview preview = service.BuildPreview(
            profile,
            ConsoleMotionPreset.Adaptive,
            report,
            userMotionBlurOverride: MotionBlurPreference.GameDefault,
            userMinScalePercent: 40.0,
            userMaxScalePercent: 120.0);

        Assert.True(preview.IsAdaptiveQualitySupported);
        Assert.False(preview.NativeMotionBlurSupported);
        Assert.Equal(TargetFpsMode.Custom, preview.TargetFpsMode);
        Assert.Equal(48, preview.EffectiveTargetFps);

        GameSettingChange drsChange = Assert.Single(preview.ProposedChanges);
        Assert.Equal("DynamicInternalResolution", drsChange.SettingKey);
        Assert.Equal("60-95%", drsChange.ProposedValue);
        Assert.Equal(IntegrationCapabilityKind.DynamicInternalResolution, drsChange.Capability);
        Assert.Equal(60.0, drsChange.NumericValue);
        Assert.Empty(preview.SkippedUnsupportedItems);
    }

    [Fact]
    public void BuildPreview_CoexistenceNotes_AreTruthfulForFrameGenAndExternalUpscalers()
    {
        var service = new ConsoleMotionProfileService();
        var report = CreateNoOpReport();

        var fgEnabledProfile = new GameProfile { EnableFrameGenCoordination = true };
        ConsoleMotionProfilePreview enabledPreview = service.BuildPreview(
            fgEnabledProfile,
            ConsoleMotionPreset.Performance,
            report);

        Assert.True(enabledPreview.FrameGenCoordinationEnabled);
        Assert.Contains("does not generate frames", enabledPreview.FrameGenCoordinationNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("DLL filenames", enabledPreview.FrameGenCoordinationNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("managed independently outside Cadence", enabledPreview.ExternalUpscalerNote, StringComparison.OrdinalIgnoreCase);

        var fgDisabledProfile = new GameProfile { EnableFrameGenCoordination = false };
        ConsoleMotionProfilePreview disabledPreview = service.BuildPreview(
            fgDisabledProfile,
            ConsoleMotionPreset.Performance,
            report);

        Assert.False(disabledPreview.FrameGenCoordinationEnabled);
        Assert.Contains("off", disabledPreview.FrameGenCoordinationNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("OptiScaler", disabledPreview.ExternalUpscalerNote, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveStatus_MapsAllTruthfulStatesCorrectly()
    {
        var service = new ConsoleMotionProfileService();
        var unsupportedReport = CreateNoOpReport();
        var drsReport = CreateVerifiedReport(supportsLiveDrs: true);

        // 1. Failed restore takes highest priority.
        var failedRestore = new RestoreSettingsResult(
            RestoreStatus.Failed,
            "Failed to write config.",
            [],
            [],
            RecoveryRecordPersisted: true);
        AdaptiveQualityStatusPresentation restoreStatus = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport,
            lastRestore: failedRestore);
        Assert.Equal(AdaptiveQualityUiStatus.RestorationNeeded, restoreStatus.Status);
        Assert.Equal("Restoration needed", restoreStatus.BadgeText);
        Assert.Contains("original setting could not be restored", restoreStatus.PlainLanguageMessage, StringComparison.OrdinalIgnoreCase);

        // 2. Unsupported with GPU-bound diagnosis.
        AdaptiveQualityStatusPresentation unsupportedGpu = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: unsupportedReport,
            latestDiagnosis: CreateDiagnosis(StabilityVerdict.GpuBound));
        Assert.Equal(AdaptiveQualityUiStatus.UnsupportedForGame, unsupportedGpu.Status);
        Assert.False(unsupportedGpu.CanEnableAdaptiveQuality);
        Assert.Equal("GPU-bound — no compatible quality adapter", unsupportedGpu.PlainLanguageMessage);

        // 3. Unsupported general fallback.
        AdaptiveQualityStatusPresentation unsupportedGeneral = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: unsupportedReport);
        Assert.Equal(AdaptiveQualityUiStatus.UnsupportedForGame, unsupportedGeneral.Status);
        Assert.Equal("Unsupported for this game", unsupportedGeneral.PlainLanguageMessage);

        // 4. Disabled when adapter supports live DRS.
        AdaptiveQualityStatusPresentation disabled = service.ResolveStatus(
            adaptiveQualityEnabled: false,
            capabilityReport: drsReport);
        Assert.Equal(AdaptiveQualityUiStatus.Disabled, disabled.Status);
        Assert.True(disabled.CanEnableAdaptiveQuality);

        // 5. Paused by manual user edit.
        var pausedDecision = new AdaptiveResolutionDecision(
            AdaptiveResolutionAction.PausedManualOverride,
            85.0,
            85.0,
            AtMinimumScale: false,
            IsHaltedIneffective: false,
            IsPausedByManualOverride: true,
            StatusMessage: "Paused — user changed graphics settings.");
        AdaptiveQualityStatusPresentation paused = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport,
            latestDecision: pausedDecision);
        Assert.Equal(AdaptiveQualityUiStatus.PausedManualSettingsChanged, paused.Status);
        Assert.Equal("Paused — user changed graphics settings", paused.PlainLanguageMessage);

        // 6. Active on StepDown.
        var stepDownDecision = new AdaptiveResolutionDecision(
            AdaptiveResolutionAction.StepDown,
            90.0,
            85.0,
            AtMinimumScale: false,
            IsHaltedIneffective: false,
            IsPausedByManualOverride: false,
            StatusMessage: "GPU-bound — stepped render scale 90.0% → 85.0%.");
        AdaptiveQualityStatusPresentation activeStep = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport,
            latestDecision: stepDownDecision);
        Assert.Equal(AdaptiveQualityUiStatus.Active, activeStep.Status);
        Assert.Equal(stepDownDecision.StatusMessage, activeStep.PlainLanguageMessage);

        // 7. Monitoring on CPU-bound diagnosis.
        AdaptiveQualityStatusPresentation cpuBound = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport,
            latestDiagnosis: CreateDiagnosis(StabilityVerdict.CpuBound));
        Assert.Equal(AdaptiveQualityUiStatus.Monitoring, cpuBound.Status);
        Assert.Equal("CPU-bound — resolution reduction would not help", cpuBound.PlainLanguageMessage);

        // 8. Active on GPU-bound diagnosis (no step decision yet).
        AdaptiveQualityStatusPresentation gpuBound = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport,
            latestDiagnosis: CreateDiagnosis(StabilityVerdict.GpuBound));
        Assert.Equal(AdaptiveQualityUiStatus.Active, gpuBound.Status);
        Assert.Equal("GPU-bound — adaptive resolution available", gpuBound.PlainLanguageMessage);

        // 9. Default baseline monitoring.
        AdaptiveQualityStatusPresentation baseline = service.ResolveStatus(
            adaptiveQualityEnabled: true,
            capabilityReport: drsReport);
        Assert.Equal(AdaptiveQualityUiStatus.Monitoring, baseline.Status);
        Assert.Equal("Monitoring — collecting a baseline", baseline.PlainLanguageMessage);
    }

    [Fact]
    public void GameProfile_Clone_CopiesAdaptiveQualityAndConsoleMotionFields()
    {
        var original = new GameProfile
        {
            DisplayName = "Clone Test",
            ExeName = "clonetest.exe",
            EnableAdaptiveQuality = true,
            ConsoleMotionPreset = ConsoleMotionPreset.Adaptive,
            MotionBlurPreference = MotionBlurPreference.Low,
            AdaptiveMinScalePercent = 62.5,
            AdaptiveMaxScalePercent = 95.0
        };

        GameProfile clone = original.Clone();

        Assert.True(clone.EnableAdaptiveQuality);
        Assert.Equal(ConsoleMotionPreset.Adaptive, clone.ConsoleMotionPreset);
        Assert.Equal(MotionBlurPreference.Low, clone.MotionBlurPreference);
        Assert.Equal(62.5, clone.AdaptiveMinScalePercent);
        Assert.Equal(95.0, clone.AdaptiveMaxScalePercent);
    }

    [Fact]
    public void ConfigStore_LoadConfig_SanitizesInvalidAdaptiveQualityFieldsAndDefaultsLegacyProfilesOff()
    {
        string tempDir = Path.Combine(Path.GetTempPath(), $"cadence-m5-{Guid.NewGuid():N}");
        Directory.CreateDirectory(tempDir);
        try
        {
            string configPath = Path.Combine(tempDir, "config.json");
            const string json = """
                {
                  "Profiles": [
                    {
                      "ExeName": "legacy.exe",
                      "DisplayName": "Legacy Game"
                    },
                    {
                      "ExeName": "invalid.exe",
                      "DisplayName": "Invalid Bounds",
                      "ConsoleMotionPreset": 999,
                      "MotionBlurPreference": 999,
                      "AdaptiveMinScalePercent": 10.0,
                      "AdaptiveMaxScalePercent": 20.0
                    }
                  ]
                }
                """;
            File.WriteAllText(configPath, json);

            var store = new ConfigStore(tempDir);
            AppConfig loaded = store.LoadConfig();

            Assert.Equal(2, loaded.Profiles.Count);

            GameProfile legacy = loaded.Profiles[0];
            Assert.False(legacy.EnableAdaptiveQuality);
            Assert.Equal(ConsoleMotionPreset.Balanced, legacy.ConsoleMotionPreset);
            Assert.Equal(MotionBlurPreference.GameDefault, legacy.MotionBlurPreference);
            Assert.Equal(67.0, legacy.AdaptiveMinScalePercent);
            Assert.Equal(100.0, legacy.AdaptiveMaxScalePercent);

            GameProfile invalid = loaded.Profiles[1];
            Assert.False(invalid.EnableAdaptiveQuality);
            Assert.Equal(ConsoleMotionPreset.Balanced, invalid.ConsoleMotionPreset);
            Assert.Equal(MotionBlurPreference.GameDefault, invalid.MotionBlurPreference);
            Assert.Equal(50.0, invalid.AdaptiveMinScalePercent);
            Assert.Equal(50.0, invalid.AdaptiveMaxScalePercent);
        }
        finally
        {
            Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void ProfilePortabilityService_Import_SanitizesAdaptiveQualityBoundsAndDisablesAutoEnable()
    {
        const string json = """
            {
              "SchemaVersion": 1,
              "Profiles": [
                {
                  "ExeName": "portable.exe",
                  "DisplayName": "Portable Game",
                  "EnableAdaptiveQuality": true,
                  "ConsoleMotionPreset": "Cinematic",
                  "MotionBlurPreference": "Cinematic",
                  "AdaptiveMinScalePercent": 120.0,
                  "AdaptiveMaxScalePercent": 30.0
                }
              ]
            }
            """;

        var targets = new List<GameProfile>();
        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, targets);

        Assert.Equal(1, result.ImportedCount);
        GameProfile imported = Assert.Single(targets);
        Assert.False(imported.EnableAdaptiveQuality);
        Assert.Equal(ConsoleMotionPreset.Cinematic, imported.ConsoleMotionPreset);
        Assert.Equal(MotionBlurPreference.Cinematic, imported.MotionBlurPreference);
        Assert.Equal(100.0, imported.AdaptiveMinScalePercent);
        Assert.Equal(100.0, imported.AdaptiveMaxScalePercent);
    }
}
