using Cadence.Models;
using Cadence.Services;
using Cadence.Services.AdaptiveQuality;
using Xunit;

namespace Cadence.Tests;

public sealed class AdaptiveResolutionGovernorTests
{
    private static IntegrationCapabilityReport LiveDrsReport(
        double minScale = 60.0,
        double maxScale = 100.0,
        SettingApplicationMode mode = SettingApplicationMode.Live,
        IntegrationMatchConfidence confidence = IntegrationMatchConfidence.Verified) =>
        new(
            AdapterId: "test.ue.drs",
            AdapterDisplayName: "Test UE DRS Adapter",
            AdapterVersion: "1.0.0",
            Match: new IntegrationMatchResult("test.ue.drs", confidence, "Matched test."),
            Capabilities:
            [
                new IntegrationCapability(
                    IntegrationCapabilityKind.DynamicInternalResolution,
                    IsSupported: true,
                    ApplicationMode: mode,
                    MinValue: minScale,
                    MaxValue: maxScale)
            ]);

    private static StabilityDiagnosis Diag(
        StabilityVerdict verdict,
        DateTimeOffset now,
        double? gpuExecMs = 24.5,
        InstrumentationStatus gpuStatus = InstrumentationStatus.Available,
        DiagnosisConfidence confidence = DiagnosisConfidence.High,
        MeasurementFreshness freshness = MeasurementFreshness.Fresh)
    {
        var snap = new FrameStabilitySnapshot(
            FrameCount: 240,
            LastWorkTimeMs: 18.0,
            AvgWorkTimeMs: 18.0,
            P99FrameTimeMs: 25.0,
            OnePercentLowFps: 40.0,
            HitchCount: 0,
            BudgetOverrunCount: 0,
            HeadroomPercent: 0.0,
            JitterMs: 0.4,
            GpuExecutionTimeMs: gpuExecMs,
            GpuExecutionStatus: gpuStatus,
            SampledAtUtc: now);

        return new StabilityDiagnosis(
            Verdict: verdict,
            Headline: verdict.ToString(),
            Detail: "Test diagnosis",
            Recommendation: "None",
            RecommendedTargetFps: null,
            CulpritProcessName: null,
            ActiveOptimizations: StabilityOptimizationFlags.None,
            OnBudgetPercent: 95.0,
            SessionHitchCount: 0,
            LatestFrame: snap,
            LatestSystem: null,
            EvaluatedAtUtc: now,
            Instrumentation: snap.BuildInstrumentationReport(NativeGraphicsApi.DirectX12, now),
            SystemTelemetryFreshness: freshness,
            SystemTelemetryAgeMs: freshness == MeasurementFreshness.Fresh ? 200.0 : 12000.0,
            Details: new StabilityDiagnosisDetails(confidence, [], now.AddSeconds(-1), now, null));
    }

