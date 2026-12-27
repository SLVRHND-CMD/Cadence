using Cadence.Models;

namespace Cadence.Services;

public sealed class BottleneckAnalyzer
{
    private const int RollingWindowCapacity = 10;
    private const int WorkMedianWindowCapacity = 12;
    private const int WarmupMinSamples = 3;
    private const ulong WarmupMinFrames = 30;
    public static readonly TimeSpan StaleSystemSampleThreshold = TimeSpan.FromSeconds(5);

    private readonly record struct TickSample(
        ulong DeltaFrames,
        uint DeltaHitches,
        uint DeltaOverruns);

    private readonly Queue<TickSample> _recentWindow = new();
    private readonly Queue<DateTimeOffset> _windowTimestamps = new();
    private readonly Queue<double> _recentWorkMs = new();
    private readonly Dictionary<StabilityVerdict, int> _verdictCounts = [];

    private ulong _lastFrameCount;
    private uint _lastHitchCount;
    private uint _lastOverrunCount;
    private uint _lastScanoutJudderCount;
    private bool _hasBaseline;

    private ulong _totalFrames;
    private ulong _totalOverruns;
    private uint _totalHitches;
    private double _workTimeSumMs;
    private double _onePctLowSumFps;
    private int _sampleCount;
    private StabilityVerdict _lastVerdict = StabilityVerdict.Unknown;

    public double CurrentOverrunRatio { get; private set; }
    public uint LastDeltaHitches { get; private set; }
    public uint LastDeltaScanoutJudder { get; private set; }
    public bool LastSampleWasShaderSpike { get; private set; }

    public void Reset()
    {
        _recentWindow.Clear();
        _windowTimestamps.Clear();
        _recentWorkMs.Clear();
        _verdictCounts.Clear();
        _lastFrameCount = 0;
        _lastHitchCount = 0;
        _lastOverrunCount = 0;
        _lastScanoutJudderCount = 0;
        _hasBaseline = false;
        _totalFrames = 0;
        _totalOverruns = 0;
        _totalHitches = 0;
        _workTimeSumMs = 0;
        _onePctLowSumFps = 0;
        _sampleCount = 0;
        _lastVerdict = StabilityVerdict.Unknown;
        CurrentOverrunRatio = 0.0;
        LastDeltaHitches = 0;
        LastDeltaScanoutJudder = 0;
        LastSampleWasShaderSpike = false;
    }

