using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Cadence.UI;
using Xunit;

namespace Cadence.Tests;

/// <summary>
/// Pre-Flight checker + Launch &amp; Inject workflow tests. Everything is mocked:
/// no real processes are started, no DLLs injected, no display or VRR changes.
/// </summary>
public sealed class ControlCenterTests
{
    private sealed class FakeDisplay : IDisplayService
    {
        public DisplayCapabilities Caps { get; set; } = new()
        {
            Width = 2560,
            Height = 1440,
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        public List<int> SetCalls { get; } = [];
        public DisplayCapabilities GetPrimaryDisplayCapabilities() => Caps;
        public bool SetRefreshRate(int refreshRateHz)
        {
            SetCalls.Add(refreshRateHz);
            return true;
        }
    }

    private sealed class FakeEngine : INativeEngineService
    {
        public bool HookPresent { get; set; } = true;
        public bool Ipc { get; set; } = true;
        public bool Telemetry { get; set; }
        public NativeGraphicsApi Api { get; set; } = NativeGraphicsApi.DirectX11;
        public List<string> AttachCalls { get; } = [];
        public bool IsProtectedExecutable(string? exeName) => NativeEngineService.CheckProtectedExecutable(exeName);
        public NativeEngineStatus GetStatus() =>
            new(HookPresent, "hook.dll", Ipc, Telemetry ? 4321u : 0u, Api, 40, 25, Telemetry);
        public NativeAttachResult AttachAndConfigure(string exeName, RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, string? expectedExePath = null, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
        {
            AttachCalls.Add(exeName);
            return new NativeAttachResult(true, 4321, "Attached");
        }
        public bool UpdateActiveConfig(RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC) => true;
        public bool UpdateStabilityStatus(StabilityVerdict verdict, StabilityOptimizationFlags flags, uint recommendedFps, string? culpritProcessName) => true;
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
        public void TriggerStart(string exe) => ProfileProcessStarted?.Invoke(this, exe);
        public void TriggerExit(string exe) => ProfileProcessExited?.Invoke(this, exe);
        public void TriggerInstanceChanged(string exe) => ProfileProcessInstanceChanged?.Invoke(this, exe);
        public void Dispose() { }
    }

    private sealed class FakeVrr : IVrrProvider
    {
        public GpuVrrVendor Vendor => GpuVrrVendor.None;
        public string ProviderSummary => "Hardware VRR unavailable";
        public bool IsSupported { get; set; }
        public bool IsVrrEnabled() => false;
        public bool TrySetVrrEnabled(bool enabled) => false;
        public void Dispose() { }
    }

    private sealed class MemoryConfig : IConfigStore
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

    private sealed class FakeLauncher : IGameLauncher
    {
        public bool LaunchSucceeds { get; set; } = true;
        public int LaunchCalls { get; private set; }
        public int RunningAfterProbes { get; set; } = 2;
        public bool AlreadyRunning { get; set; }
        public Action? OnLaunch { get; set; }
        private int _probes;

        public GameLaunchResult Launch(GameProfile profile)
        {
            LaunchCalls++;
            OnLaunch?.Invoke();
            return LaunchSucceeds
                ? new GameLaunchResult(true, 4321, "Launched")
                : new GameLaunchResult(false, 0, "boom");
        }

        public bool IsProcessRunning(string exeName)
        {
            if (AlreadyRunning) return true;
            if (LaunchCalls == 0) return false;
            return ++_probes >= RunningAfterProbes;
        }
    }

    private static GameProfile Profile(string exe = "eldenring.exe", string path = @"C:\Games\ELDEN RING\eldenring.exe", bool autoApply = false) => new()
    {
        ExeName = exe,
        DisplayName = "Elden Ring",
        ExePath = path,
        TargetFpsMode = TargetFpsMode.Balanced40,
        SyncStrategy = SyncStrategy.FixedIntegerRefresh,
        AutoApply = autoApply
    };

    private static PrerequisiteCheck Find(PrerequisiteReport r, string name) => r.Checks.Single(c => c.Name == name);

    // ---------------- Pre-Flight ----------------

    [Fact]
    public void Preflight_AllGood_IsReady()
    {
        var checker = new PrerequisiteChecker(new FakeEngine(), new FakeDisplay(), new FakeVrr(), new FakeLauncher(),
            fileExists: _ => true, isElevated: () => true, driversDllPath: "drivers.dll");

        PrerequisiteReport report = checker.Run(Profile());

        Assert.True(report.IsReady);
        Assert.Equal(0, report.FailureCount);
        Assert.Equal(PrerequisiteStatus.Pass, Find(report, "Game Location").Status);
        Assert.Contains("ready to launch", Find(report, "Game Status").Detail);
    }

