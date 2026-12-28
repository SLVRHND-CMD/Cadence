using System.Globalization;
using System.Net;
using System.Reflection;
using System.Text;
using System.Text.RegularExpressions;
using Cadence.Models;

namespace Cadence.Services;

internal readonly record struct StabilityReportContext(
    string CadenceVersion,
    SessionDiagnosticMetadata Metadata,
    StabilityDiagnosis? CurrentDiagnosis,
    SessionHealthSummary? LastSessionSummary,
    bool SessionActive,
    string SessionGameDisplayName,
    string SessionExeName,
    NativeGraphicsApi LastApi);

internal static partial class StabilityDiagnosticReportBuilder
{
    internal const string TelemetryDisclaimer =
        "Note: Bottleneck verdicts are telemetry-based estimates and suggest likely causes rather than proving a single root cause.";

    internal static string BuildSummaryText(in StabilityReportContext ctx, bool redactBackgroundProcess)
    {
        SessionDiagnosticMetadata meta = ctx.Metadata;
        string? bgName = ctx.CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = ctx.CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine($"Cadence {ctx.CadenceVersion} — Diagnostic Summary");
        sb.AppendLine($"Status: {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");

        if (ctx.CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"Game: {S(ctx.SessionGameDisplayName)} ({S(ctx.SessionExeName)}) | API: {ctx.LastApi}");
            sb.AppendLine($"Config: {meta.TargetFpsLabel} | Sync: {FormatSyncStrategy(meta.SyncStrategy)} | Display: {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"Automation: VRR {FormatBool(meta.VrrRequested)} (supported: {FormatBool(meta.VrrSupported)}) | HDR: {meta.HdrMode} | Audio Switch: {FormatBool(meta.AudioSwitchRequested)}");
            sb.AppendLine($"Verdict: {diag.Verdict} — {S(diag.Headline)}");
            if (diag.Details is { } summaryDetails)
            {
                sb.AppendLine($"Confidence: {summaryDetails.Confidence}");
            }
            sb.AppendLine($"Metrics: On-Budget {diag.OnBudgetPercent:0.0}% | 1% Low {diag.LatestFrame.OnePercentLowFps:0.0} FPS | P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms | Hitches {diag.SessionHitchCount}");
            if (!string.IsNullOrWhiteSpace(diag.LatestSystem?.TopBackgroundProcessName))
            {
                string displayBg = redactBackgroundProcess ? "[Redacted]" : S(diag.LatestSystem.TopBackgroundProcessName);
                sb.AppendLine($"Top Background Process: {displayBg} ({diag.LatestSystem.TopBackgroundProcessCpuPercent:0.0}% CPU)");
            }
            sb.AppendLine($"Recommendation: {S(diag.Recommendation)}");
        }
        else if (ctx.LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
        {
            sb.AppendLine($"Last Game: {S(sum.GameDisplayName)} ({S(sum.ExeName)}) | API: {sum.GraphicsApi} | Duration: {sum.Duration:hh\\:mm\\:ss}");
            sb.AppendLine($"Config: {meta.TargetFpsLabel} | Sync: {FormatSyncStrategy(meta.SyncStrategy)} | Display: {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"Automation: VRR {FormatBool(meta.VrrRequested)} (supported: {FormatBool(meta.VrrSupported)}) | HDR: {meta.HdrMode} | Audio Switch: {FormatBool(meta.AudioSwitchRequested)}");
            sb.AppendLine($"Verdict: {sum.DominantVerdict} | On-Budget {sum.OnBudgetPercent:0.0}% | Avg 1% Low {sum.AvgOnePercentLowFps:0.0} FPS | Hitches {sum.TotalHitches}");
        }
        else if (ctx.SessionActive)
        {
            sb.AppendLine($"Game: {S(ctx.SessionGameDisplayName)} ({S(ctx.SessionExeName)}) | API: {ctx.LastApi}");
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

    internal static string BuildTextReport(in StabilityReportContext ctx, bool redactBackgroundProcess)
    {
        SessionDiagnosticMetadata meta = ctx.Metadata;
        string? bgName = ctx.CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = ctx.CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine("Cadence — Stability Guard Diagnostic Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"Cadence Version: {ctx.CadenceVersion}");
        sb.AppendLine($"Attach / Session State: {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");
        sb.AppendLine();

        if (ctx.CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"Active Session: {S(ctx.SessionGameDisplayName)} ({S(ctx.SessionExeName)})");
            sb.AppendLine($"Graphics API: {ctx.LastApi}");
            sb.AppendLine($"Verdict: {diag.Verdict} — {S(diag.Headline)}");
            if (diag.Details is { } textDetails)
            {
                sb.AppendLine($"Confidence: {textDetails.Confidence}");
                if (!string.IsNullOrWhiteSpace(textDetails.DataQualityNote))
                {
                    sb.AppendLine($"Data Quality Note: {S(textDetails.DataQualityNote)}");
                }
            }
            sb.AppendLine($"Detail: {S(diag.Detail)}");
            sb.AppendLine($"Recommendation: {S(diag.Recommendation)}");
            sb.AppendLine($"On-Budget Frames: {diag.OnBudgetPercent:0.0}%");
            sb.AppendLine($"Session Hitches: {diag.SessionHitchCount}");
            sb.AppendLine($"Render Work: avg {diag.LatestFrame.AvgWorkTimeMs:0.0} ms, last {diag.LatestFrame.LastWorkTimeMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0.0}% headroom)");
            sb.AppendLine($"Frame Consistency: 1% low {diag.LatestFrame.OnePercentLowFps:0.0} FPS, P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms, jitter {diag.LatestFrame.JitterMs:0.0} ms");
            sb.AppendLine(TelemetryDisclaimer);
            sb.AppendLine();
            if (diag.Details is { Evidence.Count: > 0 } evidenceDetails)
            {
                sb.AppendLine("Supporting Evidence");
                foreach (DiagnosisEvidence item in evidenceDetails.Evidence)
                {
                    sb.AppendLine($"- {item.Metric}: {FormatEvidenceValue(item)} [{item.Source}] — {S(item.Interpretation)}");
                }
                sb.AppendLine();
            }
            sb.AppendLine("Technical Details");
            AppendTechnicalTextLines(sb, meta, diag.ActiveOptimizations, diag.LatestFrame, diag.LatestSystem, redactBackgroundProcess, bgName, culprit, diag);
        }
        else if (ctx.LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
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
            if (sum.LastFrameSnapshot is { } lastFrame)
            {
                sb.AppendLine($"GPU Execution: {FormatGpuExecution(lastFrame)}");
                sb.AppendLine($"GPU Wait: {lastFrame.GpuWaitTimeMs:0.0} ms, Active SyncInterval: {FormatActiveSyncInterval(lastFrame)}");
                AppendPresentDiagText(sb, lastFrame);
            }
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

    internal static string BuildMarkdownReport(in StabilityReportContext ctx, bool redactBackgroundProcess)
    {
        SessionDiagnosticMetadata meta = ctx.Metadata;
        string? bgName = ctx.CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = ctx.CurrentDiagnosis?.CulpritProcessName;
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);

        var sb = new StringBuilder();
        sb.AppendLine("# Cadence — Stability Guard Diagnostic Report");
        sb.AppendLine($"Generated: {DateTimeOffset.Now:yyyy-MM-dd HH:mm:ss zzz}");
        sb.AppendLine($"- **Cadence Version:** {ctx.CadenceVersion}");
        sb.AppendLine($"- **Attach / Session State:** {FormatAttachState(meta.AttachState)} — {S(meta.AttachStateDetail)}");
        sb.AppendLine();

        if (ctx.CurrentDiagnosis is { } diag)
        {
            sb.AppendLine($"## Active Session — {S(ctx.SessionGameDisplayName)} (`{S(ctx.SessionExeName)}`)");
            sb.AppendLine($"- **Graphics API:** {ctx.LastApi}");
            sb.AppendLine($"- **Verdict:** {diag.Verdict} — {S(diag.Headline)}");
            if (diag.Details is { } mdDetails)
            {
                sb.AppendLine($"- **Confidence:** {mdDetails.Confidence}");
                if (!string.IsNullOrWhiteSpace(mdDetails.DataQualityNote))
                {
                    sb.AppendLine($"- **Data Quality Note:** {S(mdDetails.DataQualityNote)}");
                }
            }
            sb.AppendLine($"- **Detail:** {S(diag.Detail)}");
            sb.AppendLine($"- **Recommendation:** {S(diag.Recommendation)}");
            sb.AppendLine($"- **On-Budget Frames:** {diag.OnBudgetPercent:0.0}%");
            sb.AppendLine($"- **Session Hitches:** {diag.SessionHitchCount}");
            sb.AppendLine($"- **Render Work:** avg {diag.LatestFrame.AvgWorkTimeMs:0.0} ms, last {diag.LatestFrame.LastWorkTimeMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0.0}% headroom)");
            sb.AppendLine($"- **Frame Consistency:** 1% low {diag.LatestFrame.OnePercentLowFps:0.0} FPS, P99 {diag.LatestFrame.P99FrameTimeMs:0.0} ms, jitter {diag.LatestFrame.JitterMs:0.0} ms");
            sb.AppendLine($"- **Scanout Jitter:** {diag.LatestFrame.ScanoutJitterMs:0.0} ms, **Scanout Judder:** {diag.LatestFrame.ScanoutJudderCount}");
            sb.AppendLine($"- **GPU Execution:** {FormatGpuExecution(diag)}");
            sb.AppendLine($"- **GPU Wait:** {diag.LatestFrame.GpuWaitTimeMs:0.0} ms, **Active SyncInterval:** {FormatActiveSyncInterval(diag.LatestFrame)}");
            sb.AppendLine($"- **Active Boosts:** {FormatFlags(diag.ActiveOptimizations)}");
            sb.AppendLine();
            sb.AppendLine($"> {TelemetryDisclaimer}");
            if (diag.Details is { Evidence.Count: > 0 } mdEvidence)
            {
                sb.AppendLine();
                sb.AppendLine("### Supporting Evidence");
                foreach (DiagnosisEvidence item in mdEvidence.Evidence)
                {
                    sb.AppendLine($"- **{item.Metric}:** {FormatEvidenceValue(item)} *({item.Source})* — {S(item.Interpretation)}");
                }
            }
            sb.AppendLine();
            sb.AppendLine("### Technical Details");
            sb.AppendLine($"- **Target FPS Mode:** {meta.TargetFpsLabel}");
            sb.AppendLine($"- **Sync Strategy:** {FormatSyncStrategy(meta.SyncStrategy)}");
            sb.AppendLine($"- **Pacing Mode:** {meta.PacingMode}");
            sb.AppendLine($"- **Target Display:** {S(meta.TargetDisplayLabel)}");
            sb.AppendLine($"- **VRR Requested / Supported / Currently Enabled:** {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)} / {FormatNullableBool(meta.VrrCurrentlyEnabled)}");
            sb.AppendLine($"- **Allow Tearing / GPU Fence Requested:** {FormatBool(meta.AllowTearingRequested)} / {FormatBool(meta.GpuFencePacingRequested)}");
            sb.AppendLine($"- **HDR Automation:** {meta.HdrMode}");
            sb.AppendLine($"- **Audio Switch Requested:** {FormatBool(meta.AudioSwitchRequested)}");
            AppendPresentDiagMarkdown(sb, diag.LatestFrame);

            if (diag.LatestSystem is { } sys)
            {
                sb.AppendLine();
                sb.AppendLine("### System Telemetry Snapshot");
                sb.AppendLine($"- **Telemetry Freshness:** {FormatSystemFreshness(diag)} (periodic Windows telemetry)");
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
        else if (ctx.LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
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
            if (sum.LastFrameSnapshot is { } lastFrame)
            {
                sb.AppendLine($"- **GPU Execution:** {FormatGpuExecution(lastFrame)}");
                sb.AppendLine($"- **GPU Wait:** {lastFrame.GpuWaitTimeMs:0.0} ms");
                sb.AppendLine($"- **Active SyncInterval:** {FormatActiveSyncInterval(lastFrame)}");
                AppendPresentDiagMarkdown(sb, lastFrame);
            }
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

    internal static string BuildHtmlReport(in StabilityReportContext ctx, bool redactBackgroundProcess)
    {
        static string E(string? value) => WebUtility.HtmlEncode(value ?? string.Empty);

        static string SvgBar(string label, double percent, string fillHex)
        {
            double clamped = double.IsFinite(percent) ? Math.Clamp(percent, 0.0, 100.0) : 0.0;
            string width = clamped.ToString("0.0", CultureInfo.InvariantCulture);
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

        SessionDiagnosticMetadata meta = ctx.Metadata;
        string? bgName = ctx.CurrentDiagnosis?.LatestSystem?.TopBackgroundProcessName;
        string? culprit = ctx.CurrentDiagnosis?.CulpritProcessName;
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
        sb.AppendLine($"<div class=\"header\"><div class=\"brand\">Cadence {E(ctx.CadenceVersion)} — Stability Guard Report</div><div class=\"meta\">Generated {E(DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss zzz"))}</div></div>");
        sb.AppendLine($"<div class=\"card\"><p class=\"muted\"><strong>Session Status:</strong> {E(FormatAttachState(meta.AttachState))} — {E(S(meta.AttachStateDetail))}</p></div>");

        if (ctx.CurrentDiagnosis is { } diag)
        {
            string color = VerdictColor(diag.Verdict);
            string syncText = FormatActiveSyncInterval(diag.LatestFrame, htmlSubLabel: true);
            sb.AppendLine("<div class=\"card\">");
            sb.AppendLine($"<span class=\"badge\" style=\"background:{color}\">{E(diag.Verdict.ToString())}</span>");
            if (diag.Details is { } htmlDetails)
            {
                sb.AppendLine($" <span class=\"muted\"><strong>Confidence:</strong> {E(htmlDetails.Confidence.ToString())}</span>");
            }
            sb.AppendLine($"<h2>{E(S(ctx.SessionGameDisplayName))} <span class=\"muted\">({E(S(ctx.SessionExeName))} • {E(ctx.LastApi.ToString())})</span></h2>");
            sb.AppendLine($"<p><strong>{E(S(diag.Headline))}</strong></p>");
            sb.AppendLine($"<p class=\"muted\">{E(S(diag.Detail))}</p>");
            if (diag.Details is { DataQualityNote: { Length: > 0 } dqNote })
            {
                sb.AppendLine($"<p class=\"muted\"><strong>Data Quality Note:</strong> {E(S(dqNote))}</p>");
            }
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
            sb.AppendLine(KpiCard("GPU Execution", FormatGpuExecution(diag), "Timestamp query"));
            sb.AppendLine(KpiCard("GPU Wait", $"{diag.LatestFrame.GpuWaitTimeMs:0.0} ms", "Fence/query wait"));
            sb.AppendLine(KpiCard("Active Boosts", FormatFlags(diag.ActiveOptimizations)));
            sb.AppendLine("</div>");
            sb.AppendLine($"<p class=\"muted\" style=\"margin-top:12px\">{E(TelemetryDisclaimer)}</p></div>");

            sb.AppendLine("<div class=\"card\"><details><summary>Technical Details</summary>");
            if (diag.Details is { Evidence.Count: > 0 } htmlEvidence)
            {
                sb.AppendLine("<h3 style=\"margin-top:12px;font-size:14px\">Supporting Evidence</h3><table>");
                sb.AppendLine("<tr><th>Metric</th><th>Value</th><th>Source</th><th>Interpretation</th></tr>");
                foreach (DiagnosisEvidence item in htmlEvidence.Evidence)
                {
                    sb.AppendLine($"<tr><td>{E(item.Metric)}</td><td>{E(FormatEvidenceValue(item))}</td><td>{E(item.Source)}</td><td>{E(S(item.Interpretation))}</td></tr>");
                }
                sb.AppendLine("</table>");
            }
            sb.AppendLine("<table>");
            AppendSessionMetadataHtmlRows(sb, meta, E, S);
            AppendPresentDiagHtmlRows(sb, diag.LatestFrame, E);
            if (diag.LatestSystem is { } sys)
            {
                sb.AppendLine($"<tr><th>Telemetry Freshness</th><td>{E(FormatSystemFreshness(diag))} (periodic Windows telemetry)</td></tr>");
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
        else if (ctx.LastSessionSummary is { } sum && meta.AttachState == DiagnosticAttachState.SessionEnded)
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
            if (sum.LastFrameSnapshot is { } lastFrame)
            {
                sb.AppendLine($"<tr><th>GPU Execution</th><td>{E(FormatGpuExecution(lastFrame))}</td></tr>");
                sb.AppendLine($"<tr><th>GPU Wait</th><td>{E($"{lastFrame.GpuWaitTimeMs:0.0} ms")}</td></tr>");
                sb.AppendLine($"<tr><th>Active SyncInterval</th><td>{E(FormatActiveSyncInterval(lastFrame))}</td></tr>");
                AppendPresentDiagHtmlRows(sb, lastFrame, E);
            }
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

    internal static string FormatFlags(StabilityOptimizationFlags flags)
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

    internal static string SanitizeDisplayLabel(string? raw) =>
        string.IsNullOrWhiteSpace(raw) ? "Primary Display" : ScrubPathsAndIdentities(raw.Trim());

    internal static string GetCadenceVersion() => AppVersionInfo.DiagnosticVersion;

    private static void AppendSessionMetadataHtmlRows(
        StringBuilder sb,
        SessionDiagnosticMetadata meta,
        Func<string?, string> E,
        Func<string?, string> S)
    {
        sb.AppendLine($"<tr><th>Cadence Version</th><td>{E(meta.CadenceVersion)}</td></tr>");
        sb.AppendLine($"<tr><th>Target FPS Mode</th><td>{E(meta.TargetFpsLabel)}</td></tr>");
        sb.AppendLine($"<tr><th>Sync Strategy</th><td>{E(FormatSyncStrategy(meta.SyncStrategy))}</td></tr>");
        sb.AppendLine($"<tr><th>Pacing Mode</th><td>{E(meta.PacingMode.ToString())}</td></tr>");
        sb.AppendLine($"<tr><th>Target Display</th><td>{E(S(meta.TargetDisplayLabel))}</td></tr>");
        sb.AppendLine($"<tr><th>VRR Requested / Supported / Currently Enabled</th><td>{FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)} / {FormatNullableBool(meta.VrrCurrentlyEnabled)}</td></tr>");
        sb.AppendLine($"<tr><th>Allow Tearing / GPU Fence Requested</th><td>{FormatBool(meta.AllowTearingRequested)} / {FormatBool(meta.GpuFencePacingRequested)}</td></tr>");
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
        sb.AppendLine($"Pacing Mode: {meta.PacingMode}");
        sb.AppendLine($"Target Display: {S(meta.TargetDisplayLabel)}");
        sb.AppendLine($"VRR Requested / Supported / Currently Enabled: {FormatBool(meta.VrrRequested)} / {FormatBool(meta.VrrSupported)} / {FormatNullableBool(meta.VrrCurrentlyEnabled)}");
        sb.AppendLine($"Allow Tearing / GPU Fence Requested: {FormatBool(meta.AllowTearingRequested)} / {FormatBool(meta.GpuFencePacingRequested)}");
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
        string? culprit,
        StabilityDiagnosis diag)
    {
        string S(string? text) => SanitizeReportText(text, redactBackgroundProcess, bgName, culprit);
        AppendSessionConfigTextLines(sb, meta, flags, S);
        sb.AppendLine($"Scanout Jitter: {frame.ScanoutJitterMs:0.0} ms, Scanout Judder: {frame.ScanoutJudderCount}");
        sb.AppendLine($"GPU Execution: {FormatGpuExecution(diag)}");
        sb.AppendLine($"GPU Wait: {frame.GpuWaitTimeMs:0.0} ms, Active SyncInterval: {FormatActiveSyncInterval(frame)}");
        AppendPresentDiagText(sb, frame);
        if (sys is not null)
        {
            sb.AppendLine($"Telemetry Freshness: {FormatSystemFreshness(diag)} (periodic Windows telemetry)");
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

    internal static string FormatActiveSyncInterval(FrameStabilitySnapshot frame, bool htmlSubLabel = false)
    {
        if (!frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.HasSample))
        {
            if (frame.ActiveSyncInterval == 0)
            {
                return "VRR (0)";
            }

            return htmlSubLabel ? $"Fixed ({frame.ActiveSyncInterval})" : frame.ActiveSyncInterval.ToString();
        }

        if (frame.ActiveSyncInterval == 0)
        {
            return frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.PresentAllowTearing)
                ? "0 (VRR Tearing)"
                : "0 (No Tearing Flag)";
        }

        return htmlSubLabel ? $"Fixed ({frame.ActiveSyncInterval})" : frame.ActiveSyncInterval.ToString();
    }

    private static string FormatAvgScanoutInterval(FrameStabilitySnapshot frame) =>
        frame.AvgScanoutIntervalMs > 0.0 && double.IsFinite(frame.AvgScanoutIntervalMs)
            ? $"{frame.AvgScanoutIntervalMs:0.00} ms"
            : "n/a";

    private static string FormatScanoutSource(FrameStabilitySnapshot frame) =>
        frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.ScanoutHardwareStats)
            ? "DXGI_FRAME_STATISTICS (Hardware)"
            : "Post-Present QPC (Fallback)";

    private static void AppendPresentDiagText(StringBuilder sb, FrameStabilitySnapshot frame)
    {
        if (!frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.HasSample))
        {
            return;
        }

        NativePresentDiagFlags flags = frame.PresentDiagFlags;
        sb.AppendLine();
        sb.AppendLine("Presentation & VRR Path");
        sb.AppendLine($"- SwapChain Creation Intercepted: {(flags.HasFlag(NativePresentDiagFlags.SwapChainIntercepted) ? "Yes (CreateSwapChain)" : "No (Late Attach)")}");
        sb.AppendLine($"- SwapChain ALLOW_TEARING: {FormatBool(flags.HasFlag(NativePresentDiagFlags.SwapChainAllowTearing))}");
        sb.AppendLine($"- Present ALLOW_TEARING Injected: {FormatBool(flags.HasFlag(NativePresentDiagFlags.PresentAllowTearing))}");
        sb.AppendLine($"- Presentation Mode: {(flags.HasFlag(NativePresentDiagFlags.ExclusiveFullscreen) ? "Exclusive Fullscreen" : "Windowed / Borderless")}");
        sb.AppendLine($"- Present SyncInterval (Raw -> Effective): {frame.RawSyncInterval} -> {frame.ActiveSyncInterval}");
        sb.AppendLine($"- Waitable SwapChain Active: {(flags.HasFlag(NativePresentDiagFlags.WaitableSwapChainActive) ? "Yes (MaxFrameLatency=1)" : "No")}");
        sb.AppendLine($"- Flip Model Upgraded: {FormatBool(flags.HasFlag(NativePresentDiagFlags.FlipUpgraded))}");
        sb.AppendLine($"- Scanout Timing: avg {FormatAvgScanoutInterval(frame)}, jitter {frame.ScanoutJitterMs:0.00} ms, judder {frame.ScanoutJudderCount}, source {FormatScanoutSource(frame)}");
    }

    private static void AppendPresentDiagMarkdown(StringBuilder sb, FrameStabilitySnapshot frame)
    {
        if (!frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.HasSample))
        {
            return;
        }

        NativePresentDiagFlags flags = frame.PresentDiagFlags;
        sb.AppendLine();
        sb.AppendLine("### Presentation & VRR Path");
        sb.AppendLine($"- **SwapChain Creation Intercepted:** {(flags.HasFlag(NativePresentDiagFlags.SwapChainIntercepted) ? "Yes (CreateSwapChain)" : "No (Late Attach)")}");
        sb.AppendLine($"- **SwapChain ALLOW_TEARING:** {FormatBool(flags.HasFlag(NativePresentDiagFlags.SwapChainAllowTearing))}");
        sb.AppendLine($"- **Present ALLOW_TEARING Injected:** {FormatBool(flags.HasFlag(NativePresentDiagFlags.PresentAllowTearing))}");
        sb.AppendLine($"- **Presentation Mode:** {(flags.HasFlag(NativePresentDiagFlags.ExclusiveFullscreen) ? "Exclusive Fullscreen" : "Windowed / Borderless")}");
        sb.AppendLine($"- **Present SyncInterval (Raw -> Effective):** {frame.RawSyncInterval} -> {frame.ActiveSyncInterval}");
        sb.AppendLine($"- **Waitable SwapChain Active:** {(flags.HasFlag(NativePresentDiagFlags.WaitableSwapChainActive) ? "Yes (MaxFrameLatency=1)" : "No")}");
        sb.AppendLine($"- **Flip Model Upgraded:** {FormatBool(flags.HasFlag(NativePresentDiagFlags.FlipUpgraded))}");
        sb.AppendLine($"- **Scanout Timing:** avg {FormatAvgScanoutInterval(frame)}, jitter {frame.ScanoutJitterMs:0.00} ms, judder {frame.ScanoutJudderCount}, source {FormatScanoutSource(frame)}");
    }

    private static void AppendPresentDiagHtmlRows(
        StringBuilder sb,
        FrameStabilitySnapshot frame,
        Func<string?, string> E)
    {
        if (!frame.PresentDiagFlags.HasFlag(NativePresentDiagFlags.HasSample))
        {
            return;
        }

        NativePresentDiagFlags flags = frame.PresentDiagFlags;
        sb.AppendLine($"<tr><th colspan=\"2\">Presentation &amp; VRR Path</th></tr>");
        sb.AppendLine($"<tr><th>SwapChain Creation Intercepted</th><td>{E(flags.HasFlag(NativePresentDiagFlags.SwapChainIntercepted) ? "Yes (CreateSwapChain)" : "No (Late Attach)")}</td></tr>");
        sb.AppendLine($"<tr><th>SwapChain ALLOW_TEARING</th><td>{FormatBool(flags.HasFlag(NativePresentDiagFlags.SwapChainAllowTearing))}</td></tr>");
        sb.AppendLine($"<tr><th>Present ALLOW_TEARING Injected</th><td>{FormatBool(flags.HasFlag(NativePresentDiagFlags.PresentAllowTearing))}</td></tr>");
        sb.AppendLine($"<tr><th>Presentation Mode</th><td>{E(flags.HasFlag(NativePresentDiagFlags.ExclusiveFullscreen) ? "Exclusive Fullscreen" : "Windowed / Borderless")}</td></tr>");
        sb.AppendLine($"<tr><th>Present SyncInterval (Raw -&gt; Effective)</th><td>{frame.RawSyncInterval} -&gt; {frame.ActiveSyncInterval}</td></tr>");
        sb.AppendLine($"<tr><th>Waitable SwapChain Active</th><td>{E(flags.HasFlag(NativePresentDiagFlags.WaitableSwapChainActive) ? "Yes (MaxFrameLatency=1)" : "No")}</td></tr>");
        sb.AppendLine($"<tr><th>Flip Model Upgraded</th><td>{FormatBool(flags.HasFlag(NativePresentDiagFlags.FlipUpgraded))}</td></tr>");
        sb.AppendLine($"<tr><th>Scanout Timing</th><td>{E($"avg {FormatAvgScanoutInterval(frame)}, jitter {frame.ScanoutJitterMs:0.00} ms, judder {frame.ScanoutJudderCount}, source {FormatScanoutSource(frame)}")}</td></tr>");
    }

    internal static string FormatGpuExecution(StabilityDiagnosis diag)
    {
        MetricMeasurement? metric = diag.Instrumentation?.GpuExecutionTime;
        if (metric is { HasValidValue: true, Value: double ms })
        {
            return $"{ms:0.0} ms";
        }

        InstrumentationStatus status = metric?.Status ?? diag.LatestFrame.GpuExecutionStatus;
        return status.ToString();
    }

    internal static string FormatGpuExecution(FrameStabilitySnapshot frame)
    {
        if (frame.GpuExecutionStatus == InstrumentationStatus.Available &&
            frame.GpuExecutionTimeMs is double ms &&
            double.IsFinite(ms) &&
            ms > 0.0)
        {
            return $"{ms:0.0} ms";
        }

        return frame.GpuExecutionStatus.ToString();
    }

    internal static string FormatSystemFreshness(StabilityDiagnosis diag)
    {
        if (diag.SystemTelemetryAgeMs is double ageMs)
        {
            return $"{diag.SystemTelemetryFreshness} ({ageMs / 1000.0:0.0} s old)";
        }

        return diag.SystemTelemetryFreshness.ToString();
    }

    internal static string FormatEvidenceValue(DiagnosisEvidence evidence)
    {
        if (evidence.ObservedValue is not double value || !double.IsFinite(value))
        {
            return "n/a";
        }

        return string.IsNullOrWhiteSpace(evidence.Unit)
            ? value.ToString("0.##", CultureInfo.InvariantCulture)
            : $"{value.ToString("0.##", CultureInfo.InvariantCulture)} {evidence.Unit}";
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

    private static string FormatNullableBool(bool? value) => value.HasValue ? FormatBool(value.Value) : "n/a";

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

    internal static string ScrubPathsAndIdentities(string text)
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
}