    public StabilityDiagnosis Evaluate(
        FrameStabilitySnapshot frame,
        SystemTelemetrySample? system,
        int targetFps,
        StabilityOptimizationFlags activeOptimizations,
        DateTimeOffset? evaluatedAtUtc = null,
        NativeGraphicsApi graphicsApi = NativeGraphicsApi.Unknown)
    {
        DateTimeOffset timestamp = evaluatedAtUtc ?? DateTimeOffset.UtcNow;
        FrameInstrumentationReport instrumentation = frame.BuildInstrumentationReport(
            graphicsApi,
            timestamp,
            StaleSystemSampleThreshold);
        (MeasurementFreshness systemFreshness, double? systemAgeMs) = system is null
            ? (MeasurementFreshness.Unavailable, (double?)null)
            : system.EvaluateFreshness(timestamp, StaleSystemSampleThreshold);
        SystemTelemetrySample? classificationSystem = systemFreshness == MeasurementFreshness.Stale
            ? null
            : system;

        ulong deltaFrames = 0;
        uint deltaHitches = 0;
        uint deltaOverruns = 0;
        uint deltaScanoutJudder = 0;

        if (!_hasBaseline || frame.FrameCount < _lastFrameCount)
        {
            _hasBaseline = true;
            deltaFrames = frame.FrameCount;
            deltaHitches = frame.HitchCount;
            deltaOverruns = frame.BudgetOverrunCount;
            deltaScanoutJudder = frame.ScanoutJudderCount;
        }
        else
        {
            deltaFrames = frame.FrameCount - _lastFrameCount;
            deltaHitches = frame.HitchCount >= _lastHitchCount ? frame.HitchCount - _lastHitchCount : frame.HitchCount;
            deltaOverruns = frame.BudgetOverrunCount >= _lastOverrunCount ? frame.BudgetOverrunCount - _lastOverrunCount : frame.BudgetOverrunCount;
            deltaScanoutJudder = frame.ScanoutJudderCount >= _lastScanoutJudderCount
                ? frame.ScanoutJudderCount - _lastScanoutJudderCount
                : frame.ScanoutJudderCount;
        }

        _lastFrameCount = frame.FrameCount;
        _lastHitchCount = frame.HitchCount;
        _lastOverrunCount = frame.BudgetOverrunCount;
        _lastScanoutJudderCount = frame.ScanoutJudderCount;

        LastDeltaHitches = deltaHitches;
        LastDeltaScanoutJudder = deltaScanoutJudder;
        LastSampleWasShaderSpike = false;
        _totalFrames += deltaFrames;
        _totalOverruns += deltaOverruns;
        _totalHitches += deltaHitches;

        _recentWindow.Enqueue(new TickSample(deltaFrames, deltaHitches, deltaOverruns));
        _windowTimestamps.Enqueue(timestamp);
        while (_recentWindow.Count > RollingWindowCapacity)
        {
            _recentWindow.Dequeue();
        }
        while (_windowTimestamps.Count > RollingWindowCapacity)
        {
            _windowTimestamps.Dequeue();
        }
        DateTimeOffset windowStart = _windowTimestamps.Count > 0 ? _windowTimestamps.Peek() : timestamp;

        ulong recentFrames = 0;
        uint recentHitches = 0;
        uint recentOverruns = 0;
        foreach (TickSample item in _recentWindow)
        {
            recentFrames += item.DeltaFrames;
            recentHitches += item.DeltaHitches;
            recentOverruns += item.DeltaOverruns;
        }

        double overrunRatio = recentFrames > 0 ? (double)recentOverruns / recentFrames : 0.0;
        CurrentOverrunRatio = overrunRatio;

        double workMs = frame.AvgWorkTimeMs > 0 ? frame.AvgWorkTimeMs : frame.LastWorkTimeMs;
        if (workMs > 0)
        {
            _recentWorkMs.Enqueue(workMs);
            while (_recentWorkMs.Count > WorkMedianWindowCapacity)
            {
                _recentWorkMs.Dequeue();
            }
        }
        double medianWorkMs = ComputeMedianWorkMs(workMs);
        double onBudgetPct = _totalFrames > 0
            ? Math.Clamp((1.0 - ((double)_totalOverruns / _totalFrames)) * 100.0, 0.0, 100.0)
            : 100.0;

        _sampleCount++;
        if (workMs > 0)
        {
            _workTimeSumMs += workMs;
        }
        if (frame.OnePercentLowFps > 0)
        {
            _onePctLowSumFps += frame.OnePercentLowFps;
        }

        if (_sampleCount < WarmupMinSamples || frame.FrameCount < WarmupMinFrames)
        {
            _lastVerdict = StabilityVerdict.Unknown;
            var warmupDetails = new StabilityDiagnosisDetails(
                Confidence: DiagnosisConfidence.Unknown,
                Evidence:
                [
                    new DiagnosisEvidence(
                        "FrameCount",
                        frame.FrameCount,
                        "frames",
                        "Native Present boundary",
                        $"Collected {frame.FrameCount}/{WarmupMinFrames} baseline frames ({_sampleCount}/{WarmupMinSamples} samples).")
                ],
                WindowStartedAtUtc: windowStart,
                WindowEndedAtUtc: timestamp,
                DataQualityNote: "Warm-up: collecting baseline frames before classifying.");

            return new StabilityDiagnosis(
                Verdict: StabilityVerdict.Unknown,
                Headline: "Analyzing frame pacing...",
                Detail: $"Collecting baseline samples ({frame.FrameCount}/{WarmupMinFrames} frames).",
                Recommendation: "Keep playing normally for a few seconds.",
                RecommendedTargetFps: null,
                CulpritProcessName: null,
                ActiveOptimizations: activeOptimizations,
                OnBudgetPercent: Math.Round(onBudgetPct, 1),
                SessionHitchCount: _totalHitches,
                LatestFrame: frame,
                LatestSystem: system,
                EvaluatedAtUtc: timestamp,
                Instrumentation: instrumentation,
                SystemTelemetryFreshness: systemFreshness,
                SystemTelemetryAgeMs: systemAgeMs,
                Details: warmupDetails);
        }

        double budgetMs = targetFps > 0 ? 1000.0 / targetFps : 0.0;
        double jitterThresholdMs = budgetMs > 0 ? Math.Max(1.5, budgetMs * 0.08) : 2.5;
        double scanoutJitterThresholdMs = budgetMs > 0 ? Math.Max(2.0, budgetMs * 0.10) : 3.0;
        bool workWithinBudget = budgetMs <= 0 || workMs <= budgetMs * 0.95;
        bool scanoutDrifting = workWithinBudget &&
                               (frame.ScanoutJitterMs >= scanoutJitterThresholdMs || deltaScanoutJudder >= 2);
        bool isTransientShaderSpike = budgetMs > 0 &&
                                      deltaHitches is > 0 and <= 2 &&
                                      medianWorkMs > 0 &&
                                      medianWorkMs <= budgetMs * 0.85 &&
                                      overrunRatio < 0.08;

        StabilityVerdict verdict;
        string headline;
        string detail;
        string recommendation;
        int? recommendedFps = null;
        string? culprit = null;
        DiagnosisConfidence confidence;
        List<DiagnosisEvidence> evidence = [];

        if (instrumentation.CpuWorkTime.HasValidValue)
        {
            evidence.Add(new DiagnosisEvidence(
                "CpuWorkTime",
                Math.Round(instrumentation.CpuWorkTime.Value!.Value, 2),
                "ms",
                instrumentation.CpuWorkTime.Source,
                budgetMs > 0
                    ? $"Frame work vs {budgetMs:0.0} ms target budget."
                    : "Observed CPU frame work time around Present boundary."));
        }
        if (instrumentation.GpuExecutionTime.HasValidValue)
        {
            evidence.Add(new DiagnosisEvidence(
                "GpuExecutionTime",
                Math.Round(instrumentation.GpuExecutionTime.Value!.Value, 2),
                "ms",
                instrumentation.GpuExecutionTime.Source,
                "Measured per-frame GPU execution duration."));
        }
        if (instrumentation.GpuWaitTime.HasValidValue)
        {
            evidence.Add(new DiagnosisEvidence(
                "GpuWaitTime",
                Math.Round(instrumentation.GpuWaitTime.Value!.Value, 2),
                "ms",
                instrumentation.GpuWaitTime.Source,
                "Fence/query wait time (includes queueing/sync; distinct from GPU execution time)."));
        }

        evidence.Add(new DiagnosisEvidence(
            "OverrunRatio",
            Math.Round(overrunRatio * 100.0, 1),
            "%",
            "Native Present boundary",
            $"{recentOverruns} budget overrun(s) across {recentFrames} recent frame(s)."));
        evidence.Add(new DiagnosisEvidence(
            "HitchCount",
            recentHitches,
            "events",
            "Native Present boundary",
            $"{recentHitches} hitch(es) in the rolling window ({deltaHitches} in latest sample)."));
        evidence.Add(new DiagnosisEvidence(
            "JitterMs",
            Math.Round(frame.JitterMs, 2),
            "ms",
            "Native Present boundary",
            $"Frame-time jitter MAD vs {jitterThresholdMs:0.0} ms threshold."));

        if (classificationSystem is { TopBackgroundProcessCpuPercent: >= 12.0 } &&
            !string.IsNullOrWhiteSpace(classificationSystem.TopBackgroundProcessName) &&
            (recentHitches > 1 || overrunRatio >= 0.08 || frame.JitterMs >= jitterThresholdMs || !workWithinBudget || scanoutDrifting))
        {
            verdict = StabilityVerdict.BackgroundInterference;
            culprit = classificationSystem.TopBackgroundProcessName;
            headline = $"Background CPU hog: {culprit}";
            detail = $"{culprit} is consuming {classificationSystem.TopBackgroundProcessCpuPercent:0.0}% total CPU alongside {recentHitches} hitch(es).";
            recommendation = !activeOptimizations.HasFlag(StabilityOptimizationFlags.ProcessPriorityBoosted)
                ? $"Enable 'Optimize CPU scheduling' or close/pause {culprit}."
                : $"Close or pause {culprit} (e.g., Windows Defender scan, browser video, or launcher update) to stop stutters.";
            confidence = (recentHitches > 1 || overrunRatio >= 0.08 || !workWithinBudget)
                ? DiagnosisConfidence.High
                : DiagnosisConfidence.Medium;
            evidence.Add(new DiagnosisEvidence(
                "TopBackgroundProcessCpuPercent",
                Math.Round(classificationSystem.TopBackgroundProcessCpuPercent, 1),
                "%",
                "Windows process telemetry",
                $"{culprit} exceeded the 12% background CPU threshold."));
        }
        else if (classificationSystem is not null &&
                 ((classificationSystem.VramUsagePercent >= 93.0) ||
                  (classificationSystem.RamUsagePercent >= 92.0) ||
                  (classificationSystem.AvailableRamMb > 0 && classificationSystem.AvailableRamMb < 1024) ||
                  (classificationSystem.TargetPageFaultsPerSec >= 4000 && recentHitches >= 1)) &&
                 (recentHitches > 1 || overrunRatio >= 0.08 || frame.JitterMs >= jitterThresholdMs || !workWithinBudget || scanoutDrifting))
        {
            verdict = StabilityVerdict.MemoryOrPagingHitch;
            bool vramHigh = classificationSystem.VramUsagePercent >= 93.0;
            headline = vramHigh ? "VRAM saturation hitch" : "RAM / paging hitch";
            detail = vramHigh
                ? $"Dedicated VRAM is at {classificationSystem.VramUsagePercent:0.0}% with {recentHitches} hitch(es)."
                : $"System RAM is {classificationSystem.RamUsagePercent:0.0}% ({classificationSystem.AvailableRamMb} MB free, {classificationSystem.TargetPageFaultsPerSec:0}/s page faults).";
            recommendation = vramHigh
                ? "Lower texture quality or disable high-VRAM features so assets stay resident on GPU."
                : "Close memory-heavy background apps (browsers, launchers) to avoid disk paging stalls.";
            bool severeMemory = classificationSystem.VramUsagePercent >= 93.0 ||
                                classificationSystem.RamUsagePercent >= 92.0 ||
                                (classificationSystem.AvailableRamMb > 0 && classificationSystem.AvailableRamMb < 1024);
            confidence = severeMemory && (recentHitches > 1 || overrunRatio >= 0.08 || !workWithinBudget)
                ? DiagnosisConfidence.High
                : DiagnosisConfidence.Medium;
            if (classificationSystem.VramUsagePercent.HasValue)
            {
                evidence.Add(new DiagnosisEvidence(
                    "VramUsagePercent",
                    Math.Round(classificationSystem.VramUsagePercent.Value, 1),
                    "%",
                    "Windows PDH GPU telemetry",
                    "Periodic dedicated VRAM usage snapshot."));
            }
            evidence.Add(new DiagnosisEvidence(
                "RamUsagePercent",
                Math.Round(classificationSystem.RamUsagePercent, 1),
                "%",
                "Windows memory telemetry",
                $"{classificationSystem.AvailableRamMb} MB available RAM."));
            evidence.Add(new DiagnosisEvidence(
                "TargetPageFaultsPerSec",
                Math.Round(classificationSystem.TargetPageFaultsPerSec, 0),
                "/s",
                "Windows process telemetry",
                "Target process page-fault rate."));
        }
        else if (scanoutDrifting)
        {
            verdict = StabilityVerdict.ScanoutCadenceDrift;
            headline = "Physical scanout cadence drift";
            detail = $"CPU frame work fits budget ({workMs:0.0} ms), but display scanout jitter is {frame.ScanoutJitterMs:0.0} ms ({deltaScanoutJudder} judder event(s), SyncInterval {frame.ActiveSyncInterval}).";
            recommendation = "Enable GPU-Synced Pacing, turn off in-game V-Sync in VRR mode, launch through Cadence so swapchain flags attach, or try Fixed 120 Hz lock.";
            confidence = (frame.ScanoutJitterMs >= scanoutJitterThresholdMs && deltaScanoutJudder >= 2)
                ? DiagnosisConfidence.High
                : DiagnosisConfidence.Medium;
            evidence.Add(new DiagnosisEvidence(
                "ScanoutJitterMs",
                Math.Round(frame.ScanoutJitterMs, 2),
                "ms",
                instrumentation.ScanoutJitter.Source,
                $"Display scanout jitter vs {scanoutJitterThresholdMs:0.0} ms threshold."));
            evidence.Add(new DiagnosisEvidence(
                "ScanoutJudderDelta",
                deltaScanoutJudder,
                "events",
                instrumentation.ScanoutJitter.Source,
                $"Observed {deltaScanoutJudder} scanout judder event(s) in latest sample."));
        }
        else if (isTransientShaderSpike)
        {
            LastSampleWasShaderSpike = true;
            verdict = StabilityVerdict.Stable;
            headline = "Stable frame pacing";
            detail = $"Transient shader/traversal spike filtered ({deltaHitches} hitch(es), median work {medianWorkMs:0.0} ms inside {budgetMs:0.0} ms budget).";
            recommendation = "No tier change needed.";
            confidence = DiagnosisConfidence.Medium;
            evidence.Add(new DiagnosisEvidence(
                "MedianWorkTimeMs",
                Math.Round(medianWorkMs, 2),
                "ms",
                "Native Present boundary",
                $"Filtered {deltaHitches} isolated hitch(es); median work remains inside {budgetMs:0.0} ms budget."));
        }
        else if (recentHitches <= 1 &&
                 overrunRatio < 0.08 &&
                 frame.JitterMs < jitterThresholdMs &&
                 workWithinBudget)
        {
            verdict = StabilityVerdict.Stable;
            headline = "Stable frame pacing";
            detail = budgetMs > 0
                ? $"Render work {workMs:0.0} ms fits cleanly inside the {budgetMs:0.0} ms target ({frame.HeadroomPercent:0}% headroom)."
                : $"Uncapped work {workMs:0.0} ms with low jitter ({frame.JitterMs:0.0} ms MAD) and 1% low {frame.OnePercentLowFps:0.0} FPS.";
            recommendation = "No changes needed.";
            confidence = (_recentWindow.Count >= 5 && recentFrames >= 120 && systemFreshness != MeasurementFreshness.Stale)
                ? DiagnosisConfidence.High
                : (_recentWindow.Count >= 3 ? DiagnosisConfidence.Medium : DiagnosisConfidence.Low);
        }
        else if (classificationSystem is not null &&
                 (classificationSystem.TargetPeakThreadCpuPercent >= 88.0 || classificationSystem.SystemCpuPercent >= 90.0) &&
                 (classificationSystem.GpuUtilizationPercent is null || classificationSystem.GpuUtilizationPercent < 92.0))
        {
            verdict = StabilityVerdict.CpuBound;
            headline = "CPU thread bottleneck";
            detail = $"Main game thread peaked at {classificationSystem.TargetPeakThreadCpuPercent:0.0}% (system CPU {classificationSystem.SystemCpuPercent:0.0}%) while missing frame deadlines.";
            recommendedFps = ComputeSustainableTargetFps(targetFps, workMs);
            recommendation = !activeOptimizations.HasFlag(StabilityOptimizationFlags.CpuAffinityOptimized) &&
                             !activeOptimizations.HasFlag(StabilityOptimizationFlags.ProcessPriorityBoosted)
                ? "Enable 'Optimize CPU scheduling' (P-core affinity + AboveNormal priority) or reduce CPU-heavy settings (crowds, physics, draw distance)."
                : (recommendedFps.HasValue
                    ? $"Try stepping target to {recommendedFps.Value} FPS or lowering CPU-heavy settings (geometry, physics, NPCs)."
                    : "Lower CPU-heavy settings (physics, NPC density, draw distance).");
            confidence = (classificationSystem.GpuUtilizationPercent.HasValue && (overrunRatio >= 0.08 || !workWithinBudget))
                ? DiagnosisConfidence.High
                : DiagnosisConfidence.Medium;
            evidence.Add(new DiagnosisEvidence(
                "TargetPeakThreadCpuPercent",
                Math.Round(classificationSystem.TargetPeakThreadCpuPercent, 1),
                "%",
                "Windows process telemetry",
                "Peak game-thread CPU saturation proxy."));
            evidence.Add(new DiagnosisEvidence(
                "SystemCpuPercent",
                Math.Round(classificationSystem.SystemCpuPercent, 1),
                "%",
                "Windows system telemetry",
                "Overall system CPU utilization."));
            if (classificationSystem.GpuUtilizationPercent.HasValue)
            {
                evidence.Add(new DiagnosisEvidence(
                    "GpuUtilizationPercent",
                    Math.Round(classificationSystem.GpuUtilizationPercent.Value, 1),
                    "%",
                    "Windows PDH GPU telemetry",
                    "Periodic GPU 3D load remained below saturation threshold."));
            }
        }
        else if ((classificationSystem?.GpuUtilizationPercent >= 92.0) ||
                 (budgetMs > 0 && workMs > budgetMs * 0.96 && (classificationSystem is null || classificationSystem.TargetPeakThreadCpuPercent < 85.0)))
        {
            verdict = StabilityVerdict.GpuBound;
            recommendedFps = ComputeSustainableTargetFps(targetFps, workMs);
            headline = "GPU budget overrun";
            string gpuText = classificationSystem?.GpuUtilizationPercent.HasValue == true
                ? $" (GPU 3D load {classificationSystem.GpuUtilizationPercent.Value:0.0}%)"
                : string.Empty;
            detail = budgetMs > 0
                ? $"Frame work ({workMs:0.0} ms) exceeds the {budgetMs:0.0} ms budget{gpuText} — {overrunRatio * 100.0:0}% overruns."
                : $"GPU is saturated at {classificationSystem?.GpuUtilizationPercent ?? 95:0.0}% with {workMs:0.0} ms average work.";
            recommendation = recommendedFps.HasValue
                ? $"Step down to {recommendedFps.Value} FPS (or enable Smart Auto-Tier / in-game upscaling) for flat frame pacing."
                : "Enable upscaling or lower GPU-heavy settings (volumetrics, shadows, reflection MSAA).";
            bool hasValidGpuExecOverBudget = instrumentation.GpuExecutionTime.HasValidValue &&
                                             budgetMs > 0 &&
                                             instrumentation.GpuExecutionTime.Value!.Value >= budgetMs * 0.90;
            bool hasFreshGpuLoad = classificationSystem?.GpuUtilizationPercent is >= 92.0;
            confidence = (hasValidGpuExecOverBudget ||
                          (!workWithinBudget && hasFreshGpuLoad && (classificationSystem?.TargetPeakThreadCpuPercent ?? 0.0) < 85.0))
                ? DiagnosisConfidence.High
                : ((hasFreshGpuLoad || (!workWithinBudget && classificationSystem is not null))
                    ? DiagnosisConfidence.Medium
                    : DiagnosisConfidence.Low);
            if (classificationSystem?.GpuUtilizationPercent is double gpuLoad)
            {
                evidence.Add(new DiagnosisEvidence(
                    "GpuUtilizationPercent",
                    Math.Round(gpuLoad, 1),
                    "%",
                    "Windows PDH GPU telemetry",
                    "Periodic GPU 3D engine activity (coarse trend, not per-frame timing)."));
            }
        }
        else
        {
            verdict = StabilityVerdict.PacingJitter;
            if (classificationSystem?.IsPowerSaverPlanActive == true)
            {
                headline = "Power Saver throttling jitter";
                detail = $"Windows Power Saver plan is active; frame-time jitter is {frame.JitterMs:0.0} ms with {recentHitches} hitch(es).";
                recommendation = "Switch Windows Power Plan to Balanced or High Performance.";
                confidence = DiagnosisConfidence.High;
                evidence.Add(new DiagnosisEvidence(
                    "PowerSaverPlanActive",
                    1,
                    "flag",
                    "Windows power plan",
                    "Windows Power Saver plan is currently active."));
            }
            else
            {
                headline = "Frame-pacing / engine jitter";
                detail = $"Jitter {frame.JitterMs:0.0} ms (1% low {frame.OnePercentLowFps:0.0} FPS, {recentHitches} hitch(es)) despite average headroom.";
                recommendation = "Try 'Max Smoothness (BusyWait)' pacing or disable overlapping overlays/background capture tools.";
                confidence = classificationSystem is not null ? DiagnosisConfidence.Medium : DiagnosisConfidence.Low;
            }
        }

        List<string> notes = [];
        if (systemFreshness == MeasurementFreshness.Stale)
        {
            notes.Add("System telemetry sample is stale and was excluded from bottleneck classification.");
        }
        else if (system is null)
        {
            notes.Add("System telemetry unavailable; classification relies on native frame timing only.");
        }
        if (verdict == StabilityVerdict.GpuBound && !instrumentation.GpuExecutionTime.HasValidValue)
        {
            notes.Add("Per-frame GPU execution timing is not instrumented; GPU-bound verdict is inferred from frame work time and/or periodic GPU utilization.");
        }
        string? dataQualityNote = notes.Count > 0 ? string.Join(" ", notes) : null;

        var details = new StabilityDiagnosisDetails(
            Confidence: confidence,
            Evidence: evidence,
            WindowStartedAtUtc: windowStart,
            WindowEndedAtUtc: timestamp,
            DataQualityNote: dataQualityNote);

        _verdictCounts[verdict] = _verdictCounts.GetValueOrDefault(verdict) + 1;
        _lastVerdict = verdict;

        return new StabilityDiagnosis(
            Verdict: verdict,
            Headline: headline,
            Detail: detail,
            Recommendation: recommendation,
            RecommendedTargetFps: recommendedFps,
            CulpritProcessName: culprit,
            ActiveOptimizations: activeOptimizations,
            OnBudgetPercent: Math.Round(onBudgetPct, 1),
            SessionHitchCount: _totalHitches,
            LatestFrame: frame,
            LatestSystem: system,
            EvaluatedAtUtc: timestamp,
            Instrumentation: instrumentation,
            SystemTelemetryFreshness: systemFreshness,
            SystemTelemetryAgeMs: systemAgeMs,
            Details: details);
    }