    [Fact]
    public void Preflight_MissingHookDll_Fails_MissingDriversDll_Warns()
    {
        var engine = new FakeEngine { HookPresent = false };
        var checker = new PrerequisiteChecker(engine, new FakeDisplay(), new FakeVrr(), new FakeLauncher(),
            fileExists: p => p != "drivers.dll", isElevated: () => true, driversDllPath: "drivers.dll");

        PrerequisiteReport report = checker.Run(Profile());

        Assert.False(report.IsReady);
        Assert.Equal(PrerequisiteStatus.Fail, Find(report, "Frame Pacer Engine").Status);
        Assert.Equal(PrerequisiteStatus.Warn, Find(report, "GPU VRR Driver").Status);
    }

    [Fact]
    public void Preflight_NotElevated_And60HzDisplay_Warn_ButBalanced40FixedFails()
    {
        var display = new FakeDisplay
        {
            Caps = new DisplayCapabilities { Width = 1920, Height = 1080, CurrentRefreshRateHz = 60, SupportedRefreshRatesHz = [60] }
        };
        var checker = new PrerequisiteChecker(new FakeEngine(), display, new FakeVrr(), new FakeLauncher(),
            fileExists: _ => true, isElevated: () => false, driversDllPath: "drivers.dll");

        PrerequisiteReport report = checker.Run(Profile());

        Assert.Equal(PrerequisiteStatus.Warn, Find(report, "Admin Permissions").Status);
        Assert.Equal(PrerequisiteStatus.Warn, Find(report, "Monitor Refresh Rate").Status);
        Assert.Equal(PrerequisiteStatus.Fail, Find(report, "Game Profile").Status);
        Assert.False(report.IsReady);
    }

    [Fact]
    public void Preflight_GamePathMismatchOrMissing_Fails_EmptyPathWarns()
    {
        var checker = new PrerequisiteChecker(new FakeEngine(), new FakeDisplay(), new FakeVrr(), new FakeLauncher(),
            fileExists: _ => false, isElevated: () => true, driversDllPath: "drivers.dll");

        Assert.Equal(PrerequisiteStatus.Fail, Find(checker.Run(Profile()), "Game Location").Status);
        Assert.Equal(PrerequisiteStatus.Fail, Find(checker.Run(Profile(path: @"C:\Games\other.exe")), "Game Location").Status);
        Assert.Equal(PrerequisiteStatus.Warn, Find(checker.Run(Profile(path: "")), "Game Location").Status);
    }

    [Fact]
    public void Preflight_ProtectedExecutable_Fails()
    {
        var checker = new PrerequisiteChecker(new FakeEngine(), new FakeDisplay(), new FakeVrr(), new FakeLauncher(),
            fileExists: _ => true, isElevated: () => true, driversDllPath: "drivers.dll");

        PrerequisiteReport report = checker.Run(Profile(exe: "explorer.exe", path: @"C:\Windows\explorer.exe"));

        Assert.Equal(PrerequisiteStatus.Fail, Find(report, "Game Profile").Status);
        Assert.Equal(PrerequisiteStatus.Fail, Find(report, "Game Location").Status);
    }

    [Fact]
    public void Preflight_RunningAndAttached_ReportsHookApi()
    {
        var engine = new FakeEngine { Telemetry = true };
        var checker = new PrerequisiteChecker(engine, new FakeDisplay(), new FakeVrr(), new FakeLauncher { AlreadyRunning = true },
            fileExists: _ => true, isElevated: () => true, driversDllPath: "drivers.dll");

        Assert.Contains("connected (", Find(checker.Run(Profile()), "Game Status").Detail);
    }

    [Theory]
    [InlineData(NativeGraphicsApi.Vulkan, "Vulkan")]
    [InlineData(NativeGraphicsApi.OpenGL, "OpenGL")]
    public void Preflight_RunningAndAttached_ReportsVulkanAndOpenGL(NativeGraphicsApi api, string expectedLabel)
    {
        var engine = new FakeEngine { Telemetry = true, Api = api };
        var checker = new PrerequisiteChecker(engine, new FakeDisplay(), new FakeVrr(), new FakeLauncher { AlreadyRunning = true },
            fileExists: _ => true, isElevated: () => true, driversDllPath: "drivers.dll");

        Assert.Contains($"connected ({expectedLabel})", Find(checker.Run(Profile()), "Game Status").Detail);
    }

    [Fact]
    public void AddGameDialog_ResolveExePath_OnlyKeepsMatchingPath()
    {
        Assert.Equal(@"C:\G\game.exe", AddGameDialog.ResolveExePathForName(@"C:\G\game.exe", "GAME.exe"));
        Assert.Equal(string.Empty, AddGameDialog.ResolveExePathForName(@"C:\G\game.exe", "other.exe"));
        Assert.Equal(string.Empty, AddGameDialog.ResolveExePathForName(string.Empty, "game.exe"));
    }

