using System.IO;
using System.Text;
using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed class StabilityGuardService : IDisposable
{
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
            ? StabilityDiagnosticReportBuilder.GetCadenceVersion()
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
            now,
            _lastApi);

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

    public string BuildDiagnosticSummaryText(bool redactBackgroundProcess = false) =>
        StabilityDiagnosticReportBuilder.BuildSummaryText(BuildReportContext(), redactBackgroundProcess);

    public string BuildDiagnosticReportText(bool redactBackgroundProcess = false) =>
        StabilityDiagnosticReportBuilder.BuildTextReport(BuildReportContext(), redactBackgroundProcess);

    public string BuildDiagnosticReportMarkdown(bool redactBackgroundProcess = false) =>
        StabilityDiagnosticReportBuilder.BuildMarkdownReport(BuildReportContext(), redactBackgroundProcess);

    public string BuildDiagnosticReportHtml(bool redactBackgroundProcess = false) =>
        StabilityDiagnosticReportBuilder.BuildHtmlReport(BuildReportContext(), redactBackgroundProcess);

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

    public static string GetDefaultReportsDirectory() =>
        Path.Combine(AppContext.BaseDirectory, "Reports");

    public static string GetFallbackReportsDirectory() =>
        Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            "Cadence",
            "Reports");

    public string ExportQuickDiagnosticSnapshot(
        bool redactBackgroundProcess = true,
        string? reportsDirectory = null,
        DateTimeOffset? timestamp = null)
    {
        bool usingDefaultDir = string.IsNullOrWhiteSpace(reportsDirectory);
        string dir = usingDefaultDir
            ? GetDefaultReportsDirectory()
            : reportsDirectory!;
        DateTimeOffset ts = timestamp ?? DateTimeOffset.Now;

        string rawExe = _sessionActive
            ? _sessionExeName
            : (LastSessionSummary?.ExeName ?? "idle");
        string exeBase = Path.GetFileNameWithoutExtension(rawExe);
        var tagBuilder = new StringBuilder(Math.Min(exeBase.Length, 32));
        foreach (char ch in exeBase)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_')
            {
                tagBuilder.Append(ch);
                if (tagBuilder.Length >= 32)
                {
                    break;
                }
            }
        }
        string gameTag = tagBuilder.Length > 0 ? tagBuilder.ToString() : "session";
        string fileName = $"Cadence-Snapshot-{ts:yyyyMMdd-HHmmss}-{gameTag}.md";

        string primaryPath = Path.Combine(dir, fileName);
        if (!usingDefaultDir)
        {
            ExportDiagnosticReport(primaryPath, redactBackgroundProcess);
            return primaryPath;
        }

        try
        {
            ExportDiagnosticReport(primaryPath, redactBackgroundProcess);
            return primaryPath;
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException)
        {
            string fallbackPath = Path.Combine(GetFallbackReportsDirectory(), fileName);
            _logger.Warn("Stability", $"Could not write snapshot to '{dir}' ({ex.Message}); falling back to '{fallbackPath}'.");
            ExportDiagnosticReport(fallbackPath, redactBackgroundProcess);
            return fallbackPath;
        }
    }

    public static string FormatFlags(StabilityOptimizationFlags flags) =>
        StabilityDiagnosticReportBuilder.FormatFlags(flags);

    private StabilityReportContext BuildReportContext()
    {
        (DiagnosticAttachState attachState, string attachDetail) = ResolveCurrentAttachState();
        SessionDiagnosticMetadata meta = GetCurrentMetadata(attachState, attachDetail);
        return new StabilityReportContext(
            _cadenceVersion,
            meta,
            CurrentDiagnosis,
            LastSessionSummary,
            _sessionActive,
            _sessionGameDisplayName,
            _sessionExeName,
            _lastApi);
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
                $"Native hook failed to attach: {StabilityDiagnosticReportBuilder.ScrubPathsAndIdentities(_orchestrator.LastAttachFailureReason)}");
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
                VrrSupported = _orchestrator.IsVrrProviderSupported,
                VrrCurrentlyEnabled = _orchestrator.IsVrrCurrentlyEnabled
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
            TargetDisplayLabel: StabilityDiagnosticReportBuilder.SanitizeDisplayLabel(_orchestrator.ActiveTargetDisplayLabel),
            VrrRequested: false,
            VrrSupported: _orchestrator.IsVrrProviderSupported,
            HdrMode: ProfileHdrMode.Unchanged,
            AudioSwitchRequested: false,
            VrrCurrentlyEnabled: _orchestrator.IsVrrCurrentlyEnabled);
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
            TargetDisplayLabel: StabilityDiagnosticReportBuilder.SanitizeDisplayLabel(_orchestrator.ActiveTargetDisplayLabel),
            VrrRequested: profile.SyncStrategy == SyncStrategy.Vrr,
            VrrSupported: _orchestrator.IsVrrProviderSupported,
            HdrMode: profile.HdrMode,
            AudioSwitchRequested: !string.IsNullOrWhiteSpace(profile.TargetAudioDeviceId),
            VrrCurrentlyEnabled: _orchestrator.IsVrrCurrentlyEnabled,
            PacingMode: profile.PacingMode,
            AllowTearingRequested: profile.AllowTearing,
            GpuFencePacingRequested: profile.EnableGpuFencePacing);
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

        FrameStabilitySnapshot? lastFrame = CurrentDiagnosis?.LatestFrame;
        LastSessionSummary = _analyzer.BuildSessionSummary(
            _sessionGameDisplayName,
            _sessionExeName,
            _lastApi,
            _sessionStartedAtUtc,
            now,
            _lastAppliedFlags) with
        {
            Metadata = finalMeta,
            LastFrameSnapshot = lastFrame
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
