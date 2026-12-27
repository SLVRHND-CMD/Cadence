namespace Cadence.Models;

public enum TargetFpsMode
{
    Off,
    Performance60,
    Balanced40,
    Cinematic30,
    Custom
}

public enum SyncStrategy
{
    FixedIntegerRefresh,
    Vrr
}

public enum NativePacingMode : uint
{
    HybridWait = 0,
    WaitableSwapChain = 1,
    BusyWait = 2
}

public sealed class GameProfile
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");
    public string ExeName { get; set; } = string.Empty;
    public string DisplayName { get; set; } = string.Empty;

    /// <summary>
    /// Optional full path to the game executable. When set, Cadence can launch the
    /// game directly or verify it exists during Ready Check.
    /// </summary>
    public string ExePath { get; set; } = string.Empty;

    /// <summary>
    /// Optional Steam App ID. When set, Launch Game uses steam://rungameid/&lt;AppId&gt;
    /// so Steam DRM titles launch cleanly without stub/re-launch failures.
    /// </summary>
    public string SteamAppId { get; set; } = string.Empty;

    public TargetFpsMode TargetFpsMode { get; set; } = TargetFpsMode.Balanced40;
    public int CustomTargetFps { get; set; } = 45;
    public SyncStrategy SyncStrategy { get; set; } = SyncStrategy.FixedIntegerRefresh;
    public NativePacingMode PacingMode { get; set; } = NativePacingMode.HybridWait;
    public bool ForceFlipModel { get; set; } = false;
    public bool AllowTearing { get; set; } = true;
    public bool EnableOverlay { get; set; } = true;
    public Services.NativeOverlayHudMode DefaultOverlayHudMode { get; set; } = Services.NativeOverlayHudMode.Mini;
    public bool AutoApply { get; set; } = false;
    public bool OptimizeCpuScheduling { get; set; } = false;
    public bool EnableSmartAutoTier { get; set; } = false;
    public bool EnableGpuFencePacing { get; set; } = false;
    public bool EnableVrrSafeCap { get; set; } = false;
    public bool EnableFrameGenCoordination { get; set; } = false;

    // Opt-in Adaptive Quality & Console Motion Profile settings (all default off / conservative)
    public bool EnableAdaptiveQuality { get; set; } = false;
    public ConsoleMotionPreset ConsoleMotionPreset { get; set; } = ConsoleMotionPreset.Balanced;
    public MotionBlurPreference MotionBlurPreference { get; set; } = MotionBlurPreference.GameDefault;
    public double AdaptiveMinScalePercent { get; set; } = 67.0;
    public double AdaptiveMaxScalePercent { get; set; } = 100.0;
    public string ConfirmedIntegrationAdapterId { get; set; } = string.Empty;

    // Opt-in native diagnostic instrumentation flags (all default off)
    public bool EnableGpuExecutionTimestamps { get; set; } = false;
    public bool EnableResourceInspector { get; set; } = false;

    // Couch PC per-profile targeting (all default to no-op for single-monitor SDR setups)
    public string TargetDisplayDeviceName { get; set; } = string.Empty;
    public bool MakeTargetDisplayPrimary { get; set; } = false;
    public ProfileHdrMode HdrMode { get; set; } = ProfileHdrMode.Unchanged;
    public string TargetAudioDeviceId { get; set; } = string.Empty;

    public GameProfile Clone() => new()
    {
        Id = Id,
        ExeName = ExeName,
        DisplayName = DisplayName,
        ExePath = ExePath,
        SteamAppId = SteamAppId,
        TargetFpsMode = TargetFpsMode,
        CustomTargetFps = CustomTargetFps,
        SyncStrategy = SyncStrategy,
        PacingMode = PacingMode,
        ForceFlipModel = ForceFlipModel,
        AllowTearing = AllowTearing,
        EnableOverlay = EnableOverlay,
        DefaultOverlayHudMode = DefaultOverlayHudMode,
        AutoApply = AutoApply,
        OptimizeCpuScheduling = OptimizeCpuScheduling,
        EnableSmartAutoTier = EnableSmartAutoTier,
        EnableGpuFencePacing = EnableGpuFencePacing,
        EnableVrrSafeCap = EnableVrrSafeCap,
        EnableFrameGenCoordination = EnableFrameGenCoordination,
        EnableAdaptiveQuality = EnableAdaptiveQuality,
        ConsoleMotionPreset = ConsoleMotionPreset,
        MotionBlurPreference = MotionBlurPreference,
        AdaptiveMinScalePercent = AdaptiveMinScalePercent,
        AdaptiveMaxScalePercent = AdaptiveMaxScalePercent,
        ConfirmedIntegrationAdapterId = ConfirmedIntegrationAdapterId,
        EnableGpuExecutionTimestamps = EnableGpuExecutionTimestamps,
        EnableResourceInspector = EnableResourceInspector,
        TargetDisplayDeviceName = TargetDisplayDeviceName,
        MakeTargetDisplayPrimary = MakeTargetDisplayPrimary,
        HdrMode = HdrMode,
        TargetAudioDeviceId = TargetAudioDeviceId
    };
}
