namespace Cadence.Models;

public enum ConsoleMotionPreset
{
    Performance = 0,
    Balanced = 1,
    Cinematic = 2,
    Adaptive = 3
}

public enum MotionBlurPreference
{
    GameDefault = 0,
    Off = 1,
    Low = 2,
    Balanced = 3,
    Cinematic = 4
}

public enum AdaptiveQualityUiStatus
{
    Disabled = 0,
    Monitoring = 1,
    Active = 2,
    UnsupportedForGame = 3,
    PausedManualSettingsChanged = 4,
    RestorationNeeded = 5
}

public sealed record ConsoleMotionProfilePreview(
    ConsoleMotionPreset Preset,
    TargetFpsMode TargetFpsMode,
    int EffectiveTargetFps,
    string AdapterId,
    string AdapterDisplayName,
    bool IsAdaptiveQualitySupported,
    bool NativeMotionBlurSupported,
    MotionBlurPreference ProposedMotionBlurPreference,
    bool FrameGenCoordinationEnabled,
    string FrameGenCoordinationNote,
    string ExternalUpscalerNote,
    IReadOnlyList<GameSettingChange> ProposedChanges,
    IReadOnlyList<string> SkippedUnsupportedItems,
    string PlainLanguageSummary);

public sealed record AdaptiveQualityStatusPresentation(
    AdaptiveQualityUiStatus Status,
    string BadgeText,
    string PlainLanguageMessage,
    bool CanEnableAdaptiveQuality);
