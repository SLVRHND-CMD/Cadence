using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class SessionOrchestratorTests
{
    private sealed class FakeDisplayService : IDisplayService
    {
        public DisplayCapabilities Caps { get; set; } = new()
        {
            DeviceName = @"\\.\DISPLAY1",
            Width = 2560,
            Height = 1440,
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };

        public List<int> SetRefreshCalls { get; } = [];

        public DisplayCapabilities GetPrimaryDisplayCapabilities() => Caps;

        public bool SetRefreshRate(int refreshRateHz)
        {
            SetRefreshCalls.Add(refreshRateHz);
            Caps = new DisplayCapabilities
            {
                DeviceName = Caps.DeviceName,
                Width = Caps.Width,
                Height = Caps.Height,
                CurrentRefreshRateHz = refreshRateHz,
                SupportedRefreshRatesHz = Caps.SupportedRefreshRatesHz,
                ExactRefreshRatesByNominalHz = Caps.ExactRefreshRatesByNominalHz
            };
            return true;
        }
    }

    private sealed class FakeNativeEngine : INativeEngineService
    {
        public List<(string Exe, RationalFps Fps, NativePacingMode Mode, NativeFeatureFlags Flags)> AttachCalls { get; } = [];
        public List<(RationalFps Fps, NativePacingMode Mode, NativeFeatureFlags Flags)> UpdateCalls { get; } = [];
        public uint LastAttachSyncInterval { get; private set; }
        public uint LastUpdateSyncInterval { get; private set; }
        public OverlayChordPreset LastAttachChordPreset { get; private set; }
        public OverlayChordPreset LastUpdateChordPreset { get; private set; }
        public int ClearCalls { get; private set; }
        public bool ShouldFailAttach { get; set; }
        public int FailAttachAttemptsRemaining { get; set; }

        public bool IsProtectedExecutable(string? exeName) => NativeEngineService.CheckProtectedExecutable(exeName);

        public NativeEngineStatus GetStatus() => new(true, "Cadence.Hook.x64.dll", true, 0, NativeGraphicsApi.DirectX12, 40.0, 25.0, false, NativeFeatureFlags.ForceFlipModel);

        public NativeAttachResult AttachAndConfigure(string exeName, RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, string? expectedExePath = null, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
        {
            AttachCalls.Add((exeName, targetFps, pacingMode, flags));
            LastAttachSyncInterval = targetSyncInterval;
            LastAttachChordPreset = overlayChordPreset;
            if (FailAttachAttemptsRemaining > 0)
            {
                FailAttachAttemptsRemaining--;
                return new NativeAttachResult(false, 0, "Simulated transient attach failure");
            }
            return ShouldFailAttach
                ? new NativeAttachResult(false, 0, "Simulated attach failure")
                : new NativeAttachResult(true, 1234, "Attached");
        }

        public List<(StabilityVerdict Verdict, StabilityOptimizationFlags Flags, uint RecommendedFps, string? Culprit)> StabilityCalls { get; } = [];

        public bool UpdateActiveConfig(RationalFps targetFps, NativePacingMode pacingMode, NativeFeatureFlags flags, uint targetSyncInterval = 0, OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default, OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC)
        {
            UpdateCalls.Add((targetFps, pacingMode, flags));
            LastUpdateSyncInterval = targetSyncInterval;
            LastUpdateChordPreset = overlayChordPreset;
            return true;
        }

        public bool UpdateStabilityStatus(StabilityVerdict verdict, StabilityOptimizationFlags flags, uint recommendedFps, string? culpritProcessName)
        {
            StabilityCalls.Add((verdict, flags, recommendedFps, culpritProcessName));
            return true;
        }

        public void ClearActiveConfig() => ClearCalls++;
        public void Dispose() { }
    }

    private sealed class FakeProcessWatcher : IProcessWatcher
    {
        public event EventHandler<string>? ProfileProcessStarted;
        public event EventHandler<string>? ProfileProcessExited;
        public event EventHandler<string>? ProfileProcessInstanceChanged;
        public List<string> Watched { get; private set; } = [];

        public void UpdateWatchedExecutables(IEnumerable<string> exeNames) => Watched = exeNames.ToList();
        public void Start() { }
        public void Stop() { }
        public IReadOnlyList<RunningAppInfo> GetRunningWindowedApps() => [];
        public void TriggerStart(string exe) => ProfileProcessStarted?.Invoke(this, exe);
        public void TriggerExit(string exe) => ProfileProcessExited?.Invoke(this, exe);
        public void TriggerInstanceChanged(string exe) => ProfileProcessInstanceChanged?.Invoke(this, exe);
        public void Dispose() { }
    }

    private sealed class InMemoryConfigStore : IConfigStore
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

    [Fact]
    public void AutoApply_Balanced40_SwitchesTo120Hz_AttachesHook_AndRestoresOnExit()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        store.Config.Profiles.Add(new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        });

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        orchestrator.SyncWatchedProcesses();

        watcher.TriggerStart("game.exe");

        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
        Assert.Single(engine.AttachCalls);
        Assert.Equal(new RationalFps(40, 1), engine.AttachCalls[0].Fps);
        Assert.Equal([120], display.SetRefreshCalls);
        Assert.NotNull(store.Recovery);

        watcher.TriggerExit("game.exe");

        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(1, engine.ClearCalls);
        Assert.Equal([120, 144], display.SetRefreshCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void Balanced40_OnNtsc119_88Hz_AppliesExactRational3996Over100()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                Width = 3840,
                Height = 2160,
                CurrentRefreshRateHz = 119,
                ExactRefreshRateHz = 119.88,
                SupportedRefreshRatesHz = [59, 119],
                ExactRefreshRatesByNominalHz = new Dictionary<int, double> { [119] = 119.88 }
            }
        };
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        bool ok = orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "ntsc_game.exe",
            DisplayName = "NTSC Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        }, isManual: true);

        Assert.True(ok);
        Assert.Equal(new RationalFps(3996, 100), engine.AttachCalls[0].Fps);
    }

    [Fact]
    public void RecoverIfNeeded_ClearsNativeConfig_AndRestoresDisplayHz()
    {
        var display = new FakeDisplayService();
        display.SetRefreshRate(120);
        display.SetRefreshCalls.Clear();

        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "crashed.exe",
                RefreshRateWasChanged = true,
                NativeEngineWasActive = true
            }
        };

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        orchestrator.RecoverIfNeeded();

        Assert.Equal(1, engine.ClearCalls);
        Assert.Equal([144], display.SetRefreshCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void UpdateActiveProfileIfMatching_PushesLiveConfigWithoutRestart()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        var profile = new GameProfile
        {
            ExeName = "live_game.exe",
            DisplayName = "Live Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Single(engine.AttachCalls);

        profile.TargetFpsMode = TargetFpsMode.Custom;
        profile.CustomTargetFps = 48;
        profile.PacingMode = NativePacingMode.BusyWait;
        profile.ForceFlipModel = true;
        profile.AllowTearing = false;

        Assert.True(orchestrator.UpdateActiveProfileIfMatching(profile));
        Assert.Single(engine.AttachCalls); // No re-attach or restart
        Assert.Single(engine.UpdateCalls);
        Assert.Equal(new RationalFps(48, 1), engine.UpdateCalls[0].Fps);
        Assert.Equal(NativePacingMode.BusyWait, engine.UpdateCalls[0].Mode);
        Assert.Equal(
            NativeFeatureFlags.ForceFlipModel | NativeFeatureFlags.EnableOverlay,
            engine.UpdateCalls[0].Flags);
        Assert.Equal(SessionState.ActiveManual, orchestrator.State);
    }

    [Fact]
    public void EnableOverlay_AndSyncFromOverlayIfChanged_UpdatesActiveSession()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        var profile = new GameProfile
        {
            ExeName = "overlay_game.exe",
            DisplayName = "Overlay Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableOverlay = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.True(engine.AttachCalls[0].Flags.HasFlag(NativeFeatureFlags.EnableOverlay));

        var status = new NativeEngineStatus(
            true,
            "Cadence.Hook.x64.dll",
            true,
            1234,
            NativeGraphicsApi.DirectX12,
            60.0,
            16.67,
            true,
            NativeFeatureFlags.EnableOverlay,
            new OverlayOverrideSnapshot(
                CommandSequence: 1,
                TargetFps: new RationalFps(60, 1),
                PacingMode: NativePacingMode.BusyWait,
                HudMode: NativeOverlayHudMode.Graph,
                MenuVisible: true));

        Assert.True(orchestrator.SyncFromOverlayIfChanged(status));
        Assert.Equal(TargetFpsMode.Performance60, orchestrator.ActiveProfile!.TargetFpsMode);
        Assert.Equal(NativePacingMode.BusyWait, orchestrator.ActiveProfile.PacingMode);
        Assert.Contains("60 FPS", orchestrator.StatusMessage);

        // Same sequence number is idempotent
        Assert.False(orchestrator.SyncFromOverlayIfChanged(status));
    }

    private sealed class FakeVrrProvider : IVrrProvider
    {
        public GpuVrrVendor Vendor { get; set; } = GpuVrrVendor.Nvidia;
        public string ProviderSummary => Vendor == GpuVrrVendor.Amd ? "AMD FreeSync (ADLX)" : "NVIDIA G-Sync (NVAPI)";
        public bool IsSupported { get; set; } = true;
        public bool Enabled { get; set; }
        public List<bool> SetCalls { get; } = [];

        public bool IsVrrEnabled() => Enabled;

        public bool TrySetVrrEnabled(bool enabled)
        {
            if (!IsSupported) return false;
            SetCalls.Add(enabled);
            Enabled = enabled;
            return true;
        }

        public void Dispose() { }
    }

    [Fact]
    public void VrrStrategy_EnablesVrrWhenOff_SavesRecovery_AndRestoresOffOnExit()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { Enabled = false };
        var store = new InMemoryConfigStore();

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, vrr, store);
        bool ok = orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "vrr_game.exe",
            DisplayName = "VRR Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.Vrr
        }, isManual: true);

        Assert.True(ok);
        Assert.True(vrr.Enabled);
        Assert.Equal([true], vrr.SetCalls);
        Assert.NotNull(store.Recovery);
        Assert.True(store.Recovery!.VrrWasChanged);
        Assert.False(store.Recovery.OriginalVrrEnabled);

        orchestrator.Deactivate();

        Assert.False(vrr.Enabled);
        Assert.Equal([true, false], vrr.SetCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void FixedIntegerStrategy_DisablesVrrWhenOn_AndRestoresOnExit()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { Vendor = GpuVrrVendor.Amd, Enabled = true };
        var store = new InMemoryConfigStore();

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, vrr, store);
        bool ok = orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "fixed_game.exe",
            DisplayName = "Fixed Refresh Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        }, isManual: true);

        Assert.True(ok);
        Assert.False(vrr.Enabled);
        Assert.Equal([false], vrr.SetCalls);
        Assert.True(store.Recovery!.VrrWasChanged);
        Assert.True(store.Recovery.OriginalVrrEnabled);

        orchestrator.Deactivate();

        Assert.True(vrr.Enabled);
        Assert.Equal([false, true], vrr.SetCalls);
    }

    [Fact]
    public void RecoverIfNeeded_RestoresOriginalVrrStateAfterCrash()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { Enabled = false };
        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                ActiveExeName = "crashed_vrr.exe",
                NativeEngineWasActive = true,
                VrrWasChanged = true,
                OriginalVrrEnabled = true
            }
        };

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, vrr, store);
        orchestrator.RecoverIfNeeded();

        Assert.True(vrr.Enabled);
        Assert.Equal([true], vrr.SetCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void NativeVrrProvider_InitializesGracefullyWhenDriverDllMissing()
    {
        using var provider = new NativeVrrProvider(
            logger: null,
            driversDllPath: @"C:\Mock\Cadence.Drivers.x64.dll",
            fileExists: _ => false);
        Assert.Equal(GpuVrrVendor.None, provider.Vendor);
        Assert.False(provider.IsSupported);
        Assert.False(provider.IsVrrEnabled());
        Assert.False(string.IsNullOrWhiteSpace(provider.ProviderSummary));
    }

    [Fact]
    public void OverlayFlags_RespectGlobalMasterSwitch_StartingHudMode_AndLiveRefresh()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        store.Config.Global.EnableInGameOverlay = false;

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        var profile = new GameProfile
        {
            ExeName = "hud_test.exe",
            DisplayName = "HUD Test",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableOverlay = true,
            DefaultOverlayHudMode = NativeOverlayHudMode.Graph
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.False(engine.AttachCalls[0].Flags.HasFlag(NativeFeatureFlags.EnableOverlay));
        Assert.False(engine.AttachCalls[0].Flags.HasFlag(NativeFeatureFlags.OverlayGraphMode));
        Assert.False(engine.AttachCalls[0].Flags.HasFlag(NativeFeatureFlags.OverlayStartHidden));

        // Flip global switch on live while session is running
        store.Config.Global.EnableInGameOverlay = true;
        Assert.True(orchestrator.RefreshActiveGlobalSettings());
        Assert.Single(engine.UpdateCalls);
        Assert.True(engine.UpdateCalls[0].Flags.HasFlag(NativeFeatureFlags.EnableOverlay));
        Assert.True(engine.UpdateCalls[0].Flags.HasFlag(NativeFeatureFlags.OverlayGraphMode));
        Assert.False(engine.UpdateCalls[0].Flags.HasFlag(NativeFeatureFlags.OverlayStartHidden));

        // Switching profile default HUD bar to Hidden sets OverlayStartHidden
        profile.DefaultOverlayHudMode = NativeOverlayHudMode.Hidden;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(profile));
        Assert.Equal(2, engine.UpdateCalls.Count);
        Assert.True(engine.UpdateCalls[1].Flags.HasFlag(NativeFeatureFlags.EnableOverlay));
        Assert.True(engine.UpdateCalls[1].Flags.HasFlag(NativeFeatureFlags.OverlayStartHidden));
        Assert.False(engine.UpdateCalls[1].Flags.HasFlag(NativeFeatureFlags.OverlayGraphMode));
    }

    private sealed class ImmediateTestLauncher : IGameLauncher
    {
        public GameLaunchResult Launch(GameProfile profile) => new(true, 999, "Launched");
        public bool IsProcessRunning(string exeName) => true;
    }

    [Fact]
    public async Task LaunchAndActivate_WithAutoApply_AttachesImmediatelyInActiveAuto_AndRestoresOnExit()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        var profile = new GameProfile
        {
            ExeName = "steam_game.exe",
            DisplayName = "Steam Game",
            SteamAppId = "1245620",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        };
        store.Config.Profiles.Add(profile);

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, new NoOpVrrProvider(), store);
        bool ok = await orchestrator.LaunchAndActivateAsync(
            profile,
            new ImmediateTestLauncher(),
            TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(5));

        Assert.True(ok);
        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
        Assert.Single(engine.AttachCalls);
        Assert.Equal([120], display.SetRefreshCalls);

        watcher.TriggerExit("steam_game.exe");

        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(1, engine.ClearCalls);
        Assert.Equal([120, 144], display.SetRefreshCalls);
    }

    [Fact]
    public void ActivateProfile_WhenAttachFails_CallsClearActiveConfig_AndClearsRecoveryState()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine { ShouldFailAttach = true };
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        DateTime bootUtc = new(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            store,
            bootTimestampProvider: () => bootUtc);

        bool ok = orchestrator.ActivateProfile(new GameProfile
        {
            ExeName = "failing_game.exe",
            DisplayName = "Failing Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        }, isManual: true);

        Assert.False(ok);
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Single(engine.AttachCalls);
        Assert.Equal(1, engine.ClearCalls);
        Assert.Equal([120, 144], display.SetRefreshCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void RecoverIfNeeded_WhenBootTimestampDriftExceeds60Seconds_SkipsHardwareMutations_AndClearsRecovery()
    {
        var display = new FakeDisplayService();
        display.SetRefreshRate(120);
        display.SetRefreshCalls.Clear();

        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { Enabled = false };
        DateTime savedBootUtc = new(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);
        DateTime currentBootUtc = savedBootUtc.AddSeconds(120);

        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "previous_boot_game.exe",
                RefreshRateWasChanged = true,
                NativeEngineWasActive = true,
                VrrWasChanged = true,
                OriginalVrrEnabled = true,
                BootTimestampUtc = savedBootUtc,
                DisplayDeviceName = @"\\.\DISPLAY1"
            }
        };

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            vrr,
            store,
            bootTimestampProvider: () => currentBootUtc);

        orchestrator.RecoverIfNeeded();

        Assert.Equal(1, engine.ClearCalls);
        Assert.Empty(display.SetRefreshCalls);
        Assert.Equal([true], vrr.SetCalls);
        Assert.True(vrr.Enabled);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void RecoverIfNeeded_WhenPrimaryDisplayChanged_SkipsRefreshRateSwitch_AndClearsRecovery()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                DeviceName = @"\\.\DISPLAY2",
                Width = 2560,
                Height = 1440,
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120, 144]
            }
        };
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        DateTime bootUtc = new(2026, 12, 14, 1, 0, 0, DateTimeKind.Utc);

        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "changed_monitor_game.exe",
                RefreshRateWasChanged = true,
                NativeEngineWasActive = true,
                BootTimestampUtc = bootUtc,
                DisplayDeviceName = @"\\.\DISPLAY1"
            }
        };

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            store,
            bootTimestampProvider: () => bootUtc.AddSeconds(5));

        orchestrator.RecoverIfNeeded();

        Assert.Equal(1, engine.ClearCalls);
        Assert.Empty(display.SetRefreshCalls);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void RecoverIfNeeded_WithLegacyRecoveryNullBootAndDisplay_StillRestoresNormally()
    {
        var display = new FakeDisplayService();
        display.SetRefreshRate(120);
        display.SetRefreshCalls.Clear();

        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { Enabled = false };
        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                OriginalRefreshRateHz = 144,
                AppliedRefreshRateHz = 120,
                ActiveExeName = "legacy_game.exe",
                RefreshRateWasChanged = true,
                NativeEngineWasActive = true,
                VrrWasChanged = true,
                OriginalVrrEnabled = true,
                BootTimestampUtc = null,
                DisplayDeviceName = null
            }
        };

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            vrr,
            store,
            bootTimestampProvider: () => new DateTime(2026, 12, 14, 6, 0, 0, DateTimeKind.Utc));

        orchestrator.RecoverIfNeeded();

        Assert.Equal(1, engine.ClearCalls);
        Assert.Equal([144], display.SetRefreshCalls);
        Assert.Equal([true], vrr.SetCalls);
        Assert.True(vrr.Enabled);
        Assert.Null(store.Recovery);
    }

    private sealed class FakeProcessOptimizer : IProcessOptimizer
    {
        public List<(uint Pid, string Exe)> ApplyCalls { get; } = [];
        public List<uint> RestoreCalls { get; } = [];
        public StabilityOptimizationFlags ActiveFlags { get; private set; } = StabilityOptimizationFlags.None;

        public ProcessOptimizationResult Apply(uint pid, string exeName)
        {
            ApplyCalls.Add((pid, exeName));
            ActiveFlags = StabilityOptimizationFlags.CpuAffinityOptimized |
                          StabilityOptimizationFlags.ProcessPriorityBoosted |
                          StabilityOptimizationFlags.EcoQosDisabled;
            return new ProcessOptimizationResult(true, ActiveFlags, "P-Core Affinity + AboveNormal Priority + EcoQoS Off");
        }

        public bool Restore(uint pid)
        {
            RestoreCalls.Add(pid);
            ActiveFlags = StabilityOptimizationFlags.None;
            return true;
        }

        public StabilityOptimizationFlags GetAppliedFlags(uint pid) => ActiveFlags;
    }

    [Fact]
    public void OptimizeCpuScheduling_AppliesOnActivate_TogglesMidSessionWithoutClobberingAutoTier_AndRestoresOnDeactivate()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        var optimizer = new FakeProcessOptimizer();

        using var orchestrator = new SessionOrchestrator(
            display, engine, watcher, new NoOpVrrProvider(), store, processOptimizer: optimizer);

        var profile = new GameProfile
        {
            ExeName = "RDR2.exe",
            DisplayName = "Red Dead Redemption 2",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            OptimizeCpuScheduling = true,
            EnableSmartAutoTier = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Single(optimizer.ApplyCalls);
        Assert.Equal((1234u, "RDR2.exe"), optimizer.ApplyCalls[0]);
        Assert.True(orchestrator.ActiveOptimizationFlags.HasFlag(StabilityOptimizationFlags.CpuAffinityOptimized));

        // Step down via Smart Auto-Tier (120Hz allows 60 -> 40 without SetRefreshRate)
        display.SetRefreshCalls.Clear();
        Assert.True(orchestrator.ApplyRuntimeAutoTier(TargetFpsMode.Balanced40, out string tierLabel));
        Assert.Contains("40 FPS", tierLabel);
        Assert.Empty(display.SetRefreshCalls);
        Assert.Equal(TargetFpsMode.Balanced40, orchestrator.EffectiveRuntimeFpsMode);

        // Disabling CPU optimization mid-session restores optimizer WITHOUT clobbering active 40 FPS auto-tier
        GameProfile toggledCpuOff = profile.Clone();
        toggledCpuOff.OptimizeCpuScheduling = false;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(toggledCpuOff));
        Assert.Single(optimizer.RestoreCalls);
        Assert.Equal(StabilityOptimizationFlags.None, orchestrator.ActiveOptimizationFlags);
        Assert.Equal(TargetFpsMode.Balanced40, orchestrator.EffectiveRuntimeFpsMode);
        Assert.Equal(new RationalFps(40, 1), engine.UpdateCalls[^1].Fps);

        // Re-enabling CPU optimization re-applies cleanly
        GameProfile toggledCpuOn = toggledCpuOff.Clone();
        toggledCpuOn.OptimizeCpuScheduling = true;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(toggledCpuOn));
        Assert.Equal(2, optimizer.ApplyCalls.Count);

        // Disabling Smart Auto-Tier while stepped down restores original 60 FPS target
        GameProfile autoTierOff = toggledCpuOn.Clone();
        autoTierOff.EnableSmartAutoTier = false;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(autoTierOff));
        Assert.Equal(TargetFpsMode.Performance60, orchestrator.EffectiveRuntimeFpsMode);
        Assert.Equal(new RationalFps(60, 1), engine.UpdateCalls[^1].Fps);

        orchestrator.Deactivate();
        Assert.Equal(2, optimizer.RestoreCalls.Count);
        Assert.Equal(0u, orchestrator.ActiveTargetPid);
        Assert.Null(orchestrator.EffectiveRuntimeFpsMode);
    }

    [Fact]
    public void ActiveManual_WhenGameExits_AutoRestoresDesktopRefreshRateAndVrr()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var vrr = new FakeVrrProvider { IsSupported = true, Enabled = true };
        var store = new InMemoryConfigStore();

        var profile = new GameProfile
        {
            ExeName = "manual_game.exe",
            DisplayName = "Manual Game",
            AutoApply = false,
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };
        store.Config.Profiles.Add(profile);

        using var orchestrator = new SessionOrchestrator(display, engine, watcher, vrr, store);
        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(SessionState.ActiveManual, orchestrator.State);
        Assert.Contains("manual_game.exe", watcher.Watched, StringComparer.OrdinalIgnoreCase);
        Assert.Equal(120, display.Caps.CurrentRefreshRateHz);
        Assert.False(vrr.Enabled);

        watcher.TriggerExit("manual_game.exe");

        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Equal(144, display.Caps.CurrentRefreshRateHz);
        Assert.True(vrr.Enabled);
        Assert.Null(store.Recovery);
        Assert.DoesNotContain("manual_game.exe", watcher.Watched, StringComparer.OrdinalIgnoreCase);
    }

    [Fact]
    public void ProcessInstanceChanged_ReattachesNativeHookAndCpuOptimizerWithoutResettingRecovery()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        var optimizer = new FakeProcessOptimizer();

        var profile = new GameProfile
        {
            ExeName = "handoff_game.exe",
            DisplayName = "Handoff Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            OptimizeCpuScheduling = true
        };

        using var orchestrator = new SessionOrchestrator(
            display, engine, watcher, new NoOpVrrProvider(), store, processOptimizer: optimizer);
        Assert.True(orchestrator.ActivateProfile(profile, isManual: false));
        Assert.Single(engine.AttachCalls);
        Assert.NotNull(store.Recovery);
        int originalRecoveryHz = store.Recovery!.OriginalRefreshRateHz;

        // Simulate launcher -> shipping PID handoff.
        watcher.TriggerInstanceChanged("handoff_game.exe");

        Assert.Equal(2, engine.AttachCalls.Count);
        Assert.Equal(2, optimizer.ApplyCalls.Count);
        Assert.Equal(originalRecoveryHz, store.Recovery!.OriginalRefreshRateHz);
        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
    }

    [Fact]
    public void UpdateActiveProfile_AfterOverlayOverride_PreservesOverlayFpsOnUnrelatedToggle()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        var optimizer = new FakeProcessOptimizer();

        var profile = new GameProfile
        {
            ExeName = "overlay_keep.exe",
            DisplayName = "Overlay Keep",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.Vrr,
            PacingMode = NativePacingMode.HybridWait,
            EnableOverlay = true,
            OptimizeCpuScheduling = false
        };

        using var orchestrator = new SessionOrchestrator(
            display, engine, watcher, new NoOpVrrProvider(), store, processOptimizer: optimizer);
        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));

        // User switches to 30 FPS / BusyWait from the in-game Quick Access overlay (session-only).
        var status = new NativeEngineStatus(
            HookDllPresent: true,
            HookDllPath: "hook.dll",
            IpcInitialized: true,
            HookedPid: 1234,
            DetectedApi: NativeGraphicsApi.DirectX12,
            LiveFps: 30,
            LastFrameTimeMs: 33.3,
            IsReceivingTelemetry: true,
            ActiveFlags: NativeFeatureFlags.EnableOverlay,
            LatestOverlayOverride: new OverlayOverrideSnapshot(
                1,
                new RationalFps(30, 1),
                NativePacingMode.BusyWait,
                NativeOverlayHudMode.Mini,
                true));
        Assert.True(orchestrator.SyncFromOverlayIfChanged(status));

        // User toggles an unrelated checkbox (OptimizeCpuScheduling) in MainWindow, which still has 60 FPS saved.
        GameProfile unrelatedEdit = profile.Clone();
        unrelatedEdit.OptimizeCpuScheduling = true;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(unrelatedEdit));

        Assert.Equal(TargetFpsMode.Cinematic30, orchestrator.EffectiveRuntimeFpsMode);
        Assert.Equal(new RationalFps(30, 1), engine.UpdateCalls[^1].Fps);
        Assert.Equal(NativePacingMode.BusyWait, engine.UpdateCalls[^1].Mode);
        Assert.Single(optimizer.ApplyCalls);
    }

    [Theory]
    [InlineData(60, 60, true)]
    [InlineData(60, 59, true)]
    [InlineData(120, 119, true)]
    [InlineData(240, 239, true)]
    [InlineData(144, 60, false)]
    [InlineData(120, 60, false)]
    public void DisplayService_IsMatchingOrNtscAliasHz_HandlesNtscPairs(int requestedHz, int verifiedHz, bool expected)
    {
        Assert.Equal(expected, DisplayService.IsMatchingOrNtscAliasHz(requestedHz, verifiedHz));
    }

    [Theory]
    [InlineData(60, 59)]
    [InlineData(120, 116)]
    [InlineData(144, 138)]
    [InlineData(165, 158)]
    [InlineData(240, 225)]
    public void DisplayCapabilities_ComputeVrrSafeCapFps_MatchesFormula(int activeHz, int expectedCap)
    {
        Assert.Equal(expectedCap, DisplayCapabilities.ComputeVrrSafeCapFps(activeHz));
    }

    [Theory]
    [InlineData(TargetFpsMode.Cinematic30, 60, 2u)]
    [InlineData(TargetFpsMode.Cinematic30, 120, 4u)]
    [InlineData(TargetFpsMode.Balanced40, 120, 3u)]
    [InlineData(TargetFpsMode.Performance60, 60, 1u)]
    [InlineData(TargetFpsMode.Performance60, 120, 2u)]
    [InlineData(TargetFpsMode.Performance60, 240, 4u)]
    [InlineData(TargetFpsMode.Balanced40, 144, 0u)]
    public void DisplayCapabilities_ComputeFixedSyncInterval_ReturnsExactDivisor(
        TargetFpsMode mode,
        int activeHz,
        uint expected)
    {
        Assert.Equal(expected, DisplayCapabilities.ComputeFixedSyncInterval(mode, activeHz));
    }

    [Fact]
    public void DisplayCapabilities_GetBestVrrCeilingHz_PrefersCleanMultipleForSub48Fps()
    {
        var caps144With120 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        Assert.Equal(120, caps144With120.GetBestVrrCeilingHz(TargetFpsMode.Cinematic30));
        Assert.Equal(120, caps144With120.GetBestVrrCeilingHz(TargetFpsMode.Balanced40));
        Assert.Null(caps144With120.GetBestVrrCeilingHz(TargetFpsMode.Performance60));

        var capsWith240 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144, 240]
        };
        Assert.Equal(240, capsWith240.GetBestVrrCeilingHz(TargetFpsMode.Cinematic30));

        var alreadyClean = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        Assert.Null(alreadyClean.GetBestVrrCeilingHz(TargetFpsMode.Cinematic30));
        Assert.Null(alreadyClean.GetBestVrrCeilingHz(TargetFpsMode.Balanced40));
    }

    [Theory]
    [InlineData(45, 90, 2u)]
    [InlineData(45, 180, 4u)]
    [InlineData(48, 144, 3u)]
    [InlineData(36, 144, 4u)]
    [InlineData(45, 144, 0u)]
    public void DisplayCapabilities_ComputeFixedSyncInterval_SupportsCustomFps(
        int customFps,
        int activeHz,
        uint expected)
    {
        Assert.Equal(expected, DisplayCapabilities.ComputeFixedSyncInterval(TargetFpsMode.Custom, activeHz, customFps));
    }

    [Fact]
    public void DisplayCapabilities_GetBestVrrCeilingHz_SupportsCustomSub48Fps()
    {
        var capsWith180 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144, 179, 180]
        };
        Assert.Equal(180, capsWith180.GetBestVrrCeilingHz(TargetFpsMode.Custom, 45));

        var capsWithout180 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        Assert.Null(capsWithout180.GetBestVrrCeilingHz(TargetFpsMode.Custom, 45));
        Assert.Equal(120, capsWithout180.GetBestVrrCeilingHz(TargetFpsMode.Custom, 40));
        Assert.Null(capsWithout180.GetBestVrrCeilingHz(TargetFpsMode.Custom, 60));

        var caps120With144 = new DisplayCapabilities
        {
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        Assert.Equal(144, caps120With144.GetBestVrrCeilingHz(TargetFpsMode.Custom, 36));
    }

    [Fact]
    public void ActivateProfile_Custom45VrrAndFixed_UsesCleanCeilingAndSyncInterval()
    {
        // VRR Custom 45 on [60, 120, 144, 180] at 144 Hz switches to 180 Hz and restores 144 Hz on exit
        var vrrDisplay = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 144,
                SupportedRefreshRatesHz = [60, 120, 144, 180]
            }
        };
        var vrrEngine = new FakeNativeEngine();
        using var vrrOrchestrator = new SessionOrchestrator(
            vrrDisplay,
            vrrEngine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var vrrProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Custom 45 VRR",
            TargetFpsMode = TargetFpsMode.Custom,
            CustomTargetFps = 45,
            SyncStrategy = SyncStrategy.Vrr
        };

        Assert.True(vrrOrchestrator.ActivateProfile(vrrProfile, isManual: true));
        Assert.Contains(180, vrrDisplay.SetRefreshCalls);
        Assert.Equal(0u, vrrEngine.LastAttachSyncInterval);
        vrrOrchestrator.Deactivate();
        Assert.Equal(144, vrrDisplay.SetRefreshCalls[^1]);

        // Fixed-Hz Custom 45 at 180 Hz sends targetSyncInterval = 4
        var fixedDisplay = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 180,
                SupportedRefreshRatesHz = [60, 120, 180]
            }
        };
        var fixedEngine = new FakeNativeEngine();
        using var fixedOrchestrator = new SessionOrchestrator(
            fixedDisplay,
            fixedEngine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var fixedProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Custom 45 Fixed",
            TargetFpsMode = TargetFpsMode.Custom,
            CustomTargetFps = 45,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(fixedOrchestrator.ActivateProfile(fixedProfile, isManual: true));
        Assert.Equal(4u, fixedEngine.LastAttachSyncInterval);
    }

    [Fact]
    public void ActivateProfile_Vrr30On144Hz_SwitchesTo120HzAndRestoresOnDeactivate()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 144,
                SupportedRefreshRatesHz = [60, 120, 144]
            }
        };
        var engine = new FakeNativeEngine();
        var config = new InMemoryConfigStore();
        using var orchestrator = new SessionOrchestrator(display, engine, new FakeProcessWatcher(), new NoOpVrrProvider(), config);

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Cinematic30,
            SyncStrategy = SyncStrategy.Vrr
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Contains(120, display.SetRefreshCalls);
        Assert.Equal(0u, engine.LastAttachSyncInterval);
        Assert.True(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagVrrMode));
        Assert.False(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagGpuFencePacing));
        Assert.Equal(144, config.Recovery?.OriginalRefreshRateHz);
        Assert.Equal(120, config.Recovery?.AppliedRefreshRateHz);

        profile.EnableGpuFencePacing = true;
        Assert.True(orchestrator.UpdateActiveProfileIfMatching(profile));
        Assert.True(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagGpuFencePacing));

        orchestrator.Deactivate();
        Assert.Equal(144, display.SetRefreshCalls[^1]);
    }

    [Fact]
    public void ActivateProfile_VrrSafeCap_UsesActive120HzInsteadOfMax240Hz()
    {
        // Review Focus #4: 240 Hz panel currently at 120 Hz desktop mode with Custom 120 -> clamp to 116 FPS
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120, 240]
            }
        };
        var engine = new FakeNativeEngine();
        using var orchestrator = new SessionOrchestrator(display, engine, new FakeProcessWatcher(), new NoOpVrrProvider(), new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "VRR Cap Game",
            TargetFpsMode = TargetFpsMode.Custom,
            CustomTargetFps = 120,
            SyncStrategy = SyncStrategy.Vrr,
            EnableVrrSafeCap = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(new RationalFps(116, 1), engine.AttachCalls[^1].Fps);
    }

    [Fact]
    public void ActivateProfile_Fixed40At120Hz_PassesSyncInterval3AndClearsVrrFlag()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            }
        };
        var engine = new FakeNativeEngine();
        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Fixed 40 Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableFrameGenCoordination = true
        };

        Assert.True(orchestrator.ActivateProfile(profile, isManual: true));
        Assert.Equal(3u, engine.LastAttachSyncInterval);
        Assert.False(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagVrrMode));
        Assert.True(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));
    }

    [Fact]
    public void InstanceChanged_PreservesSyncIntervalManualFgAndVrrSafeCap()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            }
        };
        var engine = new FakeNativeEngine();
        var watcher = new FakeProcessWatcher();
        using var fixedOrch = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var fixedProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Fixed 40 Handoff",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableFrameGenCoordination = true
        };

        Assert.True(fixedOrch.ActivateProfile(fixedProfile, isManual: true));
        watcher.TriggerInstanceChanged("game.exe");
        Assert.Equal(2, engine.AttachCalls.Count);
        Assert.Equal(3u, engine.LastAttachSyncInterval);
        Assert.True(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));

        // VRR-Safe Cap case
        var vrrDisplay = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120, 240]
            }
        };
        var vrrEngine = new FakeNativeEngine();
        var vrrWatcher = new FakeProcessWatcher();
        using var vrrOrch = new SessionOrchestrator(
            vrrDisplay,
            vrrEngine,
            vrrWatcher,
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var vrrProfile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "VRR Cap Handoff",
            TargetFpsMode = TargetFpsMode.Custom,
            CustomTargetFps = 120,
            SyncStrategy = SyncStrategy.Vrr,
            EnableVrrSafeCap = true
        };

        Assert.True(vrrOrch.ActivateProfile(vrrProfile, isManual: true));
        vrrWatcher.TriggerInstanceChanged("game.exe");
        Assert.Equal(2, vrrEngine.AttachCalls.Count);
        Assert.Equal(new RationalFps(116, 1), vrrEngine.AttachCalls[^1].Fps);
        Assert.Equal(0u, vrrEngine.LastAttachSyncInterval);
    }

    private sealed class CouchDisplayService : IDisplayService
    {
        public List<string> Events { get; } = [];
        public List<DisplayInfo> Displays { get; set; } = [];
        public Dictionary<string, DisplayCapabilities> CapsByDevice { get; } = new(StringComparer.OrdinalIgnoreCase);
        public Dictionary<string, bool?> HdrByDevice { get; } = new(StringComparer.OrdinalIgnoreCase);
        public string PrimaryDevice { get; set; } = @"\\.\DISPLAY1";

        public DisplayCapabilities GetPrimaryDisplayCapabilities() =>
            CapsByDevice.TryGetValue(PrimaryDevice, out DisplayCapabilities? caps)
                ? caps
                : new DisplayCapabilities { DeviceName = PrimaryDevice, CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };

        public IReadOnlyList<DisplayInfo> GetAvailableDisplays() => Displays;

        public DisplayCapabilities GetDisplayCapabilities(string? deviceName)
        {
            string key = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice : deviceName;
            return CapsByDevice.TryGetValue(key, out DisplayCapabilities? caps) ? caps : GetPrimaryDisplayCapabilities();
        }

        public bool SetRefreshRate(int refreshRateHz) => SetRefreshRate(PrimaryDevice, refreshRateHz);

        public bool FailSetRefreshRate { get; set; }

        public bool SetRefreshRate(string? deviceName, int refreshRateHz)
        {
            string key = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice : deviceName;
            Events.Add($"Hz:{key}:{refreshRateHz}");
            return !FailSetRefreshRate;
        }

        public bool SetPrimaryDisplay(string deviceName)
        {
            Events.Add($"Primary:{deviceName}");
            PrimaryDevice = deviceName;
            return true;
        }

        public bool? GetHdrEnabled(string? deviceName)
        {
            string key = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice : deviceName;
            return HdrByDevice.TryGetValue(key, out bool? val) ? val : null;
        }

        public bool SetHdrEnabled(string? deviceName, bool enabled)
        {
            string key = string.IsNullOrWhiteSpace(deviceName) ? PrimaryDevice : deviceName;
            Events.Add($"Hdr:{key}:{enabled}");
            HdrByDevice[key] = enabled;
            return true;
        }
    }

    private sealed class FakeAudioService(List<string> events) : IAudioEndpointService
    {
        public List<AudioEndpointInfo> Devices { get; set; } =
        [
            new("audio-desk", "Desk Speakers", true),
            new("audio-tv", "Living Room TV", false)
        ];
        public string DefaultId { get; set; } = "audio-desk";

        public IReadOnlyList<AudioEndpointInfo> GetOutputDevices() => Devices;
        public string? GetDefaultOutputDeviceId() => DefaultId;

        public bool SetDefaultOutputDevice(string deviceId)
        {
            events.Add($"Audio:{deviceId}");
            DefaultId = deviceId;
            return true;
        }
    }

    private sealed class FailingLauncher : IGameLauncher
    {
        public GameLaunchResult Launch(GameProfile profile) => new(false, 0, "Simulated launch failure");
        public bool IsProcessRunning(string exeName) => false;
    }

    [Fact]
    public void ActivateProfile_DisconnectedTargetDisplay_FallsBackToPrimaryWithoutPrimarySwitch()
    {
        // Review Focus #1
        var display = new CouchDisplayService
        {
            Displays = [new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false)]
        };
        var engine = new FakeNativeEngine();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Missing TV Test",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.DoesNotContain(display.Events, e => e.StartsWith("Primary:", StringComparison.Ordinal));
    }

    [Fact]
    public async Task LaunchAndActivate_WhenLaunchFails_StagesBeforeLaunchAndRollsBackInReverseOrder()
    {
        // Review Focus #2
        var display = new CouchDisplayService
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 144, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY1"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY1", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY2", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.HdrByDevice[@"\\.\DISPLAY2"] = false;

        var audio = new FakeAudioService(display.Events);
        var store = new InMemoryConfigStore();
        var engine = new FakeNativeEngine();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            audioService: audio);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "audio-tv"
        };

        bool ok = await orch.LaunchAndActivateAsync(profile, new FailingLauncher(), TimeSpan.FromSeconds(1));
        Assert.False(ok);
        Assert.Null(store.Recovery);
        Assert.Equal(
            [
                @"Primary:\\.\DISPLAY2",
                @"Hz:\\.\DISPLAY2:120",
                @"Hdr:\\.\DISPLAY2:True",
                "Audio:audio-tv",
                "Audio:audio-desk",
                @"Hdr:\\.\DISPLAY2:False",
                @"Hz:\\.\DISPLAY2:144",
                @"Primary:\\.\DISPLAY1"
            ],
            display.Events);
    }

    [Fact]
    public void ActivateProfile_WhenAttachFails_RollsBackAllStagedEnvironmentChanges()
    {
        // Review Focus #3
        var display = new CouchDisplayService
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 144, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY2", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.HdrByDevice[@"\\.\DISPLAY2"] = false;
        var audio = new FakeAudioService(display.Events);
        var store = new InMemoryConfigStore();
        var engine = new FakeNativeEngine { ShouldFailAttach = true };
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            audioService: audio);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "audio-tv"
        };

        Assert.False(orch.ActivateProfile(profile, isManual: true));
        Assert.Equal(SessionState.Idle, orch.State);
        Assert.Null(store.Recovery);
        Assert.Equal(@"\\.\DISPLAY1", display.PrimaryDevice);
        Assert.False(display.HdrByDevice[@"\\.\DISPLAY2"]);
        Assert.Equal("audio-desk", audio.DefaultId);
    }

    [Fact]
    public void ActivateProfile_HdrForceOnOnSdrDisplay_SkipsHdrToggleCleanly()
    {
        // Review Focus #4
        var display = new CouchDisplayService
        {
            Displays = [new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p SDR", true, 1920, 1080, 144, false, false)]
        };
        display.HdrByDevice[@"\\.\DISPLAY1"] = null;
        var store = new InMemoryConfigStore();
        using var orch = new SessionOrchestrator(
            display,
            new FakeNativeEngine(),
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store);

        var profile = new GameProfile
        {
            ExeName = "sdrgame.exe",
            DisplayName = "SDR Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            HdrMode = ProfileHdrMode.ForceOn
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.DoesNotContain(display.Events, e => e.StartsWith("Hdr:", StringComparison.Ordinal));
        Assert.False(store.Recovery?.HdrWasChanged);
    }

    [Fact]
    public void RecoverIfNeeded_PreviousBoot_RestoresPersistentAudioHdrAndPrimary_ButSkipsTransientHz()
    {
        var display = new CouchDisplayService();
        var audio = new FakeAudioService(display.Events) { DefaultId = "audio-tv" };
        var savedBoot = new DateTime(2026, 12, 20, 1, 0, 0, DateTimeKind.Utc);
        var currentBoot = savedBoot.AddHours(2);
        var store = new InMemoryConfigStore
        {
            Recovery = new RecoveryState
            {
                ActiveExeName = "tvgame.exe",
                BootTimestampUtc = savedBoot,
                DisplayDeviceName = @"\\.\DISPLAY2",
                RefreshRateWasChanged = true,
                OriginalRefreshRateHz = 144,
                PrimaryDisplayWasChanged = true,
                OriginalPrimaryDisplayDeviceName = @"\\.\DISPLAY1",
                HdrWasChanged = true,
                HdrDisplayDeviceName = @"\\.\DISPLAY2",
                OriginalHdrEnabled = false,
                AudioDeviceWasChanged = true,
                OriginalAudioDeviceId = "audio-desk"
            }
        };

        using var orch = new SessionOrchestrator(
            display,
            new FakeNativeEngine(),
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            bootTimestampProvider: () => currentBoot,
            audioService: audio);

        orch.RecoverIfNeeded();
        Assert.Equal(["Audio:audio-desk", @"Hdr:\\.\DISPLAY2:False", @"Primary:\\.\DISPLAY1"], display.Events);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public void Deactivate_WhenDisplayRestoreFails_PreservesFailedStepInRecoveryState()
    {
        var display = new CouchDisplayService
        {
            PrimaryDevice = @"\\.\DISPLAY1",
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 120, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY1"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY1",
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY2",
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60, 120]
        };
        display.HdrByDevice[@"\\.\DISPLAY2"] = false;
        var audio = new FakeAudioService(display.Events) { DefaultId = "audio-desk" };
        var store = new InMemoryConfigStore();

        using var orch = new SessionOrchestrator(
            display,
            new FakeNativeEngine(),
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            audioService: audio);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "audio-tv"
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.NotNull(store.Recovery);
        Assert.True(store.Recovery.AudioDeviceWasChanged);
        Assert.True(store.Recovery.HdrWasChanged);
        Assert.True(store.Recovery.PrimaryDisplayWasChanged);
        Assert.True(store.Recovery.RefreshRateWasChanged);

        display.FailSetRefreshRate = true;
        orch.Deactivate();

        Assert.NotNull(store.Recovery);
        Assert.False(store.Recovery.AudioDeviceWasChanged);
        Assert.False(store.Recovery.HdrWasChanged);
        Assert.False(store.Recovery.PrimaryDisplayWasChanged);
        Assert.True(store.Recovery.RefreshRateWasChanged);
        Assert.Equal(60, store.Recovery.OriginalRefreshRateHz);
    }

    [Fact]
    public void StateChanged_CallbackCanReenterOrchestratorWithoutDeadlock()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var store = new InMemoryConfigStore();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store);

        bool callbackRan = false;
        bool crossThreadReadOk = false;
        SessionState? seenState = null;

        orch.StateChanged += (state, message) =>
        {
            if (state == SessionState.ActiveManual && !callbackRan)
            {
                callbackRan = true;
                // Access orchestrator properties from another thread while inside StateChanged.
                // If StateChanged were invoked under lock (_sync), this Wait() would deadlock.
                Task readTask = Task.Run(() =>
                {
                    seenState = orch.State;
                    _ = orch.ActiveProfile;
                });
                crossThreadReadOk = readTask.Wait(TimeSpan.FromSeconds(2));
            }
        };

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.True(callbackRan);
        Assert.True(crossThreadReadOk);
        Assert.Equal(SessionState.ActiveManual, seenState);
    }

    [Fact]
    public void RefreshActiveGlobalSettings_PushesPlayStationGlyphsAndOverlayChordLive()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine();
        var store = new InMemoryConfigStore();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store);

        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Live Glyphs",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.False(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagPlayStationGlyphs));
        Assert.Equal(OverlayChordPreset.Default, engine.LastAttachChordPreset);

        store.Config.Global.ControllerGlyphs = ControllerGlyphStyle.PlayStation;
        store.Config.Global.OverlayChordPreset = OverlayChordPreset.TriggerBack;
        Assert.True(orch.RefreshActiveGlobalSettings());
        Assert.True(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagPlayStationGlyphs));
        Assert.Equal(OverlayChordPreset.TriggerBack, engine.LastUpdateChordPreset);
    }

    private sealed class NeverRunningLauncher : IGameLauncher
    {
        public GameLaunchResult Launch(GameProfile profile) => new(true, 0, "Launched");
        public bool IsProcessRunning(string exeName) => false;
    }

    [Fact]
    public void RefreshActiveGlobalSettings_AndUpdateProfile_QueryNonPrimaryTargetDisplay()
    {
        var display = new CouchDisplayService
        {
            PrimaryDevice = @"\\.\DISPLAY1",
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 60Hz", true, 1920, 1080, 60, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "TV 120Hz", false, 3840, 2160, 120, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY1"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY1",
            CurrentRefreshRateHz = 60,
            SupportedRefreshRatesHz = [60]
        };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY2",
            CurrentRefreshRateHz = 120,
            SupportedRefreshRatesHz = [60, 120]
        };

        var engine = new FakeNativeEngine();
        var store = new InMemoryConfigStore();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV 40 FPS",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = false
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.Equal(3u, engine.LastAttachSyncInterval);
        Assert.Equal(new RationalFps(40, 1), engine.AttachCalls[^1].Fps);

        // Live global update must still query the 120Hz target TV, not the 60Hz primary monitor.
        store.Config.Global.ControllerGlyphs = ControllerGlyphStyle.PlayStation;
        Assert.True(orch.RefreshActiveGlobalSettings());
        Assert.Equal(3u, engine.LastUpdateSyncInterval);
        Assert.Equal(new RationalFps(40, 1), engine.UpdateCalls[^1].Fps);

        // Live profile update must also succeed against the 120Hz target TV (40 FPS is unsupported on 60Hz primary).
        GameProfile edited = profile.Clone();
        edited.PacingMode = NativePacingMode.BusyWait;
        Assert.True(orch.UpdateActiveProfileIfMatching(edited));
        Assert.Equal(3u, engine.LastUpdateSyncInterval);
        Assert.Equal(NativePacingMode.BusyWait, engine.UpdateCalls[^1].Mode);
    }

    [Fact]
    public void ActivateProfile_WhenAttachFails_RestoresHzEvenIfRestoreRefreshRateOnExitIsFalse()
    {
        var display = new CouchDisplayService
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 144, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities
        {
            DeviceName = @"\\.\DISPLAY2",
            CurrentRefreshRateHz = 144,
            SupportedRefreshRatesHz = [60, 120, 144]
        };
        var store = new InMemoryConfigStore();
        store.Config.Global.RestoreRefreshRateOnExit = false;
        var engine = new FakeNativeEngine { ShouldFailAttach = true };
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2"
        };

        Assert.False(orch.ActivateProfile(profile, isManual: true));
        Assert.Equal([@"Hz:\\.\DISPLAY2:120", @"Hz:\\.\DISPLAY2:144"], display.Events);
        Assert.Null(store.Recovery);
    }

    [Fact]
    public async Task LaunchAndActivate_WhenCancelled_RollsBackHzHdrAudioAndPrimaryEvenIfRestoreOnExitIsFalse()
    {
        var display = new CouchDisplayService
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 144, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY1"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY1", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY2", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.HdrByDevice[@"\\.\DISPLAY2"] = false;

        var audio = new FakeAudioService(display.Events);
        var store = new InMemoryConfigStore();
        store.Config.Global.RestoreRefreshRateOnExit = false;
        using var orch = new SessionOrchestrator(
            display,
            new FakeNativeEngine(),
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            audioService: audio);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "audio-tv"
        };

        using var cts = new CancellationTokenSource();
        cts.CancelAfter(TimeSpan.FromMilliseconds(40));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            orch.LaunchAndActivateAsync(profile, new NeverRunningLauncher(), TimeSpan.FromSeconds(2), cts.Token, TimeSpan.FromMilliseconds(15)));

        Assert.Null(store.Recovery);
        Assert.Equal(
            [
                @"Primary:\\.\DISPLAY2",
                @"Hz:\\.\DISPLAY2:120",
                @"Hdr:\\.\DISPLAY2:True",
                "Audio:audio-tv",
                "Audio:audio-desk",
                @"Hdr:\\.\DISPLAY2:False",
                @"Hz:\\.\DISPLAY2:144",
                @"Primary:\\.\DISPLAY1"
            ],
            display.Events);
    }

    [Fact]
    public async Task AutoApply_WhenFirstAttachFails_RetriesAndActivatesOnSubsequentAttempt()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine { FailAttachAttemptsRemaining = 2 };
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        store.Config.Profiles.Add(new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        });

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            store,
            autoApplyRetryCount: 4,
            autoApplyRetryDelay: TimeSpan.FromMilliseconds(15));

        watcher.TriggerStart("game.exe");

        DateTime deadline = DateTime.UtcNow.AddSeconds(1);
        while (orchestrator.State != SessionState.ActiveAuto && DateTime.UtcNow < deadline)
        {
            await Task.Delay(10);
        }

        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
        Assert.Equal(3, engine.AttachCalls.Count);
    }

    [Fact]
    public async Task AutoApply_WhenProcessExitsDuringRetry_CancelsRetryLoop()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine { ShouldFailAttach = true };
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        store.Config.Profiles.Add(new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        });

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            store,
            autoApplyRetryCount: 5,
            autoApplyRetryDelay: TimeSpan.FromMilliseconds(40));

        watcher.TriggerStart("game.exe");
        watcher.TriggerExit("game.exe");

        await Task.Delay(150);

        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Single(engine.AttachCalls);
    }

    [Fact]
    public void InstanceChanged_WhenIdle_TriggersAutoApplyForNewPid()
    {
        var display = new FakeDisplayService();
        var engine = new FakeNativeEngine { FailAttachAttemptsRemaining = 1 };
        var watcher = new FakeProcessWatcher();
        var store = new InMemoryConfigStore();
        store.Config.Profiles.Add(new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "Test Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            AutoApply = true
        });

        using var orchestrator = new SessionOrchestrator(
            display,
            engine,
            watcher,
            new NoOpVrrProvider(),
            store,
            autoApplyRetryCount: 0);

        watcher.TriggerStart("game.exe");
        Assert.Equal(SessionState.Idle, orchestrator.State);
        Assert.Single(engine.AttachCalls);

        watcher.TriggerInstanceChanged("game.exe");
        Assert.Equal(SessionState.ActiveAuto, orchestrator.State);
        Assert.Equal(2, engine.AttachCalls.Count);
    }

    [Fact]
    public async Task LaunchAndActivateAsync_WhenFirstAttachFails_RetriesWithoutFlappingEnvironment()
    {
        var display = new CouchDisplayService
        {
            Displays =
            [
                new DisplayInfo(@"\\.\DISPLAY1", "Desk 1080p", true, 1920, 1080, 144, false, false),
                new DisplayInfo(@"\\.\DISPLAY2", "OLED TV", false, 3840, 2160, 144, true, false)
            ]
        };
        display.CapsByDevice[@"\\.\DISPLAY1"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY1", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.CapsByDevice[@"\\.\DISPLAY2"] = new DisplayCapabilities { DeviceName = @"\\.\DISPLAY2", CurrentRefreshRateHz = 144, SupportedRefreshRatesHz = [60, 120, 144] };
        display.HdrByDevice[@"\\.\DISPLAY2"] = false;

        var audio = new FakeAudioService(display.Events);
        var store = new InMemoryConfigStore();
        var engine = new FakeNativeEngine { FailAttachAttemptsRemaining = 1 };
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            store,
            audioService: audio);

        var profile = new GameProfile
        {
            ExeName = "tvgame.exe",
            DisplayName = "TV Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            MakeTargetDisplayPrimary = true,
            HdrMode = ProfileHdrMode.ForceOn,
            TargetAudioDeviceId = "audio-tv",
            AutoApply = true
        };

        bool ok = await orch.LaunchAndActivateAsync(
            profile,
            new ImmediateTestLauncher(),
            TimeSpan.FromSeconds(2),
            pollInterval: TimeSpan.FromMilliseconds(10));

        Assert.True(ok);
        Assert.Equal(SessionState.ActiveAuto, orch.State);
        Assert.Equal(2, engine.AttachCalls.Count);
        Assert.Equal(
            [
                @"Primary:\\.\DISPLAY2",
                @"Hz:\\.\DISPLAY2:120",
                @"Hdr:\\.\DISPLAY2:True",
                "Audio:audio-tv"
            ],
            display.Events);
    }

    [Fact]
    public void FrameGenCoordination_ManualOff_ClearsFlagFrameGenAware()
    {
        var profile = new GameProfile
        {
            ExeName = "game.exe",
            DisplayName = "No FG Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            EnableFrameGenCoordination = false
        };

        NativeFeatureFlags flags = SessionOrchestrator.BuildFeatureFlags(profile, new GlobalSettings());
        Assert.False(flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));
    }

    [Fact]
    public void FrameGenCoordination_ManualOn_SetsFlagFrameGenAwareWithoutUpscalerManager()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            }
        };
        var engine = new FakeNativeEngine();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "fg_game.exe",
            DisplayName = "Manual FG Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.Vrr,
            EnableFrameGenCoordination = true
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.True(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));
    }

    [Fact]
    public void FrameGenCoordination_RuntimeProfileToggle_UpdatesFlagFrameGenAwareLive()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            }
        };
        var engine = new FakeNativeEngine();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "live_fg.exe",
            DisplayName = "Live FG Game",
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = SyncStrategy.Vrr,
            EnableFrameGenCoordination = false
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.False(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));

        profile.EnableFrameGenCoordination = true;
        Assert.True(orch.UpdateActiveProfileIfMatching(profile));
        Assert.True(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));

        profile.EnableFrameGenCoordination = false;
        Assert.True(orch.UpdateActiveProfileIfMatching(profile));
        Assert.False(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));
    }

    [Fact]
    public void FrameGenCoordination_AutoTierAndGlobalRefresh_PreserveManualFlag()
    {
        var display = new FakeDisplayService
        {
            Caps = new DisplayCapabilities
            {
                CurrentRefreshRateHz = 120,
                SupportedRefreshRatesHz = [60, 120]
            }
        };
        var engine = new FakeNativeEngine();
        using var orch = new SessionOrchestrator(
            display,
            engine,
            new FakeProcessWatcher(),
            new NoOpVrrProvider(),
            new InMemoryConfigStore());

        var profile = new GameProfile
        {
            ExeName = "tier_fg.exe",
            DisplayName = "Tier FG Game",
            TargetFpsMode = TargetFpsMode.Performance60,
            SyncStrategy = SyncStrategy.FixedIntegerRefresh,
            EnableFrameGenCoordination = true
        };

        Assert.True(orch.ActivateProfile(profile, isManual: true));
        Assert.True(engine.AttachCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));

        Assert.True(orch.ApplyRuntimeAutoTier(TargetFpsMode.Balanced40, out _));
        Assert.True(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));

        Assert.True(orch.RefreshActiveGlobalSettings());
        Assert.True(engine.UpdateCalls[^1].Flags.HasFlag(NativeFeatureFlags.FlagFrameGenAware));
    }

    [Fact]
    public void BuildFeatureFlags_OptInInstrumentationFlags_DefaultOffAndSetWhenEnabled()
    {
        var defaults = new GameProfile
        {
            ExeName = "default.exe",
            DisplayName = "Default Profile",
            TargetFpsMode = TargetFpsMode.Balanced40
        };

        NativeFeatureFlags defaultFlags = SessionOrchestrator.BuildFeatureFlags(defaults, new GlobalSettings());
        Assert.False(defaultFlags.HasFlag(NativeFeatureFlags.FlagEnableGpuTimestamps));
        Assert.False(defaultFlags.HasFlag(NativeFeatureFlags.FlagEnableResourceInspector));

        var enabled = new GameProfile
        {
            ExeName = "diag.exe",
            DisplayName = "Diagnostics Profile",
            TargetFpsMode = TargetFpsMode.Balanced40,
            EnableGpuExecutionTimestamps = true,
            EnableResourceInspector = true
        };

        NativeFeatureFlags enabledFlags = SessionOrchestrator.BuildFeatureFlags(enabled, new GlobalSettings());
        Assert.True(enabledFlags.HasFlag(NativeFeatureFlags.FlagEnableGpuTimestamps));
        Assert.True(enabledFlags.HasFlag(NativeFeatureFlags.FlagEnableResourceInspector));
    }
}