    [Fact]
    public void GameProfile_Clone_PreservesExePathAndSteamAppId_AndDefaultsForceFlipModelOff()
    {
        GameProfile profile = Profile();
        profile.SteamAppId = "1245620";

        GameProfile cloned = profile.Clone();
        Assert.Equal(@"C:\Games\ELDEN RING\eldenring.exe", cloned.ExePath);
        Assert.Equal("1245620", cloned.SteamAppId);
        Assert.False(cloned.ForceFlipModel);
    }

    [Fact]
    public void GameLauncher_ValidateLaunchPath_SupportsSteamAppId_AndEnforcesProtectedBlocklist()
    {
        GameProfile steamWithExe = new()
        {
            ExeName = "eldenring.exe",
            ExePath = @"C:\Steam\eldenring.exe",
            SteamAppId = "1245620"
        };
        (bool okWithExe, string msgWithExe) = GameLauncher.ValidateLaunchPath(steamWithExe, _ => true);
        Assert.True(okWithExe);
        Assert.Contains("Steam (App 1245620)", msgWithExe);

        GameProfile steamOnly = new()
        {
            ExeName = "eldenring.exe",
            ExePath = string.Empty,
            SteamAppId = "1245620"
        };
        (bool okSteamOnly, string msgSteamOnly) = GameLauncher.ValidateLaunchPath(steamOnly, _ => false);
        Assert.True(okSteamOnly);
        Assert.Contains("Steam (App 1245620)", msgSteamOnly);

        GameProfile badSteamId = new()
        {
            ExeName = "eldenring.exe",
            ExePath = string.Empty,
            SteamAppId = "abc123"
        };
        Assert.False(GameLauncher.ValidateLaunchPath(badSteamId, _ => true).IsValid);

        GameProfile protectedSteam = new()
        {
            ExeName = "explorer.exe",
            ExePath = string.Empty,
            SteamAppId = "1245620"
        };
        Assert.False(GameLauncher.ValidateLaunchPath(protectedSteam, _ => true).IsValid);
    }

    [Fact]
    public void Preflight_SteamAppIdWithoutExePath_PassesGameLocation()
    {
        var checker = new PrerequisiteChecker(new FakeEngine(), new FakeDisplay(), new FakeVrr(), new FakeLauncher(),
            fileExists: _ => true, isElevated: () => true, driversDllPath: "drivers.dll");
        GameProfile profile = Profile(path: "");
        profile.SteamAppId = "1245620";

        PrerequisiteReport report = checker.Run(profile);

        Assert.True(report.IsReady);
        Assert.Equal(PrerequisiteStatus.Pass, Find(report, "Game Location").Status);
        Assert.Contains("Steam (App 1245620)", Find(report, "Game Location").Detail);
    }

    [Theory]
    [InlineData("AMD Radeon RX 6600", GpuVrrVendor.Amd)]
    [InlineData("ATI Technologies Inc.", GpuVrrVendor.Amd)]
    [InlineData("NVIDIA GeForce RTX 4070", GpuVrrVendor.Nvidia)]
    [InlineData("Intel(R) Arc(TM) A770 Graphics", GpuVrrVendor.Intel)]
    [InlineData("Microsoft Basic Display Adapter", GpuVrrVendor.None)]
    [InlineData("", GpuVrrVendor.None)]
    public void GpuVendorDetector_ClassifyDeviceString_IdentifiesVendors(string deviceString, GpuVrrVendor expected)
    {
        Assert.Equal(expected, GpuVendorDetector.ClassifyDeviceString(deviceString));
    }

    [Fact]
    public void AddGameDialog_ResolveSteamAppId_OnlyKeepsMatchingExe()
    {
        Assert.Equal("1245620", AddGameDialog.ResolveSteamAppIdForName("1245620", @"C:\Steam\eldenring.exe", "ELDENRING.exe"));
        Assert.Equal(string.Empty, AddGameDialog.ResolveSteamAppIdForName("1245620", @"C:\Steam\eldenring.exe", "other.exe"));
        Assert.Equal(string.Empty, AddGameDialog.ResolveSteamAppIdForName("1245620", string.Empty, "eldenring.exe"));
    }

    // ---------------- Launch & Inject ----------------

    private static (SessionOrchestrator Orch, FakeEngine Engine, FakeWatcher Watcher, MemoryConfig Config) CreateOrchestrator()
    {
        var engine = new FakeEngine();
        var watcher = new FakeWatcher();
        var config = new MemoryConfig();
        var orch = new SessionOrchestrator(new FakeDisplay(), engine, watcher, new FakeVrr(), config);
        return (orch, engine, watcher, config);
    }

    private static readonly TimeSpan FastPoll = TimeSpan.FromMilliseconds(5);

