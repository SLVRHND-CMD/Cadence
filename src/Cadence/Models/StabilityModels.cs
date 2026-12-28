using Cadence.Services;

namespace Cadence.Models;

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

public enum InstrumentationStatus
{
    NotInstrumented = 0,
    Available = 1,
    Unsupported = 2,
    Unavailable = 3,
    InvalidSample = 4,
    Disjoint = 5,
    DeviceRemoved = 6
}

public enum MeasurementFreshness
{
    Unknown = 0,
    Fresh = 1,
    Stale = 2,
    Unavailable = 3
}

public sealed record MetricMeasurement(
    double? Value,
    string Unit,
    string Source,
    InstrumentationStatus Status,
    MeasurementFreshness Freshness = MeasurementFreshness.Fresh,
    DateTimeOffset? SampledAtUtc = null,
    string? Note = null)
{
    public bool HasValidValue =>
        Status == InstrumentationStatus.Available &&
        Freshness != MeasurementFreshness.Stale &&
        Value.HasValue &&
        double.IsFinite(Value.Value);
}

public sealed record FrameInstrumentationReport(
    NativeGraphicsApi GraphicsApi,
    MetricMeasurement CpuWorkTime,
    MetricMeasurement GpuExecutionTime,
    MetricMeasurement GpuWaitTime,
    MetricMeasurement ScanoutJitter);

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
    uint ActiveSyncInterval = 0,
    double? GpuExecutionTimeMs = null,
    InstrumentationStatus GpuExecutionStatus = InstrumentationStatus.NotInstrumented,
    InstrumentationStatus GpuWaitStatus = InstrumentationStatus.NotInstrumented,
    InstrumentationStatus ScanoutStatus = InstrumentationStatus.NotInstrumented,
    DateTimeOffset? SampledAtUtc = null,
    NativePresentDiagFlags PresentDiagFlags = NativePresentDiagFlags.None,
    uint RawSyncInterval = 0,
    double AvgScanoutIntervalMs = 0.0)
{
    public FrameInstrumentationReport BuildInstrumentationReport(
        NativeGraphicsApi graphicsApi,
        DateTimeOffset? evaluatedAtUtc = null,
        TimeSpan? staleThreshold = null)
    {
        TimeSpan maxAge = staleThreshold ?? TimeSpan.FromSeconds(5);
        MeasurementFreshness frameFreshness = MeasurementFreshness.Fresh;
        if (SampledAtUtc.HasValue && evaluatedAtUtc.HasValue)
        {
            frameFreshness = (evaluatedAtUtc.Value - SampledAtUtc.Value) > maxAge
                ? MeasurementFreshness.Stale
                : MeasurementFreshness.Fresh;
        }

        double cpuWorkCandidate = AvgWorkTimeMs > 0 ? AvgWorkTimeMs : LastWorkTimeMs;
        bool hasValidCpuWork = double.IsFinite(cpuWorkCandidate) && cpuWorkCandidate > 0.0;
        var cpuWork = new MetricMeasurement(
            Value: hasValidCpuWork ? cpuWorkCandidate : null,
            Unit: "ms",
            Source: "Native Present boundary (CPU frame work)",
            Status: hasValidCpuWork ? InstrumentationStatus.Available : InstrumentationStatus.Unavailable,
            Freshness: hasValidCpuWork ? frameFreshness : MeasurementFreshness.Unavailable,
            SampledAtUtc: SampledAtUtc);

        InstrumentationStatus resolvedGpuExecStatus = GpuExecutionStatus;
        double? resolvedGpuExecValue = null;
        string? gpuExecNote = null;
        if (resolvedGpuExecStatus == InstrumentationStatus.Available)
        {
            if (GpuExecutionTimeMs.HasValue && double.IsFinite(GpuExecutionTimeMs.Value) && GpuExecutionTimeMs.Value > 0.0)
            {
                resolvedGpuExecValue = GpuExecutionTimeMs.Value;
            }
            else
            {
                resolvedGpuExecStatus = InstrumentationStatus.InvalidSample;
                gpuExecNote = "Timestamp sample was missing, non-finite, or non-positive.";
            }
        }
        else if (resolvedGpuExecStatus == InstrumentationStatus.NotInstrumented &&
                 graphicsApi is NativeGraphicsApi.Vulkan or NativeGraphicsApi.OpenGL)
        {
            resolvedGpuExecStatus = InstrumentationStatus.Unsupported;
            gpuExecNote = $"{graphicsApi} GPU timestamp queries are not instrumented.";
        }

        var gpuExecution = new MetricMeasurement(
            Value: resolvedGpuExecValue,
            Unit: "ms",
            Source: "GPU timestamp query",
            Status: resolvedGpuExecStatus,
            Freshness: resolvedGpuExecValue.HasValue ? frameFreshness : MeasurementFreshness.Unavailable,
            SampledAtUtc: SampledAtUtc,
            Note: gpuExecNote);

        InstrumentationStatus resolvedGpuWaitStatus = GpuWaitStatus;
        double? resolvedGpuWaitValue = null;
        string? gpuWaitNote = null;
        if (resolvedGpuWaitStatus == InstrumentationStatus.Available ||
            (resolvedGpuWaitStatus == InstrumentationStatus.NotInstrumented && GpuWaitTimeMs > 0.0))
        {
            if (double.IsFinite(GpuWaitTimeMs) && GpuWaitTimeMs >= 0.0)
            {
                resolvedGpuWaitStatus = InstrumentationStatus.Available;
                resolvedGpuWaitValue = GpuWaitTimeMs;
            }
            else
            {
                resolvedGpuWaitStatus = InstrumentationStatus.InvalidSample;
                gpuWaitNote = "GPU completion wait duration was non-finite or negative.";
            }
        }

        var gpuWait = new MetricMeasurement(
            Value: resolvedGpuWaitValue,
            Unit: "ms",
            Source: "Native GPU completion wait",
            Status: resolvedGpuWaitStatus,
            Freshness: resolvedGpuWaitValue.HasValue ? frameFreshness : MeasurementFreshness.Unavailable,
            SampledAtUtc: SampledAtUtc,
            Note: gpuWaitNote ?? "Fence/query wait time includes queueing and synchronization; it is not GPU execution time.");

        InstrumentationStatus resolvedScanoutStatus = ScanoutStatus;
        double? resolvedScanoutValue = null;
        string? scanoutNote = null;
        if (resolvedScanoutStatus == InstrumentationStatus.Available ||
            (resolvedScanoutStatus == InstrumentationStatus.NotInstrumented && (ScanoutJitterMs > 0.0 || ScanoutJudderCount > 0)))
        {
            if (double.IsFinite(ScanoutJitterMs) && ScanoutJitterMs >= 0.0)
            {
                resolvedScanoutStatus = InstrumentationStatus.Available;
                resolvedScanoutValue = ScanoutJitterMs;
            }
            else
            {
                resolvedScanoutStatus = InstrumentationStatus.InvalidSample;
                scanoutNote = "Scanout jitter value was non-finite or negative.";
            }
        }
        else if (resolvedScanoutStatus == InstrumentationStatus.NotInstrumented &&
                 graphicsApi is NativeGraphicsApi.Vulkan or NativeGraphicsApi.OpenGL)
        {
            resolvedScanoutStatus = InstrumentationStatus.Unsupported;
            scanoutNote = $"DXGI frame statistics are unavailable for {graphicsApi}.";
        }

        var scanoutJitter = new MetricMeasurement(
            Value: resolvedScanoutValue,
            Unit: "ms",
            Source: "DXGI frame statistics",
            Status: resolvedScanoutStatus,
            Freshness: resolvedScanoutValue.HasValue ? frameFreshness : MeasurementFreshness.Unavailable,
            SampledAtUtc: SampledAtUtc,
            Note: scanoutNote);

        return new FrameInstrumentationReport(
            GraphicsApi: graphicsApi,
            CpuWorkTime: cpuWork,
            GpuExecutionTime: gpuExecution,
            GpuWaitTime: gpuWait,
            ScanoutJitter: scanoutJitter);
    }
}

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
    DateTimeOffset SampledAtUtc,
    double SamplingIntervalMs = 0.0,
    InstrumentationStatus GpuUtilizationStatus = InstrumentationStatus.Unavailable,
    InstrumentationStatus VramUsageStatus = InstrumentationStatus.Unavailable)
{
    public (MeasurementFreshness Freshness, double? AgeMs) EvaluateFreshness(
        DateTimeOffset evaluatedAtUtc,
        TimeSpan? maxAge = null)
    {
        if (SampledAtUtc == default)
        {
            return (MeasurementFreshness.Unknown, null);
        }

        TimeSpan threshold = maxAge ?? TimeSpan.FromSeconds(5);
        double ageMs = Math.Max(0.0, (evaluatedAtUtc - SampledAtUtc).TotalMilliseconds);
        MeasurementFreshness freshness = ageMs > threshold.TotalMilliseconds
            ? MeasurementFreshness.Stale
            : MeasurementFreshness.Fresh;
        return (freshness, ageMs);
    }
}

