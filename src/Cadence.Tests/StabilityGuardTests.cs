using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class StabilityGuardTests
{
    private sealed class FakeDisplay : IDisplayService
    {
        public DisplayCapabilities Caps { get; set; } = new()
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 2560,
            Height = 1440,
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };

        public List<int> SetRefreshCalls { get; } = [];
        public DisplayCapabilities GetPrimaryDisplayCapabilities() => Caps;
        public bool SetRefreshRate(int refreshRateHz)
        {
            SetRefreshCalls.Add(refreshRateHz);
            return true;
        }
    }

    private sealed class FakeEngine : INativeEngineService
    {
        public List<(RationalFps Fps, NativePacingMode Mode, NativeFeatureFlags Flags)> UpdateCalls { get; } = [];
        public List<(StabilityVerdict Verdict, StabilityOptimizationFlags Flags, uint RecommendedFps, string? Culprit)> StabilityCalls { get; } = [];

        public bool IsProtectedExecutable(string? exeName) => NativeEngineService.CheckProtectedExecutable(exeName);
        public NativeEngineStatus GetStatus() => new(true, "hook.dll", true, 7777, NativeGraphicsApi.Vulkan, 40.0, 25.0, true);
        public NativeAttachResult AttachAndConfigure(string exeName, RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, string? expectedExePath = null, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC) =>
            new(true, 7777, "Attached");
        public bool UpdateActiveConfig(RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
        {
            UpdateCalls.Add((targetFps, pacingMode, flags));
            return true;
        }
        public bool UpdateStabilityStatus(StabilityVerdict verdict, StabilityOptimizationFlags flags, uint recommendedFps, string? culpritProcessName)
        {
            StabilityCalls.Add((verdict, flags, recommendedFps, culpritProcessName));
            return true;
        }
        public void ClearActiveConfig() { }
        public void Dispose() { }
    }

    private sealed class FakeWatcher : IProcessWatcher
    {
        public event EventHandler<string>? ProfileProcessStarted;
        public event EventHandler<string>? ProfileProcessExited;
        public event EventHandler<string>? ProfileProcessInstanceChanged;
        public void UpdateWatchedExecutables(IEnumerable<string> exeNames) { }
        public void Start() { }
        public void Stop() { }
        public IReadOnlyList<RunningAppInfo> GetRunningWindowedApps() => [];
        public void TriggerExit(string exe) => ProfileProcessExited?.Invoke(this, exe);
        public void TriggerStart(string exe) => ProfileProcessStarted?.Invoke(this, exe);
        public void TriggerInstanceChanged(string exe) => ProfileProcessInstanceChanged?.Invoke(this, exe);
        public void Dispose() { }
    }

    private sealed class InMemoryConfig : IConfigStore
    {
        public string DataDirectory => string.Empty;
        public AppConfig Config { get; set; } = new();
        public RecoveryState? Recovery { get; set; }
        public AppConfig LoadConfig() => Config;
        public void SaveConfig(AppConfig config) => Config = config;
        public RecoveryState? LoadRecoveryState() => Recovery;
        public void SaveRecoveryStateAtomic(RecoveryState state) => Recovery = state;
        public void ClearRecoveryState() => Recovery = null;
    }

    private sealed class StubSystemTelemetryProvider : ISystemTelemetryProvider
    {
        public SystemTelemetrySample? NextSample { get; set; }
        public int ResetCalls { get; private set; }
        public SystemTelemetrySample? Sample(uint targetPid) => NextSample;
        public void Reset() => ResetCalls++;
        public void Dispose() { }
    }

    private static FrameStabilitySnapshot Frame(
        ulong count,
        double avgWorkMs,
        double onePctLow = 40.0,
        uint hitches = 0,
        uint overruns = 0,
        double jitterMs = 0.4) => new(
            FrameCount: count,
            LastWorkTimeMs: avgWorkMs,
            AvgWorkTimeMs: avgWorkMs,
            P99FrameTimeMs: onePctLow > 0 ? 1000.0 / onePctLow : 0,
            OnePercentLowFps: onePctLow,
            HitchCount: hitches,
            BudgetOverrunCount: overruns,
            HeadroomPercent: avgWorkMs < 25.0 ? ((25.0 - avgWorkMs) / 25.0) * 100.0 : 0.0,
            JitterMs: jitterMs);

    private static SystemTelemetrySample Sys(
        double peakThreadCpu = 45.0,
        double sysCpu = 30.0,
        double ramPct = 55.0,
        ulong availRamMb = 12000,
        double? gpuPct = 65.0,
        double? vramPct = 60.0,
        string topBg = "svchost.exe",
        double topBgCpu = 1.2,
        double pageFaultsPerSec = 50.0,
        bool powerSaver = false) => new(
            TargetProcessCpuPercent: 25.0,
            TargetPeakThreadCpuPercent: peakThreadCpu,
            SystemCpuPercent: sysCpu,
            TargetWorkingSetMb: 4200.0,
            TargetPageFaultsPerSec: pageFaultsPerSec,
            RamUsagePercent: ramPct,
            AvailableRamMb: availRamMb,
            GpuUtilizationPercent: gpuPct,
            VramUsagePercent: vramPct,
            TopBackgroundProcessName: topBg,
            TopBackgroundProcessCpuPercent: topBgCpu,
            IsPowerSaverPlanActive: powerSaver,
            SampledAtUtc: DateTimeOffset.UtcNow);

    // ---------------- CpuTopologyAnalyzer ----------------

    [Fact]
    public void CpuTopologyAnalyzer_HybridIntelCpu_ReturnsPCoreMask()
    {
        List<CpuCoreInfo> cores = [];
        for (byte i = 0; i < 8; i++) cores.Add(new CpuCoreInfo(i, 0, i, EfficiencyClass: 1));
        for (byte i = 8; i < 16; i++) cores.Add(new CpuCoreInfo(i, 0, i, EfficiencyClass: 0));

        (nuint mask, int pCount, int total, bool isHybrid) = CpuTopologyAnalyzer.ComputePCoreMask(cores);

        Assert.True(isHybrid);
        Assert.Equal(8, pCount);
        Assert.Equal(16, total);
        Assert.Equal((nuint)0x00FFu, mask);
    }

    [Fact]
    public void CpuTopologyAnalyzer_HomogeneousAmdCpu_LeavesMaskUnrestricted()
    {
        List<CpuCoreInfo> cores = [];
        for (byte i = 0; i < 16; i++) cores.Add(new CpuCoreInfo(i, 0, i, EfficiencyClass: 0));

        (nuint mask, int pCount, int total, bool isHybrid) = CpuTopologyAnalyzer.ComputePCoreMask(cores);

        Assert.False(isHybrid);
        Assert.Equal(16, pCount);
        Assert.Equal(16, total);
        Assert.Equal((nuint)0, mask);
    }

    [Fact]
    public void CpuTopologyAnalyzer_BelowFourPCores_AppliesSafetyFloorMaskZero()
    {
        List<CpuCoreInfo> cores =
        [
            new CpuCoreInfo(0, 0, 0, EfficiencyClass: 1),
            new CpuCoreInfo(1, 0, 1, EfficiencyClass: 1),
            new CpuCoreInfo(2, 0, 2, EfficiencyClass: 0),
            new CpuCoreInfo(3, 0, 3, EfficiencyClass: 0),
            new CpuCoreInfo(4, 0, 4, EfficiencyClass: 0),
            new CpuCoreInfo(5, 0, 5, EfficiencyClass: 0)
        ];

        (nuint mask, int pCount, int total, bool isHybrid) = CpuTopologyAnalyzer.ComputePCoreMask(cores);

        Assert.True(isHybrid);
        Assert.Equal(2, pCount);
        Assert.Equal(6, total);
        Assert.Equal((nuint)0, mask);
    }

    // ---------------- BottleneckAnalyzer ----------------

    [Fact]
    public void BottleneckAnalyzer_WarmupThenStableAndBottleneckVerdicts()
    {
        var analyzer = new BottleneckAnalyzer();

        // Warm-up (< 3 samples or < 30 frames)
        var d1 = analyzer.Evaluate(Frame(10, 14.0), Sys(), 40, StabilityOptimizationFlags.None);
        var d2 = analyzer.Evaluate(Frame(25, 14.0), Sys(), 40, StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.Unknown, d1.Verdict);
        Assert.Equal(StabilityVerdict.Unknown, d2.Verdict);

        // Steady 14ms under 40 FPS (25ms budget) -> Stable
        var d3 = analyzer.Evaluate(Frame(60, 14.0), Sys(), 40, StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.Stable, d3.Verdict);

        // Background CPU hog (MsMpEng.exe at 24%)
        var dBg = analyzer.Evaluate(
            Frame(100, 18.0, 22.0, hitches: 2, overruns: 5, jitterMs: 5.0),
            Sys(topBg: "MsMpEng.exe", topBgCpu: 24.0),
            40,
            StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.BackgroundInterference, dBg.Verdict);
        Assert.Equal("MsMpEng.exe", dBg.CulpritProcessName);

        // VRAM / Paging hitch
        var dMem = analyzer.Evaluate(
            Frame(140, 20.0, 20.0, hitches: 4, overruns: 10, jitterMs: 6.0),
            Sys(vramPct: 96.5),
            40,
            StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.MemoryOrPagingHitch, dMem.Verdict);

        // CPU thread bottleneck
        var dCpu = analyzer.Evaluate(
            Frame(180, 27.0, 28.0, hitches: 4, overruns: 25, jitterMs: 4.5),
            Sys(peakThreadCpu: 95.0, gpuPct: 68.0),
            40,
            StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.CpuBound, dCpu.Verdict);
        Assert.Contains("Optimize CPU scheduling", dCpu.Recommendation);

        // GPU budget overrun at 60 FPS with 19ms work -> recommends 40 FPS
        var dGpu = analyzer.Evaluate(
            Frame(240, 19.0, 48.0, hitches: 4, overruns: 55, jitterMs: 2.8),
            Sys(peakThreadCpu: 55.0, gpuPct: 98.0),
            60,
            StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.GpuBound, dGpu.Verdict);
        Assert.Equal(40, dGpu.RecommendedTargetFps);

        // Power Saver pacing jitter
        var dPower = analyzer.Evaluate(
            Frame(280, 15.0, 31.0, hitches: 6, overruns: 55, jitterMs: 4.2),
            Sys(peakThreadCpu: 40.0, gpuPct: 50.0, powerSaver: true),
            40,
            StabilityOptimizationFlags.None);
        Assert.Equal(StabilityVerdict.PacingJitter, dPower.Verdict);
        Assert.Contains("Power Saver", dPower.Headline);

        SessionHealthSummary summary = analyzer.BuildSessionSummary(
            "Red Dead Redemption 2",
            "RDR2.exe",
            NativeGraphicsApi.Vulkan,
            DateTimeOffset.UtcNow.AddMinutes(-5),
            DateTimeOffset.UtcNow,
            StabilityOptimizationFlags.CpuAffinityOptimized);
        Assert.NotEqual(StabilityVerdict.Unknown, summary.DominantVerdict);
        Assert.Equal(6u, summary.TotalHitches);
    }

    // ---------------- AutoTierController ----------------

    [Fact]
    public void AutoTierController_Fixed120Hz_StepsDownAndRecoversWithHysteresis()
    {
        var ctrl = new AutoTierController();
        ctrl.Reset(TargetFpsMode.Performance60, 60);
        var caps120 = new DisplayCapabilities { CurrentRefreshRateHz = 120, SupportedRefreshRatesHz = [60, 120] };
        DateTimeOffset t = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        // 5 overloaded seconds shouldn't step down yet
        for (int i = 0; i < 5; i++)
        {
            var d = ctrl.Evaluate(t.AddSeconds(i), Frame((ulong)(i + 1) * 40, 20.0), 0.8, 0, caps120, SyncStrategy.FixedIntegerRefresh, true);
            Assert.Equal(AutoTierAction.None, d.Action);
        }

        // 6th consecutive overloaded second triggers 60 -> 40
        var stepDown = ctrl.Evaluate(t.AddSeconds(5), Frame(240, 20.0), 0.8, 0, caps120, SyncStrategy.FixedIntegerRefresh, true);
        Assert.Equal(AutoTierAction.StepDown, stepDown.Action);
        Assert.Equal(TargetFpsMode.Balanced40, stepDown.NewMode);
        Assert.True(stepDown.IsSteppedDown);

        // Cooldown prevents immediate step up or down within 15s even with clean frames
        var duringCooldown = ctrl.Evaluate(t.AddSeconds(10), Frame(400, 10.0), 0.0, 0, caps120, SyncStrategy.FixedIntegerRefresh, true);
        Assert.Equal(AutoTierAction.None, duringCooldown.Action);

        // After cooldown (t+21s..t+40s = 20 clean seconds <= 12.5ms = 75% of 16.67ms), restores 60 FPS
        AutoTierDecision last = AutoTierDecision.NoChange(TargetFpsMode.Balanced40, true);
        for (int i = 0; i < 20; i++)
        {
            last = ctrl.Evaluate(t.AddSeconds(21 + i), Frame(500 + (ulong)i * 40, 11.0), 0.0, 0, caps120, SyncStrategy.FixedIntegerRefresh, true);
            if (i < 19) Assert.Equal(AutoTierAction.None, last.Action);
        }
        Assert.Equal(AutoTierAction.StepUp, last.Action);
        Assert.Equal(TargetFpsMode.Performance60, last.NewMode);
        Assert.False(last.IsSteppedDown);
    }

    [Fact]
    public void AutoTierController_RespectsDisplayTopology_AndManualOverrideLock()
    {
        var ctrl = new AutoTierController();
        DateTimeOffset t = new(2026, 12, 15, 12, 0, 0, TimeSpan.Zero);

        // Fixed 60Hz skips 40 FPS and steps 60 -> 30
        ctrl.Reset(TargetFpsMode.Performance60, 60);
        var caps60 = new DisplayCapabilities { CurrentRefreshRateHz = 60, SupportedRefreshRatesHz = [60] };
        AutoTierDecision d60 = AutoTierDecision.NoChange(TargetFpsMode.Performance60, false);
        for (int i = 0; i < 6; i++)
        {
            d60 = ctrl.Evaluate(t.AddSeconds(i), Frame((ulong)(i + 1) * 30, 22.0), 0.9, 0, caps60, SyncStrategy.FixedIntegerRefresh, true);
        }
        Assert.Equal(AutoTierAction.StepDown, d60.Action);
        Assert.Equal(TargetFpsMode.Cinematic30, d60.NewMode);

        // Fixed 144Hz never auto-steps (no integer divider)
        ctrl.Reset(TargetFpsMode.Performance60, 60);
        var caps144 = new DisplayCapabilities { CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [144] };
        for (int i = 0; i < 10; i++)
        {
            var d144 = ctrl.Evaluate(t.AddSeconds(i), Frame((ulong)(i + 1) * 40, 22.0), 0.9, 0, caps144, SyncStrategy.FixedIntegerRefresh, true);
            Assert.Equal(AutoTierAction.None, d144.Action);
        }

        // VRR >= 119Hz steps 60 -> 40, and NotifyManualOverride locks out further steps
        ctrl.Reset(TargetFpsMode.Performance60, 60);
        var capsVrr = new DisplayCapabilities { CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        ctrl.NotifyManualOverride();
        for (int i = 0; i < 10; i++)
        {
            var dLocked = ctrl.Evaluate(t.AddSeconds(i), Frame((ulong)(i + 1) * 40, 22.0), 0.9, 0, capsVrr, SyncStrategy.Vrr, true);
            Assert.Equal(AutoTierAction.None, dLocked.Action);
        }
    }

    // ---------------- StabilityGuardService End-to-End ----------------

    [Fact]
    public void StabilityGuardService_DiagnosesAutoTiersWithoutDisplayModeSwitch_AndBuildsReport()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        var sysProvider = new StubSystemTelemetryProvider { NextSample = Sys(peakThreadCpu: 50.0, gpuPct: 97.0) };

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(orchestrator, engine, display, sysProvider, sampleSynchronously: true);

        var profile = new GameProfile
        {
            ExeName = "RDR2.exe",
            DisplayName = "Red Dead Redemption 2",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableSmartAutoTier = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        display.SetRefreshCalls.Clear(); // Reset after initial 120Hz setup

        DateTimeOffset t = new(2026, 12, 15, 13, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 9; i++)
        {
            var status = new NativeEngineStatus(
                true, "hook.dll", true, 7777, NativeGraphicsApi.Vulkan,
                48.0, 20.5, true,
                StabilityTelemetry: new FrameStabilitySnapshot(
                    FrameCount: (ulong)(i + 1) * 40,
                    LastWorkTimeMs: 20.5,
                    AvgWorkTimeMs: 20.5,
                    P99FrameTimeMs: 22.0,
                    OnePercentLowFps: 45.4,
                    HitchCount: 0,
                    BudgetOverrunCount: (uint)(i + 1) * 30,
                    HeadroomPercent: 0.0,
                    JitterMs: 2.2));
            guard.ProcessTick(status, t.AddSeconds(i));
        }

        Assert.NotNull(guard.CurrentDiagnosis);
        Assert.Equal(StabilityVerdict.GpuBound, guard.CurrentDiagnosis!.Verdict);
        Assert.Contains(engine.UpdateCalls, c => c.Fps == new RationalFps(40, 1));
        Assert.Empty(display.SetRefreshCalls); // Auto-tier must NOT trigger monitor SetRefreshRate
        Assert.True(guard.CurrentDiagnosis.ActiveOptimizations.HasFlag(StabilityOptimizationFlags.AutoTierSteppedDown));
        Assert.NotEmpty(engine.StabilityCalls);

        string activeMd = guard.BuildDiagnosticReportMarkdown();
        Assert.Contains("Red Dead Redemption 2", activeMd);
        Assert.Contains("GpuBound", activeMd);

        orchestrator.Deactivate();
        guard.ProcessTick(new NativeEngineStatus(true, "hook.dll", true, 0, NativeGraphicsApi.Unknown, 0, 0, false), t.AddSeconds(10));

        Assert.Null(guard.CurrentDiagnosis);
        Assert.NotNull(guard.LastSessionSummary);
        Assert.Equal("RDR2.exe", guard.LastSessionSummary!.ExeName);
        Assert.True(sysProvider.ResetCalls >= 2);
    }

    [Fact]
    public void BottleneckAnalyzer_ShaderSpike_IsFilteredAndFreezesAutoTierStreak()
    {
        var analyzer = new BottleneckAnalyzer();
        var autoTier = new AutoTierController();
        var caps = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };
        autoTier.Reset(TargetFpsMode.Performance60, 60);
        DateTimeOffset t = new(2026, 12, 20, 10, 0, 0, TimeSpan.Zero);

        // Warm up with 12 clean 10 ms frames at 60 FPS (median 10.0 <= 85% of 16.67 ms = 14.17 ms)
        for (int i = 0; i < 12; i++)
        {
            var clean = new FrameStabilitySnapshot(
                FrameCount: (ulong)(i + 1) * 60,
                LastWorkTimeMs: 10.0,
                AvgWorkTimeMs: 10.0,
                P99FrameTimeMs: 12.0,
                OnePercentLowFps: 59.0,
                HitchCount: 0,
                BudgetOverrunCount: 0,
                HeadroomPercent: 40.0,
                JitterMs: 0.4);
            analyzer.Evaluate(clean, Sys(), 60, StabilityOptimizationFlags.None, t.AddSeconds(i));
        }

        // Build an active overload streak of 3 (below threshold 6)
        for (int i = 0; i < 3; i++)
        {
            var over = new FrameStabilitySnapshot(
                FrameCount: 2000UL + (ulong)i * 60,
                LastWorkTimeMs: 20.0,
                AvgWorkTimeMs: 20.0,
                P99FrameTimeMs: 22.0,
                OnePercentLowFps: 45.0,
                HitchCount: 0,
                BudgetOverrunCount: (uint)(i + 1) * 20,
                HeadroomPercent: 0.0,
                JitterMs: 1.5);
            Assert.Equal(AutoTierAction.None, autoTier.Evaluate(t.AddSeconds(20 + i), over, 0.5, 0, caps, SyncStrategy.FixedIntegerRefresh, enabled: true).Action);
        }

        // Inject a 2-frame shader-compilation spike while rolling median work stays 10.0 ms
        var spike = new FrameStabilitySnapshot(
            FrameCount: 12 * 60 + 60,
            LastWorkTimeMs: 28.0,
            AvgWorkTimeMs: 10.2,
            P99FrameTimeMs: 28.0,
            OnePercentLowFps: 35.7,
            HitchCount: 2,
            BudgetOverrunCount: 1,
            HeadroomPercent: 38.0,
            JitterMs: 2.2);
        StabilityDiagnosis diag = analyzer.Evaluate(spike, Sys(), 60, StabilityOptimizationFlags.None, t.AddSeconds(13));
        Assert.True(analyzer.LastSampleWasShaderSpike);
        Assert.Equal(StabilityVerdict.Stable, diag.Verdict);
        Assert.Contains("Transient shader/traversal spike filtered", diag.Detail);

        // Spike must freeze _overloadStreak at 3 (not step down, not wipe streak)
        AutoTierDecision spikeDecision = autoTier.Evaluate(t.AddSeconds(23), spike, 0.5, 2, caps, SyncStrategy.FixedIntegerRefresh, enabled: true, isShaderSpike: true);
        Assert.Equal(AutoTierAction.None, spikeDecision.Action);

        // 3 more genuine overload frames (3 + 3 = 6) now trigger step-down, proving streak was frozen (not reset to 0)
        AutoTierDecision last = AutoTierDecision.NoChange(TargetFpsMode.Performance60, false);
        for (int i = 0; i < 3; i++)
        {
            var over = new FrameStabilitySnapshot(
                FrameCount: 3000UL + (ulong)i * 60,
                LastWorkTimeMs: 20.0,
                AvgWorkTimeMs: 20.0,
                P99FrameTimeMs: 22.0,
                OnePercentLowFps: 45.0,
                HitchCount: 0,
                BudgetOverrunCount: (uint)(i + 1) * 20,
                HeadroomPercent: 0.0,
                JitterMs: 1.5);
            last = autoTier.Evaluate(t.AddSeconds(24 + i), over, 0.5, 0, caps, SyncStrategy.FixedIntegerRefresh, enabled: true);
        }
        Assert.Equal(AutoTierAction.StepDown, last.Action);
    }

    [Fact]
    public void BottleneckAnalyzer_ScanoutCadenceDrift_RespectsPrecedence()
    {
        DateTimeOffset t = new(2026, 12, 20, 11, 0, 0, TimeSpan.Zero);

        FrameStabilitySnapshot MakeSnap(ulong frameCount, uint judder) => new(
            FrameCount: frameCount,
            LastWorkTimeMs: 12.0,
            AvgWorkTimeMs: 12.0,
            P99FrameTimeMs: 25.0,
            OnePercentLowFps: 40.0,
            HitchCount: 0,
            BudgetOverrunCount: 0,
            HeadroomPercent: 52.0,
            JitterMs: 0.3,
            ScanoutJudderCount: judder,
            ScanoutJitterMs: 4.5,
            GpuWaitTimeMs: 8.2,
            ActiveSyncInterval: 0u);

        // 1. CPU flat, scanout jitter high, no background/memory stall -> ScanoutCadenceDrift
        var a1 = new BottleneckAnalyzer();
        StabilityDiagnosis d1 = default!;
        for (int i = 1; i <= 4; i++)
        {
            d1 = a1.Evaluate(MakeSnap((ulong)i * 40, (uint)i * 2), Sys(), 40, StabilityOptimizationFlags.None, t.AddSeconds(i));
        }
        Assert.Equal(StabilityVerdict.ScanoutCadenceDrift, d1.Verdict);

        // 2. Background hog takes precedence over ScanoutCadenceDrift (Review Focus #5)
        var a2 = new BottleneckAnalyzer();
        StabilityDiagnosis d2 = default!;
        for (int i = 1; i <= 4; i++)
        {
            d2 = a2.Evaluate(MakeSnap((ulong)i * 40, (uint)i * 2), Sys(topBg: "MsMpEng.exe", topBgCpu: 20.0), 40, StabilityOptimizationFlags.None, t.AddSeconds(i));
        }
        Assert.Equal(StabilityVerdict.BackgroundInterference, d2.Verdict);

        // 3. VRAM saturation takes precedence over ScanoutCadenceDrift (Review Focus #5)
        var a3 = new BottleneckAnalyzer();
        StabilityDiagnosis d3 = default!;
        for (int i = 1; i <= 4; i++)
        {
            d3 = a3.Evaluate(MakeSnap((ulong)i * 40, (uint)i * 2), Sys(vramPct: 96.0), 40, StabilityOptimizationFlags.None, t.AddSeconds(i));
        }
        Assert.Equal(StabilityVerdict.MemoryOrPagingHitch, d3.Verdict);
    }

    [Fact]
    public void StabilityGuardService_ReportMarkdown_IncludesScanoutAndGpuFields()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(orchestrator, engine, display, new StubSystemTelemetryProvider { NextSample = Sys() }, sampleSynchronously: true);

        Assert.True(orchestrator.ActivateProfile(new GameProfile { ExeName = "game.exe", DisplayName = "Scanout Test", TargetFpsMode = TargetFpsMode.Balanced40 }, isManual: true));
        DateTimeOffset t = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 4; i++)
        {
            var status = new NativeEngineStatus(
                true, "hook.dll", true, 7777, NativeGraphicsApi.DirectX12, 40.0, 25.0, true,
                StabilityTelemetry: new FrameStabilitySnapshot(
                    (ulong)i * 40, 12.0, 12.0, 25.0, 40.0, 0, 0, 52.0, 0.3,
                    ScanoutJudderCount: (uint)i, ScanoutJitterMs: 3.4, GpuWaitTimeMs: 7.1, ActiveSyncInterval: 3u));
            guard.ProcessTick(status, t.AddSeconds(i));
        }

        string md = guard.BuildDiagnosticReportMarkdown();
        Assert.Contains("Scanout Jitter", md);
        Assert.Contains("Scanout Judder", md);
        Assert.Contains("GPU Wait", md);
        Assert.Contains("SyncInterval", md);
    }

    [Fact]
    public void StabilityGuardService_ReportHtml_EscapesText_IncludesSvgAndRoutesByExtension()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(orchestrator, engine, display, new StubSystemTelemetryProvider { NextSample = Sys() }, sampleSynchronously: true);

        Assert.True(orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test <script>alert(1)</script>",
            TargetFpsMode = TargetFpsMode.Balanced40
        }, isManual: true));

        DateTimeOffset t = new(2026, 12, 20, 12, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 4; i++)
        {
            var status = new NativeEngineStatus(
                true, "hook.dll", true, 7777, NativeGraphicsApi.DirectX12, 40.0, 25.0, true,
                StabilityTelemetry: new FrameStabilitySnapshot(
                    (ulong)i * 40, 12.0, 12.0, 25.0, 40.0, 0, 0, 52.0, 0.3,
                    ScanoutJudderCount: (uint)i, ScanoutJitterMs: 3.4, GpuWaitTimeMs: 7.1, ActiveSyncInterval: 3u));
            guard.ProcessTick(status, t.AddSeconds(i));
        }

        string html = guard.BuildDiagnosticReportHtml();
        Assert.StartsWith("<!DOCTYPE html>", html);
        Assert.Contains("<svg", html);
        Assert.Contains("On-Budget", html);
        Assert.Contains("1% Low", html);
        Assert.Contains("Scanout Jitter", html);
        Assert.DoesNotContain("<script>alert(1)</script>", html);
        Assert.Contains("&lt;script&gt;alert(1)&lt;/script&gt;", html);

        string tempDir = Path.Combine(Path.GetTempPath(), $"CadenceReportTest_{Guid.NewGuid():N}");
        try
        {
            string htmlPath = Path.Combine(tempDir, "report.html");
            string htmPath = Path.Combine(tempDir, "report.htm");
            string mdPath = Path.Combine(tempDir, "report.md");
            string txtPath = Path.Combine(tempDir, "report.txt");
            guard.ExportDiagnosticReport(htmlPath);
            guard.ExportDiagnosticReport(htmPath);
            guard.ExportDiagnosticReport(mdPath);
            guard.ExportDiagnosticReport(txtPath);

            Assert.StartsWith("<!DOCTYPE html>", File.ReadAllText(htmlPath));
            Assert.StartsWith("<!DOCTYPE html>", File.ReadAllText(htmPath));
            Assert.StartsWith("# Cadence — Stability Guard Diagnostic Report", File.ReadAllText(mdPath));
            Assert.StartsWith("Cadence — Stability Guard Diagnostic Report", File.ReadAllText(txtPath));
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void BuildDiagnosticReport_WhenRedactBackgroundProcessTrue_RedactsProcessName()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(
            orchestrator,
            engine,
            display,
            new StubSystemTelemetryProvider { NextSample = Sys(topBg: "PrivateWorkApp.exe", topBgCpu: 32.0) },
            sampleSynchronously: true,
            cadenceVersion: "v1.6.0");

        Assert.True(orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "game.exe",
            ExePath = @"C:\Users\Alice\Games\Secret\game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.Vrr,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "local-endpoint-guid-1234"
        }, isManual: true));

        DateTimeOffset t = new(2026, 12, 21, 8, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 4; i++)
        {
            var status = new NativeEngineStatus(
                true, "hook.dll", true, 7777, NativeGraphicsApi.DirectX12, 40.0, 25.0, true,
                StabilityTelemetry: new FrameStabilitySnapshot((ulong)i * 40, 18.0, 18.0, 42.0, 23.0, (uint)i * 2, (uint)i * 5, 28.0, 5.2));
            guard.ProcessTick(status, t.AddSeconds(i));
        }

        string unredactedHtml = guard.BuildDiagnosticReportHtml(redactBackgroundProcess: false);
        string redactedHtml = guard.BuildDiagnosticReportHtml(redactBackgroundProcess: true);
        string redactedMd = guard.BuildDiagnosticReportMarkdown(redactBackgroundProcess: true);
        string redactedTxt = guard.BuildDiagnosticReportText(redactBackgroundProcess: true);
        string redactedSummary = guard.BuildDiagnosticSummaryText(redactBackgroundProcess: true);

        Assert.Equal(StabilityVerdict.BackgroundInterference, guard.CurrentDiagnosis!.Verdict);
        Assert.Contains("PrivateWorkApp.exe", unredactedHtml);

        foreach (string export in new[] { redactedHtml, redactedMd, redactedTxt, redactedSummary })
        {
            Assert.DoesNotContain("PrivateWorkApp.exe", export, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("[Redacted]", export);
            Assert.DoesNotContain(@"C:\Users\Alice\Games\Secret\game.exe", export, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain("local-endpoint-guid-1234", export, StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(Environment.MachineName, export, StringComparison.OrdinalIgnoreCase);
            Assert.Contains("v1.6.0", export);
            Assert.Contains("DirectX12", export);
            Assert.Contains("40 FPS (Balanced40)", export);
            Assert.Contains("VRR", export);
            Assert.Contains("ForceOn", export);
        }

        Assert.Contains("<details><summary>Technical Details</summary>", redactedHtml);
    }

    [Fact]
    public void StabilityGuardService_DistinguishesAllDiagnosticAttachStates()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(
            orchestrator,
            engine,
            display,
            new StubSystemTelemetryProvider { NextSample = Sys() },
            sampleSynchronously: true,
            cadenceVersion: "v1.6.0");

        // 1. IdleNoSession
        Assert.Equal(DiagnosticAttachState.IdleNoSession, guard.CurrentAttachState);
        Assert.Contains("Idle (No Session)", guard.BuildDiagnosticSummaryText());

        // 2. BlockedExecutable
        Assert.False(orchestrator.ActivateProfile(new GameProfile { ExeName = "explorer.exe", DisplayName = "Explorer" }, isManual: true));
        Assert.Equal(DiagnosticAttachState.BlockedExecutable, guard.CurrentAttachState);
        Assert.Contains("Blocked Executable", guard.BuildDiagnosticReportMarkdown());

        // 3. AttachFailed
        var failEngine = new AlwaysFailAttachEngine();
        using var failOrch = new SessionOrchestrator(display, failEngine, watcher, new NoOpVrrProvider(), config);
        using var failGuard = new StabilityGuardService(failOrch, failEngine, display, new StubSystemTelemetryProvider(), sampleSynchronously: true, cadenceVersion: "v1.6.0");
        Assert.False(failOrch.ActivateProfile(new GameProfile { ExeName = "game.exe", DisplayName = "Game", TargetFpsMode = TargetFpsMode.Balanced40 }, isManual: true));
        Assert.Equal(DiagnosticAttachState.AttachFailed, failGuard.CurrentAttachState);
        Assert.Contains("Attach Failed", failGuard.BuildDiagnosticReportText());
        Assert.DoesNotContain(@"C:\Users\Alice", failGuard.BuildDiagnosticReportText());

        // 4. HookLoadedNoTelemetry
        Assert.True(orchestrator.ActivateProfile(new GameProfile { ExeName = "game.exe", DisplayName = "Game", TargetFpsMode = TargetFpsMode.Balanced40 }, isManual: true));
        DateTimeOffset t = new(2026, 12, 21, 9, 0, 0, TimeSpan.Zero);
        guard.ProcessTick(new NativeEngineStatus(true, "hook.dll", true, 7777, NativeGraphicsApi.Unknown, 0, 0, false), t);
        Assert.Equal(DiagnosticAttachState.HookLoadedNoTelemetry, guard.CurrentAttachState);
        Assert.Contains("Hook Loaded (No Telemetry Yet)", guard.BuildDiagnosticSummaryText());

        // 5. GraphicsApiUnrecognized
        guard.ProcessTick(new NativeEngineStatus(
            true, "hook.dll", true, 7777, NativeGraphicsApi.Unknown, 40.0, 25.0, true,
            StabilityTelemetry: new FrameStabilitySnapshot(40, 14.0, 14.0, 25.0, 40.0, 0, 0, 44.0, 0.2)), t.AddSeconds(1));
        Assert.Equal(DiagnosticAttachState.GraphicsApiUnrecognized, guard.CurrentAttachState);
        Assert.Contains("Unrecognized Graphics API", guard.BuildDiagnosticReportHtml());

        // 6. ActiveTelemetry
        guard.ProcessTick(new NativeEngineStatus(
            true, "hook.dll", true, 7777, NativeGraphicsApi.Vulkan, 40.0, 25.0, true,
            StabilityTelemetry: new FrameStabilitySnapshot(80, 14.0, 14.0, 25.0, 40.0, 0, 0, 44.0, 0.2)), t.AddSeconds(2));
        Assert.Equal(DiagnosticAttachState.ActiveTelemetry, guard.CurrentAttachState);
        Assert.Contains("Active (Receiving Telemetry)", guard.BuildDiagnosticSummaryText());

        // 7. SessionEnded (retains metadata)
        orchestrator.Deactivate();
        guard.ProcessTick(new NativeEngineStatus(true, "hook.dll", true, 0, NativeGraphicsApi.Unknown, 0, 0, false), t.AddSeconds(3));
        Assert.Equal(DiagnosticAttachState.SessionEnded, guard.CurrentAttachState);
        Assert.NotNull(guard.LastSessionSummary?.Metadata);
        Assert.Contains("v1.6.0", guard.BuildDiagnosticSummaryText());
        Assert.Contains("Vulkan", guard.BuildDiagnosticSummaryText());
    }

    private sealed class AlwaysFailAttachEngine : INativeEngineService
    {
        public bool IsProtectedExecutable(string? exeName) => NativeEngineService.CheckProtectedExecutable(exeName);
        public NativeEngineStatus GetStatus() => new(true, "hook.dll", true, 0, NativeGraphicsApi.Unknown, 0, 0, false);
        public NativeAttachResult AttachAndConfigure(string exeName, RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, string? expectedExePath = null, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC) =>
            new(false, 0, @"Failed loading C:\Users\Alice\App\hook.dll");
        public bool UpdateActiveConfig(RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC) => false;
        public bool UpdateStabilityStatus(StabilityVerdict verdict, StabilityOptimizationFlags flags, uint recommendedFps, string? culpritProcessName) => false;
        public void ClearActiveConfig() { }
        public void Dispose() { }
    }

    private sealed class TrackingMultiDisplayService : IDisplayService
    {
        public int PrimaryQueries { get; private set; }
        public List<string?> QueriedDevices { get; } = [];

        public DisplayCapabilities GetPrimaryDisplayCapabilities()
        {
            PrimaryQueries++;
            return new DisplayCapabilities
            {
                DeviceName = @"\\.\DISPLAY1",
                CurrentRefreshRateHz = 144,
                SupportedRefreshRatesHz = [60, 120, 144]
            };
        }

        public DisplayCapabilities GetDisplayCapabilities(string? deviceName)
        {
            QueriedDevices.Add(deviceName);
            return new DisplayCapabilities
            {
                DeviceName = deviceName ?? @"\\.\DISPLAY2",
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            };
        }

        public bool SetRefreshRate(int refreshRateHz) => true;
    }

    [Fact]
    public void ProcessTick_UsesTargetDisplayCapabilitiesForAutoTier()
    {
        var display = new TrackingMultiDisplayService();
        var engine = new FakeEngine();
        var store = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            new FakeWatcher(),
            new NoOpVrrProvider(),
            store);
        using var guard = new StabilityGuardService(
            orchestrator,
            engine,
            display,
            new StubSystemTelemetryProvider(),
            sampleSynchronously: true);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            EnableSmartAutoTier = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        int primaryBefore = display.PrimaryQueries;
        display.QueriedDevices.Clear();

        DateTimeOffset t = new(2026, 12, 25, 10, 0, 0, TimeSpan.Zero);
        for (int i = 0; i < 3; i++)
        {
            guard.ProcessTick(new NativeEngineStatus(
                true,
                "hook.dll",
                true,
                7777,
                NativeGraphicsApi.DirectX12,
                45.0,
                22.2,
                true,
                StabilityTelemetry: new FrameStabilitySnapshot((ulong)((i + 1) * 60), 20.0, 20.0, 24.0, 40.0, (uint)((i + 1) * 2), (uint)((i + 1) * 10), 0.0, 1.5)),
                t.AddSeconds(i));
        }

        Assert.Equal(primaryBefore, display.PrimaryQueries);
        Assert.Contains(@"\\.\DISPLAY2", display.QueriedDevices);
    }

    // ---------------- Stability Guard 2.0 (M1 PR 1) ----------------

    [Theory]
    [InlineData(InstrumentationStatus.NotInstrumented, null, InstrumentationStatus.NotInstrumented)]
    [InlineData(InstrumentationStatus.Unsupported, null, InstrumentationStatus.Unsupported)]
    [InlineData(InstrumentationStatus.Disjoint, 14.5, InstrumentationStatus.Disjoint)]
    [InlineData(InstrumentationStatus.InvalidSample, 14.5, InstrumentationStatus.InvalidSample)]
    [InlineData(InstrumentationStatus.DeviceRemoved, 14.5, InstrumentationStatus.DeviceRemoved)]
    [InlineData(InstrumentationStatus.Available, 0.0, InstrumentationStatus.InvalidSample)]
    [InlineData(InstrumentationStatus.Available, double.NaN, InstrumentationStatus.InvalidSample)]
    [InlineData(InstrumentationStatus.Available, -2.0, InstrumentationStatus.InvalidSample)]
    public void FrameStabilitySnapshot_GpuExecutionStatus_NeverFabricatesZeroOrSubstitutesWaitTime(
        InstrumentationStatus inputStatus,
        double? inputGpuExecMs,
        InstrumentationStatus expectedStatus)
    {
        var snap = new FrameStabilitySnapshot(
            FrameCount: 120,
            LastWorkTimeMs: 16.0,
            AvgWorkTimeMs: 16.0,
            P99FrameTimeMs: 25.0,
            OnePercentLowFps: 40.0,
            HitchCount: 0,
            BudgetOverrunCount: 0,
            HeadroomPercent: 36.0,
            JitterMs: 0.3,
            GpuWaitTimeMs: 3.4,
            GpuExecutionTimeMs: inputGpuExecMs,
            GpuExecutionStatus: inputStatus);

        FrameInstrumentationReport report = snap.BuildInstrumentationReport(NativeGraphicsApi.DirectX12);

        Assert.Equal(expectedStatus, report.GpuExecutionTime.Status);
        Assert.Null(report.GpuExecutionTime.Value);
        Assert.False(report.GpuExecutionTime.HasValidValue);

        Assert.Equal(InstrumentationStatus.Available, report.GpuWaitTime.Status);
        Assert.Equal(3.4, report.GpuWaitTime.Value);
        Assert.True(report.GpuWaitTime.HasValidValue);
    }

    [Fact]
    public void FrameStabilitySnapshot_GpuExecutionAvailable_ReportsValidMeasurement()
    {
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);
        var snap = new FrameStabilitySnapshot(
            FrameCount: 240,
            LastWorkTimeMs: 19.0,
            AvgWorkTimeMs: 19.0,
            P99FrameTimeMs: 26.0,
            OnePercentLowFps: 38.5,
            HitchCount: 0,
            BudgetOverrunCount: 0,
            HeadroomPercent: 24.0,
            JitterMs: 0.4,
            GpuWaitTimeMs: 2.1,
            GpuExecutionTimeMs: 18.4,
            GpuExecutionStatus: InstrumentationStatus.Available,
            GpuWaitStatus: InstrumentationStatus.Available,
            SampledAtUtc: now);

        FrameInstrumentationReport report = snap.BuildInstrumentationReport(NativeGraphicsApi.DirectX12, now);

        Assert.Equal(InstrumentationStatus.Available, report.GpuExecutionTime.Status);
        Assert.Equal(18.4, report.GpuExecutionTime.Value);
        Assert.True(report.GpuExecutionTime.HasValidValue);
        Assert.Equal(InstrumentationStatus.Available, report.GpuWaitTime.Status);
        Assert.Equal(2.1, report.GpuWaitTime.Value);
    }

    [Theory]
    [InlineData(NativeGraphicsApi.Vulkan)]
    [InlineData(NativeGraphicsApi.OpenGL)]
    public void FrameStabilitySnapshot_UnsupportedApi_ReportsUnsupportedGpuExecutionAndScanout(NativeGraphicsApi api)
    {
        var snap = Frame(100, 15.0);

        FrameInstrumentationReport report = snap.BuildInstrumentationReport(api);

        Assert.Equal(api, report.GraphicsApi);
        Assert.Equal(InstrumentationStatus.Unsupported, report.GpuExecutionTime.Status);
        Assert.Null(report.GpuExecutionTime.Value);
        Assert.Equal(InstrumentationStatus.Unsupported, report.ScanoutJitter.Status);
        Assert.Null(report.ScanoutJitter.Value);
    }

    [Fact]
    public void BottleneckAnalyzer_StaleSystemSample_MarkedStaleAndDoesNotTriggerFalseVerdict()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 20, TimeSpan.Zero);

        analyzer.Evaluate(Frame(10, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(25, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        SystemTelemetrySample staleSample = Sys(topBg: "stale_hog.exe", topBgCpu: 35.0) with
        {
            SampledAtUtc = now.AddSeconds(-12)
        };

        StabilityDiagnosis diag = analyzer.Evaluate(
            Frame(80, 18.0, 22.0, hitches: 2, overruns: 5, jitterMs: 5.0),
            staleSample,
            40,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);

        Assert.NotEqual(StabilityVerdict.BackgroundInterference, diag.Verdict);
        Assert.Equal(MeasurementFreshness.Stale, diag.SystemTelemetryFreshness);
        Assert.NotNull(diag.SystemTelemetryAgeMs);
        Assert.True(diag.SystemTelemetryAgeMs >= 12000.0);
        Assert.Equal(InstrumentationStatus.NotInstrumented, diag.Instrumentation?.GpuExecutionTime.Status);
    }

    [Fact]
    public void BottleneckAnalyzer_FreshSystemSample_MarkedFreshAndClassifiesNormally()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 20, TimeSpan.Zero);

        analyzer.Evaluate(Frame(10, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(25, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        SystemTelemetrySample freshSample = Sys(topBg: "fresh_hog.exe", topBgCpu: 28.0) with
        {
            SampledAtUtc = now.AddMilliseconds(-500)
        };

        StabilityDiagnosis diag = analyzer.Evaluate(
            Frame(80, 18.0, 22.0, hitches: 2, overruns: 5, jitterMs: 5.0),
            freshSample,
            40,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);

        Assert.Equal(StabilityVerdict.BackgroundInterference, diag.Verdict);
        Assert.Equal("fresh_hog.exe", diag.CulpritProcessName);
        Assert.Equal(MeasurementFreshness.Fresh, diag.SystemTelemetryFreshness);
        Assert.NotNull(diag.SystemTelemetryAgeMs);
        Assert.InRange(diag.SystemTelemetryAgeMs.Value, 400.0, 600.0);
    }

    [Fact]
    public void StabilityDiagnosticReportBuilder_SeparatesGpuExecutionStatusFromGpuWaitAndShowsFreshness()
    {
        DateTimeOffset now = new(2026, 12, 27, 12, 0, 20, TimeSpan.Zero);
        var snap = new FrameStabilitySnapshot(
            FrameCount: 120,
            LastWorkTimeMs: 14.0,
            AvgWorkTimeMs: 14.0,
            P99FrameTimeMs: 25.0,
            OnePercentLowFps: 39.2,
            HitchCount: 0,
            BudgetOverrunCount: 0,
            HeadroomPercent: 44.0,
            JitterMs: 0.3,
            GpuWaitTimeMs: 2.5,
            GpuExecutionTimeMs: null,
            GpuExecutionStatus: InstrumentationStatus.Disjoint,
            GpuWaitStatus: InstrumentationStatus.Available,
            SampledAtUtc: now);

        var sys = Sys() with { SampledAtUtc = now.AddSeconds(-12) };
        var diag = new StabilityDiagnosis(
            Verdict: StabilityVerdict.Stable,
            Headline: "Stable frame pacing",
            Detail: "Inside budget.",
            Recommendation: "No changes needed.",
            RecommendedTargetFps: null,
            CulpritProcessName: null,
            ActiveOptimizations: StabilityOptimizationFlags.None,
            OnBudgetPercent: 100.0,
            SessionHitchCount: 0,
            LatestFrame: snap,
            LatestSystem: sys,
            EvaluatedAtUtc: now,
            Instrumentation: snap.BuildInstrumentationReport(NativeGraphicsApi.DirectX12, now),
            SystemTelemetryFreshness: MeasurementFreshness.Stale,
            SystemTelemetryAgeMs: 12000.0);

        var ctx = new StabilityReportContext(
            CadenceVersion: "v1.7.0",
            Metadata: new SessionDiagnosticMetadata(
                "v1.7.0",
                DiagnosticAttachState.ActiveTelemetry,
                "Receiving live telemetry via DirectX12.",
                "40 FPS (Balanced40)",
                SyncStrategy.Vrr,
                "Primary Display",
                VrrRequested: true,
                VrrSupported: true,
                HdrMode: ProfileHdrMode.Unchanged,
                AudioSwitchRequested: false),
            CurrentDiagnosis: diag,
            LastSessionSummary: null,
            SessionActive: true,
            SessionGameDisplayName: "Test Game",
            SessionExeName: "test.exe",
            LastApi: NativeGraphicsApi.DirectX12);

        string text = StabilityDiagnosticReportBuilder.BuildTextReport(ctx, redactBackgroundProcess: false);
        string md = StabilityDiagnosticReportBuilder.BuildMarkdownReport(ctx, redactBackgroundProcess: false);
        string html = StabilityDiagnosticReportBuilder.BuildHtmlReport(ctx, redactBackgroundProcess: false);

        foreach (string report in new[] { text, md, html })
        {
            Assert.Contains("GPU Execution", report);
            Assert.Contains("Disjoint", report);
            Assert.Contains("GPU Wait", report);
            Assert.Contains("2.5 ms", report);
            Assert.Contains("Stale (12.0 s old)", report);
            Assert.Contains("periodic Windows telemetry", report);
        }
    }

    // ---------------- Stability Guard 2.0 (M1 PR 2) ----------------

    [Fact]
    public void BottleneckAnalyzer_Warmup_ReturnsUnknownConfidenceAndDataQualityNote()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset t = new(2026, 12, 27, 12, 0, 0, TimeSpan.Zero);

        StabilityDiagnosis diag = analyzer.Evaluate(Frame(10, 14.0), Sys(), 40, StabilityOptimizationFlags.None, t, NativeGraphicsApi.DirectX12);

        Assert.Equal(StabilityVerdict.Unknown, diag.Verdict);
        Assert.NotNull(diag.Details);
        Assert.Equal(DiagnosisConfidence.Unknown, diag.Details.Confidence);
        Assert.Contains(diag.Details.Evidence, e => e.Metric == "FrameCount");
        Assert.Contains("Warm-up", diag.Details.DataQualityNote);
        Assert.Equal(t, diag.Details.WindowStartedAtUtc);
        Assert.Equal(t, diag.Details.WindowEndedAtUtc);
    }

    [Fact]
    public void BottleneckAnalyzer_GpuBound_HighVsLowConfidenceBasedOnEvidenceAndFreshness()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 1, 0, TimeSpan.Zero);

        analyzer.Evaluate(Frame(15, 20.0), null, 60, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(30, 20.0), null, 60, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        SystemTelemetrySample freshGpu = Sys(peakThreadCpu: 50.0, gpuPct: 97.0) with { SampledAtUtc = now.AddMilliseconds(-300) };
        StabilityDiagnosis highDiag = analyzer.Evaluate(
            Frame(90, 20.0, 46.0, hitches: 2, overruns: 20, jitterMs: 2.2),
            freshGpu,
            60,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);

        Assert.Equal(StabilityVerdict.GpuBound, highDiag.Verdict);
        Assert.Equal(DiagnosisConfidence.High, highDiag.Details?.Confidence);
        Assert.Contains(highDiag.Details!.Evidence, e => e.Metric == "GpuUtilizationPercent");
        Assert.Contains("not instrumented", highDiag.Details.DataQualityNote);

        SystemTelemetrySample staleGpu = Sys(peakThreadCpu: 50.0, gpuPct: 97.0) with { SampledAtUtc = now.AddSeconds(-15) };
        StabilityDiagnosis lowDiag = analyzer.Evaluate(
            Frame(150, 20.0, 46.0, hitches: 2, overruns: 40, jitterMs: 2.2),
            staleGpu,
            60,
            StabilityOptimizationFlags.None,
            now.AddSeconds(1),
            NativeGraphicsApi.DirectX12);

        Assert.Equal(StabilityVerdict.GpuBound, lowDiag.Verdict);
        Assert.Equal(DiagnosisConfidence.Low, lowDiag.Details?.Confidence);
        Assert.Contains("stale", lowDiag.Details!.DataQualityNote, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("not instrumented", lowDiag.Details.DataQualityNote);
    }

    [Fact]
    public void BottleneckAnalyzer_CpuBound_PopulatesStructuredEvidenceAndConfidence()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 2, 0, TimeSpan.Zero);

        analyzer.Evaluate(Frame(15, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(30, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        SystemTelemetrySample freshCpu = Sys(peakThreadCpu: 96.0, sysCpu: 72.0, gpuPct: 62.0) with { SampledAtUtc = now.AddMilliseconds(-250) };
        StabilityDiagnosis diag = analyzer.Evaluate(
            Frame(90, 27.0, 30.0, hitches: 3, overruns: 20, jitterMs: 3.5),
            freshCpu,
            40,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);

        Assert.Equal(StabilityVerdict.CpuBound, diag.Verdict);
        Assert.Equal(DiagnosisConfidence.High, diag.Details?.Confidence);
        Assert.Contains(diag.Details!.Evidence, e => e.Metric == "TargetPeakThreadCpuPercent");
        Assert.Contains(diag.Details.Evidence, e => e.Metric == "SystemCpuPercent");
        Assert.Contains(diag.Details.Evidence, e => e.Metric == "GpuUtilizationPercent");
    }

    [Fact]
    public void BottleneckAnalyzer_ScanoutDrift_HighVsMediumConfidence()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 3, 0, TimeSpan.Zero);

        analyzer.Evaluate(Frame(15, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-3), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(30, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);

        var mediumSnap = Frame(70, 14.0) with { ScanoutJitterMs = 4.0, ScanoutJudderCount = 1, ScanoutStatus = InstrumentationStatus.Available };
        StabilityDiagnosis mediumDiag = analyzer.Evaluate(mediumSnap, Sys() with { SampledAtUtc = now.AddSeconds(-1) }, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);
        Assert.Equal(StabilityVerdict.ScanoutCadenceDrift, mediumDiag.Verdict);
        Assert.Equal(DiagnosisConfidence.Medium, mediumDiag.Details?.Confidence);

        var highSnap = Frame(110, 14.0) with { ScanoutJitterMs = 5.0, ScanoutJudderCount = 4, ScanoutStatus = InstrumentationStatus.Available };
        StabilityDiagnosis highDiag = analyzer.Evaluate(highSnap, Sys() with { SampledAtUtc = now }, 40, StabilityOptimizationFlags.None, now, NativeGraphicsApi.DirectX12);
        Assert.Equal(StabilityVerdict.ScanoutCadenceDrift, highDiag.Verdict);
        Assert.Equal(DiagnosisConfidence.High, highDiag.Details?.Confidence);
        Assert.Contains(highDiag.Details!.Evidence, e => e.Metric == "ScanoutJitterMs");
        Assert.Contains(highDiag.Details.Evidence, e => e.Metric == "ScanoutJudderDelta");
    }

    [Fact]
    public void BottleneckAnalyzer_TransientShaderSpike_PreservesStableVerdictWithEvidence()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 4, 0, TimeSpan.Zero);

        analyzer.Evaluate(Frame(20, 14.0), Sys() with { SampledAtUtc = now.AddSeconds(-3) }, 40, StabilityOptimizationFlags.None, now.AddSeconds(-3), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(60, 14.0), Sys() with { SampledAtUtc = now.AddSeconds(-2) }, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(100, 14.0), Sys() with { SampledAtUtc = now.AddSeconds(-1) }, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        StabilityDiagnosis diag = analyzer.Evaluate(
            Frame(140, 14.0, onePctLow: 28.0, hitches: 1, overruns: 1, jitterMs: 2.5),
            Sys() with { SampledAtUtc = now },
            40,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);

        Assert.True(analyzer.LastSampleWasShaderSpike);
        Assert.Equal(StabilityVerdict.Stable, diag.Verdict);
        Assert.Equal(DiagnosisConfidence.Medium, diag.Details?.Confidence);
        Assert.Contains(diag.Details!.Evidence, e => e.Metric == "MedianWorkTimeMs");
    }

    [Fact]
    public void StabilityDiagnosticReportBuilder_IncludesConfidenceEvidenceAndRedactsCulprit()
    {
        var analyzer = new BottleneckAnalyzer();
        DateTimeOffset now = new(2026, 12, 27, 12, 5, 0, TimeSpan.Zero);

        analyzer.Evaluate(Frame(15, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-2), NativeGraphicsApi.DirectX12);
        analyzer.Evaluate(Frame(30, 14.0), null, 40, StabilityOptimizationFlags.None, now.AddSeconds(-1), NativeGraphicsApi.DirectX12);

        SystemTelemetrySample bg = Sys(topBg: "MsMpEng.exe", topBgCpu: 25.0) with { SampledAtUtc = now };
        StabilityDiagnosis diag = analyzer.Evaluate(
            Frame(90, 18.0, 22.0, hitches: 2, overruns: 6, jitterMs: 4.5),
            bg,
            40,
            StabilityOptimizationFlags.None,
            now,
            NativeGraphicsApi.DirectX12);
        diag = diag with
        {
            Details = diag.Details! with { DataQualityNote = "Sample note mentioning MsMpEng.exe." }
        };

        var ctx = new StabilityReportContext(
            CadenceVersion: "v1.7.0",
            Metadata: new SessionDiagnosticMetadata(
                "v1.7.0",
                DiagnosticAttachState.ActiveTelemetry,
                "Receiving live telemetry via DirectX12.",
                "40 FPS (Balanced40)",
                SyncStrategy.Vrr,
                "Primary Display",
                VrrRequested: true,
                VrrSupported: true,
                HdrMode: ProfileHdrMode.Unchanged,
                AudioSwitchRequested: false),
            CurrentDiagnosis: diag,
            LastSessionSummary: null,
            SessionActive: true,
            SessionGameDisplayName: "Test Game",
            SessionExeName: "test.exe",
            LastApi: NativeGraphicsApi.DirectX12);

        string summary = StabilityDiagnosticReportBuilder.BuildSummaryText(ctx, redactBackgroundProcess: true);
        string text = StabilityDiagnosticReportBuilder.BuildTextReport(ctx, redactBackgroundProcess: true);
        string md = StabilityDiagnosticReportBuilder.BuildMarkdownReport(ctx, redactBackgroundProcess: true);
        string html = StabilityDiagnosticReportBuilder.BuildHtmlReport(ctx, redactBackgroundProcess: true);

        Assert.Contains("Confidence: High", summary);
        foreach (string report in new[] { text, md, html })
        {
            Assert.Contains("Confidence", report);
            Assert.Contains("High", report);
            Assert.Contains("Supporting Evidence", report);
            Assert.Contains("TopBackgroundProcessCpuPercent", report);
            Assert.Contains("Data Quality Note", report);
            Assert.DoesNotContain("MsMpEng.exe", report);
            Assert.Contains("[Redacted]", report);
        }
    }

    [Fact]
    public void StabilityDiagnosticReportBuilder_IncludesPresentationAndVrrDiagnostics()
    {
        DateTimeOffset now = new(2026, 12, 27, 12, 10, 0, TimeSpan.Zero);

        // Case 1: Active VRR tearing with intercepted swapchain and hardware scanout stats.
        var tearingSnap = Frame(120, 10.0) with
        {
            ActiveSyncInterval = 0u,
            RawSyncInterval = 1u,
            ScanoutJitterMs = 0.65,
            ScanoutJudderCount = 0u,
            AvgScanoutIntervalMs = 25.02,
            PresentDiagFlags =
                NativePresentDiagFlags.HasSample |
                NativePresentDiagFlags.SwapChainIntercepted |
                NativePresentDiagFlags.SwapChainAllowTearing |
                NativePresentDiagFlags.PresentAllowTearing |
                NativePresentDiagFlags.WaitableSwapChainActive |
                NativePresentDiagFlags.ScanoutHardwareStats
        };
        var tearingDiag = new StabilityDiagnosis(
            StabilityVerdict.Stable,
            "Smooth pacing",
            "Detail",
            "Tip",
            null,
            null,
            StabilityOptimizationFlags.None,
            100.0,
            0,
            tearingSnap,
            null,
            now,
            Instrumentation: tearingSnap.BuildInstrumentationReport(NativeGraphicsApi.DirectX12, now));
        var tearingCtx = new StabilityReportContext(
            CadenceVersion: "v1.7.0",
            Metadata: new SessionDiagnosticMetadata(
                "v1.7.0",
                DiagnosticAttachState.ActiveTelemetry,
                "Receiving live telemetry via DirectX12.",
                "40 FPS (Balanced40)",
                SyncStrategy.Vrr,
                "Primary Display",
                VrrRequested: true,
                VrrSupported: true,
                HdrMode: ProfileHdrMode.Unchanged,
                AudioSwitchRequested: false,
                VrrCurrentlyEnabled: true,
                PacingMode: NativePacingMode.WaitableSwapChain,
                AllowTearingRequested: true,
                GpuFencePacingRequested: false),
            CurrentDiagnosis: tearingDiag,
            LastSessionSummary: null,
            SessionActive: true,
            SessionGameDisplayName: "RDR2",
            SessionExeName: "RDR2.exe",
            LastApi: NativeGraphicsApi.DirectX12);

        foreach (string report in new[]
        {
            StabilityDiagnosticReportBuilder.BuildTextReport(tearingCtx, false),
            StabilityDiagnosticReportBuilder.BuildMarkdownReport(tearingCtx, false),
            StabilityDiagnosticReportBuilder.BuildHtmlReport(tearingCtx, false)
        })
        {
            Assert.Contains("0 (VRR Tearing)", report);
            Assert.Contains("Yes (CreateSwapChain)", report);
            Assert.Contains("WaitableSwapChain", report);
            Assert.Contains("Yes (MaxFrameLatency=1)", report);
            Assert.Contains("DXGI_FRAME_STATISTICS (Hardware)", report);
            Assert.Contains("25.02 ms", report);
        }

        // Case 2: Late attach fallback with exclusive fullscreen and no tearing flag.
        var fallbackSnap = tearingSnap with
        {
            ActiveSyncInterval = 0u,
            RawSyncInterval = 0u,
            AvgScanoutIntervalMs = 24.80,
            PresentDiagFlags =
                NativePresentDiagFlags.HasSample |
                NativePresentDiagFlags.ExclusiveFullscreen
        };
        var fallbackCtx = tearingCtx with
        {
            Metadata = tearingCtx.Metadata with { VrrCurrentlyEnabled = null },
            CurrentDiagnosis = tearingDiag with { LatestFrame = fallbackSnap }
        };

        foreach (string report in new[]
        {
            StabilityDiagnosticReportBuilder.BuildTextReport(fallbackCtx, false),
            StabilityDiagnosticReportBuilder.BuildMarkdownReport(fallbackCtx, false),
            StabilityDiagnosticReportBuilder.BuildHtmlReport(fallbackCtx, false)
        })
        {
            Assert.Contains("0 (No Tearing Flag)", report);
            Assert.Contains("No (Late Attach)", report);
            Assert.Contains("Exclusive Fullscreen", report);
            Assert.Contains("Post-Present QPC (Fallback)", report);
            Assert.Contains("24.80 ms", report);
        }
    }

    [Fact]
    public void ExportQuickDiagnosticSnapshot_WritesTimestampedMarkdownWithPresentationDiagnostics()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(
            orchestrator,
            engine,
            display,
            new StubSystemTelemetryProvider { NextSample = Sys() },
            sampleSynchronously: true);

        Assert.True(orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "RDR2.exe",
            DisplayName = "Red Dead Redemption 2",
            TargetFpsMode = TargetFpsMode.Balanced40
        }, isManual: true));

        DateTimeOffset t = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        for (int i = 1; i <= 3; i++)
        {
            var status = new NativeEngineStatus(
                true,
                "hook.dll",
                true,
                8888,
                NativeGraphicsApi.DirectX12,
                40.0,
                25.0,
                true,
                StabilityTelemetry: new FrameStabilitySnapshot(
                    (ulong)i * 40,
                    12.0,
                    12.0,
                    25.0,
                    40.0,
                    0,
                    0,
                    52.0,
                    0.3,
                    ScanoutJudderCount: 0,
                    ScanoutJitterMs: 0.4,
                    GpuWaitTimeMs: 1.5,
                    ActiveSyncInterval: 0u,
                    GpuExecutionTimeMs: 9.2,
                    GpuExecutionStatus: InstrumentationStatus.Available,
                    PresentDiagFlags:
                        NativePresentDiagFlags.HasSample |
                        NativePresentDiagFlags.SwapChainIntercepted |
                        NativePresentDiagFlags.SwapChainAllowTearing |
                        NativePresentDiagFlags.PresentAllowTearing |
                        NativePresentDiagFlags.ScanoutHardwareStats,
                    RawSyncInterval: 1u,
                    AvgScanoutIntervalMs: 25.0));
            guard.ProcessTick(status, t.AddSeconds(i));
        }

        string tempDir = Path.Combine(Path.GetTempPath(), $"CadenceSnapshotTest_{Guid.NewGuid():N}");
        try
        {
            string savedPath = guard.ExportQuickDiagnosticSnapshot(
                redactBackgroundProcess: true,
                reportsDirectory: tempDir,
                timestamp: t);

            Assert.Equal(Path.Combine(AppContext.BaseDirectory, "Reports"), StabilityGuardService.GetDefaultReportsDirectory());
            Assert.Equal(Path.Combine(tempDir, "Cadence-Snapshot-20261228-120000-RDR2.md"), savedPath);
            Assert.True(File.Exists(savedPath));

            string md = File.ReadAllText(savedPath);
            Assert.Contains(AppVersionInfo.DiagnosticVersion, md);
            Assert.Contains("Presentation & VRR Path", md);
            Assert.Contains("Present SyncInterval (Raw -> Effective):", md);
            Assert.Contains("1 -> 0", md);
            Assert.Contains("Scanout Timing", md);
            Assert.Contains("GPU Execution", md);
            Assert.Contains("GPU Wait", md);
        }
        finally
        {
            if (Directory.Exists(tempDir))
            {
                Directory.Delete(tempDir, recursive: true);
            }
        }
    }

    [Fact]
    public void DiagnosticReports_IncludeVersionWithBuildCommit()
    {
        const string versionWithCommit = "v0.0.0 (531b4e7)";
        var ctx = new StabilityReportContext(
            CadenceVersion: versionWithCommit,
            Metadata: new SessionDiagnosticMetadata(
                versionWithCommit,
                DiagnosticAttachState.IdleNoSession,
                "Waiting for game launch.",
                "40 FPS (Balanced40)",
                SyncStrategy.Vrr,
                "Primary Display",
                VrrRequested: true,
                VrrSupported: true,
                HdrMode: ProfileHdrMode.Unchanged,
                AudioSwitchRequested: false),
            CurrentDiagnosis: null,
            LastSessionSummary: null,
            SessionActive: false,
            SessionGameDisplayName: string.Empty,
            SessionExeName: string.Empty,
            LastApi: NativeGraphicsApi.Unknown);

        Assert.Contains(versionWithCommit, StabilityDiagnosticReportBuilder.BuildSummaryText(ctx, redactBackgroundProcess: false));
        Assert.Contains(versionWithCommit, StabilityDiagnosticReportBuilder.BuildTextReport(ctx, redactBackgroundProcess: false));
        Assert.Contains(versionWithCommit, StabilityDiagnosticReportBuilder.BuildMarkdownReport(ctx, redactBackgroundProcess: false));
        Assert.Contains(versionWithCommit, StabilityDiagnosticReportBuilder.BuildHtmlReport(ctx, redactBackgroundProcess: false));
    }

    [Fact]
    public void FinalizeSession_PreservesLastFrameSnapshotInPostSessionReports()
    {
        var display = new FakeDisplay();
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new InMemoryConfig();
        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), config);
        using var guard = new StabilityGuardService(
            orchestrator,
            engine,
            display,
            new StubSystemTelemetryProvider { NextSample = Sys() },
            sampleSynchronously: true);

        Assert.True(orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "RDR2.exe",
            DisplayName = "Red Dead Redemption 2",
            TargetFpsMode = TargetFpsMode.Balanced40
        }, isManual: true));

        DateTimeOffset t = new(2026, 12, 28, 12, 0, 0, TimeSpan.Zero);
        var frameSnap = new FrameStabilitySnapshot(
            120,
            12.0,
            12.0,
            25.0,
            40.0,
            0,
            0,
            52.0,
            0.3,
            ScanoutJudderCount: 0,
            ScanoutJitterMs: 0.2,
            GpuWaitTimeMs: 1.5,
            ActiveSyncInterval: 0u,
            GpuExecutionTimeMs: 8.7,
            GpuExecutionStatus: InstrumentationStatus.Available,
            PresentDiagFlags:
                NativePresentDiagFlags.HasSample |
                NativePresentDiagFlags.SwapChainIntercepted |
                NativePresentDiagFlags.SwapChainAllowTearing |
                NativePresentDiagFlags.PresentAllowTearing |
                NativePresentDiagFlags.ScanoutHardwareStats,
            RawSyncInterval: 1u,
            AvgScanoutIntervalMs: 25.0);

        guard.ProcessTick(new NativeEngineStatus(
            true,
            "hook.dll",
            true,
            8888,
            NativeGraphicsApi.DirectX12,
            40.0,
            25.0,
            true,
            StabilityTelemetry: frameSnap), t);

        orchestrator.Deactivate();
        guard.ProcessTick(new NativeEngineStatus(true, "hook.dll", true, 0, NativeGraphicsApi.Unknown, 0, 0, false), t.AddSeconds(5));

        Assert.Equal(DiagnosticAttachState.SessionEnded, guard.CurrentAttachState);
        Assert.NotNull(guard.LastSessionSummary?.LastFrameSnapshot);

        string md = guard.BuildDiagnosticReportMarkdown();
        string txt = guard.BuildDiagnosticReportText();
        string html = guard.BuildDiagnosticReportHtml();

        foreach (string report in new[] { md, txt, html })
        {
            Assert.Contains("Presentation &", report);
            Assert.Contains("25.00 ms", report);
            Assert.Contains("1.5 ms", report);
        }
        Assert.Contains("1 -> 0", md);
        Assert.Contains("1 -> 0", txt);
        Assert.Contains("1 -&gt; 0", html);
    }
}