    [Fact]
    public async Task LaunchAndActivate_LaunchesThenInjectsOnceProcessAppears()
    {
        var (orch, engine, _, config) = CreateOrchestrator();
        var launcher = new FakeLauncher { RunningAfterProbes = 3 };

        bool ok = await orch.LaunchAndActivateAsync(Profile(), launcher, TimeSpan.FromSeconds(5), pollInterval: FastPoll);

        Assert.True(ok);
        Assert.Equal(1, launcher.LaunchCalls);
        Assert.Equal(["eldenring.exe"], engine.AttachCalls);
        Assert.Equal(SessionState.ActiveManual, orch.State);
        Assert.NotNull(config.Recovery);
    }

    [Fact]
    public async Task LaunchAndActivate_LaunchFailure_DoesNotInject()
    {
        var (orch, engine, _, _) = CreateOrchestrator();
        var launcher = new FakeLauncher { LaunchSucceeds = false };

        bool ok = await orch.LaunchAndActivateAsync(Profile(), launcher, TimeSpan.FromSeconds(1), pollInterval: FastPoll);

        Assert.False(ok);
        Assert.Empty(engine.AttachCalls);
        Assert.Equal(SessionState.Idle, orch.State);
        Assert.Contains("Launch failed", orch.StatusMessage);
    }

    [Fact]
    public async Task LaunchAndActivate_TimesOut_WhenProcessNeverAppears()
    {
        var (orch, engine, _, _) = CreateOrchestrator();
        var launcher = new FakeLauncher { RunningAfterProbes = int.MaxValue };

        bool ok = await orch.LaunchAndActivateAsync(Profile(), launcher, TimeSpan.FromMilliseconds(60), pollInterval: FastPoll);

        Assert.False(ok);
        Assert.Empty(engine.AttachCalls);
        Assert.Contains("Timed out", orch.StatusMessage);
    }

    [Fact]
    public async Task LaunchAndActivate_ProtectedExecutable_NeverLaunches()
    {
        var (orch, engine, _, _) = CreateOrchestrator();
        var launcher = new FakeLauncher();

        bool ok = await orch.LaunchAndActivateAsync(Profile(exe: "ConsoleModePro.exe", path: @"C:\x\ConsoleModePro.exe"),
            launcher, TimeSpan.FromSeconds(1), pollInterval: FastPoll);

        Assert.False(ok);
        Assert.Equal(0, launcher.LaunchCalls);
        Assert.Empty(engine.AttachCalls);
    }

    [Fact]
    public async Task LaunchAndActivate_AutoApplyWatcherAttachesFirst_NoDoubleInjection()
    {
        var (orch, engine, watcher, config) = CreateOrchestrator();
        GameProfile profile = Profile(autoApply: true);
        config.Config.Profiles.Add(profile);

        // Simulate the process watcher firing as soon as the game starts.
        var launcher = new FakeLauncher { RunningAfterProbes = 1, OnLaunch = () => watcher.TriggerStart("eldenring.exe") };

        bool ok = await orch.LaunchAndActivateAsync(profile, launcher, TimeSpan.FromSeconds(5),
            pollInterval: FastPoll, autoApplyGrace: TimeSpan.FromSeconds(2));

        Assert.True(ok);
        Assert.Single(engine.AttachCalls);
        Assert.Equal(SessionState.ActiveAuto, orch.State);
    }

    [Fact]
    public async Task LaunchAndActivate_Cancelled_StopsWaitingWithoutInjecting()
    {
        var (orch, engine, _, _) = CreateOrchestrator();
        var launcher = new FakeLauncher { RunningAfterProbes = int.MaxValue };
        using var cts = new CancellationTokenSource();
        cts.CancelAfter(25);

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orch.LaunchAndActivateAsync(Profile(), launcher, TimeSpan.FromSeconds(5), cts.Token, pollInterval: FastPoll));

        Assert.Equal(1, launcher.LaunchCalls);
        Assert.Empty(engine.AttachCalls);
        Assert.Equal(SessionState.Idle, orch.State);
    }

    // ---------------- MainWindow Diagnostics Formatting ----------------

    [Fact]
    public void MainWindow_FormatMonitorSummary_ClarifiesPrimaryMonitorAndHandlesMissingCaps()
    {
        var validCaps = new DisplayCapabilities
        {
            Width = 2560,
            Height = 1440,
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };
        Assert.Equal("Primary monitor: 2560×1440 at 120Hz", MainWindow.FormatMonitorSummary(validCaps));

        var missingCaps = new DisplayCapabilities();
        Assert.Equal("Primary monitor: Unavailable", MainWindow.FormatMonitorSummary(missingCaps));
    }

    [Fact]
    public void MainWindow_FormatMonitorCapabilities_GivesActionableVrrFeedback()
    {
        var caps60 = new DisplayCapabilities
        {
            Width = 1920,
            Height = 1080,
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60]
        };

        string unsupportedText = MainWindow.FormatMonitorCapabilities(caps60, new FakeVrr { IsSupported = false });
        Assert.Contains("120Hz+ needed for 40 FPS", unsupportedText);
        Assert.Contains("use Fixed Hz or toggle VRR in GPU driver", unsupportedText);

