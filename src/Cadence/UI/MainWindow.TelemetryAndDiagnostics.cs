using System.IO;
using System.Runtime.InteropServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Interop;
using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using ButtonBase = System.Windows.Controls.Primitives.ButtonBase;
using CheckBox = System.Windows.Controls.CheckBox;
using Clipboard = System.Windows.Clipboard;
using ComboBox = System.Windows.Controls.ComboBox;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;
using OpenFolderDialog = Microsoft.Win32.OpenFolderDialog;
using RadioButton = System.Windows.Controls.RadioButton;
using SaveFileDialog = Microsoft.Win32.SaveFileDialog;

namespace Cadence.UI;

public partial class MainWindow
{
    internal static string FormatMonitorSummary(DisplayCapabilities caps)
    {
        if (caps.Width <= 0 || caps.Height <= 0 || caps.CurrentRefreshRateHz <= 0)
        {
            return "Primary monitor: Unavailable";
        }

        return $"Primary monitor: {caps.Width}×{caps.Height} at {caps.CurrentRefreshRateHz}Hz";
    }

    internal static string FormatDisplayOptionLabel(DisplayInfo info)
    {
        string primaryBadge = info.IsPrimary ? " [Primary]" : string.Empty;
        string hdrBadge = info.HdrSupported ? " [HDR]" : string.Empty;
        return $"{info.FriendlyName} ({info.Width}×{info.Height} @ {info.CurrentRefreshRateHz}Hz){primaryBadge}{hdrBadge}";
    }

    internal static string FormatMonitorCapabilities(DisplayCapabilities caps, IVrrProvider vrrProvider)
    {
        string fpsSummary = caps.MaxRefreshRateHz <= 0
            ? "Refresh rate capabilities unavailable"
            : caps.Supports40Fps
                ? $"Up to {caps.MaxRefreshRateHz}Hz • 60 / 40 / 30 / Custom ready"
                : $"Up to {caps.MaxRefreshRateHz}Hz • 60 / 30 / Custom ready (120Hz+ needed for 40 FPS)";

        string providerSummary = string.IsNullOrWhiteSpace(vrrProvider.ProviderSummary)
            ? "Hardware VRR unavailable"
            : vrrProvider.ProviderSummary;

        string vrrSummary = vrrProvider.IsSupported
            ? $"{providerSummary}: {(vrrProvider.IsVrrEnabled() ? "On" : "Off")}"
            : $"{providerSummary} — use Fixed Hz or toggle VRR in GPU driver";

        return $"{fpsSummary}\n{vrrSummary}";
    }

    internal static (string Detail, string Telemetry, string FeatureLabel) FormatEngineStatus(
        NativeEngineStatus status,
        GameProfile? activeProfile)
    {
        if (!status.HookDllPresent)
        {
            return (
                $"Frame pacer DLL missing — keep {NativeEngineService.HookDllFileName} next to Cadence.exe.",
                "Live FPS: Unavailable",
                string.Empty);
        }

        if (!status.IpcInitialized)
        {
            return (
                "IPC link unavailable — restart Cadence if this persists.",
                "Live FPS: Unavailable",
                string.Empty);
        }

        string featureLabel = string.Empty;
        if (status.IsReceivingTelemetry)
        {
            List<string> active = [];
            if (status.ActiveFlags.HasFlag(NativeFeatureFlags.ForceFlipModel))
            {
                active.Add("Flip Model");
            }
            else if (activeProfile is { ForceFlipModel: true } &&
                     status.DetectedApi == NativeGraphicsApi.DirectX11)
            {
                active.Add("Late attach (game swapchain kept)");
            }

            if (status.ActiveFlags.HasFlag(NativeFeatureFlags.AllowTearing)) active.Add("Low-Lag VRR");
            if (status.ActiveFlags.HasFlag(NativeFeatureFlags.EnableOverlay)) active.Add("Overlay");
            if (status.ActiveFlags.HasFlag(NativeFeatureFlags.FlagEnableGpuTimestamps)) active.Add("GPU Timestamps");
            if (status.ActiveFlags.HasFlag(NativeFeatureFlags.FlagEnableResourceInspector)) active.Add("RRI");

            if (active.Count > 0)
            {
                featureLabel = $" • {string.Join(" + ", active)}";
            }

            string telemetryText = status.StabilityTelemetry is { OnePercentLowFps: > 0 } stab
                ? $"Live FPS: {status.LiveFps:0.0} (1% Low: {stab.OnePercentLowFps:0.0} • Work: {stab.AvgWorkTimeMs:0.0} ms)"
                : $"Live FPS: {status.LiveFps:0.0} ({status.LastFrameTimeMs:0.00} ms)";

            return (
                $"Connected ({status.DetectedApi}){featureLabel}",
                telemetryText,
                featureLabel);
        }

        return (
            "Ready — waiting for a game to start",
            "Live FPS: Idle",
            string.Empty);
    }