public enum DiagnosisConfidence
{
    Unknown = 0,
    Low = 1,
    Medium = 2,
    High = 3
}

public sealed record DiagnosisEvidence(
    string Metric,
    double? ObservedValue,
    string Unit,
    string Source,
    string Interpretation);

public sealed record StabilityDiagnosisDetails(
    DiagnosisConfidence Confidence,
    IReadOnlyList<DiagnosisEvidence> Evidence,
    DateTimeOffset WindowStartedAtUtc,
    DateTimeOffset WindowEndedAtUtc,
    string? DataQualityNote);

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
    DateTimeOffset EvaluatedAtUtc,
    FrameInstrumentationReport? Instrumentation = null,
    MeasurementFreshness SystemTelemetryFreshness = MeasurementFreshness.Unavailable,
    double? SystemTelemetryAgeMs = null,
    StabilityDiagnosisDetails? Details = null);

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
    bool AudioSwitchRequested,
    bool? VrrCurrentlyEnabled = null,
    NativePacingMode PacingMode = NativePacingMode.HybridWait,
    bool AllowTearingRequested = false,
    bool GpuFencePacingRequested = false);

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
    SessionDiagnosticMetadata? Metadata = null,
    FrameStabilitySnapshot? LastFrameSnapshot = null)
{
    public TimeSpan Duration => EndedAtUtc >= StartedAtUtc ? EndedAtUtc - StartedAtUtc : TimeSpan.Zero;
}

public readonly record struct CpuCoreInfo(
    uint Id,
    ushort Group,
    byte LogicalProcessorIndex,
    byte EfficiencyClass);