        var supportedVrr = new ConfigurableVrr("AMD FreeSync (ADLX)", isSupported: true, enabled: true);
        var caps144 = new DisplayCapabilities
        {
            Width = 2560,
            Height = 1440,
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        string supportedText = MainWindow.FormatMonitorCapabilities(caps144, supportedVrr);
        Assert.Contains("60 / 40 / 30 / Custom ready", supportedText);
        Assert.Contains("AMD FreeSync (ADLX): On", supportedText);
    }

    [Fact]
    public void MainWindow_FormatEngineStatus_ReportsMissingDllIpcAndConnectedFeatures()
    {
        var missingDll = new NativeEngineStatus(false, "hook.dll", false, 0, NativeGraphicsApi.Unknown, 0, 0, false);
        var (missingDetail, missingTelemetry, _) = MainWindow.FormatEngineStatus(missingDll, null);
        Assert.Contains(NativeEngineService.HookDllFileName, missingDetail);
        Assert.Equal("Live FPS: Unavailable", missingTelemetry);

        var ipcDown = new NativeEngineStatus(true, "hook.dll", false, 0, NativeGraphicsApi.Unknown, 0, 0, false);
        var (ipcDetail, ipcTelemetry, _) = MainWindow.FormatEngineStatus(ipcDown, null);
        Assert.Contains("IPC link unavailable", ipcDetail);
        Assert.Equal("Live FPS: Unavailable", ipcTelemetry);

        var connected = new NativeEngineStatus(
            true,
            "hook.dll",
            true,
            4321,
            NativeGraphicsApi.DirectX11,
            40.0,
            25.0,
            true,
            NativeFeatureFlags.AllowTearing | NativeFeatureFlags.EnableOverlay);
        var profile = Profile();
        profile.ForceFlipModel = true;

        var (connDetail, connTelemetry, _) = MainWindow.FormatEngineStatus(connected, profile);
        Assert.Contains("Connected (DirectX11)", connDetail);
        Assert.Contains("Late attach (game swapchain kept)", connDetail);
        Assert.Contains("Low-Lag VRR", connDetail);
        Assert.Contains("Overlay", connDetail);
        Assert.Equal("Live FPS: 40.0 (25.00 ms)", connTelemetry);

        var withStability = connected with
        {
            StabilityTelemetry = new FrameStabilitySnapshot(500, 14.5, 15.0, 26.0, 38.5, 0, 0, 40.0, 0.4)
        };
        var (_, richTelemetry, _) = MainWindow.FormatEngineStatus(withStability, profile);
        Assert.Contains("1% Low: 38.5", richTelemetry);
        Assert.Contains("Work: 15.0 ms", richTelemetry);
    }

    [Fact]
    public void GameProfile_StabilityFlags_DefaultFalseAndSurviveClone()
    {
        GameProfile profile = Profile();
        Assert.False(profile.OptimizeCpuScheduling);
        Assert.False(profile.EnableSmartAutoTier);

        profile.OptimizeCpuScheduling = true;
        profile.EnableSmartAutoTier = true;

        GameProfile cloned = profile.Clone();
        Assert.True(cloned.OptimizeCpuScheduling);
        Assert.True(cloned.EnableSmartAutoTier);
    }

    [Fact]
    public void MainWindow_FormatStabilityHeader_FormatsIdleLiveAndLastSessionStates()
    {
        var (idleText, idleBrush) = MainWindow.FormatStabilityHeader(null, null);
        Assert.Contains("Idle", idleText);
        Assert.Equal("AccentBrush", idleBrush);

        var snap = new FrameStabilitySnapshot(120, 14.0, 14.0, 25.0, 39.2, 0, 0, 44.0, 0.3);
        var stableDiag = new StabilityDiagnosis(
            StabilityVerdict.Stable,
            "Stable frame pacing",
            "Detail",
            "No changes needed.",
            null,
            null,
            StabilityOptimizationFlags.CpuAffinityOptimized,
            99.5,
            0,
            snap,
            null,
            DateTimeOffset.UtcNow);
        var (stableText, stableBrush) = MainWindow.FormatStabilityHeader(stableDiag, null);
        Assert.Contains("Stable frame pacing", stableText);
        Assert.Contains("100% on-budget", stableText);
        Assert.Equal("SuccessBrush", stableBrush);

        var gpuDiag = stableDiag with { Verdict = StabilityVerdict.GpuBound, Headline = "GPU budget overrun" };
        var (gpuText, gpuBrush) = MainWindow.FormatStabilityHeader(gpuDiag, null);
        Assert.Contains("GPU budget overrun", gpuText);
        Assert.Equal("DangerBrush", gpuBrush);

        var summary = new SessionHealthSummary(
            "Red Dead Redemption 2",
            "RDR2.exe",
            NativeGraphicsApi.Vulkan,
            DateTimeOffset.UtcNow.AddMinutes(-10),
            DateTimeOffset.UtcNow,
            96.0,
            2,
            18.5,
            37.0,
            StabilityVerdict.GpuBound,
            "Summary",
            "Recommendation",
            StabilityOptimizationFlags.None);
        var (lastText, lastBrush) = MainWindow.FormatStabilityHeader(null, summary);
        Assert.Contains("Red Dead Redemption 2", lastText);
        Assert.Contains("2 hitch(es)", lastText);
        Assert.Equal("WarningBrush", lastBrush);

        var scanoutDiag = stableDiag with
        {
            Verdict = StabilityVerdict.ScanoutCadenceDrift,
            Headline = "Display scanout cadence drift"
        };
        var (scanoutText, scanoutBrush) = MainWindow.FormatStabilityHeader(scanoutDiag, null);
        Assert.Contains("Display scanout cadence drift", scanoutText);
        Assert.Equal("WarningBrush", scanoutBrush);
    }