    internal static (string HeaderSummary, string BrushKey) FormatStabilityHeader(
        StabilityDiagnosis? diagnosis,
        SessionHealthSummary? lastSummary)
    {
        if (diagnosis is not null)
        {
            string brush = diagnosis.Verdict switch
            {
                StabilityVerdict.Stable => "SuccessBrush",
                StabilityVerdict.Unknown => "AccentBrush",
                StabilityVerdict.PacingJitter or StabilityVerdict.ScanoutCadenceDrift => "WarningBrush",
                _ => "DangerBrush"
            };

            string text = diagnosis.Verdict == StabilityVerdict.Unknown
                ? diagnosis.Headline
                : $"{diagnosis.Headline} ({diagnosis.OnBudgetPercent:0}% on-budget • 1% low {diagnosis.LatestFrame.OnePercentLowFps:0.0})";

            return (text, brush);
        }

        if (lastSummary is not null)
        {
            string brush = lastSummary.DominantVerdict == StabilityVerdict.Stable ? "SuccessBrush" : "WarningBrush";
            return ($"Last: {lastSummary.GameDisplayName} — {lastSummary.OnBudgetPercent:0}% on-budget, {lastSummary.TotalHitches} hitch(es)", brush);
        }

        return ("Idle — diagnostics activate while a game runs.", "AccentBrush");
    }

    internal static string FormatStabilityMetrics(StabilityDiagnosis diag)
    {
        double workMs = diag.LatestFrame.AvgWorkTimeMs > 0
            ? diag.LatestFrame.AvgWorkTimeMs
            : diag.LatestFrame.LastWorkTimeMs;
        string boosts = StabilityGuardService.FormatFlags(diag.ActiveOptimizations);
        string syncMode = diag.LatestFrame.ActiveSyncInterval == 0
            ? "VRR"
            : $"Sync {diag.LatestFrame.ActiveSyncInterval}";
        string cpuGpuSuffix = diag.LatestSystem is { } sys
            ? $" | Peak Thread: {sys.TargetPeakThreadCpuPercent:0}% | RAM: {sys.RamUsagePercent:0}%" +
              (sys.GpuUtilizationPercent.HasValue ? $" | GPU: {sys.GpuUtilizationPercent.Value:0}%" : string.Empty)
            : string.Empty;
        string gpuExecSuffix = diag.LatestFrame.GpuExecutionStatus == InstrumentationStatus.NotInstrumented
            ? string.Empty
            : (diag.LatestFrame.GpuExecutionStatus == InstrumentationStatus.Available &&
               diag.LatestFrame.GpuExecutionTimeMs is double gpuMs &&
               double.IsFinite(gpuMs) &&
               gpuMs > 0.0
                ? $" | GPU Exec: {gpuMs:0.00} ms"
                : $" | GPU Exec: {diag.LatestFrame.GpuExecutionStatus}");

        return $"1% Low: {diag.LatestFrame.OnePercentLowFps:0.0} FPS | Work: {workMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0}% free) | " +
               $"Scanout Jitter: {diag.LatestFrame.ScanoutJitterMs:0.00} ms ({syncMode}) | " +
               $"Hitches: {diag.SessionHitchCount} | On-Budget: {diag.OnBudgetPercent:0.0}% | Boosts: {boosts}{cpuGpuSuffix}{gpuExecSuffix}";
    }

    private void RefreshDisplayCapabilities()
    {
        DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
        MonitorSummaryText.Text = FormatMonitorSummary(caps);
        MonitorCapabilityText.Text = FormatMonitorCapabilities(caps, _vrrProvider);
        RefreshCouchPcDeviceLists(SelectedProfile);
    }

