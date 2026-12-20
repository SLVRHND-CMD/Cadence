using System.IO;
using System.Text;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class StabilityGuardService : IDisposable
{
    private readonly SessionOrchestrator _orchestrator;
    private readonly INativeEngineService _nativeEngine;
    private readonly IDisplayService _displayService;
    private readonly ISystemTelemetryProvider _telemetryProvider;
    private readonly IAppLogger _logger;
    private readonly BottleneckAnalyzer _analyzer = new();
    private readonly AutoTierController _autoTier = new();
    private readonly bool _sampleSynchronously;
    private readonly object _sync = new();

    private bool _sessionActive;
    private DateTimeOffset _sessionStartedAtUtc;
    private string _sessionGameDisplayName = string.Empty;
    private string _sessionExeName = string.Empty;
    private uint _activePid;
    private NativeGraphicsApi _lastApi = NativeGraphicsApi.Unknown;
    private uint _lastManualOverrideSeq;
    private StabilityOptimizationFlags _lastAppliedFlags = StabilityOptimizationFlags.None;
    private SystemTelemetrySample? _latestSystemSample;
    private Task? _backgroundSampleTask;
    private bool _disposed;

    public StabilityGuardService(
        SessionOrchestrator orchestrator,
        INativeEngineService nativeEngine,
        IDisplayService displayService,
        ISystemTelemetryProvider telemetryProvider,
        IAppLogger? logger = null,
        bool sampleSynchronously = false)
    {
        _orchestrator = orchestrator;
        _nativeEngine = nativeEngine;
        _displayService = displayService;
        _telemetryProvider = telemetryProvider;
        _logger = logger ?? NullAppLogger.Instance;
        _sampleSynchronously = sampleSynchronously;
    }

    public StabilityDiagnosis? CurrentDiagnosis { get; private set; }
    public SessionHealthSummary? LastSessionSummary { get; private set; }

    public void ProcessTick(NativeEngineStatus status, DateTimeOffset? nowUtc = null)
    {
        if (_disposed)
        {
            return;
        }

        DateTimeOffset now = nowUtc ?? DateTimeOffset.UtcNow;
        SessionState sessionState = _orchestrator.State;
        GameProfile? activeProfile = _orchestrator.ActiveProfile;

        if (sessionState == SessionState.Idle || activeProfile is null)
        {
            if (_sessionActive)
            {
                FinalizeSession(now);
            }
            return;
        }

        uint resolvedPid = _orchestrator.ActiveTargetPid != 0
            ? _orchestrator.ActiveTargetPid
            : status.HookedPid;

        bool isNewSession = !_sessionActive ||
                            !string.Equals(_sessionExeName, activeProfile.ExeName, StringComparison.OrdinalIgnoreCase) ||
                            (resolvedPid != 0 && _activePid != 0 && _activePid != resolvedPid);

        if (isNewSession)
        {
            if (_sessionActive)
            {
                FinalizeSession(now);
            }

            StartSession(activeProfile, resolvedPid, status.DetectedApi, now);
        }

        if (_activePid == 0 && resolvedPid != 0)
        {
            _activePid = resolvedPid;
        }

        if (status.DetectedApi != NativeGraphicsApi.Unknown)
        {
            _lastApi = status.DetectedApi;
        }

        uint manualSeq = _orchestrator.ManualOverrideSequence;
        if (manualSeq != _lastManualOverrideSeq)
        {
            _lastManualOverrideSeq = manualSeq;
            _autoTier.NotifyManualOverride();
        }

        if (!status.IsReceivingTelemetry || status.StabilityTelemetry is null)
        {
            return;
        }

        SystemTelemetrySample? systemSample = AcquireSystemSample(_activePid);

        if (!activeProfile.EnableSmartAutoTier && _autoTier.IsSteppedDown)
        {
            _autoTier.Reset(activeProfile.TargetFpsMode, activeProfile.CustomTargetFps);
        }

        TargetFpsMode effectiveMode = _orchestrator.EffectiveRuntimeFpsMode ?? activeProfile.TargetFpsMode;
        int effectiveTargetFps = DisplayCapabilities.GetTargetFps(effectiveMode, activeProfile.CustomTargetFps);

        StabilityOptimizationFlags currentFlags = _orchestrator.ActiveOptimizationFlags;
        if (_autoTier.IsSteppedDown)
        {
            currentFlags |= StabilityOptimizationFlags.AutoTierSteppedDown;
        }

        StabilityDiagnosis diagnosis = _analyzer.Evaluate(
            status.StabilityTelemetry,
            systemSample,
            effectiveTargetFps,
            currentFlags,
            now);

        if (diagnosis.Verdict != StabilityVerdict.Unknown)
        {
            DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
            AutoTierDecision decision = _autoTier.Evaluate(
                now,
                status.StabilityTelemetry,
                _analyzer.CurrentOverrunRatio,
                _analyzer.LastDeltaHitches,
                caps,
                activeProfile.SyncStrategy,
                activeProfile.EnableSmartAutoTier,
                isShaderSpike: _analyzer.LastSampleWasShaderSpike);

            if (decision.Action != AutoTierAction.None &&
                _orchestrator.ApplyRuntimeAutoTier(decision.NewMode, out _))
            {
                _logger.Info("Stability", $"Smart Auto-Tier ({decision.Action}): {decision.Reason}");
                if (decision.IsSteppedDown)
                {
                    currentFlags |= StabilityOptimizationFlags.AutoTierSteppedDown;
                }
                else
                {
                    currentFlags &= ~StabilityOptimizationFlags.AutoTierSteppedDown;
                }

                diagnosis = diagnosis with { ActiveOptimizations = currentFlags };
            }
        }

        _lastAppliedFlags |= currentFlags;
        CurrentDiagnosis = diagnosis;

        uint recFps = diagnosis.RecommendedTargetFps.HasValue && diagnosis.RecommendedTargetFps.Value > 0
            ? (uint)diagnosis.RecommendedTargetFps.Value
            : 0u;
        _nativeEngine.UpdateStabilityStatus(
            diagnosis.Verdict,
            diagnosis.ActiveOptimizations,
            recFps,
            diagnosis.CulpritProcessName);
    }

    public bool ApplyRecommendedTier()
    {
        StabilityDiagnosis? diagnosis = CurrentDiagnosis;
        if (diagnosis?.RecommendedTargetFps is not int recFps)
        {
            return false;
        }

        TargetFpsMode? mode = recFps switch
        {
            60 => TargetFpsMode.Performance60,
            40 => TargetFpsMode.Balanced40,
            30 => TargetFpsMode.Cinematic30,
            _ => null
        };

        if (!mode.HasValue)
        {
            return false;
        }

        if (_orchestrator.ApplyRuntimeAutoTier(mode.Value, out string label))
        {
            _autoTier.NotifyManualOverride();
            _logger.Info("Stability", $"Applied recommended target tier: {label}.");
            return true;
        }

        return false;
    }

    public string BuildDiagnosticReportMarkdown()
    {
        var sb = new StringBuilder();
        sb.AppendLine("# Cadence — Stability Guard Diagnostic Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine();

        if (CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"## Active Session — {_sessionGameDisplayName} (`{_sessionExeName}`)");
            sb.AppendLine($"- **Graphics API:** {_lastApi}");
            sb.AppendLine($"- **Verdict:** {diag.Verdict} — {diag.Headline}");
            sb.AppendLine($"- **Detail:** {diag.Detail}");
            sb.AppendLine($"- **Recommendation:** {diag.Recommendation}");
            sb.AppendLine($"- **On-Budget Frames:** {diag.OnBudgetPercent:0.0}%");
            sb.AppendLine($"- **Session Hitches:** {diag.SessionHitchCount}");
            sb.AppendLine($"- **Render Work:** avg {diag.LatestFrame.AvgWorkTimeMs:0.0} ms, last {diag.LatestFrame.LastWorkTimeMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0.0}% headroom)");
            sb.AppendLine($"- **Frame Consistency:** 1% low {diag.LatestFrame.OnePercentLowFps:0.0} FPS, P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms, jitter {diag.LatestFrame.JitterMs:0.0} ms");
            sb.AppendLine($"- **Scanout Jitter:** {diag.LatestFrame.ScanoutJitterMs:0.0} ms, **Scanout Judder:** {diag.LatestFrame.ScanoutJudderCount}");
            sb.AppendLine($"- **GPU Wait:** {diag.LatestFrame.GpuWaitTimeMs:0.0} ms, **Active SyncInterval:** {(diag.LatestFrame.ActiveSyncInterval == 0 ? "VRR (0)" : diag.LatestFrame.ActiveSyncInterval.ToString())}");
            sb.AppendLine($"- **Active Boosts:** {FormatFlags(diag.ActiveOptimizations)}");

            if (diag.LatestSystem is { } sys)
            {
                sb.AppendLine();
                sb.AppendLine("### System Telemetry Snapshot");
                sb.AppendLine($"- **Target CPU:** {sys.TargetProcessCpuPercent:0.0}% (peak thread {sys.TargetPeakThreadCpuPercent:0.0}%)");
                sb.AppendLine($"- **System CPU:** {sys.SystemCpuPercent:0.0}%");
                sb.AppendLine($"- **RAM:** {sys.RamUsagePercent:0.0}% ({sys.AvailableRamMb} MB free), working set {sys.TargetWorkingSetMb:0.0} MB, page faults {sys.TargetPageFaultsPerSec:0}/s");
                if (sys.GpuUtilizationPercent.HasValue || sys.VramUsagePercent.HasValue)
                {
                    sb.AppendLine($"- **GPU / VRAM:** 3D load {sys.GpuUtilizationPercent?.ToString("0.0") ?? "n/a"}%, VRAM {sys.VramUsagePercent?.ToString("0.0") ?? "n/a"}%");
                }
                if (!string.IsNullOrWhiteSpace(sys.TopBackgroundProcessName))
                {
                    sb.AppendLine($"- **Top Background Process:** {sys.TopBackgroundProcessName} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)");
                }
                sb.AppendLine($"- **Windows Power Saver Active:** {(sys.IsPowerSaverPlanActive ? "Yes" : "No")}");
            }
        }
        else if (LastSessionSummary is { } sum)
        {
            sb.AppendLine($"## Last Session Summary — {sum.GameDisplayName} (`{sum.ExeName}`)");
            sb.AppendLine($"- **Graphics API:** {sum.GraphicsApi}");
            sb.AppendLine($"- **Duration:** {sum.Duration:hh\\:mm\\:ss}");
            sb.AppendLine($"- **Dominant Verdict:** {sum.DominantVerdict}");
            sb.AppendLine($"- **Summary:** {sum.SummaryText}");
            sb.AppendLine($"- **Recommendation:** {sum.RecommendationText}");
            sb.AppendLine($"- **On-Budget Frames:** {sum.OnBudgetPercent:0.0}%");
            sb.AppendLine($"- **Total Hitches:** {sum.TotalHitches}");
            sb.AppendLine($"- **Avg Render Work:** {sum.AvgWorkTimeMs:0.00} ms");
            sb.AppendLine($"- **Avg 1% Low:** {sum.AvgOnePercentLowFps:0.0} FPS");
            sb.AppendLine($"- **Applied Boosts:** {FormatFlags(sum.AppliedOptimizations)}");
        }
        else
        {
            sb.AppendLine("No active or completed game session has been recorded yet.");
        }

        return sb.ToString();
    }

    public void ExportDiagnosticReport(string filePath)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        File.WriteAllText(filePath, BuildDiagnosticReportMarkdown(), Encoding.UTF8);
        _logger.Info("Stability", $"Exported diagnostic report to '{filePath}'.");
    }

    public static string FormatFlags(StabilityOptimizationFlags flags)
    {
        if (flags == StabilityOptimizationFlags.None)
        {
            return "None";
        }

        List<string> labels = [];
        if (flags.HasFlag(StabilityOptimizationFlags.CpuAffinityOptimized)) labels.Add("P-Cores");
        if (flags.HasFlag(StabilityOptimizationFlags.ProcessPriorityBoosted)) labels.Add("AboveNormal Priority");
        if (flags.HasFlag(StabilityOptimizationFlags.EcoQosDisabled)) labels.Add("EcoQoS Off");
        if (flags.HasFlag(StabilityOptimizationFlags.AutoTierSteppedDown)) labels.Add("Auto-Tier Active");
        return string.Join(", ", labels);
    }

    private void StartSession(GameProfile profile, uint pid, NativeGraphicsApi api, DateTimeOffset now)
    {
        _analyzer.Reset();
        _autoTier.Reset(profile.TargetFpsMode, profile.CustomTargetFps);
        _telemetryProvider.Reset();

        lock (_sync)
        {
            _latestSystemSample = null;
        }

        _sessionActive = true;
        _sessionStartedAtUtc = now;
        _sessionGameDisplayName = profile.DisplayName;
        _sessionExeName = profile.ExeName;
        _activePid = pid;
        _lastApi = api;
        _lastManualOverrideSeq = _orchestrator.ManualOverrideSequence;
        _lastAppliedFlags = _orchestrator.ActiveOptimizationFlags;
        CurrentDiagnosis = null;
    }

    private void FinalizeSession(DateTimeOffset now)
    {
        LastSessionSummary = _analyzer.BuildSessionSummary(
            _sessionGameDisplayName,
            _sessionExeName,
            _lastApi,
            _sessionStartedAtUtc,
            now,
            _lastAppliedFlags);

        _logger.Info("Stability", $"Session summary for '{_sessionGameDisplayName}': {LastSessionSummary.SummaryText}");

        CurrentDiagnosis = null;
        _sessionActive = false;
        _activePid = 0;
        _lastAppliedFlags = StabilityOptimizationFlags.None;

        lock (_sync)
        {
            _latestSystemSample = null;
            _sessionGeneration++;
            _lastBackgroundSampleUtc = DateTime.MinValue;
        }

        _telemetryProvider.Reset();
        _nativeEngine.UpdateStabilityStatus(StabilityVerdict.Unknown, StabilityOptimizationFlags.None, 0, null);
    }

    private int _sessionGeneration;
    private DateTime _lastBackgroundSampleUtc = DateTime.MinValue;

    private SystemTelemetrySample? AcquireSystemSample(uint pid)
    {
        if (pid == 0)
        {
            return null;
        }

        if (_sampleSynchronously)
        {
            SystemTelemetrySample? sample = _telemetryProvider.Sample(pid);
            lock (_sync)
            {
                if (sample is not null)
                {
                    _latestSystemSample = sample;
                }
                return _latestSystemSample;
            }
        }

        DateTime nowUtc = DateTime.UtcNow;
        bool shouldLaunch = false;
        int capturedGen;
        lock (_sync)
        {
            capturedGen = _sessionGeneration;
            if ((_backgroundSampleTask is null || _backgroundSampleTask.IsCompleted) &&
                (nowUtc - _lastBackgroundSampleUtc) >= TimeSpan.FromSeconds(2))
            {
                _lastBackgroundSampleUtc = nowUtc;
                shouldLaunch = true;
            }
        }

        if (shouldLaunch)
        {
            _backgroundSampleTask = Task.Run(() =>
            {
                try
                {
                    SystemTelemetrySample? sampled = _telemetryProvider.Sample(pid);
                    if (sampled is not null)
                    {
                        lock (_sync)
                        {
                            if (_sessionGeneration == capturedGen)
                            {
                                _latestSystemSample = sampled;
                            }
                        }
                    }
                }
                catch
                {
                    // Telemetry probes are best-effort and must never crash the session loop.
                }
            });
        }

        lock (_sync)
        {
            return _latestSystemSample;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _telemetryProvider.Dispose();
    }
}