    private double ComputeMedianWorkMs(double fallback)
    {
        if (_recentWorkMs.Count == 0)
        {
            return fallback;
        }

        double[] sorted = _recentWorkMs.ToArray();
        Array.Sort(sorted);
        int mid = sorted.Length / 2;
        return (sorted.Length & 1) == 1
            ? sorted[mid]
            : (sorted[mid - 1] + sorted[mid]) * 0.5;
    }

    public SessionHealthSummary BuildSessionSummary(
        string gameDisplayName,
        string exeName,
        NativeGraphicsApi api,
        DateTimeOffset startedAtUtc,
        DateTimeOffset endedAtUtc,
        StabilityOptimizationFlags appliedOptimizations)
    {
        double onBudget = _totalFrames > 0
            ? Math.Clamp((1.0 - ((double)_totalOverruns / _totalFrames)) * 100.0, 0.0, 100.0)
            : 100.0;
        double avgWork = _sampleCount > 0 ? _workTimeSumMs / _sampleCount : 0.0;
        double avgOnePctLow = _sampleCount > 0 ? _onePctLowSumFps / _sampleCount : 0.0;

        StabilityVerdict dominant = _lastVerdict;
        if (_verdictCounts.Count > 0)
        {
            // Prefer dominant non-Stable bottleneck if it accounted for at least 25% of classified samples.
            int totalClassified = _verdictCounts.Values.Sum();
            KeyValuePair<StabilityVerdict, int>? topIssue = _verdictCounts
                .Where(kv => kv.Key != StabilityVerdict.Stable && kv.Key != StabilityVerdict.Unknown)
                .OrderByDescending(kv => kv.Value)
                .Cast<KeyValuePair<StabilityVerdict, int>?>()
                .FirstOrDefault();

            dominant = topIssue.HasValue && topIssue.Value.Value * 4 >= totalClassified
                ? topIssue.Value.Key
                : _verdictCounts.OrderByDescending(kv => kv.Value).First().Key;
        }

        string summaryText = dominant switch
        {
            StabilityVerdict.Stable => $"Smooth session: {onBudget:0.0}% on-budget, {_totalHitches} hitch(es), avg work {avgWork:0.0} ms.",
            StabilityVerdict.GpuBound => $"GPU-limited: {onBudget:0.0}% on-budget (avg work {avgWork:0.0} ms, 1% low {avgOnePctLow:0.0} FPS).",
            StabilityVerdict.CpuBound => $"CPU thread bottleneck: {onBudget:0.0}% on-budget, {_totalHitches} hitch(es).",
            StabilityVerdict.BackgroundInterference => $"Background CPU interference detected ({_totalHitches} hitch(es)).",
            StabilityVerdict.MemoryOrPagingHitch => $"Memory/VRAM paging stalls detected ({_totalHitches} hitch(es)).",
            StabilityVerdict.PacingJitter => $"Inconsistent frame pacing ({_totalHitches} hitch(es), {onBudget:0.0}% on-budget).",
            _ => $"Session ended ({_totalHitches} hitch(es), avg work {avgWork:0.0} ms)."
        };

        string recommendation = dominant switch
        {
            StabilityVerdict.GpuBound when avgWork > 17.5 && avgWork <= 24.0 =>
                "Consider 40 FPS (Balanced) or enabling Smart Auto-Tier for locked frame pacing.",
            StabilityVerdict.GpuBound when avgWork > 24.0 =>
                "Consider 30 FPS (Cinematic) or lowering GPU settings / enabling upscaling.",
            StabilityVerdict.CpuBound =>
                "Enable 'Optimize CPU scheduling' (P-core affinity + AboveNormal priority) or trim CPU settings.",
            StabilityVerdict.BackgroundInterference =>
                "Pause heavy background apps (AV scans, browsers, updaters) before launching.",
            StabilityVerdict.MemoryOrPagingHitch =>
                "Lower texture pool/VRAM load or close background apps before launching.",
            StabilityVerdict.PacingJitter =>
                "Try 'Max Smoothness (BusyWait)' pacing and verify Windows Power Plan is Balanced/High Performance.",
            _ => "Current settings kept frame pacing healthy."
        };

        return new SessionHealthSummary(
            GameDisplayName: gameDisplayName,
            ExeName: exeName,
            GraphicsApi: api,
            StartedAtUtc: startedAtUtc,
            EndedAtUtc: endedAtUtc,
            OnBudgetPercent: Math.Round(onBudget, 1),
            TotalHitches: _totalHitches,
            AvgWorkTimeMs: Math.Round(avgWork, 2),
            AvgOnePercentLowFps: Math.Round(avgOnePctLow, 1),
            DominantVerdict: dominant,
            SummaryText: summaryText,
            RecommendationText: recommendation,
            AppliedOptimizations: appliedOptimizations);
    }

    private static int? ComputeSustainableTargetFps(int currentTargetFps, double workMs)
    {
        if (workMs <= 0)
        {
            return null;
        }

        if ((currentTargetFps == 0 || currentTargetFps > 40) && workMs <= 24.0)
        {
            return 40;
        }

        if ((currentTargetFps == 0 || currentTargetFps > 30) && workMs <= 32.5)
        {
            return 30;
        }

        return null;
    }
}