    private void RefreshEngineStatus()
    {
        NativeEngineStatus status = _nativeEngine.GetStatus();
        _orchestrator.SyncFromOverlayIfChanged(status);
        _stabilityGuard?.ProcessTick(status);

        (string detail, string telemetry, string featureLabel) = FormatEngineStatus(status, _orchestrator.ActiveProfile);

        if (!status.HookDllPresent || !status.IpcInitialized)
        {
            _lastTelemetryOnline = false;
            EngineStatusDot.Fill = (Brush)FindResource("WarningBrush");
            EngineStatusDetail.Text = detail;
            EngineTelemetryText.Text = telemetry;
            RefreshStabilityGuardUi();
            return;
        }

        EngineStatusDot.Fill = status.IsReceivingTelemetry
            ? (Brush)FindResource("SuccessBrush")
            : (Brush)FindResource("AccentBrush");

        if (status.IsReceivingTelemetry != _lastTelemetryOnline)
        {
            _lastTelemetryOnline = status.IsReceivingTelemetry;
            if (status.IsReceivingTelemetry)
            {
                _logger.Info("Engine", $"Game connected — PID {status.HookedPid}, {status.DetectedApi}{featureLabel}.");
            }
            else
            {
                _logger.Info("Engine", "Game disconnected (session cleared or game closed).");
            }
        }

        EngineStatusDetail.Text = detail;
        EngineTelemetryText.Text = telemetry;
        RefreshStabilityGuardUi();
    }

    private void RefreshStabilityGuardUi()
    {
        if (StabilitySummaryText is null)
        {
            return;
        }

        StabilityDiagnosis? diag = _stabilityGuard?.CurrentDiagnosis;
        SessionHealthSummary? last = _stabilityGuard?.LastSessionSummary;
        (string headerSummary, string brushKey) = FormatStabilityHeader(diag, last);
        StabilityStatusDot.Fill = (Brush)FindResource(brushKey);
        StabilitySummaryText.Text = headerSummary;

        if (diag is not null)
        {
            StabilityHeadlineText.Text = diag.Headline;
            StabilityDetailText.Text = diag.Detail;

            StabilityMetricsText.Text = FormatStabilityMetrics(diag);

            StabilityRecommendationText.Text = $"Tip: {diag.Recommendation}";
            StabilityRecommendationText.Visibility = Visibility.Visible;

            if (diag.RecommendedTargetFps is int recFps)
            {
                ApplyRecommendedTierButton.Content = $"Apply {recFps} FPS";
                ApplyRecommendedTierButton.Visibility = Visibility.Visible;
            }
            else
            {
                ApplyRecommendedTierButton.Visibility = Visibility.Collapsed;
            }
        }
        else if (last is not null)
        {
            StabilityHeadlineText.Text = $"Last Session: {last.GameDisplayName} ({last.GraphicsApi})";
            StabilityDetailText.Text = last.SummaryText;
            StabilityMetricsText.Text =
                $"1% Low Avg: {last.AvgOnePercentLowFps:0.0} FPS | Work Avg: {last.AvgWorkTimeMs:0.0} ms | " +
                $"Hitches: {last.TotalHitches} | On-Budget: {last.OnBudgetPercent:0.0}% | Boosts: {StabilityGuardService.FormatFlags(last.AppliedOptimizations)}";
            StabilityRecommendationText.Text = $"Recommendation: {last.RecommendationText}";
            StabilityRecommendationText.Visibility = Visibility.Visible;
            ApplyRecommendedTierButton.Visibility = Visibility.Collapsed;
        }
        else
        {
            StabilityHeadlineText.Text = "Ready for live telemetry";
            StabilityDetailText.Text = "Start a game to check smoothness, spot stutters, and see if your GPU, CPU, or a background app is slowing it down.";
            StabilityMetricsText.Text = "Smoothness (1% Low): -- | Frame Load: -- | Headroom: -- | Stutters: 0 | Steady: --";
            StabilityRecommendationText.Visibility = Visibility.Collapsed;
            ApplyRecommendedTierButton.Visibility = Visibility.Collapsed;
        }

        RefreshAdaptiveQualityUi(SelectedProfile);
    }