    [Fact]
    public void MainWindow_FormatStabilityMetrics_IncludesScanoutJitterAndSyncMode()
    {
        var vrrSnap = new FrameStabilitySnapshot(120, 14.0, 14.0, 25.0, 39.2, 0, 0, 44.0, 0.3,
            ScanoutJudderCount: 2, ScanoutJitterMs: 1.45, GpuWaitTimeMs: 2.1, ActiveSyncInterval: 0);
        var vrrDiag = new StabilityDiagnosis(
            StabilityVerdict.ScanoutCadenceDrift,
            "Display scanout cadence drift",
            "Detail",
            "Tip",
            null,
            null,
            StabilityOptimizationFlags.None,
            95.0,
            1,
            vrrSnap,
            null,
            DateTimeOffset.UtcNow);

        string vrrMetrics = MainWindow.FormatStabilityMetrics(vrrDiag);
        Assert.Contains("Scanout Jitter: 1.45 ms (VRR)", vrrMetrics);

        var fixedSnap = vrrSnap with { ScanoutJitterMs = 0.25, ActiveSyncInterval = 3 };
        string fixedMetrics = MainWindow.FormatStabilityMetrics(vrrDiag with { LatestFrame = fixedSnap });
        Assert.Contains("Scanout Jitter: 0.25 ms (Sync 3)", fixedMetrics);
        Assert.DoesNotContain("GPU Exec:", fixedMetrics);
    }

    [Fact]
    public void MainWindow_FormatEngineStatus_ReportsGpuTimestampsAndRriWhenActive()
    {
        var connected = new NativeEngineStatus(
            true,
            "hook.dll",
            true,
            4321,
            NativeGraphicsApi.DirectX11,
            60.0,
            16.6,
            true,
            NativeFeatureFlags.FlagEnableGpuTimestamps | NativeFeatureFlags.FlagEnableResourceInspector);

        var (detail, _, _) = MainWindow.FormatEngineStatus(connected, Profile());
        Assert.Contains("GPU Timestamps", detail);
        Assert.Contains("RRI", detail);
    }

    [Fact]
    public void MainWindow_FormatStabilityMetrics_ReportsTruthfulGpuExecStatusWithoutFabricatingZero()
    {
        var baseSnap = new FrameStabilitySnapshot(120, 14.0, 14.0, 16.6, 58.0, 0, 0, 15.0, 0.2);
        var baseDiag = new StabilityDiagnosis(
            StabilityVerdict.Stable,
            "Stable",
            "Detail",
            "Tip",
            null,
            null,
            StabilityOptimizationFlags.None,
            99.0,
            0,
            baseSnap,
            null,
            DateTimeOffset.UtcNow);

        string notInstrumented = MainWindow.FormatStabilityMetrics(baseDiag);
        Assert.DoesNotContain("GPU Exec:", notInstrumented);

        string available = MainWindow.FormatStabilityMetrics(
            baseDiag with { LatestFrame = baseSnap with { GpuExecutionStatus = InstrumentationStatus.Available, GpuExecutionTimeMs = 14.25 } });
        Assert.Contains("GPU Exec: 14.25 ms", available);

        string unsupported = MainWindow.FormatStabilityMetrics(
            baseDiag with { LatestFrame = baseSnap with { GpuExecutionStatus = InstrumentationStatus.Unsupported, GpuExecutionTimeMs = null } });
        Assert.Contains("GPU Exec: Unsupported", unsupported);
        Assert.DoesNotContain("GPU Exec: 0", unsupported);

        string disjoint = MainWindow.FormatStabilityMetrics(
            baseDiag with { LatestFrame = baseSnap with { GpuExecutionStatus = InstrumentationStatus.Disjoint, GpuExecutionTimeMs = 0.0 } });
        Assert.Contains("GPU Exec: Disjoint", disjoint);
        Assert.DoesNotContain("GPU Exec: 0", disjoint);
    }

