using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class NativeEngineServiceTests
{
    private sealed class FakeNativeIpcStore : INativeIpcStore
    {
        public bool IsInitialized { get; private set; }
        public NativeIpcBlock Current { get; private set; }
        public List<NativeIpcBlock> Writes { get; } = [];
        public List<NativeStabilityIpcPayload> StabilityWrites { get; } = [];

        public bool TryInitialize(IAppLogger logger)
        {
            IsInitialized = true;
            return true;
        }

        public NativeIpcBlock Read() => Current;

        public void Write(in NativeIpcBlock block)
        {
            Current = block;
            Writes.Add(block);
        }

        public void WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0, uint overlayChordPreset = 0, uint overlayKeyboardHotkey = 0)
        {
            NativeIpcBlock updated = Current;
            updated.ApplyHostConfigPayload(publishEvenSequence, in payload, resetOverlayOverrides);
            updated.TargetSyncInterval = targetSyncInterval;
            updated.OverlayChordPreset = overlayChordPreset;
            updated.OverlayKeyboardHotkey = overlayKeyboardHotkey;
            Current = updated;
            Writes.Add(updated);
        }

        public void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload)
        {
            StabilityWrites.Add(payload);
            NativeIpcBlock updated = Current;
            updated.ApplyStabilityPayload(in payload);
            Current = updated;
        }

        public void Dispose() { }
    }

    [Fact]
    public void AttachAndConfigure_WhenHookDllMissing_DoesNotWriteActiveTargetToIpc()
    {
        var ipcStore = new FakeNativeIpcStore();
        bool injectCalled = false;

        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\Missing\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => false,
            findProcessIdentity: _ => (4242u, 123456789L),
            injectDll: (uint _, string _, out string error) =>
            {
                injectCalled = true;
                error = "Should not be invoked";
                return false;
            },
            isProcessAlive: (_, _) => true);

        int writesAfterInit = ipcStore.Writes.Count;
        Assert.Equal(0u, ipcStore.Current.TargetPid);

        NativeAttachResult result = service.AttachAndConfigure(
            "test_game.exe",
            new RationalFps(40, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.ForceFlipModel);

        Assert.False(result.Succeeded);
        Assert.Equal(4242u, result.TargetPid);
        Assert.Contains("not found", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(injectCalled);
        Assert.Equal(writesAfterInit, ipcStore.Writes.Count);
        Assert.Equal(0u, ipcStore.Current.TargetPid);
    }

    [Fact]
    public void AttachAndConfigure_WhenInjectionFails_RollsBackActiveIpcTargetToZero()
    {
        var ipcStore = new FakeNativeIpcStore();
        uint pidObservedDuringInjection = 0;

        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (4242u, 123456789L),
            injectDll: (uint _, string _, out string error) =>
            {
                pidObservedDuringInjection = ipcStore.Current.TargetPid;
                error = "Simulated OpenProcess failure";
                return false;
            },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        NativeAttachResult result = service.AttachAndConfigure(
            "test_game.exe",
            new RationalFps(40, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.ForceFlipModel);

        Assert.False(result.Succeeded);
        Assert.Equal(4242u, result.TargetPid);
        Assert.Equal("Simulated OpenProcess failure", result.Message);
        Assert.Equal(4242u, pidObservedDuringInjection);
        Assert.Equal(0u, ipcStore.Current.TargetPid);
        Assert.Equal(0u, ipcStore.Current.TargetFpsNum);
        Assert.Equal(0u, ipcStore.Current.Flags);
        Assert.False(service.UpdateActiveConfig(new RationalFps(60, 1), NativePacingMode.BusyWait, NativeFeatureFlags.None));
    }

    [Fact]
    public void UpdateStabilityStatus_WritesStabilitySliceOnly_TruncatesCulprit_AndClearResetsIt()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (4242u, 123456789L),
            injectDll: (uint _, string _, out string error) =>
            {
                error = string.Empty;
                return true;
            },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        NativeAttachResult attach = service.AttachAndConfigure(
            "RDR2.exe",
            new RationalFps(40, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.EnableOverlay);
        Assert.True(attach.Succeeded);
        int writesBeforeStability = ipcStore.Writes.Count;

        string longName = new string('A', 40) + ".exe";
        bool ok = service.UpdateStabilityStatus(
            StabilityVerdict.BackgroundInterference,
            StabilityOptimizationFlags.CpuAffinityOptimized | StabilityOptimizationFlags.ProcessPriorityBoosted,
            30u,
            longName);

        Assert.True(ok);
        Assert.Equal(writesBeforeStability, ipcStore.Writes.Count);
        Assert.Single(ipcStore.StabilityWrites);
        Assert.Equal(4242u, ipcStore.Current.TargetPid);
        Assert.Equal((uint)StabilityVerdict.BackgroundInterference, ipcStore.Current.StabilityStatusCode);
        Assert.Equal(30u, ipcStore.Current.StabilityRecommendedFps);
        Assert.Equal(new string('A', 31), ipcStore.Current.GetStabilityCulpritString());

        service.ClearActiveConfig();
        Assert.Equal(0u, ipcStore.Current.TargetPid);
        Assert.Equal(0u, ipcStore.Current.StabilityStatusCode);
        Assert.Equal(0u, ipcStore.Current.StabilityFlags);
        Assert.Equal(0u, ipcStore.Current.StabilityRecommendedFps);
        Assert.Equal(string.Empty, ipcStore.Current.GetStabilityCulpritString());
    }

    [Fact]
    public void GetStatus_WhenReceivingTelemetry_MapsStabilityMetricsAccurately()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (5555u, 1111L),
            injectDll: (uint _, string _, out string err) => { err = ""; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(40, 1), NativePacingMode.HybridWait, NativeFeatureFlags.EnableOverlay).Succeeded);

        NativeIpcBlock block = ipcStore.Read();
        block.HookedPid = 5555;
        block.GraphicsApi = (uint)NativeGraphicsApi.Vulkan;
        block.FrameCount = 1200;
        block.LastFrameTimeUs = 25000;
        block.AvgFpsX100 = 4000;
        block.HeartbeatMs = unchecked((ulong)Environment.TickCount64);
        block.LastWorkTimeUs = 14200;
        block.AvgWorkTimeUs = 15000;
        block.P99FrameTimeUs = 26500;
        block.OnePercentLowX100 = 3774;
        block.HitchCount = 2;
        block.BudgetOverrunCount = 3;
        block.HeadroomPercentX10 = 400;
        block.FrametimeJitterUs = 600;
        ipcStore.Write(in block);

        NativeEngineStatus status = service.GetStatus();
        Assert.True(status.IsReceivingTelemetry);
        Assert.NotNull(status.StabilityTelemetry);
        Assert.Equal(1200UL, status.StabilityTelemetry!.FrameCount);
        Assert.Equal(14.2, status.StabilityTelemetry.LastWorkTimeMs, 2);
        Assert.Equal(15.0, status.StabilityTelemetry.AvgWorkTimeMs, 2);
        Assert.Equal(26.5, status.StabilityTelemetry.P99FrameTimeMs, 2);
        Assert.Equal(37.74, status.StabilityTelemetry.OnePercentLowFps, 2);
        Assert.Equal(2u, status.StabilityTelemetry.HitchCount);
        Assert.Equal(3u, status.StabilityTelemetry.BudgetOverrunCount);
        Assert.Equal(40.0, status.StabilityTelemetry.HeadroomPercent, 1);
        Assert.Equal(0.6, status.StabilityTelemetry.JitterMs, 2);
    }

    [Fact]
    public void GetStatus_IgnoresUnrecognizedHookedPidFromSharedMemory()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => null,
            injectDll: (uint _, string _, out string err) => { err = ""; return false; },
            isProcessAlive: (_, _) => true);

        NativeIpcBlock forged = ipcStore.Read();
        forged.HookedPid = 9999;
        forged.GraphicsApi = (uint)NativeGraphicsApi.DirectX12;
        forged.AvgFpsX100 = 9999;
        forged.HeartbeatMs = unchecked((ulong)Environment.TickCount64);
        forged.OverlayCommandSequence = 42;
        forged.OverlayTargetFpsNum = 60;
        forged.OverlayTargetFpsDen = 1;
        ipcStore.Write(in forged);

        NativeEngineStatus status = service.GetStatus();
        Assert.False(status.IsReceivingTelemetry);
        Assert.Equal(0u, status.HookedPid);
        Assert.Equal(NativeGraphicsApi.Unknown, status.DetectedApi);
        Assert.Equal(0.0, status.LiveFps);
        Assert.Null(status.LatestOverlayOverride);
        Assert.Null(status.StabilityTelemetry);
    }

    [Fact]
    public void GetStatus_SanitizesOutOfRangeEnumsAndUnknownFeatureFlags()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (8888u, 2222L),
            injectDll: (uint _, string _, out string err) => { err = ""; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.EnableOverlay).Succeeded);

        NativeIpcBlock block = ipcStore.Read();
        block.HookedPid = 8888u;
        block.HeartbeatMs = unchecked((ulong)Environment.TickCount64);
        block.GraphicsApi = 999u;
        block.ActiveFlags = (uint)(NativeFeatureFlags.EnableOverlay | (NativeFeatureFlags)(1u << 30));
        block.OverlayCommandSequence = 1u;
        block.OverlayPacingMode = 77u;
        block.OverlayHudMode = 88u;
        block.OverlayTargetFpsNum = 60u;
        block.OverlayTargetFpsDen = 1u;
        ipcStore.Write(in block);

        NativeEngineStatus status = service.GetStatus();
        Assert.Equal(NativeGraphicsApi.Unknown, status.DetectedApi);
        Assert.Equal(NativeFeatureFlags.EnableOverlay, status.ActiveFlags);
        Assert.NotNull(status.LatestOverlayOverride);
        Assert.Equal(NativePacingMode.HybridWait, status.LatestOverlayOverride!.PacingMode);
        Assert.Equal(NativeOverlayHudMode.Mini, status.LatestOverlayOverride.HudMode);
    }

    [Fact]
    public void AttachAndConfigure_FailsClosedWhenHookHashUnavailable()
    {
        var ipcStore = new FakeNativeIpcStore();
        int injectCount = 0;
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\DoesNotExist.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (1234u, 555L),
            injectDll: (uint _, string _, out string err) => { injectCount++; err = ""; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => null);

        NativeAttachResult result = service.AttachAndConfigure(
            "game.exe",
            new RationalFps(60, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.EnableOverlay);

        Assert.False(result.Succeeded);
        Assert.Contains("integrity hash", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, injectCount);
    }

    [Fact]
    public void AttachAndConfigure_BlocksSymlinkHookDllAndDetectsDiskTampering()
    {
        var ipcStore = new FakeNativeIpcStore();
        int injectCount = 0;

        using var symlinkService = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (1234u, 555L),
            injectDll: (uint _, string _, out string err) =>
            {
                injectCount++;
                err = string.Empty;
                return true;
            },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => true);

        NativeAttachResult symlinkResult = symlinkService.AttachAndConfigure(
            "game.exe",
            new RationalFps(60, 1),
            NativePacingMode.HybridWait,
            NativeFeatureFlags.EnableOverlay);
        Assert.False(symlinkResult.Succeeded);
        Assert.Contains("symlink", symlinkResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(0, injectCount);

        string currentHash = "AAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAAA";
        var tamperIpc = new FakeNativeIpcStore();
        using var tamperService = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: tamperIpc,
            fileExists: _ => true,
            findProcessIdentityWithPath: (exe, _) => exe == "game1.exe" ? (1001u, 111L) : (1002u, 222L),
            injectDll: (uint _, string _, out string err) =>
            {
                injectCount++;
                err = string.Empty;
                return true;
            },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => currentHash);

        Assert.True(tamperService.AttachAndConfigure("game1.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.EnableOverlay).Succeeded);
        Assert.Equal(1, injectCount);

        currentHash = "BBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBBB";
        NativeAttachResult tamperedResult = tamperService.AttachAndConfigure("game2.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.EnableOverlay);
        Assert.False(tamperedResult.Succeeded);
        Assert.Contains("hash changed", tamperedResult.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal(1, injectCount);
    }

    [Theory]
    [InlineData("LosslessScaling.exe")]
    [InlineData("losslessscaling.exe")]
    [InlineData("LOSSLESSscaling.EXE")]
    [InlineData(@"C:\Program Files (x86)\Steam\steamapps\common\Lossless Scaling\LosslessScaling.exe")]
    [InlineData("/games/tools/losslessscaling.exe")]
    [InlineData("\"C:\\Tools\\LosslessScaling.exe\"")]
    [InlineData("")]
    [InlineData("Global")]
    [InlineData("ConsoleModePro.exe")]
    [InlineData("ConsoleMode.exe")]
    [InlineData("Cadence.exe")]
    [InlineData("explorer.exe")]
    [InlineData("explorer")]
    [InlineData("explorer.exe.")]
    [InlineData("explorer.exe:stream")]
    [InlineData("dwm.exe")]
    [InlineData("dwm")]
    [InlineData("csrss.exe")]
    [InlineData("csrss")]
    [InlineData("lsass.exe")]
    [InlineData("lsass")]
    [InlineData("winlogon.exe")]
    [InlineData("services.exe")]
    [InlineData("ConsoleModePro")]
    [InlineData("Cadence")]
    [InlineData("LosslessScaling")]
    public void CheckProtectedExecutable_BlocksProtectedExecutablesAndVariants(string exeName)
    {
        Assert.True(NativeEngineService.CheckProtectedExecutable(exeName));
    }

    [Fact]
    public void CheckProtectedExecutable_AllowsNormalGameExecutable()
    {
        Assert.False(NativeEngineService.CheckProtectedExecutable(@"C:\Games\eldenring.exe"));
    }

    [Fact]
    public void UpdateActiveConfig_PublishesEvenSeqlockSequenceWithoutClobberingHookTelemetry()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: null,
            hookDllPath: @"C:\App\Cadence.Hook.x64.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (7777u, 999L),
            injectDll: (uint _, string _, out string error) => { error = string.Empty; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.EnableOverlay).Succeeded);
        Assert.Equal(0u, ipcStore.Current.ConfigSequence % 2u);

        // Simulate hook-written telemetry already present in shared memory.
        NativeIpcBlock withTelemetry = ipcStore.Current;
        withTelemetry.HookedPid = 7777u;
        withTelemetry.FrameCount = 12345UL;
        withTelemetry.AvgFpsX100 = 6000u;
        ipcStore.Write(in withTelemetry);

        uint seqBefore = ipcStore.Current.ConfigSequence;
        Assert.True(service.UpdateActiveConfig(new RationalFps(3996, 100), NativePacingMode.BusyWait, NativeFeatureFlags.EnableOverlay));

        Assert.True(ipcStore.Current.ConfigSequence > seqBefore);
        Assert.Equal(0u, ipcStore.Current.ConfigSequence % 2u);
        Assert.Equal(3996u, ipcStore.Current.TargetFpsNum);
        Assert.Equal(100u, ipcStore.Current.TargetFpsDen);
        Assert.Equal(12345UL, ipcStore.Current.FrameCount);
        Assert.Equal(6000u, ipcStore.Current.AvgFpsX100);
    }

    [Fact]
    public void GetStatus_MapsScanoutTelemetryAndNewActiveFlags()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: NullAppLogger.Instance,
            hookDllPath: "hook.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (7777u, 100L),
            injectDll: (uint _, string _, out string err) => { err = string.Empty; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        NativeFeatureFlags expectedFlags = NativeFeatureFlags.FlagGpuFencePacing |
                                           NativeFeatureFlags.FlagVrrMode |
                                           NativeFeatureFlags.FlagFrameGenAware;
        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(40, 1), NativePacingMode.HybridWait, expectedFlags, targetSyncInterval: 3u).Succeeded);
        Assert.Equal(3u, ipcStore.Current.TargetSyncInterval);

        NativeIpcBlock telemetry = ipcStore.Current;
        telemetry.HookedPid = 7777u;
        telemetry.HeartbeatMs = unchecked((ulong)Environment.TickCount64);
        telemetry.ActiveFlags = (uint)expectedFlags;
        telemetry.ScanoutJudderCount = 4u;
        telemetry.ScanoutJitterUs = 4500u;
        telemetry.GpuWaitTimeUs = 12300u;
        telemetry.ActiveSyncInterval = 3u;
        ipcStore.Write(in telemetry);

        NativeEngineStatus status = service.GetStatus();
        Assert.True(status.IsReceivingTelemetry);
        Assert.Equal(expectedFlags, status.ActiveFlags);
        Assert.NotNull(status.StabilityTelemetry);
        Assert.Equal(4u, status.StabilityTelemetry!.ScanoutJudderCount);
        Assert.Equal(4.5, status.StabilityTelemetry.ScanoutJitterMs, 2);
        Assert.Equal(12.3, status.StabilityTelemetry.GpuWaitTimeMs, 2);
        Assert.Equal(3u, status.StabilityTelemetry.ActiveSyncInterval);
    }

    [Fact]
    public void GetStatus_MapsPresentationDiagnosticsAndMasksUnknownBits()
    {
        var ipcStore = new FakeNativeIpcStore();
        using var service = new NativeEngineService(
            logger: NullAppLogger.Instance,
            hookDllPath: "hook.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (7777u, 100L),
            injectDll: (uint _, string _, out string err) => { err = string.Empty; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(40, 1), NativePacingMode.WaitableSwapChain, NativeFeatureFlags.FlagVrrMode | NativeFeatureFlags.AllowTearing).Succeeded);

        NativePresentDiagFlags knownFlags =
            NativePresentDiagFlags.HasSample |
            NativePresentDiagFlags.SwapChainIntercepted |
            NativePresentDiagFlags.SwapChainAllowTearing |
            NativePresentDiagFlags.PresentAllowTearing |
            NativePresentDiagFlags.WaitableSwapChainActive |
            NativePresentDiagFlags.ScanoutHardwareStats;

        NativeIpcBlock telemetry = ipcStore.Current;
        telemetry.HookedPid = 7777u;
        telemetry.HeartbeatMs = unchecked((ulong)Environment.TickCount64);
        telemetry.PresentDiagFlags = (uint)knownFlags | (1u << 28) | (1u << 31);
        telemetry.RawSyncInterval = 1u;
        telemetry.AvgScanoutIntervalUs = 25040u;
        ipcStore.Write(in telemetry);

        NativeEngineStatus status = service.GetStatus();
        Assert.True(status.IsReceivingTelemetry);
        Assert.NotNull(status.StabilityTelemetry);
        Assert.Equal(knownFlags, status.StabilityTelemetry!.PresentDiagFlags);
        Assert.Equal(1u, status.StabilityTelemetry.RawSyncInterval);
        Assert.Equal(25.04, status.StabilityTelemetry.AvgScanoutIntervalMs, 3);
    }

    private sealed class ThrowingAfterDisposeIpcStore : INativeIpcStore
    {
        private bool _disposed;
        public bool IsInitialized { get; private set; }
        public int DisposeCount { get; private set; }
        public NativeIpcBlock Current { get; private set; }

        public bool TryInitialize(IAppLogger logger)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            IsInitialized = true;
            return true;
        }

        public NativeIpcBlock Read()
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            return Current;
        }

        public void Write(in NativeIpcBlock block)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            Current = block;
        }

        public void WriteHostConfig(uint publishEvenSequence, in NativeHostConfigPayload payload, bool resetOverlayOverrides, uint targetSyncInterval = 0, uint overlayChordPreset = 0, uint overlayKeyboardHotkey = 0)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NativeIpcBlock updated = Current;
            updated.ApplyHostConfigPayload(publishEvenSequence, in payload, resetOverlayOverrides);
            updated.TargetSyncInterval = targetSyncInterval;
            updated.OverlayChordPreset = overlayChordPreset;
            updated.OverlayKeyboardHotkey = overlayKeyboardHotkey;
            Current = updated;
        }

        public void WriteStabilitySnapshot(in NativeStabilityIpcPayload payload)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            NativeIpcBlock updated = Current;
            updated.ApplyStabilityPayload(in payload);
            Current = updated;
        }

        public void Dispose()
        {
            _disposed = true;
            IsInitialized = false;
            DisposeCount++;
        }
    }

    [Fact]
    public void Dispose_GuardsSubsequentIpcCalls_AndIsIdempotent()
    {
        var ipcStore = new ThrowingAfterDisposeIpcStore();
        var service = new NativeEngineService(
            logger: NullAppLogger.Instance,
            hookDllPath: "hook.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentity: _ => (7777u, 100L),
            injectDll: (uint _, string _, out string err) => { err = string.Empty; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        Assert.True(service.AttachAndConfigure("game.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.ForceFlipModel).Succeeded);
        Assert.Equal(7777u, ipcStore.Current.TargetPid);

        service.Dispose();
        Assert.Equal(0u, ipcStore.Current.TargetPid);
        Assert.Equal(1, ipcStore.DisposeCount);

        // Second Dispose is a no-op.
        service.Dispose();
        Assert.Equal(1, ipcStore.DisposeCount);

        // All IPC methods must return safely without touching the disposed store.
        NativeEngineStatus status = service.GetStatus();
        Assert.False(status.IpcInitialized);
        Assert.False(service.AttachAndConfigure("game.exe", new RationalFps(60, 1), NativePacingMode.HybridWait, NativeFeatureFlags.None).Succeeded);
        Assert.False(service.UpdateActiveConfig(new RationalFps(40, 1), NativePacingMode.HybridWait, NativeFeatureFlags.None));
        Assert.False(service.UpdateStabilityStatus(StabilityVerdict.Stable, StabilityOptimizationFlags.None, 60u, null));
        service.ClearActiveConfig();
    }

    [Fact]
    public void AttachAndConfigure_WhenExpectedExePathIsProtected_RefusesBeforeFindingProcess()
    {
        var ipcStore = new FakeNativeIpcStore();
        bool finderCalled = false;
        using var service = new NativeEngineService(
            logger: NullAppLogger.Instance,
            hookDllPath: "hook.dll",
            ipcStore: ipcStore,
            fileExists: _ => true,
            findProcessIdentityWithPath: (_, _) =>
            {
                finderCalled = true;
                return (1234u, 500L);
            },
            injectDll: (uint _, string _, out string err) => { err = string.Empty; return true; },
            isProcessAlive: (_, _) => true,
            isReparsePoint: _ => false,
            computeFileSha256: _ => "TESTHASH");

        NativeAttachResult result = service.AttachAndConfigure(
            exeName: "game.exe",
            targetFps: new RationalFps(60, 1),
            pacingMode: NativePacingMode.HybridWait,
            flags: NativeFeatureFlags.None,
            expectedExePath: @"C:\Windows\explorer.exe");

        Assert.False(result.Succeeded);
        Assert.False(finderCalled);
    }

    [Fact]
    public void VerifyOpenedProcessIdentity_RejectsPidReuseProtectedExeAndPathMismatch()
    {
        const long expectedStart = 638000000000000000L;
        const string expectedName = "game.exe";
        string expectedPath = Path.Combine(Path.GetTempPath(), "CadenceTests", "game.exe");
        string otherPath = Path.Combine(Path.GetTempPath(), "OtherDir", "game.exe");

        // Start-time mismatch (PID reuse)
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart + 1000L,
            expectedName,
            expectedPath,
            expectedPath,
            out _));

        // Missing actualStartTimeUtcTicks when expected != 0
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            null,
            expectedName,
            expectedPath,
            expectedPath,
            out _));

        // Missing image path fails closed
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart,
            expectedName,
            expectedPath,
            null,
            out _));

        // Protected executable rejected
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart,
            "dwm.exe",
            null,
            Path.Combine(Path.GetTempPath(), "dwm.exe"),
            out _));

        // Executable name mismatch rejected
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart,
            expectedName,
            null,
            Path.Combine(Path.GetTempPath(), "other.exe"),
            out _));

        // Full expected path mismatch rejected
        Assert.False(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart,
            expectedName,
            expectedPath,
            otherPath,
            out _));

        // Exact match succeeds
        Assert.True(NativeEngineService.VerifyOpenedProcessIdentity(
            expectedStart,
            expectedStart,
            expectedName,
            expectedPath,
            expectedPath,
            out string okErr));
        Assert.Equal(string.Empty, okErr);
    }
}
