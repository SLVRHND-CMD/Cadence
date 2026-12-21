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

    public string BuildDiagnosticReportMarkdown(bool redactBackgroundProcess = false)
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
                    string bgName = redactBackgroundProcess ? "[Redacted]" : sys.TopBackgroundProcessName;
                    sb.AppendLine($"- **Top Background Process:** {bgName} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)");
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
        sb.AppendLine(".footer{text-align:center;font-size:11px;color:var(--muted);margin-top:20px;}");
        sb.AppendLine("</style></head><body><div class=\"container\">");
        sb.AppendLine($"<div class=\"header\"><div class=\"brand\">Cadence — Stability Guard Report</div><div class=\"meta\">Generated {E(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"))}</div></div>");

        if (CurrentDiagnosis is { } diag)
        {
            string color = VerdictColor(diag.Verdict);
            string syncText = diag.LatestFrame.ActiveSyncInterval == 0 ? "VRR (0)" : $"Fixed ({diag.LatestFrame.ActiveSyncInterval})";
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<span class=\"badge\" style=\"background:{color}\">{E(diag.Verdict.ToString())}</span>");
            sb.AppendLine($"<h2>{E(_sessionGameDisplayName)} <span class=\"muted\">({E(_sessionExeName)} • {E(_lastApi.ToString())})</span></h2>");
            sb.AppendLine($"<p><strong>{E(diag.Headline)}</strong></p>");
            sb.AppendLine($"<p class=\"muted\">{E(diag.Detail)}</p>");
            sb.AppendLine($"<p><strong>Recommendation:</strong> {E(diag.Recommendation)}</p>");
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
            sb.AppendLine("</div></div>");

            if (diag.LatestSystem is { } sys)
            {
                sb.AppendLine("<div class=\"card\"><h2>System Telemetry Snapshot</h2><table>");
                sb.AppendLine($"<tr><th>Target CPU</th><td>{sys.TargetProcessCpuPercent:0.0}% (peak thread {sys.TargetPeakThreadCpuPercent:0.0}%)</td></tr>");
                sb.AppendLine($"<tr><th>System CPU</th><td>{sys.SystemCpuPercent:0.0}%</td></tr>");
                sb.AppendLine($"<tr><th>RAM</th><td>{sys.RamUsagePercent:0.0}% ({sys.AvailableRamMb} MB free) • Working set {sys.TargetWorkingSetMb:0.0} MB • Page faults {sys.TargetPageFaultsPerSec:0}/s</td></tr>");
                if (sys.GpuUtilizationPercent.HasValue || sys.VramUsagePercent.HasValue)
                {
                    sb.AppendLine($"<tr><th>GPU / VRAM</th><td>3D load {E(sys.GpuUtilizationPercent?.ToString("0.0") ?? "n/a")}% • VRAM {E(sys.VramUsagePercent?.ToString("0.0") ?? "n/a")}%</td></tr>");
                }
                if (!string.IsNullOrWhiteSpace(sys.TopBackgroundProcessName))
                {
                    string bgName = redactBackgroundProcess ? "[Redacted]" : sys.TopBackgroundProcessName;
                    sb.AppendLine($"<tr><th>Top Background Process</th><td>{E(bgName)} ({sys.TopBackgroundProcessCpuPercent:0.0}% CPU)</td></tr>");
                }
                sb.AppendLine($"<tr><th>Windows Power Saver</th><td>{(sys.IsPowerSaverPlanActive ? "Active" : "Off")}</td></tr>");
                sb.AppendLine("</table></div>");
            }
        }
        else if (LastSessionSummary is { } sum)
        {
            string color = VerdictColor(sum.DominantVerdict);
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<span class=\"badge\" style=\"background:{color}\">{E(sum.DominantVerdict.ToString())}</span>");
            sb.AppendLine($"<h2>Last Session — {E(sum.GameDisplayName)} <span class=\"muted\">({E(sum.ExeName)} • {E(sum.GraphicsApi.ToString())} • {E(sum.Duration.ToString(@"hh\:mm\:ss"))})</span></h2>");
            sb.AppendLine($"<p>{E(sum.SummaryText)}</p>");
            sb.AppendLine($"<p><strong>Recommendation:</strong> {E(sum.RecommendationText)}</p>");
            sb.AppendLine(SvgBar("On-Budget Frames", sum.OnBudgetPercent, color));
            sb.AppendLine("<div class=\"grid\">");
            sb.AppendLine(KpiCard("On-Budget", $"{sum.OnBudgetPercent:0.0}%"));
            sb.AppendLine(KpiCard("Avg 1% Low", $"{sum.AvgOnePercentLowFps:0.0} FPS"));
            sb.AppendLine(KpiCard("Avg Render Work", $"{sum.AvgWorkTimeMs:0.00} ms"));
            sb.AppendLine(KpiCard("Total Hitches", sum.TotalHitches.ToString()));
            sb.AppendLine(KpiCard("Applied Boosts", FormatFlags(sum.AppliedOptimizations)));
            sb.AppendLine("</div></div>");
        }
        else
        {
            sb.AppendLine("<div class=\"card\"><h2>No Session Recorded</h2><p class=\"muted\">No active or completed game session has been recorded yet. Start a game with Cadence active and export again.</p></div>");
        }

        sb.AppendLine("<div class=\"footer\">Self-contained offline report exported by Cadence</div></div></body></html>");
        return sb.ToString();
    }

    public void ExportDiagnosticReport(string filePath, bool redactBackgroundProcess = false)
    {
        string? dir = Path.GetDirectoryName(filePath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        bool isHtml = filePath.EndsWith(".html", StringComparison.OrdinalIgnoreCase) ||
                      filePath.EndsWith(".htm", StringComparison.OrdinalIgnoreCase);
        string content = isHtml
            ? BuildDiagnosticReportHtml(redactBackgroundProcess)
            : BuildDiagnosticReportMarkdown(redactBackgroundProcess);
        File.WriteAllText(filePath, content, Encoding.UTF8);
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
