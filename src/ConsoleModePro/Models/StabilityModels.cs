using ConsoleModePro.Services;

namespace ConsoleModePro.Models;

public enum StabilityVerdict : uint
{
    Unknown = 0,
    Stable = 1,
    GpuBound = 2,
    CpuBound = 3,
    BackgroundInterference = 4,
    MemoryOrPagingHitch = 5,
    PacingJitter = 6,
    ScanoutCadenceDrift = 7
}

[Flags]
public enum StabilityOptimizationFlags : uint
{
    None = 0,
    CpuAffinityOptimized = 1u << 0,
    ProcessPriorityBoosted = 1u << 1,
    EcoQosDisabled = 1u << 2,
    AutoTierSteppedDown = 1u << 3
}

public sealed record FrameStabilitySnapshot(
    ulong FrameCount,
    double LastWorkTimeMs,
    double AvgWorkTimeMs,
    double P99FrameTimeMs,
    double OnePercentLowFps,
    uint HitchCount,
    uint BudgetOverrunCount,
    double HeadroomPercent,
    double JitterMs,
    uint ScanoutJudderCount = 0,
    double ScanoutJitterMs = 0.0,
    double GpuWaitTimeMs = 0.0,
    uint ActiveSyncInterval = 0);

public sealed record SystemTelemetrySample(
    double TargetProcessCpuPercent,
    double TargetPeakThreadCpuPercent,
    double SystemCpuPercent,
    double TargetWorkingSetMb,
    double TargetPageFaultsPerSec,
    double RamUsagePercent,
    ulong AvailableRamMb,
    double? GpuUtilizationPercent,
    double? VramUsagePercent,
    string TopBackgroundProcessName,
    double TopBackgroundProcessCpuPercent,
    bool IsPowerSaverPlanActive,
    DateTimeOffset SampledAtUtc);

public sealed record StabilityDiagnosis(
    StabilityVerdict Verdict,
    string Headline,
    string Detail,
    string Recommendation,
    int? RecommendedTargetFps,
    string? CulpritProcessName,
    StabilityOptimizationFlags ActiveOptimizations,
    double OnBudgetPercent,
    uint SessionHitchCount,
    FrameStabilitySnapshot LatestFrame,
    SystemTelemetrySample? LatestSystem,
    DateTimeOffset EvaluatedAtUtc);

public sealed record ProcessOptimizationResult(
    bool AppliedAny,
    StabilityOptimizationFlags Flags,
    string Summary);

public enum DiagnosticAttachState
{
    IdleNoSession,
    BlockedExecutable,
    AttachFailed,
    HookLoadedNoTelemetry,
    GraphicsApiUnrecognized,
    ActiveTelemetry,
    SessionEnded
}

public sealed record SessionDiagnosticMetadata(
    string CadenceVersion,
    DiagnosticAttachState AttachState,
    string AttachStateDetail,
    string TargetFpsLabel,
    SyncStrategy SyncStrategy,
    string TargetDisplayLabel,
    bool VrrRequested,
    bool VrrSupported,
    ProfileHdrMode HdrMode,
    bool AudioSwitchRequested);

public sealed record SessionHealthSummary(
    string GameDisplayName,
    string ExeName,
    NativeGraphicsApi GraphicsApi,
    DateTimeOffset StartedAtUtc,
    DateTimeOffset EndedAtUtc,
    double OnBudgetPercent,
    uint TotalHitches,
    double AvgWorkTimeMs,
    double AvgOnePercentLowFps,
    StabilityVerdict DominantVerdict,
    string SummaryText,
    string RecommendationText,
    StabilityOptimizationFlags AppliedOptimizations,
    SessionDiagnosticMetadata? Metadata = null)
{
    public TimeSpan Duration => EndedAtUtc >= StartedAtUtc ? EndedAtUtc - StartedAtUtc : TimeSpan.Zero;
}

public readonly record struct CpuCoreInfo(
    uint Id,
    ushort Group,
    byte LogicalProcessorIndex,
    byte EfficiencyClass);