    private void ApplyRecommendedTierButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stabilityGuard?.ApplyRecommendedTier() == true)
        {
            RefreshStabilityGuardUi();
        }
    }

    private async void CopyDiagnosticSummaryButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stabilityGuard is null)
        {
            return;
        }

        try
        {
            string summary = _stabilityGuard.BuildDiagnosticSummaryText(_config.Global.RedactBackgroundProcessInReports);
            Clipboard.SetText(summary);
            _logger.Info("Stability", "Copied diagnostic summary to clipboard.");

            if (CopyDiagnosticSummaryButton is not null)
            {
                CopyDiagnosticSummaryButton.Content = "Copied!";
                await Task.Delay(2000);
                if (!Dispatcher.HasShutdownStarted)
                {
                    CopyDiagnosticSummaryButton.Content = "Copy Summary";
                }
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Stability", "Failed to copy diagnostic summary to clipboard.", ex);
            MessageBox.Show(this, $"Could not copy summary: {ex.Message}", "Copy Summary", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ExportDiagnosticReportButton_Click(object sender, RoutedEventArgs e)
    {
        if (_stabilityGuard is null)
        {
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Save Stability Guard Diagnostic Report",
            Filter = "HTML Visual Report (*.html)|*.html|Markdown Report (*.md)|*.md|Text Files (*.txt)|*.txt",
            DefaultExt = ".html",
            FileName = $"Cadence-Diagnostic-{DateTime.Now:yyyyMMdd-HHmmss}.html"
        };

        if (dlg.ShowDialog(this) == true)
        {
            try
            {
                _stabilityGuard.ExportDiagnosticReport(dlg.FileName, _config.Global.RedactBackgroundProcessInReports);
            }
            catch (Exception ex)
            {
                _logger.Error("Stability", "Failed to export diagnostic report.", ex);
                MessageBox.Show(this, $"Could not save report: {ex.Message}", "Export Report", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
    }

    private const int WmHotkey = 0x0312;
    private const int HotkeyIdQuickDiagnosticSnapshot = 0x434D;
    private const uint ModControl = 0x0002u;
    private const uint ModShift = 0x0004u;
    private const uint ModNoRepeat = 0x4000u;
    private const uint VkF9 = 0x78u;

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool RegisterHotKey(IntPtr hWnd, int id, uint fsModifiers, uint vk);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool UnregisterHotKey(IntPtr hWnd, int id);

    private HwndSource? _hotkeyHwndSource;
    private bool _quickSnapshotHotkeyRegistered;

    private void RegisterQuickDiagnosticSnapshotHotkey()
    {
        if (_quickSnapshotHotkeyRegistered)
        {
            return;
        }

        try
        {
            IntPtr hwnd = new WindowInteropHelper(this).EnsureHandle();
            _hotkeyHwndSource = HwndSource.FromHwnd(hwnd);
            if (_hotkeyHwndSource is null)
            {
                _logger.Warn("Stability", "Could not attach message hook for Ctrl+Shift+F9 diagnostic snapshot hotkey.");
                return;
            }

            _hotkeyHwndSource.AddHook(OnWindowMessage);
            if (RegisterHotKey(hwnd, HotkeyIdQuickDiagnosticSnapshot, ModControl | ModShift | ModNoRepeat, VkF9))
            {
                _quickSnapshotHotkeyRegistered = true;
                _logger.Info("Stability", "Global diagnostic snapshot hotkey registered (Ctrl+Shift+F9).");
            }
            else
            {
                int err = Marshal.GetLastWin32Error();
                _hotkeyHwndSource.RemoveHook(OnWindowMessage);
                _hotkeyHwndSource = null;
                _logger.Warn("Stability", $"Could not register Ctrl+Shift+F9 diagnostic snapshot hotkey (Win32 error {err}). Another app may already be using it.");
            }
        }
        catch (Exception ex)
        {
            _logger.Warn("Stability", $"Failed to register diagnostic snapshot hotkey: {ex.Message}");
        }
    }

    private void UnregisterQuickDiagnosticSnapshotHotkey()
    {
        if (_hotkeyHwndSource is not null)
        {
            if (_quickSnapshotHotkeyRegistered)
            {
                try
                {
                    UnregisterHotKey(_hotkeyHwndSource.Handle, HotkeyIdQuickDiagnosticSnapshot);
                }
                catch
                {
                    // Ignore teardown errors if the window handle is already destroyed.
                }
                _quickSnapshotHotkeyRegistered = false;
            }

            _hotkeyHwndSource.RemoveHook(OnWindowMessage);
            _hotkeyHwndSource = null;
        }
    }

    private IntPtr OnWindowMessage(IntPtr hwnd, int msg, IntPtr wParam, IntPtr lParam, ref bool handled)
    {
        if (msg == WmHotkey && wParam.ToInt32() == HotkeyIdQuickDiagnosticSnapshot)
        {
            handled = true;
            TriggerQuickDiagnosticSnapshot();
        }

        return IntPtr.Zero;
    }

    private void TriggerQuickDiagnosticSnapshot()
    {
        if (_stabilityGuard is null)
        {
            return;
        }

        try
        {
            NativeEngineStatus status = _nativeEngine.GetStatus();
            _orchestrator.SyncFromOverlayIfChanged(status);
            _stabilityGuard.ProcessTick(status);

            string path = _stabilityGuard.ExportQuickDiagnosticSnapshot(_config.Global.RedactBackgroundProcessInReports);
            _logger.Info("Stability", $"Saved in-game diagnostic snapshot (Ctrl+Shift+F9) to '{path}'.");
        }
        catch (Exception ex)
        {
            _logger.Error("Stability", "Failed to save in-game diagnostic snapshot (Ctrl+Shift+F9).", ex);
        }
    }
}
