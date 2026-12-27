using System.Runtime.InteropServices;
using Cadence.Models;
using Cadence.Services;
using Xunit;

namespace Cadence.Tests;

public sealed class NativeIpcProtocolTests
{
    [Fact]
    public void NativeIpcBlock_MatchesCppLayoutExactly()
    {
        Assert.Equal(256, Marshal.SizeOf<NativeIpcBlock>());
        Assert.Equal(44, Marshal.SizeOf<NativeStabilityIpcPayload>());
        Assert.Equal(0, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.Magic)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ConfigSequence)).ToInt32());
        Assert.Equal(16, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.TargetFpsNum)).ToInt32());
        Assert.Equal(32, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.HookedPid)).ToInt32());
        Assert.Equal(40, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.FrameCount)).ToInt32());
        Assert.Equal(48, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.LastFrameTimeUs)).ToInt32());
        Assert.Equal(56, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.AvgFpsX100)).ToInt32());
        Assert.Equal(64, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.HeartbeatMs)).ToInt32());
        Assert.Equal(72, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayCommandSequence)).ToInt32());
        Assert.Equal(76, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayTargetFpsNum)).ToInt32());
        Assert.Equal(80, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayTargetFpsDen)).ToInt32());
        Assert.Equal(84, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayPacingMode)).ToInt32());
        Assert.Equal(88, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayHudMode)).ToInt32());
        Assert.Equal(92, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayVisible)).ToInt32());
        Assert.Equal(96, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.LastWorkTimeUs)).ToInt32());
        Assert.Equal(104, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.AvgWorkTimeUs)).ToInt32());
        Assert.Equal(112, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.P99FrameTimeUs)).ToInt32());
        Assert.Equal(120, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OnePercentLowX100)).ToInt32());
        Assert.Equal(124, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.HitchCount)).ToInt32());
        Assert.Equal(128, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.BudgetOverrunCount)).ToInt32());
        Assert.Equal(132, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.HeadroomPercentX10)).ToInt32());
        Assert.Equal(136, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.FrametimeJitterUs)).ToInt32());
        Assert.Equal(140, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.StabilityStatusCode)).ToInt32());
        Assert.Equal(144, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.StabilityFlags)).ToInt32());
        Assert.Equal(148, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.StabilityRecommendedFps)).ToInt32());
        Assert.Equal(152, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.StabilityCulprit)).ToInt32());
        Assert.Equal(184, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.TargetSyncInterval)).ToInt32());
        Assert.Equal(188, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ScanoutJudderCount)).ToInt32());
        Assert.Equal(192, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ScanoutJitterUs)).ToInt32());
        Assert.Equal(196, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.GpuWaitTimeUs)).ToInt32());
        Assert.Equal(200, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.ActiveSyncInterval)).ToInt32());
        Assert.Equal(204, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayChordPreset)).ToInt32());
        Assert.Equal(208, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.OverlayKeyboardHotkey)).ToInt32());
        Assert.Equal(212, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.StabilitySequence)).ToInt32());
        Assert.Equal(216, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.GpuExecTimeUs)).ToInt32());
        Assert.Equal(220, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.GpuExecStatus)).ToInt32());
        Assert.Equal(224, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.PresentDiagFlags)).ToInt32());
        Assert.Equal(228, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.RawSyncInterval)).ToInt32());
        Assert.Equal(232, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.AvgScanoutIntervalUs)).ToInt32());
        Assert.Equal(236, Marshal.OffsetOf<NativeIpcBlock>(nameof(NativeIpcBlock.Reserved)).ToInt32());

        Assert.Equal(0, Marshal.OffsetOf<NativeStabilityIpcPayload>(nameof(NativeStabilityIpcPayload.StatusCode)).ToInt32());
        Assert.Equal(4, Marshal.OffsetOf<NativeStabilityIpcPayload>(nameof(NativeStabilityIpcPayload.Flags)).ToInt32());
        Assert.Equal(8, Marshal.OffsetOf<NativeStabilityIpcPayload>(nameof(NativeStabilityIpcPayload.RecommendedFps)).ToInt32());
        Assert.Equal(12, Marshal.OffsetOf<NativeStabilityIpcPayload>(nameof(NativeStabilityIpcPayload.Culprit)).ToInt32());
    }

    [Fact]
    public void NativePresentDiagFlags_MatchCppBitmasks()
    {
        Assert.Equal(0u, (uint)NativePresentDiagFlags.None);
        Assert.Equal(1u << 0, (uint)NativePresentDiagFlags.HasSample);
        Assert.Equal(1u << 1, (uint)NativePresentDiagFlags.SwapChainIntercepted);
        Assert.Equal(1u << 2, (uint)NativePresentDiagFlags.SwapChainAllowTearing);
        Assert.Equal(1u << 3, (uint)NativePresentDiagFlags.PresentAllowTearing);
        Assert.Equal(1u << 4, (uint)NativePresentDiagFlags.ExclusiveFullscreen);
        Assert.Equal(1u << 5, (uint)NativePresentDiagFlags.WaitableSwapChainActive);
        Assert.Equal(1u << 6, (uint)NativePresentDiagFlags.ScanoutHardwareStats);
        Assert.Equal(1u << 7, (uint)NativePresentDiagFlags.FlipUpgraded);
    }

    [Theory]
    [InlineData("")]
    [InlineData("Global")]
    [InlineData("ConsoleModePro.exe")]
    [InlineData(@"C:\Games\Tools\ConsoleModePro.exe")]
    [InlineData("ConsoleMode.exe")]
    [InlineData("explorer.exe")]
    [InlineData("dwm.exe")]
    public void ProtectedExecutables_AreBlocked(string exe)
    {
        Assert.True(NativeEngineService.CheckProtectedExecutable(exe));
    }

    [Theory]
    [InlineData("eldenring.exe")]
    [InlineData(@"D:\Steam\Cyberpunk2077.exe")]
    public void NormalGameExecutables_AreAllowed(string exe)
    {
        Assert.False(NativeEngineService.CheckProtectedExecutable(exe));
    }

    [Fact]
    public void NativeGraphicsApi_MatchesCppValues()
    {
        Assert.Equal(0u, (uint)NativeGraphicsApi.Unknown);
        Assert.Equal(1u, (uint)NativeGraphicsApi.DirectX11);
        Assert.Equal(2u, (uint)NativeGraphicsApi.DirectX12);
        Assert.Equal(3u, (uint)NativeGraphicsApi.Vulkan);
        Assert.Equal(4u, (uint)NativeGraphicsApi.OpenGL);
    }

    [Fact]
    public void NativeFeatureFlags_MatchCppBitmasks()
    {
        Assert.Equal(0u, (uint)NativeFeatureFlags.None);
        Assert.Equal(1u << 0, (uint)NativeFeatureFlags.ForceFlipModel);
        Assert.Equal(1u << 1, (uint)NativeFeatureFlags.AllowTearing);
        Assert.Equal(1u << 2, (uint)NativeFeatureFlags.EnableOverlay);
        Assert.Equal(1u << 3, (uint)NativeFeatureFlags.FlagGpuFencePacing);
        Assert.Equal(1u << 4, (uint)NativeFeatureFlags.FlagVrrMode);
        Assert.Equal(1u << 5, (uint)NativeFeatureFlags.OverlayStartHidden);
        Assert.Equal(1u << 6, (uint)NativeFeatureFlags.OverlayGraphMode);
        Assert.Equal(1u << 7, (uint)NativeFeatureFlags.FlagFrameGenAware);
        Assert.Equal(1u << 8, (uint)NativeFeatureFlags.FlagPlayStationGlyphs);
        Assert.Equal(1u << 9, (uint)NativeFeatureFlags.FlagEnableResourceInspector);
        Assert.Equal(1u << 10, (uint)NativeFeatureFlags.FlagEnableGpuTimestamps);
    }

    [Fact]
    public void StabilityEnums_MatchCppValuesAndBitmasks()
    {
        Assert.Equal(0u, (uint)StabilityVerdict.Unknown);
        Assert.Equal(1u, (uint)StabilityVerdict.Stable);
        Assert.Equal(2u, (uint)StabilityVerdict.GpuBound);
        Assert.Equal(3u, (uint)StabilityVerdict.CpuBound);
        Assert.Equal(4u, (uint)StabilityVerdict.BackgroundInterference);
        Assert.Equal(5u, (uint)StabilityVerdict.MemoryOrPagingHitch);
        Assert.Equal(6u, (uint)StabilityVerdict.PacingJitter);
        Assert.Equal(7u, (uint)StabilityVerdict.ScanoutCadenceDrift);

        Assert.Equal(0u, (uint)StabilityOptimizationFlags.None);
        Assert.Equal(1u << 0, (uint)StabilityOptimizationFlags.CpuAffinityOptimized);
        Assert.Equal(1u << 1, (uint)StabilityOptimizationFlags.ProcessPriorityBoosted);
        Assert.Equal(1u << 2, (uint)StabilityOptimizationFlags.EcoQosDisabled);
        Assert.Equal(1u << 3, (uint)StabilityOptimizationFlags.AutoTierSteppedDown);
    }

    [Fact]
    public void CouchPcModels_DefaultsAndClone_PreserveSettings()
    {
        Assert.Equal(0u, (uint)OverlayChordPreset.Default);
        Assert.Equal(1u, (uint)OverlayChordPreset.BumperBack);
        Assert.Equal(2u, (uint)OverlayChordPreset.BumperStart);
        Assert.Equal(3u, (uint)OverlayChordPreset.TriggerBack);
        Assert.Equal(4u, (uint)OverlayChordPreset.GuideConfirm);

        var profile = new GameProfile();
        Assert.False(profile.AutoApply);
        Assert.Equal(string.Empty, profile.TargetDisplayDeviceName);
        Assert.False(profile.MakeTargetDisplayPrimary);
        Assert.Equal(ProfileHdrMode.Unchanged, profile.HdrMode);
        Assert.Equal(string.Empty, profile.TargetAudioDeviceId);

        profile.TargetDisplayDeviceName = @"\\.\DISPLAY2";
        profile.MakeTargetDisplayPrimary = true;
        profile.HdrMode = ProfileHdrMode.ForceOn;
        profile.TargetAudioDeviceId = "{0.0.0.00000000}.{tv-audio}";

        GameProfile clone = profile.Clone();
        Assert.Equal(@"\\.\DISPLAY2", clone.TargetDisplayDeviceName);
        Assert.True(clone.MakeTargetDisplayPrimary);
        Assert.Equal(ProfileHdrMode.ForceOn, clone.HdrMode);
        Assert.Equal("{0.0.0.00000000}.{tv-audio}", clone.TargetAudioDeviceId);
    }
}
