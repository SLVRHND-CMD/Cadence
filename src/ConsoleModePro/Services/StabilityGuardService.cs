using System.IO;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class StabilityGuardService : IDisposable
{
    private const string TelemetryDisclaimer =
        "Note: Bottleneck verdicts are telemetry-based estimates and suggest likely causes rather than proving a single root cause.";

    private readonly SessionOrchestrator _orchestrator;
    private readonly INativeEngineService _nativeEngine;
    private readonly IDisplayService _displayService;
    private readonly ISystemTelemetryProvider _telemetryProvider;
    private readonly IAppLogger _logger;
    private readonly string _cadenceVersion;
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
    private DiagnosticAttachState _lastAttachState = DiagnosticAttachState.IdleNoSession;
    private string _lastAttachDetail = "No game session active.";
    private SessionDiagnosticMetadata? _sessionMetadata;
    private SystemTelemetrySample? _latestSystemSample;
    private Task? _backgroundSampleTask;
    private bool _disposed;

    public StabilityGuardService(
        SessionOrchestrator orchestrator,
        INativeEngineService nativeEngine,
        IDisplayService displayService,
        ISystemTelemetryProvider telemetryProvider,
        IAppLogger? logger = null,
        bool sampleSynchronously = false,
        string? cadenceVersion = null)
    {
        _orchestrator = orchestrator;
        _nativeEngine = nativeEngine;
        _displayService = displayService;
        _telemetryProvider = telemetryProvider;
        _logger = logger ?? NullAppLogger.Instance;
        _sampleSynchronously = sampleSynchronously;
        _cadenceVersion = string.IsNullOrWhiteSpace(cadenceVersion)
            ? GetCadenceVersion()
            : cadenceVersion.Trim();
    }

    public StabilityDiagnosis? CurrentDiagnosis { get; private set; }
    public SessionHealthSummary? LastSessionSummary { get; private set; }

    public DiagnosticAttachState CurrentAttachState => ResolveCurrentAttachState().State;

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

        UpdateSessionMetadata(activeProfile, status);

        uint manualSeq = _orchestrator.ManualOverrideSequence;
        if (manualSeq != _lastManualOverrideSeq)
        {
            _lastManualOverrideSeq = manualSeq;
            _autoTier.NotifyManualOverride();
        }

        if (!status.IsReceivingTelemetry || status.StabilityTelemetry is null)
        {
            _lastAttachState = DiagnosticAttachState.HookLoadedNoTelemetry;
            _lastAttachDetail = "Hook attached to process, waiting for first presented frame/telemetry.";
            _sessionMetadata = _sessionMetadata is null
                ? BuildSessionMetadata(activeProfile, _lastAttachState, _lastAttachDetail)
                : _sessionMetadata with
                {
                    AttachState = _lastAttachState,
                    AttachStateDetail = _lastAttachDetail
                };
            return;
        }

        if (status.DetectedApi == NativeGraphicsApi.Unknown)
        {
            _lastAttachState = DiagnosticAttachState.GraphicsApiUnrecognized;
            _lastAttachDetail = "Receiving frame telemetry, but the graphics API was not recognized.";
        }
        else
        {
            _lastAttachState = DiagnosticAttachState.ActiveTelemetry;
            _lastAttachDetail = $"Receiving live telemetry via {status.DetectedApi}.";
        }

        _sessionMetadata = BuildSessionMetadata(activeProfile, _lastAttachState, _lastAttachDetail);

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
            DisplayCapabilities caps = string.IsNullOrWhiteSpace(activeProfile.TargetDisplayDeviceName)
                ? _displayService.GetPrimaryDisplayCapabilities()
                : _displayService.GetDisplayCapabilities(activeProfile.TargetDisplayDeviceName);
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

    public string BuildDiagnosticSummaryText(bool redactBackgroundProcess = false)
    {
        (DiagnosticAttachState attachState, string attachDetail) = ResolveCurrentAttachState();
        SessionDiagnosticMetadata meta = GetCurrentMetadata(attachState, attachDetail);
        string? bgName = CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine($"Cadence {_cadenceVersion} — Diagnostic Summary");
        sb.AppendLine($"Status: {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");

        if (CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"Game: {S(_sessionGameDisplayName)} ({S(_sessionExeName)}) | API: {_lastApi}");
            sb.AppendLine($"Config: {meta.TargetFpsLabel} | Sync: {FormatSyncStrategy(meta.SyncStrategy)} | Display: {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"Automation: VRR {FormatBool(meta.VrrRequested)} (supported: {FormatBool(meta.VrrSupported)}) | HDR: {meta.HdrMode} | Audio Switch: {FormatBool(meta.AudioSwitchRequested)}");
            sb.AppendLine($"Verdict: {diag.Verdict} — {S(diag.Headline)}");
            sb.AppendLine($"Metrics: On-Budget {diag.OnBudgetPercent:0.0}% | 1% Low {diag.LatestFrame.OnePercentLowFps:0.0} FPS | P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms | Hitches {diag.SessionHitchCount}");
            if (!string.IsNullOrWhiteSpace(diag.LatestSystem?.TopBackgroundProcessName))
            {
                string displayBg = redactBackgroundProcess ? "[Redacted]" : S(diag.LatestSystem.TopBackgroundProcessName);
                sb.AppendLine($"Top Background Process: {displayBg} ({diag.LatestSystem.TopBackgroundProcessCpuPercent:0.0}% CPU)");
            }
            sb.AppendLine($"Recommendation: {S(diag.Recommendation)}");
        }
        else if (LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
        {
            sb.AppendLine($"Last Game: {S(sum.GameDisplayName)} ({S(sum.ExeName)}) | API: {sum.GraphicsApi} | Duration: {sum.Duration:hh\\:mm\\:ss}");
            sb.AppendLine($"Config: {meta.TargetFpsLabel} | Sync: {FormatSyncStrategy(meta.SyncStrategy)} | Display: {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"Automation: VRR {FormatBool(meta.VrrRequested)} (supported: {FormatBool(meta.VrrSupported)}) | HDR: {meta.HdrMode} | Audio Switch: {FormatBool(meta.AudioSwitchRequested)}");
            sb.AppendLine($"Verdict: {sum.DominantVerdict} | On-Budget {sum.OnBudgetPercent:0.0}% | Avg 1% Low {sum.AvgOnePercentLowFps:0.0} FPS | Hitches {sum.TotalHitches}");
        }
        else if (_sessionActive)
        {
            sb.AppendLine($"Game: {S(_sessionGameDisplayName)} ({S(_sessionExeName)}) | API: {_lastApi}");
            sb.AppendLine($"Config: {meta.TargetFpsLabel} | Sync: {FormatSyncStrategy(meta.SyncStrategy)} | Display: {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"Automation: VRR {FormatBool(meta.VrrRequested)} (supported: {FormatBool(meta.VrrSupported)}) | HDR: {meta.HdrMode} | Audio Switch: {FormatBool(meta.AudioSwitchRequested)}");
        }
        else
        {
            sb.AppendLine($"Display: {S(meta.TargetDisplayLabel)} | VRR Supported: {FormatBool(meta.VrrSupported)}");
        }

        sb.AppendLine(TelemetryDisclaimer);
        return sb.ToString().TrimEnd();
    }

    public string BuildDiagnosticReportText(bool redactBackgroundProcess = false)
    {
        (DiagnosticAttachState attachState, string attachDetail) = ResolveCurrentAttachState();
        SessionDiagnosticMetadata meta = GetCurrentMetadata(attachState, attachDetail);
        string? bgName = CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine("Cadence — Stability Guard Diagnostic Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Cadence Version: {_cadenceVersion}");
        sb.AppendLine($"Attach / Session State: {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");
        sb.AppendLine();

        if (CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"Active Session: {S(_sessionGameDisplayName)} ({S(_sessionExeName)})");
            sb.AppendLine($"Graphics API: {_lastApi}");
            sb.AppendLine($"Verdict: {diag.Verdict} — {S(diag.Headline)}");
            sb.AppendLine($"Detail: {S(diag.Detail)}");
            sb.AppendLine($"Recommendation: {S(diag.Recommendation)}");
            sb.AppendLine($"On-Budget Frames: {diag.OnBudgetPercent:0.0}%");
            sb.AppendLine($"Session Hitches: {diag.SessionHitchCount}");
            sb.AppendLine($"Render Work: avg {diag.LatestFrame.AvgWorkTimeMs:0.0} ms, last {diag.LatestFrame.LastWorkTimeMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0.0}% headroom)");
            sb.AppendLine($"Frame Consistency: 1% low {diag.LatestFrame.OnePercentLowFps:0.0} FPS, P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms, jitter {diag.LatestFrame.JitterMs:0.0} ms");
            sb.AppendLine(TelemetryDisclaimer);
            sb.AppendLine();
            sb.AppendLine("Technical Details");
            AppendTechnicalTextLines(sb, meta, diag.ActiveOptimizations, diag.LatestFrame, diag.LatestSystem, redactBackgroundProcess, bgName, culprit);
        }
        else if (LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
        {
            sb.AppendLine($"Last Session: {S(sum.GameDisplayName)} ({S(sum.ExeName)})");
            sb.AppendLine($"Graphics API: {sum.GraphicsApi}");
            sb.AppendLine($"Duration: {sum.Duration:hh\\:mm\\:ss}");
            sb.AppendLine($"Dominant Verdict: {sum.DominantVerdict}");
            sb.AppendLine($"Summary: {S(sum.SummaryText)}");
            sb.AppendLine($"Recommendation: {S(sum.RecommendationText)}");
            sb.AppendLine($"On-Budget Frames: {sum.OnBudgetPercent:0.0}%");
            sb.AppendLine($"Total Hitches: {sum.TotalHitches}");
            sb.AppendLine($"Avg Render Work: {sum.AvgWorkTimeMs:0.00} ms");
            sb.AppendLine($"Avg 1% Low: {sum.AvgOnePercentLowFps:0.0} FPS");
            sb.AppendLine(TelemetryDisclaimer);
            sb.AppendLine();
            sb.AppendLine("Technical Details");
            AppendSessionConfigTextLines(sb, meta, sum.AppliedOptimizations, S);
        }
        else
        {
            sb.AppendLine(S(meta.AttachStateDetail));
            sb.AppendLine();
            sb.AppendLine("Technical Details");
            AppendSessionConfigTextLines(sb, meta, StabilityOptimizationFlags.None, S);
        }

        return sb.ToString();
    }

    public string BuildDiagnosticReportMarkdown(bool redactBackgroundProcess = false)
    {
        (DiagnosticAttachState attachState, string attachDetail) = ResolveCurrentAttachState();
        SessionDiagnosticMetadata meta = GetCurrentMetadata(attachState, attachDetail);
        string? bgName = CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine("# Cadence — Stability Guard Diagnostic Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- **Cadence Version:** {_cadenceVersion}");
        sb.AppendLine($"- **Attach / Session State:** {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");
        sb.AppendLine();

        if (CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"## Active Session — {S(_sessionGameDisplayName)} (`{S(_sessionExeName)}`)");
            sb.AppendLine($"- **Graphics API:** {_lastApi}");
            sb.AppendLine($"- **Verdict:** {diag.Verdict} — {S(diag.Headline)}");
            sb.AppendLine($"- **Detail:** {S(diag.Detail)}");
            sb.AppendLine($"- **Recommendation:** {S(diag.Recommendation)}");
            sb.AppendLine($"- **On-Budget Frames:** {diag.OnBudgetPercent:0.0}%");
            sb.AppendLine($"- **Session Hitches:** {diag.SessionHitchCount}");
            sb.AppendLine($"- **Render Work:** avg {diag.LatestFrame.AvgWorkTimeMs:0.0} ms, last {diag.LatestFrame.LastWorkTimeMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0.0}% headroom)");
            sb.AppendLine($"- **Frame Consistency:** 1% low {diag.LatestFrame.OnePercentLowFps:0.0} FPS, P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms, jitter {diag.LatestFrame.JitterMs:0.0} ms");
            sb.AppendLine($"- **Scanout Jitter:** {diag.LatestFrame.ScanoutJitterMs:0.0} ms, **Scanout Judder:** {diag.LatestFrame.ScanoutJudderCount}");
            sb.AppendLine($"- **GPU Wait:** {diag.LatestFrame.GpuWaitTimeMs:0.0} ms, **Active SyncInterval:** {(diag.LatestFrame.ActiveSyncInterval == 0 ? "VRR (0)" : diag.LatestFrame.ActiveSyncInterval.ToString())}");
            sb.AppendLine($"- **Active Boosts:** {FormatFlags(diag.ActiveOptimizations)}");
            sb.AppendLine();
            sb.AppendLine($"> {TelemetryDisclaimer}");
            sb.AppendLine();
            sb.AppendLine("### Technical Details");
            sb.AppendLine($"- **Target FPS Mode:** {meta.TargetFpsLabel}");
            sb.AppendLine($"- **Sync Strategy:** {FormatSyncStrategy(meta.SyncStrategy)}");
            sb.AppendLine($"- **Target Display:** {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"- **VRR Requested / Supported:** {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)}");
            sb.AppendLine($"- **HDR Automation:** {meta.HdrMode}");
            sb.AppendLine($"- **Audio Switch Requested:** {FormatBool(meta.AudioSwitchRequested)}");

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
                    string displayBg = redactBackgroundProcess ? "[Redacted]" : S(sys.TopBackgroundProcessName);
                    sb.AppendLine($"- **Top Background Process:** {displayBg} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)");
                }
                sb.AppendLine($"- **Windows Power Saver Active:** {(sys.IsPowerSaverPlanActive ? "Yes" : "No")}");
            }
        }
        else if (LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
        {
            sb.AppendLine($"## Last Session Summary — {S(sum.GameDisplayName)} (`{S(sum.ExeName)}`)");
            sb.AppendLine($"- **Graphics API:** {sum.GraphicsApi}");
            sb.AppendLine($"- **Duration:** {sum.Duration:hh\\:mm\\:ss}");
            sb.AppendLine($"- **Dominant Verdict:** {sum.DominantVerdict}");
            sb.AppendLine($"- **Summary:** {S(sum.SummaryText)}");
            sb.AppendLine($"- **Recommendation:** {S(sum.RecommendationText)}");
            sb.AppendLine($"- **On-Budget Frames:** {sum.OnBudgetPercent:0.0}%");
            sb.AppendLine($"- **Total Hitches:** {sum.TotalHitches}");
            sb.AppendLine($"- **Avg Render Work:** {sum.AvgWorkTimeMs:0.00} ms");
            sb.AppendLine($"- **Avg 1% Low:** {sum.AvgOnePercentLowFps:0.0} FPS");
            sb.AppendLine($"- **Applied Boosts:** {FormatFlags(sum.AppliedOptimizations)}");
            sb.AppendLine();
            sb.AppendLine($"> {TelemetryDisclaimer}");
            sb.AppendLine();
            sb.AppendLine("### Technical Details");
            sb.AppendLine($"- **Target FPS Mode:** {meta.TargetFpsLabel}");
            sb.AppendLine($"- **Sync Strategy:** {FormatSyncStrategy(meta.SyncStrategy)}");
            sb.AppendLine($"- **Target Display:** {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"- **VRR Requested / Supported:** {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)}");
            sb.AppendLine($"- **HDR Automation:** {meta.HdrMode}");
            sb.AppendLine($"- **Audio Switch Requested:** {FormatBool(meta.AudioSwitchRequested)}");
        }
        else
        {
            sb.AppendLine(S(meta.AttachStateDetail));
            sb.AppendLine();
            sb.AppendLine("### Technical Details");
            sb.AppendLine($"- **Target FPS Mode:** {meta.TargetFpsLabel}");
            sb.AppendLine($"- **Sync Strategy:** {FormatSyncStrategy(meta.SyncStrategy)}");
            sb.AppendLine($"- **Target Display:** {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"- **VRR Requested / Supported:** {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)}");
            sb.AppendLine($"- **HDR Automation:** {meta.HdrMode}");
            sb.AppendLine($"- **Audio Switch Requested:** {FormatBool(meta.AudioSwitchRequested)}");
        }

        return sb.ToString();
    }

    public string BuildDiagnosticReportHtml(bool redactBackgroundProcess = false)
    {
        static string E(string? value) => System.Net.WebUtility.HtmlEncode(value ?? string.Empty);

        static string SvgBar(string label, double percent, string fillHex)
        {
            double clamped = double.IsFinite(percent) ? Math.Clamp(percent, 0.0, 100.0) : 0.0;
            string width = clamped.ToString("0.0", System.Globalization.CultureInfo.InvariantCulture);
            return $"<div class=\"bar-wrap\"><div class=\"bar-head\"><span>{E(label)}</span><span>{clamped:0.0}%</span></div>" +
                   $"<svg viewBox=\"0 0 100 8\" preserveAspectRatio=\"none\" class=\"bar-svg\" role=\"img\" aria-label=\"{E(label)} {clamped:0.0} percent\">" +
                   $"<rect x=\"0\" y=\"0\" width=\"100\" height=\"8\" rx=\"2\" fill=\"#232c33\" />" +
                   $"<rect x=\"0\" y=\"0\" width=\"{width}\" height=\"8\" rx=\"2\" fill=\"{fillHex}\" /></svg></div>";
        }

        static string KpiCard(string label, string value, string sub = "")
        {
            string subHtml = string.IsNullOrWhiteSpace(sub) ? string.Empty : $"<div class=\"kpi-sub\">{E(sub)}</div>";
            return $"<div class=\"kpi\"><div class=\"kpi-label\">{E(label)}</div><div class=\"kpi-val\">{E(value)}</div>{subHtml}</div>";
        }

        static string VerdictColor(StabilityVerdict verdict) => verdict switch
        {
            StabilityVerdict.Stable => "#22c55e",
            StabilityVerdict.Unknown => "#38bdf8",
            StabilityVerdict.PacingJitter or StabilityVerdict.ScanoutCadenceDrift => "#f59e0b",
            _ => "#ef4444"
        };

        (DiagnosticAttachState attachState, string attachDetail) = ResolveCurrentAttachState();
        SessionDiagnosticMetadata meta = GetCurrentMetadata(attachState, attachDetail);
        string? bgName = CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine("<!DOCTYPE html>");
        sb.AppendLine("<html lang=\"en\"><head><meta charset=\"utf-8\" />");
        sb.AppendLine("<meta name=\"viewport\" content=\"width=device-width, initial-scale=1\" />");
        sb.AppendLine("<title>Cadence — Stability Guard Session Report</title>");
        sb.AppendLine("<style>");
        sb.AppendLine(":root{--bg:#11161b;--card:#182026;--border:#2b3640;--text:#e6edf3;--muted:#94a3b8;--accent:#38bdf8;}");
        sb.AppendLine("*{box-sizing:border-box}body{margin:0;padding:28px 18px;background:var(--bg);color:var(--text);font-family:'Segoe UI',system-ui,-apple-system,sans-serif;line-height:1.45;}");
        sb.AppendLine(".container{max-width:920px;margin:0 auto;}");
        sb.AppendLine(".header{display:flex;justify-content:space-between;align-items:baseline;flex-wrap:wrap;gap:8px;border-bottom:1px solid var(--border);padding-bottom:12px;margin-bottom:18px;}");
        sb.AppendLine(".brand{font-size:20px;font-weight:700;color:var(--accent);letter-spacing:.3px;}.meta{font-size:12px;color:var(--muted);}");
        sb.AppendLine(".card{background:var(--card);border:1px solid var(--border);border-radius:4px;padding:18px;margin-bottom:14px;}");
        sb.AppendLine(".badge{display:inline-block;padding:3px 9px;border-radius:3px;font-size:12px;font-weight:600;color:#0b1116;margin-bottom:10px;}");
        sb.AppendLine("h2{margin:0 0 6px;font-size:18px;}p{margin:6px 0;color:var(--text);}.muted{color:var(--muted);font-size:13px;}");
        sb.AppendLine(".grid{display:grid;grid-template-columns:repeat(auto-fit,minmax(165px,1fr));gap:10px;margin-top:14px;}");
        sb.AppendLine(".kpi{background:#12191f;border:1px solid var(--border);border-radius:3px;padding:10px 12px;}");
        sb.AppendLine(".kpi-label{font-size:11px;text-transform:uppercase;letter-spacing:.4px;color:var(--muted);}.kpi-val{font-size:18px;font-weight:700;margin-top:2px;}.kpi-sub{font-size:11px;color:var(--muted);margin-top:2px;}");
        sb.AppendLine(".bar-wrap{margin-top:12px;}.bar-head{display:flex;justify-content:space-between;font-size:12px;color:var(--muted);margin-bottom:4px;}.bar-svg{width:100%;height:10px;display:block;}");
        sb.AppendLine("table{width:100%;border-collapse:collapse;margin-top:10px;font-size:13px;}th,td{text-align:left;padding:7px 10px;border-bottom:1px solid var(--border);}th{color:var(--muted);font-weight:600;}");
        sb.AppendLine("details summary{cursor:pointer;font-weight:600;color:var(--accent);}");
        sb.AppendLine(".footer{text-align:center;font-size:11px;color:var(--muted);margin-top:20px;}");
        sb.AppendLine("</style></head><body><div class=\"container\">");
        sb.AppendLine($"<div class=\"header\"><div class=\"brand\">Cadence {E(_cadenceVersion)} — Stability Guard Report</div><div class=\"meta\">Generated {E(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"))}</div></div>");
        sb.AppendLine($"<div class=\"card\"><p class=\"muted\"><strong>Session Status:</strong> {E(FormatAttachState(meta.AttachState))} — {E(S(meta.AttachStateDetail))}</p></div>");

        if (CurrentDiagnosis is { } diag)
        {
            string color = VerdictColor(diag.Verdict);
            string syncText = diag.LatestFrame.ActiveSyncInterval == 0 ? "VRR (0)" : $"Fixed ({diag.LatestFrame.ActiveSyncInterval})";
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<span class=\"badge\" style=\"background:{color}\">{E(diag.Verdict.ToString())}</span>");
            sb.AppendLine($"<h2>{E(S(_sessionGameDisplayName))} <span class=\"muted\">({E(S(_sessionExeName))} • {E(_lastApi.ToString())})</span></h2>");
            sb.AppendLine($"<p><strong>{E(S(diag.Headline))}</strong></p>");
            sb.AppendLine($"<p class=\"muted\">{E(S(diag.Detail))}</p>");
            sb.AppendLine($"<p><strong>Recommendation:</strong> {E(S(diag.Recommendation))}</p>");
            sb.AppendLine(SvgBar("On-Budget Frames", diag.OnBudgetPercent, color));
            sb.AppendLine(SvgBar("Render Frame Headroom", diag.LatestFrame.HeadroomPercent, "#38bdf8"));
            sb.AppendLine("<div class=\"grid\">");
            sb.AppendLine(KpiCard("On-Budget", $"{diag.OnBudgetPercent:0.0}%"));
            sb.AppendLine(KpiCard("1% Low FPS", $"{diag.LatestFrame.OnePercentLowFps:0.0} FPS"));
            sb.AppendLine(KpiCard("P99 Frame Time", $"{diag.LatestFrame.P99FrameTimeMs:0.0} ms"));
            sb.AppendLine(KpiCard("Avg Render Work", $"{diag.LatestFrame.AvgWorkTimeMs:0.0} ms", $"Last: {diag.LatestFrame.LastWorkTimeMs:0.0} ms"));
            sb.AppendLine(KpiCard("Scanout Jitter", $"{diag.LatestFrame.ScanoutJitterMs:0.00} ms", $"Judder: {diag.LatestFrame.ScanoutJudderCount}"));
            sb.AppendLine(KpiCard("Session Hitches", diag.SessionHitchCount.ToString(), $"Sync: {syncText}"));
            sb.AppendLine(KpiCard("GPU Wait", $"{diag.LatestFrame.GpuWaitTimeMs:0.0} ms"));
            sb.AppendLine(KpiCard("Active Boosts", FormatFlags(diag.ActiveOptimizations)));
            sb.AppendLine("</div>");
            sb.AppendLine($"<p class=\"muted\" style=\"margin-top:12px\">{E(TelemetryDisclaimer)}</p></div>");

            sb.AppendLine("<div class=\"card\"><details><summary>Technical Details</summary><table>");
            AppendSessionMetadataHtmlRows(sb, meta, E, S);
            if (diag.LatestSystem is { } sys)
            {
                sb.AppendLine($"<tr><th>Target CPU</th><td>{sys.TargetProcessCpuPercent:0.0}% (peak thread {sys.TargetPeakThreadCpuPercent:0.0}%)</td></tr>");
                sb.AppendLine($"<tr><th>System CPU</th><td>{sys.SystemCpuPercent:0.0}%</td></tr>");
                sb.AppendLine($"<tr><th>RAM</th><td>{sys.RamUsagePercent:0.0}% ({sys.AvailableRamMb} MB free) • Working set {sys.TargetWorkingSetMb:0.0} MB • Page faults {sys.TargetPageFaultsPerSec:0}/s</td></tr>");
                if (sys.GpuUtilizationPercent.HasValue || sys.VramUsagePercent.HasValue)
                {
                    sb.AppendLine($"<tr><th>GPU / VRAM</th><td>3D load {E(sys.GpuUtilizationPercent?.ToString("0.0") ?? "n/a")}% • VRAM {E(sys.VramUsagePercent?.ToString("0.0") ?? "n/a")}%</td></tr>");
                }
                if (!string.IsNullOrWhiteSpace(sys.TopBackgroundProcessName))
                {
                    string displayBg = redactBackgroundProcess ? "[Redacted]" : S(sys.TopBackgroundProcessName);
                    sb.AppendLine($"<tr><th>Top Background Process</th><td>{E(displayBg)} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)</td></tr>");
                }
                sb.AppendLine($"<tr><th>Windows Power Saver</th><td>{(sys.IsPowerSaverPlanActive ? "Active" : "Off")}</td></tr>");
            }
            sb.AppendLine("</table></details></div>");
        }
        else if (LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
        {
            string color = VerdictColor(sum.DominantVerdict);
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<span class=\"badge\" style=\"background:{color}\">{E(sum.DominantVerdict.ToString())}</span>");
            sb.AppendLine($"<h2>Last Session — {E(S(sum.GameDisplayName))} <span class=\"muted\">({E(S(sum.ExeName))} • {E(sum.GraphicsApi.ToString())} • {E(sum.Duration.ToString(@"hh\:mm\:ss"))})</span></h2>");
            sb.AppendLine($"<p>{E(S(sum.SummaryText))}</p>");
            sb.AppendLine($"<p><strong>Recommendation:</strong> {E(S(sum.RecommendationText))}</p>");
            sb.AppendLine(SvgBar("On-Budget Frames", sum.OnBudgetPercent, color));
            sb.AppendLine("<div class=\"grid\">");
            sb.AppendLine(KpiCard("On-Budget", $"{sum.OnBudgetPercent:0.0}%"));
            sb.AppendLine(KpiCard("Avg 1% Low", $"{sum.AvgOnePercentLowFps:0.0} FPS"));
            sb.AppendLine(KpiCard("Avg Render Work", $"{sum.AvgWorkTimeMs:0.00} ms"));
            sb.AppendLine(KpiCard("Total Hitches", sum.TotalHitches.ToString()));
            sb.AppendLine(KpiCard("Applied Boosts", FormatFlags(sum.AppliedOptimizations)));
            sb.AppendLine("</div>");
            sb.AppendLine($"<p class=\"muted\" style=\"margin-top:12px\">{E(TelemetryDisclaimer)}</p></div>");

            sb.AppendLine("<div class=\"card\"><details><summary>Technical Details</summary><table>");
            AppendSessionMetadataHtmlRows(sb, meta, E, S);
            sb.AppendLine("</table></details></div>");
        }
        else
        {
            sb.AppendLine($"<div class=\"card\"><h2>{E(FormatAttachState(meta.AttachState))}</h2><p class=\"muted\">{E(S(meta.AttachStateDetail))}</p></div>");
            sb.AppendLine("<div class=\"card\"><details><summary>Technical Details</summary><table>");
            AppendSessionMetadataHtmlRows(sb, meta, E, S);
            sb.AppendLine("</table></details></div>");
        }

        sb.AppendLine("<div class=\"footer\">Self-contained offline report exported by Cadence (no usernames, machine names, or local file paths included)</div></div></body></html>");
        return sb.ToString();
    }

    public void ExportDiagnosticReport(string filePath, bool redactBackgroundProcess = false)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string content;
        if (filePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
            filePath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase))
        {
            content = BuildDiagnosticReportHtml(redactBackgroundProcess);
        }
        else if (filePath.EndsWith(".md", StringComparison.OrdinalIgnoreCase))
        {
            content = BuildDiagnosticReportMarkdown(redactBackgroundProcess);
        }
        else
        {
            content = BuildDiagnosticReportText(redactBackgroundProcess);
        }

        File.WriteAllText(filePath, content, Encoding.UTF8);
        _logger.Info("Stability", $"Exported diagnostic report to '{Path.GetFileName(filePath)}'.");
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

    private (DiagnosticAttachState State, string Detail) ResolveCurrentAttachState()
    {
        if (_sessionActive)
        {
            return (_lastAttachState, _lastAttachDetail);
        }

        if (!string.IsNullOrWhiteSpace(_orchestrator.LastBlockedExeName))
        {
            return (
                DiagnosticAttachState.BlockedExecutable,
                $"Target executable '{_orchestrator.LastBlockedExeName}' is on the protected blocklist.");
        }

        if (!string.IsNullOrWhiteSpace(_orchestrator.LastAttachFailureReason))
        {
            return (
                DiagnosticAttachState.AttachFailed,
                $"Native hook failed to attach: {ScrubPathsAndIdentities(_orchestrator.LastAttachFailureReason)}");
        }

        if (LastSessionSummary is not null)
        {
            return (
                DiagnosticAttachState.SessionEnded,
                "Previous game session completed cleanly.");
        }

        return (
            DiagnosticAttachState.IdleNoSession,
            "No active or completed game session has been recorded yet.");
    }

    private SessionDiagnosticMetadata GetCurrentMetadata(DiagnosticAttachState attachState, string attachDetail)
    {
        if (_sessionActive && _sessionMetadata is not null)
        {
            return _sessionMetadata with
            {
                AttachState = attachState,
                AttachStateDetail = attachDetail,
                VrrSupported = _orchestrator.IsVrrProviderSupported
            };
        }

        if (LastSessionSummary?.Metadata is not null && attachState == DiagnosticAttachState.SessionEnded)
        {
            return LastSessionSummary.Metadata with
            {
                AttachState = attachState,
                AttachStateDetail = attachDetail
            };
        }

        return new SessionDiagnosticMetadata(
            CadenceVersion: _cadenceVersion,
            AttachState: attachState,
            AttachStateDetail: attachDetail,
            TargetFpsLabel: "None",
            SyncStrategy: SyncStrategy.FixedIntegerRefresh,
            TargetDisplayLabel: SanitizeDisplayLabel(_orchestrator.ActiveTargetDisplayLabel),
            VrrRequested: false,
            VrrSupported: _orchestrator.IsVrrProviderSupported,
            HdrMode: ProfileHdrMode.Unchanged,
            AudioSwitchRequested: false);
    }

    private void UpdateSessionMetadata(GameProfile profile, NativeEngineStatus status)
    {
        if (_sessionMetadata is null)
        {
            _sessionMetadata = BuildSessionMetadata(profile, _lastAttachState, _lastAttachDetail);
            return;
        }

        if (status.DetectedApi != NativeGraphicsApi.Unknown)
        {
            _lastApi = status.DetectedApi;
        }

        _sessionMetadata = BuildSessionMetadata(profile, _lastAttachState, _lastAttachDetail);
    }

    private SessionDiagnosticMetadata BuildSessionMetadata(
        GameProfile profile,
        DiagnosticAttachState attachState,
        string attachDetail)
    {
        TargetFpsMode effectiveMode = _orchestrator.EffectiveRuntimeFpsMode ?? profile.TargetFpsMode;
        int fps = DisplayCapabilities.GetTargetFps(effectiveMode, profile.CustomTargetFps);
        string fpsLabel = effectiveMode == TargetFpsMode.Off
            ? "Off"
            : $"{fps} FPS ({effectiveMode})";

        return new SessionDiagnosticMetadata(
            CadenceVersion: _cadenceVersion,
            AttachState: attachState,
            AttachStateDetail: attachDetail,
            TargetFpsLabel: fpsLabel,
            SyncStrategy: profile.SyncStrategy,
            TargetDisplayLabel: SanitizeDisplayLabel(_orchestrator.ActiveTargetDisplayLabel),
            VrrRequested: profile.SyncStrategy == SyncStrategy.Vrr,
            VrrSupported: _orchestrator.IsVrrProviderSupported,
            HdrMode: profile.HdrMode,
            AudioSwitchRequested: !string.IsNullOrWhiteSpace(profile.TargetAudioDeviceId));
    }

    private static void AppendSessionMetadataHtmlRows(
        StringBuilder sb,
        SessionDiagnosticMetadata meta,
        Func<string?, string> E,
        Func<string?, string> S)
    {
        sb.AppendLine($"<tr><th>Cadence Version</th><td>{E(meta.CadenceVersion)}</td></tr>");
        sb.AppendLine($"<tr><th>Target FPS Mode</th><td>{E(meta.TargetFpsLabel)}</td></tr>");
        sb.AppendLine($"<tr><th>Sync Strategy</th><td>{E(FormatSyncStrategy(meta.SyncStrategy))}</td></tr>");
        sb.AppendLine($"<tr><th>Target Display</th><td>{E(S(meta.TargetDisplayLabel))}</td></tr>");
        sb.AppendLine($"<tr><th>VRR Requested / Supported</th><td>{FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)}</td></tr>");
        sb.AppendLine($"<tr><th>HDR Automation</th><td>{E(meta.HdrMode.ToString())}</td></tr>");
        sb.AppendLine($"<tr><th>Audio Switch Requested</th><td>{FormatBool(meta.AudioSwitchRequested)}</td></tr>");
    }

    private static void AppendSessionConfigTextLines(
        StringBuilder sb,
        SessionDiagnosticMetadata meta,
        StabilityOptimizationFlags flags,
        Func<string?, string> S)
    {
        sb.AppendLine($"Target FPS Mode: {meta.TargetFpsLabel}");
        sb.AppendLine($"Sync Strategy: {FormatSyncStrategy(meta.SyncStrategy)}");
        sb.AppendLine($"Target Display: {S(meta.TargetDisplayLabel)}");
        sb.AppendLine($"VRR Requested / Supported: {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)}");
        sb.AppendLine($"HDR Automation: {meta.HdrMode}");
        sb.AppendLine($"Audio Switch Requested: {FormatBool(meta.AudioSwitchRequested)}");
        sb.AppendLine($"Active Boosts: {FormatFlags(flags)}");
    }

    private static void AppendTechnicalTextLines(
        StringBuilder sb,
        SessionDiagnosticMetadata meta,
        StabilityOptimizationFlags flags,
        FrameStabilitySnapshot frame,
        SystemTelemetrySample? sys,
        bool redactBackgroundProcess,
        string? bgName,
        string? culprit)
    {
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);
        AppendSessionConfigTextLines(sb, meta, flags, S);
        sb.AppendLine($"Scanout Jitter: {frame.ScanoutJitterMs:0.0} ms, Scanout Judder: {frame.ScanoutJudderCount}");
        sb.AppendLine($"GPU Wait: {frame.GpuWaitTimeMs:0.0} ms, Active SyncInterval: {(frame.ActiveSyncInterval == 0 ? "VRR (0)" : frame.ActiveSyncInterval.ToString())}");
        if (sys is not null)
        {
            sb.AppendLine($"Target CPU: {sys.TargetProcessCpuPercent:0.0}% (peak thread {sys.TargetPeakThreadCpuPercent:0.0}%)");
            sb.AppendLine($"System CPU: {sys.SystemCpuPercent:0.0}%");
            sb.AppendLine($"RAM: {sys.RamUsagePercent:0.0}% ({sys.AvailableRamMb} MB free), working set {sys.TargetWorkingSetMb:0.0} MB, page faults {sys.TargetPageFaultsPerSec:0}/s");
            if (sys.GpuUtilizationPercent.HasValue || sys.VramUsagePercent.HasValue)
            {
                sb.AppendLine($"GPU / VRAM: 3D load {sys.GpuUtilizationPercent?.ToString("0.0") ?? "n/a"}%, VRAM {sys.VramUsagePercent?.ToString("0.0") ?? "n/a"}%");
            }
            if (!string.IsNullOrWhiteSpace(sys.TopBackgroundProcessName))
            {
                string displayBg = redactBackgroundProcess ? "[Redacted]" : S(sys.TopBackgroundProcessName);
                sb.AppendLine($"Top Background Process: {displayBg} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)");
            }
            sb.AppendLine($"Windows Power Saver Active: {(sys.IsPowerSaverPlanActive ? "Yes" : "No")}");
        }
    }

    private static string FormatAttachState(DiagnosticAttachState state) => state switch
    {
        DiagnosticAttachState.BlockedExecutable => "Blocked Executable",
        DiagnosticAttachState.AttachFailed => "Attach Failed",
        DiagnosticAttachState.HookLoadedNoTelemetry => "Hook Loaded (No Telemetry Yet)",
        DiagnosticAttachState.GraphicsApiUnrecognized => "Active (Unrecognized Graphics API)",
        DiagnosticAttachState.ActiveTelemetry => "Active (Receiving Telemetry)",
        DiagnosticAttachState.SessionEnded => "Game Session Ended",
        _ => "Idle (No Session)"
    };

    private static string FormatSyncStrategy(SyncStrategy strategy) => strategy switch
    {
        SyncStrategy.Vrr => "VRR (FreeSync / G-Sync)",
        _ => "Fixed Integer Refresh"
    };

    private static string FormatBool(bool value) => value ? "Yes" : "No";

    private static string SanitizeDisplayLabel(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "Primary Display" : ScrubPathsAndIdentities(raw.Trim());

    private static string SanitizeReportText(
        string? text,
        bool redactBackgroundProcess,
        string? backgroundProcessName,
        string? culpritProcessName)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        string result = ScrubPathsAndIdentities(text);
        if (redactBackgroundProcess)
        {
            if (!string.IsNullOrWhiteSpace(backgroundProcessName))
            {
                result = result.Replace(backgroundProcessName, "[Redacted]", StringComparison.OrdinalIgnoreCase);
            }
            if (!string.IsNullOrWhiteSpace(culpritProcessName))
            {
                result = result.Replace(culpritProcessName, "[Redacted]", StringComparison.OrdinalIgnoreCase);
            }
        }

        return result;
    }

    private static string ScrubPathsAndIdentities(string text)
    {
        string result = WindowsPathRegex().Replace(text, "<redacted-path>");
        result = UnixHomePathRegex().Replace(result, "<redacted-path>");

        string machine = Environment.MachineName;
        if (!string.IsNullOrWhiteSpace(machine) && machine.Length >= 3)
        {
            result = result.Replace(machine, "<redacted-host>", StringComparison.OrdinalIgnoreCase);
        }

        return result;
    }

    [GeneratedRegex(@"[A-Za-z]:\\[^\s""'<>|,;)\]]+")]
    private static partial Regex WindowsPathRegex();

    [GeneratedRegex(@"/(?:home|Users)/[^\s""'<>|,;)\]]+")]
    private static partial Regex UnixHomePathRegex();

    private static string GetCadenceVersion()
    {
        try
        {
            Assembly asm = typeof(StabilityGuardService).Assembly;
            string? info = asm.GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
            if (!string.IsNullOrWhiteSpace(info))
            {
                int plusIdx = info.IndexOf('+');
                string clean = plusIdx > 0 ? info[..plusIdx] : info;
                return clean.StartsWith('v') ? clean : $"v{clean}";
            }

            Version? ver = asm.GetName().Version;
            if (ver is not null)
            {
                return $"v{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            }
        }
        catch
        {
            // Ignore reflection fallback issues.
        }

        return "v1.6.0";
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
        _lastAttachState = DiagnosticAttachState.HookLoadedNoTelemetry;
        _lastAttachDetail = "Hook attached to process, waiting for first presented frame/telemetry.";
        _sessionMetadata = BuildSessionMetadata(profile, _lastAttachState, _lastAttachDetail);
        _lastManualOverrideSeq = _orchestrator.ManualOverrideSequence;
        _lastAppliedFlags = _orchestrator.ActiveOptimizationFlags;
        CurrentDiagnosis = null;
    }

    private void FinalizeSession(DateTimeOffset now)
    {
        SessionDiagnosticMetadata? finalMeta = _sessionMetadata is null
            ? null
            : _sessionMetadata with
            {
                AttachState = DiagnosticAttachState.SessionEnded,
                AttachStateDetail = "Previous game session completed cleanly."
            };

        LastSessionSummary = _analyzer.BuildSessionSummary(
            _sessionGameDisplayName,
            _sessionExeName,
            _lastApi,
            _sessionStartedAtUtc,
            now,
            _lastAppliedFlags) with
        {
            Metadata = finalMeta
        };

        _logger.Info("Stability", $"Session summary for '{_sessionGameDisplayName}': {LastSessionSummary.SummaryText}");

        CurrentDiagnosis = null;
        _sessionActive = false;
        _activePid = 0;
        _lastAppliedFlags = StabilityOptimizationFlags.None;
        _lastAttachState = DiagnosticAttachState.SessionEnded;
        _lastAttachDetail = "Previous game session completed cleanly.";
        _sessionMetadata = finalMeta;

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
            if (_disposed)
            {
                return null;
            }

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
            Task sampleTask = Task.Run(() =>
            {
                try
                {
                    SystemTelemetrySample? sampled = _telemetryProvider.Sample(pid);
                    if (sampled is not null)
                    {
                        lock (_sync)
                        {
                            if (!_disposed && _sessionGeneration == capturedGen)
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
            lock (_sync)
            {
                _backgroundSampleTask = sampleTask;
            }
        }

        lock (_sync)
        {
            return _latestSystemSample;
        }
    }

    public void Dispose()
    {
        Task? pendingTask;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            pendingTask = _backgroundSampleTask;
        }

        if (pendingTask is not null && !pendingTask.IsCompleted)
        {
            try
            {
                pendingTask.Wait(TimeSpan.FromSeconds(2));
            }
            catch
            {
                // Ignore background sampling exceptions during disposal.
            }
        }

        _telemetryProvider.Dispose();
    }
}
