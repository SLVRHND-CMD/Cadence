using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
using Xunit;

namespace ConsoleModePro.Tests;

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
        public NativeAttachResult AttachAndConfigure(string exeName, RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, string? expectedExePath = null, uint targetSyncInterval = 0) =>
            new(true, 7777, "Attached");
        public bool UpdateActiveConfig(RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, uint targetSyncInterval = 0)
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
}
