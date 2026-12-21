using ConsoleModePro.Models;

namespace ConsoleModePro.Services.Interfaces;

public sealed record OverlayOverrideSnapshot(
    uint CommandSequence,
    RationalFps TargetFps,
    NativePacingMode PacingMode,
    NativeOverlayHudMode HudMode,
    bool MenuVisible);

public sealed record NativeEngineStatus(
    bool HookDllPresent,
    string HookDllPath,
    bool IpcInitialized,
    uint HookedPid,
    NativeGraphicsApi DetectedApi,
    double LiveFps,
    double LastFrameTimeMs,
    bool IsReceivingTelemetry,
    NativeFeatureFlags ActiveFlags = NativeFeatureFlags.None,
    OverlayOverrideSnapshot? LatestOverlayOverride = null,
    FrameStabilitySnapshot? StabilityTelemetry = null);

public sealed record NativeAttachResult(
    bool Succeeded,
    uint TargetPid,
    string Message);

public interface INativeEngineService : IDisposable
{
    bool IsProtectedExecutable(string? exeName);
    NativeEngineStatus GetStatus();
    NativeAttachResult AttachAndConfigure(
        string exeName,
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags,
        string? expectedExePath = null,
        uint targetSyncInterval = 0,
        OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default,
        OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC);
    bool UpdateActiveConfig(
        RationalFps targetFps,
        NativePacingMode pacingMode,
        NativeFeatureFlags flags,
        uint targetSyncInterval = 0,
        OverlayChordPreset overlayChordPreset = OverlayChordPreset.Default,
        OverlayKeyboardHotkey overlayKeyboardHotkey = OverlayKeyboardHotkey.AltC);
    bool UpdateStabilityStatus(
        StabilityVerdict verdict,
        StabilityOptimizationFlags flags,
        uint recommendedFps,
        string? culpritProcessName);
    void ClearActiveConfig();
}