    [Theory]
    [InlineData(true, true, false, true)]
    [InlineData(false, true, false, false)]
    [InlineData(true, false, false, false)]
    [InlineData(true, true, true, false)]
    public void MainWindow_ShouldProcessGamepadInput_RequiresVisibleActiveAndNotMinimized(
        bool isVisible,
        bool isActive,
        bool isMinimized,
        bool expected)
    {
        // Review Focus #5
        Assert.Equal(expected, MainWindow.ShouldProcessGamepadInput(isVisible, isActive, isMinimized));
    }

    [Fact]
    public void MainWindow_FormatDisplayOptionLabel_ShowsResolutionHzAndHdrBadge()
    {
        var sdr = new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false);
        Assert.Equal("Desk 1080p (1920×1080 @ 144Hz) [Primary]", MainWindow.FormatDisplayOptionLabel(sdr));

        var hdr = new DisplayInfo(@"\\.\DISPLAY2", "LG OLED", false, 3840, 2160, 120, true, true);
        Assert.Equal("LG OLED (3840×2160 @ 120Hz) [HDR]", MainWindow.FormatDisplayOptionLabel(hdr));
    }

    [Theory]
    [InlineData(true, false, SessionState.Idle, true)]
    [InlineData(false, false, SessionState.Idle, false)]
    [InlineData(true, true, SessionState.Idle, false)]
    [InlineData(true, false, SessionState.ActiveManual, false)]
    [InlineData(true, false, SessionState.ActiveAuto, false)]
    public void MainWindow_CanInstallUpdate_RequiresUpdateAvailableNotBusyAndIdleSession(
        bool hasAvailableUpdate,
        bool updateBusy,
        SessionState sessionState,
        bool expected)
    {
        Assert.Equal(expected, MainWindow.CanInstallUpdate(hasAvailableUpdate, updateBusy, sessionState));
    }

    private sealed class ConfigurableVrr(string summary, bool isSupported, bool enabled) : IVrrProvider
    {
        public GpuVrrVendor Vendor => isSupported ? GpuVrrVendor.Amd : GpuVrrVendor.None;
        public string ProviderSummary => summary;
        public bool IsSupported => isSupported;
        public bool IsVrrEnabled() => enabled;
        public bool TrySetVrrEnabled(bool value) => false;
        public void Dispose() { }
    }