    [Fact]
    public void Governor_UnsupportedOrNonLiveAdapter_ReturnsUnsupportedNoOp()
    {
        var gov = new AdaptiveResolutionGovernor();
        DateTimeOffset t = new(2026, 12, 27, 13, 0, 0, TimeSpan.Zero);

        var unverified = gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t), LiveDrsReport(confidence: IntegrationMatchConfidence.Unconfirmed), 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.Unsupported, unverified.Action);

        var restartOnly = gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t), LiveDrsReport(mode: SettingApplicationMode.RequiresRestart), 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.Unsupported, restartOnly.Action);
    }

    [Fact]
    public void Governor_CpuBoundScanoutAndShaderSpike_NeverReducesRenderScale()
    {
        var gov = new AdaptiveResolutionGovernor();
        var report = LiveDrsReport();
        DateTimeOffset t = new(2026, 12, 27, 13, 1, 0, TimeSpan.Zero);

        foreach (StabilityVerdict verdict in new[]
                 {
                     StabilityVerdict.CpuBound,
                     StabilityVerdict.ScanoutCadenceDrift,
                     StabilityVerdict.BackgroundInterference,
                     StabilityVerdict.MemoryOrPagingHitch,
                     StabilityVerdict.PacingJitter
                 })
        {
            for (int i = 0; i < 4; i++)
            {
                var d = gov.Evaluate(t.AddSeconds(i), Diag(verdict, t.AddSeconds(i)), report, 40, enabled: true);
                Assert.Equal(AdaptiveResolutionAction.None, d.Action);
                Assert.Equal(100.0, gov.CurrentScalePercent);
            }
        }

        // Shader spike while GPU-bound also ignored
        var spike = gov.Evaluate(t.AddSeconds(10), Diag(StabilityVerdict.GpuBound, t.AddSeconds(10)), report, 40, enabled: true, isShaderSpike: true);
        Assert.Equal(AdaptiveResolutionAction.None, spike.Action);
        Assert.Equal(100.0, gov.CurrentScalePercent);
    }

    [Fact]
    public void Governor_MissingOrDisjointGpuExecutionTime_DoesNotAutomateDrs()
    {
        var gov = new AdaptiveResolutionGovernor();
        var report = LiveDrsReport();
        DateTimeOffset t = new(2026, 12, 27, 13, 2, 0, TimeSpan.Zero);

        for (int i = 0; i < 4; i++)
        {
            var missing = gov.Evaluate(t.AddSeconds(i), Diag(StabilityVerdict.GpuBound, t.AddSeconds(i), gpuExecMs: null, gpuStatus: InstrumentationStatus.NotInstrumented), report, 40, enabled: true);
            Assert.Equal(AdaptiveResolutionAction.None, missing.Action);

            var disjoint = gov.Evaluate(t.AddSeconds(10 + i), Diag(StabilityVerdict.GpuBound, t.AddSeconds(10 + i), gpuExecMs: 24.5, gpuStatus: InstrumentationStatus.Disjoint), report, 40, enabled: true);
            Assert.Equal(AdaptiveResolutionAction.None, disjoint.Action);
        }

        Assert.Equal(100.0, gov.CurrentScalePercent);
    }

    [Fact]
    public void Governor_SustainedGpuBound_StepsDownThenRecoversMoreSlowlyWithBoundsClamping()
    {
        var gov = new AdaptiveResolutionGovernor();
        gov.Reset(initialScalePercent: 100.0, userMinScalePercent: 95.0, userMaxScalePercent: 100.0);
        var report = LiveDrsReport(minScale: 50.0, maxScale: 100.0);
        DateTimeOffset t = new(2026, 12, 27, 13, 3, 0, TimeSpan.Zero);

        // Tick 1 overload confirms nothing yet
        var d1 = gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t, gpuExecMs: 24.5), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.None, d1.Action);

        // Tick 2 overload steps down 100% -> 95% (clamped to user floor 95%)
        var d2 = gov.Evaluate(t.AddSeconds(1), Diag(StabilityVerdict.GpuBound, t.AddSeconds(1), gpuExecMs: 24.5), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.StepDown, d2.Action);
        Assert.Equal(100.0, d2.CurrentScalePercent);
        Assert.Equal(95.0, d2.ProposedScalePercent);
        Assert.True(d2.AtMinimumScale);

        // Cooldown elapsed, GPU time improved to 16.0 ms -> 11 ticks hold, 12th tick recovers +2.5% -> 97.5%
        DateTimeOffset recStart = t.AddSeconds(8);
        for (int i = 0; i < 11; i++)
        {
            var hold = gov.Evaluate(recStart.AddSeconds(i), Diag(StabilityVerdict.Stable, recStart.AddSeconds(i), gpuExecMs: 16.0), report, 40, enabled: true);
            Assert.Equal(AdaptiveResolutionAction.None, hold.Action);
        }

        var up = gov.Evaluate(recStart.AddSeconds(11), Diag(StabilityVerdict.Stable, recStart.AddSeconds(11), gpuExecMs: 16.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.StepUp, up.Action);
        Assert.Equal(95.0, up.CurrentScalePercent);
        Assert.Equal(97.5, up.ProposedScalePercent);
    }

    [Fact]
    public void Governor_IneffectiveReduction_HaltsFurtherStepDowns()
    {
        var gov = new AdaptiveResolutionGovernor();
        var report = LiveDrsReport(minScale: 50.0, maxScale: 100.0);
        DateTimeOffset t = new(2026, 12, 27, 13, 4, 0, TimeSpan.Zero);

        gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t, gpuExecMs: 25.0), report, 40, enabled: true);
        var step = gov.Evaluate(t.AddSeconds(1), Diag(StabilityVerdict.GpuBound, t.AddSeconds(1), gpuExecMs: 25.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.StepDown, step.Action);

        // After cooldown, GPU time is still 24.8 ms (< 3% improvement) -> halts further reductions.
        var halted = gov.Evaluate(t.AddSeconds(8), Diag(StabilityVerdict.GpuBound, t.AddSeconds(8), gpuExecMs: 24.8), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.HaltedIneffective, halted.Action);
        Assert.True(gov.IsHaltedIneffective);
        Assert.Equal(95.0, gov.CurrentScalePercent);
    }

    [Fact]
    public void Governor_ManualOverride_ImmediatelyPausesAutomation()
    {
        var gov = new AdaptiveResolutionGovernor();
        var report = LiveDrsReport();
        DateTimeOffset t = new(2026, 12, 27, 13, 5, 0, TimeSpan.Zero);

        gov.NotifyManualSettingsChange();
        var paused = gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t, gpuExecMs: 26.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.PausedManualOverride, paused.Action);
        Assert.True(gov.IsPausedByManualOverride);

        gov.ResumeFromManualPause(90.0);
        Assert.False(gov.IsPausedByManualOverride);
        Assert.Equal(90.0, gov.CurrentScalePercent);
    }

    [Fact]
    public void Governor_RateLimitCap_PreventsOscillationWithinOneMinute()
    {
        var options = new AdaptiveResolutionGovernorOptions
        {
            OverloadRequiredConsecutiveTicks = 1,
            TransitionCooldown = TimeSpan.FromSeconds(2),
            MaxChangesPerMinute = 2,
            MinImprovementFraction = 0.01
        };
        var gov = new AdaptiveResolutionGovernor(options);
        var report = LiveDrsReport(minScale: 50.0, maxScale: 100.0);
        DateTimeOffset t = new(2026, 12, 27, 13, 6, 0, TimeSpan.Zero);

        // Step 1: 100 -> 95 (26.0 ms baseline)
        var s1 = gov.Evaluate(t, Diag(StabilityVerdict.GpuBound, t, gpuExecMs: 26.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.StepDown, s1.Action);

        // Step 2: 95 -> 90 (25.0 ms -> >3.8% improvement)
        var s2 = gov.Evaluate(t.AddSeconds(3), Diag(StabilityVerdict.GpuBound, t.AddSeconds(3), gpuExecMs: 25.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.StepDown, s2.Action);

        // Attempt 3 within 60s -> blocked by MaxChangesPerMinute = 2
        var blocked = gov.Evaluate(t.AddSeconds(6), Diag(StabilityVerdict.GpuBound, t.AddSeconds(6), gpuExecMs: 24.0), report, 40, enabled: true);
        Assert.Equal(AdaptiveResolutionAction.None, blocked.Action);
        Assert.Equal(90.0, gov.CurrentScalePercent);
        Assert.Contains("Rate limit", blocked.StatusMessage);
    }

    [Fact]
    public void Arbitrator_HoldsAutoTierWhileDrsHasHeadroomAndReleasesAtFloorOrUnsupported()
    {
        var headroom = new AdaptiveResolutionDecision(
            AdaptiveResolutionAction.StepDown, 100.0, 95.0, AtMinimumScale: false, IsHaltedIneffective: false, IsPausedByManualOverride: false, "Stepping down.");
        var hold = AdaptiveOptimizationArbitrator.Arbitrate(headroom, drsEnabled: true);
        Assert.False(hold.AllowAutoTierStepDown);
        Assert.False(hold.AllowAutoTierStepUp);

        var atFloor = headroom with { AtMinimumScale = true, Action = AdaptiveResolutionAction.None };
        var releaseFloor = AdaptiveOptimizationArbitrator.Arbitrate(atFloor, drsEnabled: true);
        Assert.True(releaseFloor.AllowAutoTierStepDown);
        Assert.True(releaseFloor.AllowAutoTierStepUp);

        var unsupported = headroom with { Action = AdaptiveResolutionAction.Unsupported };
        Assert.True(AdaptiveOptimizationArbitrator.Arbitrate(unsupported, drsEnabled: true).AllowAutoTierStepDown);

        var halted = headroom with { Action = AdaptiveResolutionAction.HaltedIneffective, IsHaltedIneffective = true };
        Assert.True(AdaptiveOptimizationArbitrator.Arbitrate(halted, drsEnabled: true).AllowAutoTierStepDown);

        Assert.True(AdaptiveOptimizationArbitrator.Arbitrate(headroom, drsEnabled: false).AllowAutoTierStepDown);
    }
}