    private sealed class MultiDisplayFake : IDisplayService
    {
        public DisplayCapabilities PrimaryCaps { get; set; } = new()
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 1920,
            Height = 1080,
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60]
        };
        public List<DisplayInfo> Displays { get; set; } = [];
        public Dictionary<string, DisplayCapabilities> CapsByDevice { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool?> HdrByDevice { get; } = new(StringComparer.OrdinalIgnoreCase);

        public DisplayCapabilities GetPrimaryDisplayCapabilities() => PrimaryCaps;
        public bool SetRefreshRate(int refreshRateHz) => true;
        public IReadOnlyList<DisplayInfo> GetAvailableDisplays() => Displays;
        public DisplayCapabilities GetDisplayCapabilities(string? deviceName) =>
            !string.IsNullOrWhiteSpace(deviceName) && CapsByDevice.TryGetValue(deviceName, out DisplayCapabilities? caps)
                ? caps
                : PrimaryCaps;
        public bool? GetHdrEnabled(string? deviceName) =>
            !string.IsNullOrWhiteSpace(deviceName) && HdrByDevice.TryGetValue(deviceName, out bool? enabled)
                ? enabled
                : null;
    }

    private sealed class FakeAudioEndpoints(IReadOnlyList<AudioEndpointInfo> devices) : IAudioEndpointService
    {
        public IReadOnlyList<AudioEndpointInfo> GetOutputDevices() => devices;
        public string? GetDefaultOutputDeviceId() => devices.FirstOrDefault(d => d.IsDefault)?.Id;
        public bool SetDefaultOutputDevice(string deviceId) => true;
    }

    [Fact]
    public void Preflight_TargetDisplayConnected_EvaluatesTargetDisplayCapabilities()
    {
        var display = new MultiDisplayFake
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 60, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "Living Room OLED", false, 3840, 2160, 120, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY2",
            Width = 3840,
            Height = 2160,
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };

        var checker = new PrerequisiteChecker(
            new FakeEngine(),
            display,
            new FakeVrr(),
            new FakeLauncher(),
            fileExists: _ => true,
            isElevated: () => true,
            driversDllPath: "drivers.dll");

        GameProfile profile = Profile();
        profile.TargetDisplayDeviceName = @"\\.\DISPLAY2";
        profile.TargetFpsMode = TargetFpsMode.Balanced40;
        profile.SyncStrategy = SyncStrategy.FixedIntegerRefresh;

        PrerequisiteReport report = checker.Run(profile);

        Assert.True(report.IsReady);
        PrerequisiteCheck targetCheck = Find(report, "Target Display");
        Assert.Equal(PrerequisiteStatus.Pass, targetCheck.Status);
        Assert.Contains("Living Room OLED", targetCheck.Detail);
        Assert.Equal(PrerequisiteStatus.Pass, Find(report, "Game Profile").Status);
        Assert.Equal(PrerequisiteStatus.Pass, Find(report, "Anti-Cheat Caution").Status);
    }

    [Fact]
    public void Preflight_TargetDisplayDisconnected_WarnsAndFallsBackToPrimary()
    {
        var display = new MultiDisplayFake
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 60, false, false)
            ]
        };

        var checker = new PrerequisiteChecker(
            new FakeEngine(),
            display,
            new FakeVrr(),
            new FakeLauncher(),
            fileExists: _ => true,
            isElevated: () => true,
            driversDllPath: "drivers.dll");

        GameProfile profile = Profile();
        profile.TargetDisplayDeviceName = @"\\.\DISPLAY9";
        profile.TargetFpsMode = TargetFpsMode.Performance60;

        PrerequisiteReport report = checker.Run(profile);

        PrerequisiteCheck targetCheck = Find(report, "Target Display");
        Assert.Equal(PrerequisiteStatus.Warn, targetCheck.Status);
        Assert.Contains("disconnected", targetCheck.Detail);
    }

    [Fact]
    public void Preflight_HdrModeOnSdrVsHdrDisplay_DistinguishesNotSupportedFromOff()
    {
        var sdrDisplay = new MultiDisplayFake();
        sdrDisplay.HdrByDevice[@"\\.\DISPLAY1"] = null;
        var sdrChecker = new PrerequisiteChecker(
            new FakeEngine(),
            sdrDisplay,
            new FakeVrr(),
            new FakeLauncher(),
            fileExists: _ => true,
            isElevated: () => true,
            driversDllPath: "drivers.dll");

        GameProfile profile = Profile();
        profile.HdrMode = ProfileHdrMode.ForceOn;
        PrerequisiteReport sdrReport = sdrChecker.Run(profile);
        PrerequisiteCheck sdrCheck = Find(sdrReport, "Windows HDR");
        Assert.Equal(PrerequisiteStatus.Warn, sdrCheck.Status);
        Assert.Contains("SDR", sdrCheck.Detail);
        Assert.Contains("skipped", sdrCheck.Detail);

        var hdrDisplay = new MultiDisplayFake();
        hdrDisplay.HdrByDevice[@"\\.\DISPLAY1"] = false;
        var hdrChecker = new PrerequisiteChecker(
            new FakeEngine(),
            hdrDisplay,
            new FakeVrr(),
            new FakeLauncher(),
            fileExists: _ => true,
            isElevated: () => true,
            driversDllPath: "drivers.dll");

        PrerequisiteReport hdrReport = hdrChecker.Run(profile);
        PrerequisiteCheck hdrCheck = Find(hdrReport, "Windows HDR");
        Assert.Equal(PrerequisiteStatus.Pass, hdrCheck.Status);
        Assert.Contains("HDR supported", hdrCheck.Detail);
        Assert.Contains("Off", hdrCheck.Detail);
    }

    [Fact]
    public void Preflight_TargetAudioAvailableVsMissing_ReportsStatus()
    {
        var audio = new FakeAudioEndpoints(
        [
            new AudioEndpointInfo("audio-desk", "Desk Headset", true),
            new AudioEndpointInfo("audio-tv", "TV HDMI Audio", false)
        ]);
        var checker = new PrerequisiteChecker(
            new FakeEngine(),
            new FakeDisplay(),
            new FakeVrr(),
            new FakeLauncher(),
            fileExists: _ => true,
            isElevated: () => true,
            driversDllPath: "drivers.dll",
            audioService: audio);

        GameProfile availableProfile = Profile();
        availableProfile.TargetAudioDeviceId = "audio-tv";
        PrerequisiteReport availableReport = checker.Run(availableProfile);
        PrerequisiteCheck okCheck = Find(availableReport, "Audio Output");
        Assert.Equal(PrerequisiteStatus.Pass, okCheck.Status);
        Assert.Contains("TV HDMI Audio", okCheck.Detail);
        Assert.Equal(PrerequisiteStatus.Pass, Find(availableReport, "Anti-Cheat Caution").Status);

        GameProfile missingProfile = Profile();
        missingProfile.TargetAudioDeviceId = "audio-missing";
        PrerequisiteReport missingReport = checker.Run(missingProfile);
        PrerequisiteCheck warnCheck = Find(missingReport, "Audio Output");
        Assert.Equal(PrerequisiteStatus.Warn, warnCheck.Status);
        Assert.Contains("unavailable", warnCheck.Detail);
    }
}
