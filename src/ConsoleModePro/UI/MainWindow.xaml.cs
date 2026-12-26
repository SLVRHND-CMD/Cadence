using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Reflection;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Threading;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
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

namespace ConsoleModePro.UI;

public partial class MainWindow : Window
{
    private sealed class ProfileItemViewModel
    {
        public required GameProfile Profile { get; init; }
        public string DisplayName => Profile.DisplayName;
        public string Subtitle => string.IsNullOrWhiteSpace(Profile.SteamAppId)
            ? Profile.ExeName
            : $"{Profile.ExeName} • Steam";
        public string ModeLabel => Profile.TargetFpsMode switch
        {
            TargetFpsMode.Performance60 => "60 FPS",
            TargetFpsMode.Balanced40 => "40 FPS",
            TargetFpsMode.Cinematic30 => "30 FPS",
            TargetFpsMode.Custom => $"{Profile.CustomTargetFps} FPS",
            _ => "Off"
        };
    }

    private sealed class PreflightItemViewModel
    {
        public required string Glyph { get; init; }
        public required string Name { get; init; }
        public required string Detail { get; init; }
        public required Brush StatusBrush { get; init; }
    }

    private sealed class ActivityItemViewModel
    {
        public required string Text { get; init; }
        public required Brush LevelBrush { get; init; }
    }

    private const int MaxActivityItems = 400;
    private const int PreflightRefreshEveryTicks = 3;

    private readonly IDisplayService _displayService;
    private readonly INativeEngineService _nativeEngine;
    private readonly IProcessWatcher _processWatcher;
    private readonly IVrrProvider _vrrProvider;
    private readonly IConfigStore _configStore;
    private readonly IStartupService _startupService;
    private readonly SessionOrchestrator _orchestrator;
    private readonly IAppLogger _logger;
    private readonly Action _openLogsAction;
    private readonly ObservableCollection<ProfileItemViewModel> _profileItems = [];
    private readonly DispatcherTimer _telemetryTimer;
    private readonly IGameLauncher _gameLauncher;
    private readonly IUpscalerManager _upscalerManager;
    private readonly IUpscalerDownloader _upscalerDownloader;
    private readonly IGameLibraryScanner? _gameLibraryScanner;
    private readonly StabilityGuardService? _stabilityGuard;
    private readonly IUpdateService? _updateService;
    private readonly IAudioEndpointService? _audioService;
    private readonly IGamepadInputService? _gamepadService;
    private readonly PrerequisiteChecker _preflight;
    private readonly ObservableCollection<PreflightItemViewModel> _preflightItems = [];
    private readonly ObservableCollection<ActivityItemViewModel> _activityItems = [];
    private int _timerTicks;
    private bool _lastTelemetryOnline;
    private bool _launchInProgress;
    private CancellationTokenSource? _launchCts;
    private bool _downloadInProgress;
    private CancellationTokenSource? _downloadCts;
    private UpdateCheckResult? _availableUpdate;
    private bool _updateBusy;
    private CancellationTokenSource? _updateCts;

    private AppConfig _config;
    private bool _suppressUiEvents;
    private bool _allowRealClose;

    public MainWindow(
        IDisplayService displayService,
        INativeEngineService nativeEngine,
        IProcessWatcher processWatcher,
        IVrrProvider vrrProvider,
        IConfigStore configStore,
        IStartupService startupService,
        SessionOrchestrator orchestrator,
        IAppLogger logger,
        IGameLauncher gameLauncher,
        IUpscalerManager upscalerManager,
        IUpscalerDownloader upscalerDownloader,
        Action openLogsAction,
        IGameLibraryScanner? gameLibraryScanner = null,
        StabilityGuardService? stabilityGuard = null,
        IUpdateService? updateService = null,
        IAudioEndpointService? audioService = null,
        IGamepadInputService? gamepadService = null)
    {
        InitializeComponent();
        Version? ver = Assembly.GetExecutingAssembly().GetName().Version;
        if (ver is not null)
        {
            string verText = $"v{ver.Major}.{ver.Minor}.{Math.Max(0, ver.Build)}";
            TitleVersionText.Text = verText;
            AppSubtitleText.Text = $"Console Frame Pacing  •  {verText}";
        }

        _displayService = displayService;
        _nativeEngine = nativeEngine;
        _processWatcher = processWatcher;
        _vrrProvider = vrrProvider;
        _configStore = configStore;
        _startupService = startupService;
        _orchestrator = orchestrator;
        _logger = logger;
        _openLogsAction = openLogsAction;
        _gameLauncher = gameLauncher;
        _upscalerManager = upscalerManager;
        _upscalerDownloader = upscalerDownloader;
        _gameLibraryScanner = gameLibraryScanner;
        _stabilityGuard = stabilityGuard;
        _updateService = updateService;
        _audioService = audioService;
        _gamepadService = gamepadService;
        if (_gamepadService is not null)
        {
            _gamepadService.ActionTriggered += OnGamepadActionTriggered;
        }
        _preflight = new PrerequisiteChecker(_nativeEngine, _displayService, _vrrProvider, _gameLauncher, audioService: _audioService);

        _config = _configStore.LoadConfig();
        ProfilesListBox.ItemsSource = _profileItems;
        PreflightList.ItemsSource = _preflightItems;
        ActivityLogList.ItemsSource = _activityItems;

        foreach (LogEntry entry in _logger.GetRecentEntries().TakeLast(100))
        {
            AppendActivity(entry);
        }
        _logger.EntryLogged += OnLogEntryLogged;

        _orchestrator.StateChanged += OnOrchestratorStateChanged;
        SystemEvents.DisplaySettingsChanged += OnDisplaySettingsChanged;
        IsVisibleChanged += Window_IsVisibleChanged;
        Loaded += Window_Loaded;

        _telemetryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(1) };
        _telemetryTimer.Tick += OnTelemetryTimerTick;
        _telemetryTimer.Start();

        RefreshDisplayCapabilities();
        RefreshEngineStatus();
        LoadGlobalSettingsUi();
        ReloadProfilesList(selectIndex: 0);
        UpdateSessionBanner(_orchestrator.State, _orchestrator.StatusMessage);
    }

    private void Window_Loaded(object sender, RoutedEventArgs e)
    {
        UpdateGamepadEnabledState();
        if (_config.Global.CheckForUpdatesOnStartup && _updateService is not null)
        {
            _ = CheckForUpdatesAsync(manual: false);
        }
    }

    private void Window_Activated(object? sender, EventArgs e) => UpdateGamepadEnabledState();

    private void Window_Deactivated(object? sender, EventArgs e) => UpdateGamepadEnabledState();

    internal static bool ShouldProcessGamepadInput(bool isVisible, bool isActive, bool isMinimized)
        => isVisible && isActive && !isMinimized;

    private void UpdateGamepadEnabledState()
    {
        _gamepadService?.SetEnabled(ShouldProcessGamepadInput(IsVisible, IsActive, WindowState == WindowState.Minimized));
    }

    private void Window_StateChanged(object? sender, EventArgs e)
    {
        if (WindowState == WindowState.Maximized)
        {
            WindowRootBorder.Padding = new Thickness(7);
            MaximizeRestoreButton.Content = "\uE923";
            MaximizeRestoreButton.ToolTip = "Restore";
        }
        else
        {
            WindowRootBorder.Padding = new Thickness(0);
            MaximizeRestoreButton.Content = "\uE922";
            MaximizeRestoreButton.ToolTip = "Maximize";
        }

        UpdateGamepadEnabledState();
    }

    private void MinimizeButton_Click(object sender, RoutedEventArgs e) => WindowState = WindowState.Minimized;

    private void MaximizeRestoreButton_Click(object sender, RoutedEventArgs e)
    {
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void CloseButton_Click(object sender, RoutedEventArgs e) => Close();

    private void Window_IsVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        UpdateGamepadEnabledState();
        if (IsVisible && !Dispatcher.HasShutdownStarted)
        {
            UpdateSessionBanner(_orchestrator.State, _orchestrator.StatusMessage);
            RefreshDisplayCapabilities();
            RefreshEngineStatus();
            RefreshPreflight();
        }
    }

    public void AllowRealClose() => _allowRealClose = true;

    private void Window_Closing(object? sender, CancelEventArgs e)
    {
        if (!_allowRealClose)
        {
            e.Cancel = true;
            Hide();
        }
    }

    private bool _resourcesCleanedUp;

    private void OnTelemetryTimerTick(object? sender, EventArgs e)
    {
        if (!IsVisible)
        {
            // Avoid 24/7 Win32 display/driver/preflight polling while idle in the system tray.
            // Still pump lightweight IPC overlay sync and Stability Guard while a game session is active.
            if (_orchestrator.State != SessionState.Idle)
            {
                NativeEngineStatus status = _nativeEngine.GetStatus();
                _orchestrator.SyncFromOverlayIfChanged(status);
                _stabilityGuard?.ProcessTick(status);
            }
            return;
        }

        RefreshEngineStatus();
        if (++_timerTicks % PreflightRefreshEveryTicks == 0)
        {
            RefreshPreflight();
        }
    }

    private static void CancelDisposeCts(ref CancellationTokenSource? cts)
    {
        CancellationTokenSource? target = cts;
        cts = null;
        if (target is null)
        {
            return;
        }

        try { target.Cancel(); } catch (ObjectDisposedException) { }
        try { target.Dispose(); } catch (ObjectDisposedException) { }
    }

    public void CleanupResources()
    {
        if (_resourcesCleanedUp)
        {
            return;
        }

        _resourcesCleanedUp = true;

        CancelDisposeCts(ref _launchCts);
        CancelDisposeCts(ref _downloadCts);
        CancelDisposeCts(ref _upscalerVerifyCts);
        CancelDisposeCts(ref _updateCts);

        _telemetryTimer.Stop();
        _telemetryTimer.Tick -= OnTelemetryTimerTick;

        if (_gamepadService is not null)
        {
            _gamepadService.SetEnabled(false);
            _gamepadService.ActionTriggered -= OnGamepadActionTriggered;
            _gamepadService.Dispose();
        }

        Loaded -= Window_Loaded;
        IsVisibleChanged -= Window_IsVisibleChanged;
        _orchestrator.StateChanged -= OnOrchestratorStateChanged;
        _logger.EntryLogged -= OnLogEntryLogged;
        SystemEvents.DisplaySettingsChanged -= OnDisplaySettingsChanged;
    }

    private void Window_Closed(object? sender, EventArgs e)
    {
        CleanupResources();
    }

    private void OnLogEntryLogged(object? sender, LogEntry entry)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() => AppendActivity(entry));
    }

    private void AppendActivity(LogEntry entry)
    {
        string brushKey = entry.Level switch
        {
            LogLevel.Error => "DangerBrush",
            LogLevel.Warn => "WarningBrush",
            _ => "TextSecondaryBrush"
        };

        _activityItems.Add(new ActivityItemViewModel
        {
            Text = $"{entry.Timestamp:HH:mm:ss.fff}  [{entry.Category}]  {entry.Message}",
            LevelBrush = (Brush)FindResource(brushKey)
        });

        while (_activityItems.Count > MaxActivityItems)
        {
            _activityItems.RemoveAt(0);
        }

        if (AutoScrollCheck.IsChecked == true && _activityItems.Count > 0)
        {
            ActivityLogList.ScrollIntoView(_activityItems[^1]);
        }
    }

    private void ClearActivityButton_Click(object sender, RoutedEventArgs e) => _activityItems.Clear();

    private void RecheckButton_Click(object sender, RoutedEventArgs e)
    {
        RefreshDisplayCapabilities();
        RefreshEngineStatus();
        RefreshPreflight();
        RefreshUpscalerInspection();
    }

    private void RefreshPreflight()
    {
        GameProfile? profile = SelectedProfile;
        PrerequisiteReport report;
        try
        {
            report = _preflight.Run(profile);
        }
        catch (Exception ex)
        {
            _logger.Error("PreFlight", "Pre-flight check failed.", ex);
            return;
        }

        _preflightItems.Clear();
        foreach (PrerequisiteCheck check in report.Checks)
        {
            _preflightItems.Add(new PreflightItemViewModel
            {
                Glyph = check.Status switch
                {
                    PrerequisiteStatus.Pass => "✓",
                    PrerequisiteStatus.Warn => "!",
                    _ => "✕"
                },
                Name = check.Name,
                Detail = check.Detail,
                StatusBrush = (Brush)FindResource(StatusBrushKey(check.Status))
            });
        }

        PrerequisiteStatus overall = report.FailureCount > 0
            ? PrerequisiteStatus.Fail
            : report.WarningCount > 0 ? PrerequisiteStatus.Warn : PrerequisiteStatus.Pass;
        PreflightSummaryDot.Fill = (Brush)FindResource(StatusBrushKey(overall));
        PreflightSummaryText.Text = overall switch
        {
            PrerequisiteStatus.Pass => "Everything looks good — ready to play.",
            PrerequisiteStatus.Warn => $"Ready to play ({report.WarningCount} note(s)).",
            _ => $"{report.FailureCount} item(s) need attention before launching."
        };

        if (report.FailureCount > 0)
        {
            PreflightExpander.IsExpanded = true;
        }

        SetGamePathButton.IsEnabled = profile is not null;
        if (!_launchInProgress)
        {
            LaunchGameButton.Content = GameLauncher.IsValidSteamAppId(profile?.SteamAppId)
                ? "▶ Launch via Steam"
                : "▶ Launch Game";
        }

        LaunchGameButton.IsEnabled = _launchInProgress || (
            profile is not null &&
            profile.TargetFpsMode != TargetFpsMode.Off &&
            (!string.IsNullOrWhiteSpace(profile.ExePath) || GameLauncher.IsValidSteamAppId(profile.SteamAppId)) &&
            report.IsReady &&
            _orchestrator.State == SessionState.Idle);
    }

    private static string StatusBrushKey(PrerequisiteStatus status) => status switch
    {
        PrerequisiteStatus.Pass => "SuccessBrush",
        PrerequisiteStatus.Warn => "WarningBrush",
        _ => "DangerBrush"
    };

    private void SetGamePathButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        var dialog = new OpenFileDialog
        {
            Title = $"Locate {profile.ExeName}",
            Filter = $"{profile.ExeName}|{profile.ExeName}|Executable files (*.exe)|*.exe",
            CheckFileExists = true
        };

        string? existingDir = string.IsNullOrWhiteSpace(profile.ExePath) ? null : Path.GetDirectoryName(profile.ExePath);
        if (!string.IsNullOrWhiteSpace(existingDir) && Directory.Exists(existingDir))
        {
            dialog.InitialDirectory = existingDir;
        }

        if (dialog.ShowDialog(this) != true)
        {
            return;
        }

        string chosenExe = Path.GetFileName(dialog.FileName);
        if (_nativeEngine.IsProtectedExecutable(chosenExe))
        {
            MessageBox.Show(
                $"'{chosenExe}' is a protected Windows or system executable and cannot be hooked.",
                "Cadence",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        if (!string.Equals(chosenExe, NativeEngineService.NormalizeExeName(profile.ExeName), StringComparison.OrdinalIgnoreCase))
        {
            MessageBox.Show(
                $"The selected file '{chosenExe}' does not match this profile's executable '{profile.ExeName}'.",
                "Cadence",
                MessageBoxButton.OK,
                MessageBoxImage.Warning);
            return;
        }

        profile.ExePath = dialog.FileName;
        _configStore.SaveConfig(_config);
        _logger.Info("PreFlight", $"Game path for {profile.DisplayName} set to '{profile.ExePath}'.");
        LoadSelectedProfileIntoEditor();
        RefreshPreflight();
    }

    private async void LaunchGameButton_Click(object sender, RoutedEventArgs e)
    {
        if (_launchInProgress)
        {
            try { _launchCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        if (profile.EnableOptiScaler || profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None)
        {
            UpscalerVerificationReport verify = _upscalerManager.VerifyGame(profile, _config.Global);
            if (verify.Health == UpscalerVerificationHealth.Broken)
            {
                MessageBoxResult choice = MessageBox.Show(
                    this,
                    $"{verify.Headline}\n\n{verify.Detail}\n\nRepair the upscaler files now before launching {profile.DisplayName}?",
                    "Verify Upscaler Files",
                    MessageBoxButton.YesNoCancel,
                    MessageBoxImage.Warning);

                if (choice == MessageBoxResult.Cancel)
                {
                    return;
                }

                if (choice == MessageBoxResult.Yes)
                {
                    UpscalerActionResult repair = _upscalerManager.ApplyToGame(profile, _config.Global);
                    RefreshUpscalerInspection();
                    if (!repair.Succeeded)
                    {
                        _logger.Warn("Upscaler", repair.Message);
                        MessageBox.Show(this, repair.Message, "Verify Upscaler Files", MessageBoxButton.OK, MessageBoxImage.Warning);
                        return;
                    }

                    _logger.Info("Upscaler", $"Pre-launch repair completed: {repair.Message}");
                }
            }
        }

        using var cts = new CancellationTokenSource();
        _launchCts = cts;
        CancellationToken token = cts.Token;

        _launchInProgress = true;
        LaunchGameButton.Content = "Cancel Launch";
        LaunchGameButton.IsEnabled = true;
        try
        {
            bool ok = await _orchestrator.LaunchAndActivateAsync(profile.Clone(), _gameLauncher, TimeSpan.FromSeconds(90), token);
            if (!ok)
            {
                _logger.Warn("Launcher", $"Launch & Inject did not complete for {profile.DisplayName}: {_orchestrator.StatusMessage}");
            }
        }
        catch (OperationCanceledException)
        {
            _logger.Info("Launcher", $"Launch & Inject cancelled for {profile.DisplayName}.");
        }
        catch (Exception ex)
        {
            _logger.Error("Launcher", $"Launch & Inject failed for {profile.DisplayName}.", ex);
        }
        finally
        {
            if (ReferenceEquals(_launchCts, cts))
            {
                _launchCts = null;
            }
            _launchInProgress = false;
            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                LaunchGameButton.Content = GameLauncher.IsValidSteamAppId(SelectedProfile?.SteamAppId)
                    ? "▶ Launch via Steam"
                    : "▶ Launch Game";
                RefreshEngineStatus();
                RefreshPreflight();
            }
        }
    }

    private void OnDisplaySettingsChanged(object? sender, EventArgs e)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            RefreshDisplayCapabilities();
            RefreshPreflight();
        });
    }

    private void OnOrchestratorStateChanged(SessionState state, string message)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() =>
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            UpdateSessionBanner(state, message);
            RefreshDisplayCapabilities();
            RefreshEngineStatus();
        });
    }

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

        return $"1% Low: {diag.LatestFrame.OnePercentLowFps:0.0} FPS | Work: {workMs:0.0} ms ({diag.LatestFrame.HeadroomPercent:0}% free) | " +
               $"Scanout Jitter: {diag.LatestFrame.ScanoutJitterMs:0.00} ms ({syncMode}) | " +
               $"Hitches: {diag.SessionHitchCount} | On-Budget: {diag.OnBudgetPercent:0.0}% | Boosts: {boosts}{cpuGpuSuffix}";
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
    }

    private void LoadGlobalSettingsUi()
    {
        _suppressUiEvents = true;
        StartWithWindowsCheck.IsChecked = _startupService.IsStartWithWindowsEnabled();
        RestoreRefreshCheck.IsChecked = _config.Global.RestoreRefreshRateOnExit;
        GlobalOverlayEnableCheck.IsChecked = _config.Global.EnableInGameOverlay;
        ShowAmdUpscalerToolsCheck.IsChecked = _config.Global.ShowAmdUpscalerTools;
        RedactReportProcessCheck.IsChecked = _config.Global.RedactBackgroundProcessInReports;
        CheckForUpdatesOnStartupCheck.IsChecked = _config.Global.CheckForUpdatesOnStartup;
        Fsr4GpuTierCombo.SelectedIndex = Math.Clamp((int)_config.Global.PreferredFsr4GpuTier, 0, 3);
        SelectComboByTag(ControllerGlyphsCombo, _config.Global.ControllerGlyphs.ToString());
        SelectComboByTag(OverlayKeyboardHotkeyCombo, _config.Global.OverlayKeyboardHotkey.ToString());
        if (AdvancedModeToggle is not null)
        {
            AdvancedModeToggle.IsChecked = _config.Global.AdvancedUiMode;
        }
        _suppressUiEvents = false;
        RefreshControllerHintAndChordOptions();
        ApplyUiComplexityMode();
        LoadLibraryStatusUi();
    }

    private void RefreshCouchPcDeviceLists(GameProfile? profile)
    {
        if (TargetDisplayCombo is null || TargetAudioCombo is null)
        {
            return;
        }

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            TargetDisplayCombo.Items.Clear();
            TargetDisplayCombo.Items.Add(new ComboBoxItem
            {
                Content = "Primary Display (Default)",
                Tag = string.Empty
            });

            IReadOnlyList<DisplayInfo> displays = [];
            try
            {
                displays = _displayService.GetAvailableDisplays();
            }
            catch (Exception ex)
            {
                _logger.Warn("Display", $"Failed to enumerate displays: {ex.Message}");
            }

            string targetDisplay = profile?.TargetDisplayDeviceName?.Trim() ?? string.Empty;
            bool targetDisplayFound = string.IsNullOrEmpty(targetDisplay);
            foreach (DisplayInfo info in displays)
            {
                TargetDisplayCombo.Items.Add(new ComboBoxItem
                {
                    Content = FormatDisplayOptionLabel(info),
                    Tag = info.DeviceName
                });
                if (!targetDisplayFound &&
                    string.Equals(info.DeviceName, targetDisplay, StringComparison.OrdinalIgnoreCase))
                {
                    targetDisplayFound = true;
                }
            }

            if (!targetDisplayFound)
            {
                TargetDisplayCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{targetDisplay} (Disconnected)",
                    Tag = targetDisplay
                });
            }

            SelectComboByTag(TargetDisplayCombo, targetDisplay);

            TargetAudioCombo.Items.Clear();
            TargetAudioCombo.Items.Add(new ComboBoxItem
            {
                Content = "System Default",
                Tag = string.Empty
            });

            IReadOnlyList<AudioEndpointInfo> endpoints = [];
            if (_audioService is not null)
            {
                try
                {
                    endpoints = _audioService.GetOutputDevices();
                }
                catch (Exception ex)
                {
                    _logger.Warn("Audio", $"Failed to enumerate audio output devices: {ex.Message}");
                }
            }

            string targetAudio = profile?.TargetAudioDeviceId?.Trim() ?? string.Empty;
            bool targetAudioFound = string.IsNullOrEmpty(targetAudio);
            foreach (AudioEndpointInfo ep in endpoints)
            {
                string label = ep.IsDefault ? $"{ep.FriendlyName} [Default]" : ep.FriendlyName;
                TargetAudioCombo.Items.Add(new ComboBoxItem
                {
                    Content = label,
                    Tag = ep.Id
                });
                if (!targetAudioFound &&
                    string.Equals(ep.Id, targetAudio, StringComparison.OrdinalIgnoreCase))
                {
                    targetAudioFound = true;
                }
            }

            if (!targetAudioFound)
            {
                TargetAudioCombo.Items.Add(new ComboBoxItem
                {
                    Content = $"{targetAudio} (Disconnected)",
                    Tag = targetAudio
                });
            }

            SelectComboByTag(TargetAudioCombo, targetAudio);
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private void RefreshControllerHintAndChordOptions()
    {
        if (OverlayChordCombo is null || ControllerHintBarText is null)
        {
            return;
        }

        ControllerGlyphStyle style = _config.Global.ControllerGlyphs;
        OverlayChordPreset selectedPreset = _config.Global.OverlayChordPreset;

        bool prevSuppress = _suppressUiEvents;
        _suppressUiEvents = true;
        try
        {
            OverlayChordPreset[] presets = Enum.GetValues<OverlayChordPreset>();
            bool rebuild = OverlayChordCombo.Items.Count != presets.Length;
            if (rebuild)
            {
                OverlayChordCombo.Items.Clear();
            }

            for (int i = 0; i < presets.Length; i++)
            {
                OverlayChordPreset preset = presets[i];
                string label = preset == OverlayChordPreset.Default
                    ? $"Default ({ControllerGlyphFormatter.FormatChordPreset(preset, style)})"
                    : ControllerGlyphFormatter.FormatChordPreset(preset, style);

                if (rebuild)
                {
                    OverlayChordCombo.Items.Add(new ComboBoxItem
                    {
                        Content = label,
                        Tag = preset.ToString()
                    });
                }
                else if (OverlayChordCombo.Items[i] is ComboBoxItem existing)
                {
                    existing.Content = label;
                    existing.Tag = preset.ToString();
                }
            }

            SelectComboByTag(OverlayChordCombo, selectedPreset.ToString());
            ControllerHintBarText.Text = ControllerGlyphFormatter.FormatHintBar(style, selectedPreset);
        }
        finally
        {
            _suppressUiEvents = prevSuppress;
        }
    }

    private static void SelectComboByTag(System.Windows.Controls.ComboBox combo, string tag)
    {
        for (int i = 0; i < combo.Items.Count; i++)
        {
            if (combo.Items[i] is ComboBoxItem item &&
                string.Equals(item.Tag as string, tag, StringComparison.OrdinalIgnoreCase))
            {
                combo.SelectedIndex = i;
                return;
            }
        }

        combo.SelectedIndex = combo.Items.Count > 0 ? 0 : -1;
    }

    private static string GetSelectedComboTag(System.Windows.Controls.ComboBox combo)
    {
        return (combo.SelectedItem as ComboBoxItem)?.Tag as string ?? string.Empty;
    }

    private void ReloadProfilesList(int selectIndex = -1)
    {
        _suppressUiEvents = true;
        _profileItems.Clear();
        foreach (GameProfile profile in _config.Profiles)
        {
            _profileItems.Add(new ProfileItemViewModel { Profile = profile });
        }

        if (_profileItems.Count > 0)
        {
            int idx = Math.Clamp(selectIndex, 0, _profileItems.Count - 1);
            ProfilesListBox.SelectedIndex = idx;
        }
        _suppressUiEvents = false;

        LoadSelectedProfileIntoEditor();
        RefreshPreflight();
    }

    private GameProfile? SelectedProfile => (ProfilesListBox.SelectedItem as ProfileItemViewModel)?.Profile;

    private void LoadSelectedProfileIntoEditor()
    {
        _suppressUiEvents = true;
        GameProfile? profile = SelectedProfile;
        RemoveGameButton.IsEnabled = profile is not null;
        EmptyStateCard.Visibility = profile is null ? Visibility.Visible : Visibility.Collapsed;
        ProfileWorkspacePanel.Visibility = profile is null ? Visibility.Collapsed : Visibility.Visible;

        if (profile is null)
        {
            _suppressUiEvents = false;
            UpdateUpscalerCardVisibility(null);
            RefreshUpscalerInspection();
            return;
        }

        Mode60Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Performance60;
        Mode40Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Balanced40;
        Mode30Radio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Cinematic30;
        ModeCustomRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Custom;
        ModeOffRadio.IsChecked = profile.TargetFpsMode == TargetFpsMode.Off;

        CustomFpsPanel.Visibility = profile.TargetFpsMode == TargetFpsMode.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;
        CustomFpsTextBox.Text = profile.CustomTargetFps.ToString();

        SyncFixedRadio.IsChecked = profile.SyncStrategy == SyncStrategy.FixedIntegerRefresh;
        SyncVrrRadio.IsChecked = profile.SyncStrategy == SyncStrategy.Vrr;

        PacingModeCombo.SelectedIndex = (int)profile.PacingMode;
        OverlayHudModeCombo.SelectedIndex = Math.Clamp((int)profile.DefaultOverlayHudMode, 0, 2);
        ForceFlipModelCheck.IsChecked = profile.ForceFlipModel;
        AllowTearingCheck.IsChecked = profile.AllowTearing;
        GpuFencePacingCheck.IsChecked = profile.EnableGpuFencePacing;
        VrrSafeCapCheck.IsChecked = profile.EnableVrrSafeCap;
        FrameGenCoordCheck.IsChecked = profile.EnableFrameGenCoordination;
        EnableOverlayCheck.IsChecked = profile.EnableOverlay;
        AutoApplyCheck.IsChecked = profile.AutoApply;
        OptimizeCpuCheck.IsChecked = profile.OptimizeCpuScheduling;
        SmartAutoTierCheck.IsChecked = profile.EnableSmartAutoTier;
        SteamAppIdTextBox.Text = profile.SteamAppId;
        ProfileExePathText.Text = string.IsNullOrWhiteSpace(profile.ExePath)
            ? "Game file: Not set"
            : $"Game file: {profile.ExePath}";

        EnableOptiScalerCheck.IsChecked = profile.EnableOptiScaler;
        EnableDlssSwapCheck.IsChecked = profile.EnableDlssSwap;
        Fsr4OverrideCombo.SelectedIndex = Math.Clamp((int)profile.Fsr4OverrideVariant, 0, 5);
        CustomFsr4TextBox.Text = profile.CustomFsr4DllPath;
        CustomFsr4Panel.Visibility = profile.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile
            ? Visibility.Visible
            : Visibility.Collapsed;

        RefreshCouchPcDeviceLists(profile);
        MakePrimaryDisplayCheck.IsChecked = profile.MakeTargetDisplayPrimary;
        SelectComboByTag(HdrModeCombo, profile.HdrMode.ToString());

        _suppressUiEvents = false;
        UpdateUpscalerCardVisibility(profile);
        ApplyUiComplexityMode();
        RefreshUpscalerInspection();
        RefreshStabilityGuardUi();
    }

    private (bool ShowAmd, bool ShowNvidia) GetUpscalerControlVisibility(GameProfile? profile)
    {
        GpuVrrVendor vendor = GpuVendorDetector.DetectPrimaryVendor(
            _vrrProvider,
            () => _upscalerManager.InspectGame(new GameProfile()).AmdDriverFsr4Detected);

        bool showAll = _config.Global.ShowAmdUpscalerTools;
        bool hasAmdProfile = profile is not null && profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None;
        bool hasNvidiaProfile = profile is not null && profile.EnableDlssSwap;

        bool showAmd = showAll || vendor == GpuVrrVendor.Amd || hasAmdProfile;
        bool showNvidia = showAll || vendor == GpuVrrVendor.Nvidia || hasNvidiaProfile;
        return (showAmd, showNvidia);
    }

    private string GetDownloadUpscalersButtonLabel(GameProfile? profile)
    {
        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(profile);
        if (showAmd && showNvidia)
        {
            return "⬇ Download OptiScaler, FSR 4 & DLSS";
        }
        if (showNvidia)
        {
            return "⬇ Download OptiScaler & NVIDIA DLSS";
        }
        return "⬇ Download OptiScaler & FSR 4 Files";
    }

    private void ApplyUiComplexityMode()
    {
        bool advanced = _config.Global.AdvancedUiMode;
        Visibility advVis = advanced ? Visibility.Visible : Visibility.Collapsed;

        if (StabilityExpander is not null)
        {
            StabilityExpander.Visibility = advVis;
        }
        if (AdvancedExpander is not null)
        {
            AdvancedExpander.Visibility = advVis;
        }
        if (SwitchToAdvancedHintButton is not null)
        {
            SwitchToAdvancedHintButton.Visibility = advanced ? Visibility.Collapsed : Visibility.Visible;
        }
        if (AdvancedModeToggle is not null && AdvancedModeToggle.IsChecked != advanced)
        {
            bool prev = _suppressUiEvents;
            _suppressUiEvents = true;
            AdvancedModeToggle.IsChecked = advanced;
            _suppressUiEvents = prev;
        }
    }

    private void AdvancedModeToggle_Click(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _config.Global.AdvancedUiMode = AdvancedModeToggle.IsChecked == true;
        _configStore.SaveConfig(_config);
        ApplyUiComplexityMode();
    }

    private void SwitchToAdvancedHintButton_Click(object sender, RoutedEventArgs e)
    {
        _config.Global.AdvancedUiMode = true;
        _configStore.SaveConfig(_config);
        ApplyUiComplexityMode();
    }

    private void UpdateUpscalerCardVisibility(GameProfile? profile)
    {
        if (UpscalerExpander is null)
        {
            return;
        }

        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(profile);
        bool show = showAmd ||
                    showNvidia ||
                    (profile is not null && profile.EnableOptiScaler);

        UpscalerExpander.Visibility = show ? Visibility.Visible : Visibility.Collapsed;

        if (UpscalerExpanderTitleText is not null)
        {
            UpscalerExpanderTitleText.Text = (showAmd, showNvidia) switch
            {
                (true, true) => "Upscaler Boost — AMD FSR 4, NVIDIA DLSS & OptiScaler (Optional)",
                (false, true) => "Upscaler Boost — NVIDIA DLSS & OptiScaler (Optional)",
                (true, false) => "Upscaler Boost — AMD FSR 4 & OptiScaler (Optional)",
                _ => "Upscaler Boost — OptiScaler (Optional)"
            };
        }

        Visibility amdVis = showAmd ? Visibility.Visible : Visibility.Collapsed;
        Visibility nvidiaVis = showNvidia ? Visibility.Visible : Visibility.Collapsed;

        if (Fsr4GpuTierPanel is not null) Fsr4GpuTierPanel.Visibility = amdVis;
        if (Fsr4ModePanel is not null) Fsr4ModePanel.Visibility = amdVis;
        if (SetFsr4FolderButton is not null) SetFsr4FolderButton.Visibility = amdVis;
        if (Fsr4LibraryText is not null) Fsr4LibraryText.Visibility = amdVis;
        if (CustomFsr4Panel is not null)
        {
            CustomFsr4Panel.Visibility = (showAmd && profile?.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile)
                ? Visibility.Visible
                : Visibility.Collapsed;
        }

        if (EnableDlssSwapCheck is not null) EnableDlssSwapCheck.Visibility = nvidiaVis;
        if (SetDlssFolderButton is not null) SetDlssFolderButton.Visibility = nvidiaVis;
        if (DlssLibraryText is not null) DlssLibraryText.Visibility = nvidiaVis;
        if (DlssPreviewBanner is not null && !showNvidia)
        {
            DlssPreviewBanner.Visibility = Visibility.Collapsed;
        }

        if (!_downloadInProgress && DownloadUpscalersButton is not null)
        {
            DownloadUpscalersButton.Content = GetDownloadUpscalersButtonLabel(profile);
        }
    }

    private void ProfilesListBox_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (!_suppressUiEvents)
        {
            LoadSelectedProfileIntoEditor();
            RefreshPreflight();
        }
    }

    private void AddGameButton_Click(object sender, RoutedEventArgs e)
    {
        var dialog = new AddGameDialog(_processWatcher, _nativeEngine, _gameLibraryScanner) { Owner = this };
        if (dialog.ShowDialog() != true || string.IsNullOrWhiteSpace(dialog.SelectedExeName))
        {
            return;
        }

        string exe = NativeEngineService.NormalizeExeName(dialog.SelectedExeName);
        if (_config.Profiles.Any(p => string.Equals(p.ExeName, exe, StringComparison.OrdinalIgnoreCase)))
        {
            MessageBox.Show($"'{exe}' is already in your game list.", "Cadence", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _config.Profiles.Add(new GameProfile
        {
            ExeName = exe,
            DisplayName = string.IsNullOrWhiteSpace(dialog.SelectedDisplayName) ? exe : dialog.SelectedDisplayName,
            ExePath = dialog.SelectedExePath,
            SteamAppId = dialog.SelectedSteamAppId,
            TargetFpsMode = TargetFpsMode.Balanced40,
            SyncStrategy = _config.Global.DefaultSyncStrategy
        });

        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        ReloadProfilesList(_config.Profiles.Count - 1);
    }

    private void RemoveGameButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        _config.Profiles.Remove(profile);
        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        ReloadProfilesList(0);
    }

    private void ProfileOptionChanged(object sender, RoutedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: !ReferenceEquals(sender, MakePrimaryDisplayCheck));
    private void PacingModeCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) => SaveEditorToSelectedProfile();
    private void CouchPcProfileOption_Changed(object sender, SelectionChangedEventArgs e)
        => SaveEditorToSelectedProfile(reloadProfileList: false);
    private void CustomFpsTextBox_LostFocus(object sender, RoutedEventArgs e) => SaveEditorToSelectedProfile();
    private void SteamAppIdTextBox_LostFocus(object sender, RoutedEventArgs e) => SaveEditorToSelectedProfile();

    private void SaveEditorToSelectedProfile(bool reloadProfileList = true)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        if (Mode60Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Performance60;
        else if (Mode40Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Balanced40;
        else if (Mode30Radio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Cinematic30;
        else if (ModeCustomRadio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Custom;
        else if (ModeOffRadio.IsChecked == true) profile.TargetFpsMode = TargetFpsMode.Off;

        CustomFpsPanel.Visibility = profile.TargetFpsMode == TargetFpsMode.Custom
            ? Visibility.Visible
            : Visibility.Collapsed;

        if (int.TryParse(CustomFpsTextBox.Text, out int customFps))
        {
            profile.CustomTargetFps = Math.Clamp(customFps, 15, 360);
        }

        profile.SyncStrategy = SyncVrrRadio.IsChecked == true
            ? SyncStrategy.Vrr
            : SyncStrategy.FixedIntegerRefresh;

        if (PacingModeCombo.SelectedIndex >= 0)
        {
            profile.PacingMode = (NativePacingMode)PacingModeCombo.SelectedIndex;
        }

        if (OverlayHudModeCombo.SelectedIndex >= 0)
        {
            profile.DefaultOverlayHudMode = (NativeOverlayHudMode)OverlayHudModeCombo.SelectedIndex;
        }

        profile.ForceFlipModel = ForceFlipModelCheck.IsChecked == true;
        profile.AllowTearing = AllowTearingCheck.IsChecked == true;
        profile.EnableGpuFencePacing = GpuFencePacingCheck.IsChecked == true;
        profile.EnableVrrSafeCap = VrrSafeCapCheck.IsChecked == true;
        profile.EnableFrameGenCoordination = FrameGenCoordCheck.IsChecked == true;
        profile.EnableOverlay = EnableOverlayCheck.IsChecked == true;
        profile.AutoApply = AutoApplyCheck.IsChecked == true;
        profile.OptimizeCpuScheduling = OptimizeCpuCheck.IsChecked == true;
        profile.EnableSmartAutoTier = SmartAutoTierCheck.IsChecked == true;
        profile.SteamAppId = SteamAppIdTextBox.Text?.Trim() ?? string.Empty;
        profile.EnableOptiScaler = EnableOptiScalerCheck.IsChecked == true;
        profile.EnableDlssSwap = EnableDlssSwapCheck.IsChecked == true;
        if (Fsr4OverrideCombo.SelectedIndex >= 0)
        {
            profile.Fsr4OverrideVariant = (Fsr4OverrideVariant)Fsr4OverrideCombo.SelectedIndex;
        }

        profile.CustomFsr4DllPath = CustomFsr4TextBox.Text?.Trim() ?? string.Empty;
        profile.TargetDisplayDeviceName = GetSelectedComboTag(TargetDisplayCombo);
        profile.MakeTargetDisplayPrimary = MakePrimaryDisplayCheck.IsChecked == true;
        if (Enum.TryParse<ProfileHdrMode>(GetSelectedComboTag(HdrModeCombo), out ProfileHdrMode hdrMode))
        {
            profile.HdrMode = hdrMode;
        }
        profile.TargetAudioDeviceId = GetSelectedComboTag(TargetAudioCombo);

        _configStore.SaveConfig(_config);
        _orchestrator.SyncWatchedProcesses();
        _orchestrator.UpdateActiveProfileIfMatching(profile);

        if (reloadProfileList)
        {
            int selectedIdx = ProfilesListBox.SelectedIndex;
            ReloadProfilesList(selectedIdx);
        }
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

    private void GlobalOptionChanged(object sender, RoutedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        _startupService.SetStartWithWindows(StartWithWindowsCheck.IsChecked == true);
        _config.Global.RestoreRefreshRateOnExit = RestoreRefreshCheck.IsChecked == true;
        _config.Global.EnableInGameOverlay = GlobalOverlayEnableCheck.IsChecked == true;
        _config.Global.ShowAmdUpscalerTools = ShowAmdUpscalerToolsCheck.IsChecked == true;
        _config.Global.RedactBackgroundProcessInReports = RedactReportProcessCheck.IsChecked == true;
        _config.Global.CheckForUpdatesOnStartup = CheckForUpdatesOnStartupCheck.IsChecked == true;
        _configStore.SaveConfig(_config);
        _orchestrator.RefreshActiveGlobalSettings();
        UpdateUpscalerCardVisibility(SelectedProfile);
    }

    private void GlobalControllerCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        if (Enum.TryParse<ControllerGlyphStyle>(GetSelectedComboTag(ControllerGlyphsCombo), out ControllerGlyphStyle style))
        {
            _config.Global.ControllerGlyphs = style;
        }

        if (Enum.TryParse<OverlayChordPreset>(GetSelectedComboTag(OverlayChordCombo), out OverlayChordPreset preset))
        {
            _config.Global.OverlayChordPreset = preset;
        }

        if (Enum.TryParse<OverlayKeyboardHotkey>(GetSelectedComboTag(OverlayKeyboardHotkeyCombo), out OverlayKeyboardHotkey hotkey))
        {
            _config.Global.OverlayKeyboardHotkey = hotkey;
        }

        RefreshControllerHintAndChordOptions();
        _configStore.SaveConfig(_config);
        _orchestrator.RefreshActiveGlobalSettings();
    }

    private void ExportProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        if (_config.Profiles.Count == 0)
        {
            MessageBox.Show(this, "No game profiles to export yet.", "Export Profiles", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        var dlg = new SaveFileDialog
        {
            Title = "Export Cadence Game Profiles",
            Filter = "JSON Files (*.json)|*.json",
            DefaultExt = ".json",
            FileName = $"Cadence-Profiles-{DateTime.Now:yyyyMMdd}.json"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            string json = ProfilePortabilityService.ExportProfilesToJson(_config.Profiles);
            File.WriteAllText(dlg.FileName, json);
            _logger.Info("Config", $"Exported {_config.Profiles.Count} portable profile(s) to '{dlg.FileName}'.");
            MessageBox.Show(
                this,
                $"Exported {_config.Profiles.Count} profile(s).\nLocal paths and display/audio device IDs were stripped for portability.",
                "Export Profiles",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Config", "Failed to export profiles.", ex);
            MessageBox.Show(this, $"Could not export profiles: {ex.Message}", "Export Profiles", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void ImportProfilesButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFileDialog
        {
            Title = "Import Cadence Game Profiles",
            Filter = "JSON Files (*.json)|*.json",
            DefaultExt = ".json"
        };

        if (dlg.ShowDialog(this) != true)
        {
            return;
        }

        try
        {
            var fileInfo = new FileInfo(dlg.FileName);
            if (fileInfo.Length > ProfilePortabilityService.MaxImportBytes)
            {
                throw new InvalidDataException($"Import file exceeds the {ProfilePortabilityService.MaxImportBytes / (1024 * 1024)} MB safety limit.");
            }

            string json = File.ReadAllText(dlg.FileName);
            ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, _config.Profiles);
            if (result.ImportedCount > 0 || result.UpdatedCount > 0)
            {
                _configStore.SaveConfig(_config);
                _orchestrator.SyncWatchedProcesses();
                ReloadProfilesList(ProfilesListBox.SelectedIndex >= 0 ? ProfilesListBox.SelectedIndex : 0);
            }

            string warningText = result.Warnings.Count > 0
                ? $"\n\nWarnings:\n- {string.Join("\n- ", result.Warnings.Take(5))}"
                : string.Empty;
            _logger.Info("Config", $"Imported profiles from '{dlg.FileName}': added={result.ImportedCount}, updated={result.UpdatedCount}, skipped={result.SkippedCount}.");
            MessageBox.Show(
                this,
                $"Imported {result.ImportedCount} new, updated {result.UpdatedCount} existing, skipped {result.SkippedCount}.{warningText}",
                "Import Profiles",
                MessageBoxButton.OK,
                MessageBoxImage.Information);
        }
        catch (Exception ex)
        {
            _logger.Error("Config", "Failed to import profiles.", ex);
            MessageBox.Show(this, $"Could not import profiles: {ex.Message}", "Import Profiles", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
    }

    private void OnGamepadActionTriggered(object? sender, GamepadAction action)
    {
        if (Dispatcher.HasShutdownStarted)
        {
            return;
        }

        Dispatcher.BeginInvoke(() => HandleGamepadAction(action));
    }

    private void HandleGamepadAction(GamepadAction action)
    {
        if (!ShouldProcessGamepadInput(IsVisible, IsActive, WindowState == WindowState.Minimized))
        {
            return;
        }

        IInputElement? focused = Keyboard.FocusedElement;
        ComboBox? activeCombo = focused as ComboBox
            ?? (focused is ComboBoxItem comboItem
                ? ItemsControl.ItemsControlFromItemContainer(comboItem) as ComboBox
                : null);

        switch (action)
        {
            case GamepadAction.PrevSection:
                ProfilesListBox.Focus();
                break;

            case GamepadAction.NextSection:
                if (ProfileWorkspacePanel.Visibility == Visibility.Visible && !Mode60Radio.Focus())
                {
                    ProfileWorkspacePanel.MoveFocus(new TraversalRequest(FocusNavigationDirection.First));
                }
                break;

            case GamepadAction.MoveUp:
            case GamepadAction.MoveDown:
            {
                int delta = action == GamepadAction.MoveUp ? -1 : 1;
                if (activeCombo is { IsDropDownOpen: true } openCombo && openCombo.Items.Count > 0)
                {
                    openCombo.SelectedIndex = Math.Clamp(openCombo.SelectedIndex + delta, 0, openCombo.Items.Count - 1);
                }
                else if (ProfilesListBox.IsKeyboardFocusWithin && _profileItems.Count > 0)
                {
                    int next = Math.Clamp(ProfilesListBox.SelectedIndex + delta, 0, _profileItems.Count - 1);
                    ProfilesListBox.SelectedIndex = next;
                    ProfilesListBox.ScrollIntoView(ProfilesListBox.SelectedItem);
                }
                else if (focused is UIElement element)
                {
                    element.MoveFocus(new TraversalRequest(delta < 0 ? FocusNavigationDirection.Up : FocusNavigationDirection.Down));
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;
            }

            case GamepadAction.MoveLeft:
            case GamepadAction.MoveRight:
            {
                int delta = action == GamepadAction.MoveLeft ? -1 : 1;
                if (activeCombo is not null && activeCombo.Items.Count > 0)
                {
                    activeCombo.SelectedIndex = Math.Clamp(activeCombo.SelectedIndex + delta, 0, activeCombo.Items.Count - 1);
                }
                else if (focused is UIElement element)
                {
                    element.MoveFocus(new TraversalRequest(delta < 0 ? FocusNavigationDirection.Left : FocusNavigationDirection.Right));
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;
            }

            case GamepadAction.Confirm:
                if (activeCombo is not null)
                {
                    activeCombo.IsDropDownOpen = !activeCombo.IsDropDownOpen;
                }
                else if (focused is CheckBox check && check.IsEnabled)
                {
                    check.IsChecked = check.IsChecked != true;
                    check.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (focused is RadioButton radio && radio.IsEnabled)
                {
                    radio.IsChecked = true;
                }
                else if (focused is System.Windows.Controls.Primitives.ToggleButton toggle && toggle.IsEnabled)
                {
                    toggle.IsChecked = toggle.IsChecked != true;
                    toggle.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (focused is System.Windows.Controls.Button button && button.IsEnabled)
                {
                    button.RaiseEvent(new RoutedEventArgs(ButtonBase.ClickEvent));
                }
                else if (ProfilesListBox.IsKeyboardFocusWithin && ProfileWorkspacePanel.Visibility == Visibility.Visible)
                {
                    Mode60Radio.Focus();
                }
                break;

            case GamepadAction.Back:
                if (activeCombo is { IsDropDownOpen: true } expandedCombo)
                {
                    expandedCombo.IsDropDownOpen = false;
                }
                else
                {
                    ProfilesListBox.Focus();
                }
                break;

            case GamepadAction.LaunchSelected:
                if (LaunchGameButton.IsEnabled)
                {
                    LaunchGameButton_Click(LaunchGameButton, new RoutedEventArgs());
                }
                else if (ActivateToggleButton.IsEnabled)
                {
                    ActivateToggleButton_Click(ActivateToggleButton, new RoutedEventArgs());
                }
                break;
        }
    }

    private void ActivateToggleButton_Click(object sender, RoutedEventArgs e)
    {
        if (_orchestrator.State != SessionState.Idle)
        {
            _orchestrator.Deactivate();
            return;
        }

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            MessageBox.Show("Select a game profile first.", "Cadence", MessageBoxButton.OK, MessageBoxImage.Information);
            return;
        }

        _orchestrator.ActivateProfile(profile, isManual: true);
    }

    private void OpenLogsButton_Click(object sender, RoutedEventArgs e) => _openLogsAction();

    private void CheckForUpdatesButton_Click(object sender, RoutedEventArgs e)
    {
        _ = CheckForUpdatesAsync(manual: true);
    }

    private async Task CheckForUpdatesAsync(bool manual)
    {
        if (_updateService is null || _updateBusy)
        {
            return;
        }

        _updateBusy = true;
        CheckForUpdatesButton.IsEnabled = false;
        if (manual)
        {
            UpdateStatusText.Text = "Checking GitHub...";
        }

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        try
        {
            UpdateCheckResult result = await _updateService.CheckForUpdateAsync(_updateCts.Token);
            if (Dispatcher.HasShutdownStarted)
            {
                return;
            }

            if (result.UpdateAvailable)
            {
                _availableUpdate = result;
                UpdateStatusText.Text = $"Update {result.LatestVersion} available";
            }
            else if (manual)
            {
                UpdateStatusText.Text = result.Message;
            }
        }
        catch (OperationCanceledException)
        {
            // Ignore shutdown cancellation.
        }
        finally
        {
            _updateBusy = false;
            if (!Dispatcher.HasShutdownStarted)
            {
                CheckForUpdatesButton.IsEnabled = true;
                RefreshUpdateBannerState();
            }
        }
    }

    internal static bool CanInstallUpdate(bool hasAvailableUpdate, bool updateBusy, SessionState sessionState)
        => hasAvailableUpdate && !updateBusy && sessionState == SessionState.Idle;

    private void RefreshUpdateBannerState()
    {
        if (_availableUpdate is null || !_availableUpdate.UpdateAvailable)
        {
            UpdateBannerBorder.Visibility = Visibility.Collapsed;
            return;
        }

        UpdateBannerBorder.Visibility = Visibility.Visible;
        if (_updateBusy)
        {
            InstallUpdateButton.IsEnabled = false;
            return;
        }

        UpdateBannerText.Text = $"Update {_availableUpdate.LatestVersion} Ready";
        bool gameActive = _orchestrator.State != SessionState.Idle;
        InstallUpdateButton.IsEnabled = CanInstallUpdate(
            hasAvailableUpdate: _availableUpdate.UpdateAvailable,
            updateBusy: _updateBusy,
            sessionState: _orchestrator.State);
        if (gameActive)
        {
            UpdateBannerNoteText.Text = "Close your active game session to install this update.";
            UpdateBannerNoteText.Visibility = Visibility.Visible;
        }
        else
        {
            UpdateBannerNoteText.Text = "Downloads, verifies SHA-256, swaps files, and restarts.";
            UpdateBannerNoteText.Visibility = Visibility.Visible;
        }
    }

    private async void InstallUpdateButton_Click(object sender, RoutedEventArgs e)
    {
        if (_updateService is null || _availableUpdate is null || _updateBusy)
        {
            return;
        }

        if (_orchestrator.State != SessionState.Idle)
        {
            RefreshUpdateBannerState();
            return;
        }

        _updateBusy = true;
        InstallUpdateButton.IsEnabled = false;
        CheckForUpdatesButton.IsEnabled = false;
        UpdateProgressBar.Visibility = Visibility.Visible;
        UpdateProgressBar.Value = 5;
        UpdateBannerNoteText.Text = $"Downloading {_availableUpdate.LatestVersion}...";
        UpdateBannerNoteText.Visibility = Visibility.Visible;

        _updateCts?.Dispose();
        _updateCts = new CancellationTokenSource();

        var progress = new Progress<UpdateDownloadProgress>(p =>
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            UpdateProgressBar.Value = p.Percent;
            UpdateBannerNoteText.Text = p.StatusText;
        });

        try
        {
            UpdateApplyResult staged = await _updateService.DownloadAndStageUpdateAsync(
                _availableUpdate,
                progress,
                _updateCts.Token);

            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            if (!staged.Succeeded)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateBannerNoteText.Text = staged.Message;
                _updateBusy = false;
                RefreshUpdateBannerState();
                CheckForUpdatesButton.IsEnabled = true;
                return;
            }

            string installDir = AppContext.BaseDirectory;
            bool started = _updateService.LaunchStagedUpdateAndRequestExit(
                staged.StagedDirectory,
                installDir,
                Environment.ProcessId,
                restartMinimizedToTray: false,
                out string launchError,
                targetVersionTag: _availableUpdate.LatestVersion);

            if (!started)
            {
                UpdateProgressBar.Visibility = Visibility.Collapsed;
                UpdateBannerNoteText.Text = launchError;
                _updateBusy = false;
                RefreshUpdateBannerState();
                CheckForUpdatesButton.IsEnabled = true;
                return;
            }

            AllowRealClose();
            Application.Current.Shutdown();
        }
        catch (Exception ex)
        {
            if (Dispatcher.HasShutdownStarted || !IsLoaded)
            {
                return;
            }

            UpdateProgressBar.Visibility = Visibility.Collapsed;
            UpdateBannerNoteText.Text = $"Update failed: {ex.Message}";
            _updateBusy = false;
            RefreshUpdateBannerState();
            CheckForUpdatesButton.IsEnabled = true;
        }
    }

    private void UpdateSessionBanner(SessionState state, string message)
    {
        SessionHeadlineText.Text = state == SessionState.Idle ? "Ready" : "Active";
        SessionDetailText.Text = message;
        ActivateToggleButton.Content = state == SessionState.Idle ? "Apply Now" : "Stop Session";
        RefreshPreflight();
        RefreshUpdateBannerState();
    }

    private void OverlayHudModeCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents)
        {
            return;
        }

        SaveEditorToSelectedProfile();
    }

    private void Fsr4OverrideCombo_SelectionChanged(object sender, System.Windows.Controls.SelectionChangedEventArgs e)
    {
        if (CustomFsr4Panel is null || Fsr4OverrideCombo is null)
        {
            return;
        }

        bool isCustom = Fsr4OverrideCombo.SelectedIndex == (int)Fsr4OverrideVariant.CustomFile;
        CustomFsr4Panel.Visibility = isCustom ? Visibility.Visible : Visibility.Collapsed;
        if (_suppressUiEvents)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        RefreshUpscalerInspection();
    }

    private void BrowseCustomFsr4Button_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        var dlg = new OpenFileDialog
        {
            Title = "Select custom amd_fidelityfx_upscaler_dx12.dll file",
            Filter = "DLL files (*.dll)|*.dll|All files (*.*)|*.*",
            CheckFileExists = true
        };

        if (dlg.ShowDialog(this) == true)
        {
            CustomFsr4TextBox.Text = dlg.FileName;
            Fsr4OverrideCombo.SelectedIndex = (int)Fsr4OverrideVariant.CustomFile;
            CustomFsr4Panel.Visibility = Visibility.Visible;
            SaveEditorToSelectedProfile();
            RefreshUpscalerInspection();
        }
    }

    private void SetOptiScalerFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your downloaded OptiScaler folder (containing OptiScaler.dll or dxgi.dll)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.OptiScalerLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.OptiScalerLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.OptiScalerLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.OptiScalerLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void SetFsr4FolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your extracted FSR 4 Shader Overrides folder (containing exact / lossy / 4.1.2l-exact / 4.1.2l-lossy)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.Fsr4OverrideLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.Fsr4OverrideLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.Fsr4OverrideLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.Fsr4OverrideLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void SetDlssFolderButton_Click(object sender, RoutedEventArgs e)
    {
        var dlg = new OpenFolderDialog
        {
            Title = "Select your local NVIDIA DLSS library folder (containing nvngx_dlss.dll / nvngx_dlssg.dll / nvngx_dlssd.dll)"
        };
        if (!string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.DlssLibraryDirectory))
        {
            dlg.InitialDirectory = _config.Global.DlssLibraryDirectory;
        }

        if (dlg.ShowDialog(this) == true)
        {
            _config.Global.DlssLibraryDirectory = dlg.FolderName;
            _configStore.SaveConfig(_config);
            LoadLibraryStatusUi();
            RefreshUpscalerInspection();
        }
    }

    private void ApplyUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        if (profile.EnableDlssSwap)
        {
            DlssSwapPreview preview = _upscalerManager.PreviewDlssSwap(profile, _config.Global);
            if (!preview.BlockedByAntiCheat && preview.MatchedSwapCount > 0)
            {
                string confirmText = BuildDlssApplyConfirmationMessage(preview);
                MessageBoxImage confirmIcon = preview.Warnings.Count > 0
                    ? MessageBoxImage.Warning
                    : MessageBoxImage.Question;
                MessageBoxResult answer = MessageBox.Show(
                    this,
                    confirmText,
                    "Confirm NVIDIA DLSS Swap",
                    MessageBoxButton.YesNo,
                    confirmIcon);
                if (answer != MessageBoxResult.Yes)
                {
                    return;
                }
            }
        }

        UpscalerActionResult result = _upscalerManager.ApplyToGame(profile, _config.Global);
        RefreshUpscalerInspection();

        if (!result.Succeeded)
        {
            _logger.Warn("Upscaler", result.Message);
            MessageBox.Show(this, result.Message, "FSR 4 & Upscaler Boost", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            _logger.Info("Upscaler", result.Message);
        }
    }

    private void VerifyUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        SaveEditorToSelectedProfile();
        UpscalerVerificationReport verify = _upscalerManager.VerifyGame(profile, _config.Global);
        RefreshUpscalerInspection();

        string fileLines = verify.Files.Count > 0
            ? "\n\n" + string.Join("\n", verify.Files.Select(FormatVerificationFileLine))
            : string.Empty;

        string summaryMsg = $"{verify.Headline}\n\n{verify.Detail}{fileLines}";
        _logger.Info("Upscaler", $"File check for {profile.DisplayName}: {verify.Headline}");

        MessageBoxImage icon = verify.Health switch
        {
            UpscalerVerificationHealth.Broken => MessageBoxImage.Warning,
            UpscalerVerificationHealth.NeedsAttention or UpscalerVerificationHealth.NotInstalled => MessageBoxImage.Information,
            _ => MessageBoxImage.Information
        };
        MessageBox.Show(this, summaryMsg, "Verify Upscaler Files", MessageBoxButton.OK, icon);
    }

    private void RestoreUpscalerButton_Click(object sender, RoutedEventArgs e)
    {
        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            return;
        }

        UpscalerActionResult result = _upscalerManager.RestoreGame(profile);
        RefreshUpscalerInspection();

        if (!result.Succeeded)
        {
            _logger.Warn("Upscaler", result.Message);
            MessageBox.Show(this, result.Message, "Restore Original Files", MessageBoxButton.OK, MessageBoxImage.Warning);
        }
        else
        {
            _logger.Info("Upscaler", result.Message);
        }
    }

    private void AutoDetectDefaultDlssDirectoryIfUnset()
    {
        if (!string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory) &&
            System.IO.Directory.Exists(_config.Global.DlssLibraryDirectory))
        {
            return;
        }

        string baseDir = !string.IsNullOrWhiteSpace(_configStore.DataDirectory)
            ? _configStore.DataDirectory
            : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConsoleModePro");

        string upscalersRoot = System.IO.Path.Combine(baseDir, "Upscalers");
        string[] candidates =
        [
            System.IO.Path.Combine(upscalersRoot, "DLSS"),
            upscalersRoot
        ];

        foreach (string dir in candidates)
        {
            try
            {
                if (!System.IO.Directory.Exists(dir))
                {
                    continue;
                }

                bool hasAnyDlss = UpscalerManager.DlssDllNames.Any(name =>
                    System.IO.File.Exists(System.IO.Path.Combine(dir, name)));
                if (hasAnyDlss)
                {
                    _config.Global.DlssLibraryDirectory = dir;
                    _configStore.SaveConfig(_config);
                    _logger.Info("Upscaler", $"Auto-detected NVIDIA DLSS library folder at '{dir}'.");
                    return;
                }
            }
            catch
            {
                // Ignore inaccessible paths during best-effort detection.
            }
        }
    }

    private void LoadLibraryStatusUi()
    {
        AutoDetectDefaultDlssDirectoryIfUnset();

        OptiScalerLibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.OptiScalerLibraryDirectory)
            ? "OptiScaler folder: Not set"
            : $"OptiScaler folder: {_config.Global.OptiScalerLibraryDirectory}";

        Fsr4LibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.Fsr4OverrideLibraryDirectory)
            ? "FSR 4 overrides folder: Not set"
            : $"FSR 4 overrides folder: {_config.Global.Fsr4OverrideLibraryDirectory}";

        DlssLibraryText.Text = string.IsNullOrWhiteSpace(_config.Global.DlssLibraryDirectory)
            ? "NVIDIA DLSS library folder: Not set"
            : $"NVIDIA DLSS library folder: {_config.Global.DlssLibraryDirectory}";
    }

    private CancellationTokenSource? _upscalerVerifyCts;

    private async void RefreshUpscalerInspection()
    {
        try { _upscalerVerifyCts?.Cancel(); } catch (ObjectDisposedException) { }
        _upscalerVerifyCts?.Dispose();
        _upscalerVerifyCts = null;

        GameProfile? profile = SelectedProfile;
        if (profile is null)
        {
            UpscalerStatusText.Text = "Select a game with a located folder to inspect upscaler files.";
            ApplyOptiScalerCompatBanner(
                OptiScalerCompatibility.Unknown,
                "Locate the game's .exe first to check if OptiScaler is likely to work.");
            ApplyDlssSwapPreview(null, showWhenEmpty: false);
            UpscalerVerifyDetailText.Text = string.Empty;
            UpscalerVerifyDetailText.Visibility = Visibility.Collapsed;
            ApplyUpscalerButton.Content = "Apply Upscaler Files";
            ApplyUpscalerButton.IsEnabled = false;
            VerifyUpscalerButton.IsEnabled = false;
            RestoreUpscalerButton.IsEnabled = false;
            return;
        }

        var cts = new CancellationTokenSource();
        _upscalerVerifyCts = cts;
        CancellationToken ct = cts.Token;
        GameProfile profileSnapshot = profile.Clone();
        GlobalSettings globalSnapshot = _config.Global.Clone();
        string expectedExe = profile.ExeName;

        GameUpscalerInspection inspection;
        UpscalerVerificationReport verify;
        DlssSwapPreview dlssPreview;
        try
        {
            (inspection, verify, dlssPreview) = await Task.Run(() =>
            {
                GameUpscalerInspection insp = _upscalerManager.InspectGame(profileSnapshot);
                UpscalerVerificationReport ver = _upscalerManager.VerifyGame(profileSnapshot, globalSnapshot);
                DlssSwapPreview dlss = _upscalerManager.PreviewDlssSwap(profileSnapshot, globalSnapshot);
                return (insp, ver, dlss);
            }, ct);
        }
        catch (OperationCanceledException)
        {
            return;
        }
        catch (Exception ex)
        {
            _logger.Warn("Upscaler", $"Background upscaler inspection failed for '{expectedExe}': {ex.Message}");
            return;
        }

        if (ct.IsCancellationRequested || Dispatcher.HasShutdownStarted || !IsLoaded)
        {
            return;
        }

        GameProfile? current = SelectedProfile;
        if (current is null || !string.Equals(current.ExeName, expectedExe, StringComparison.OrdinalIgnoreCase))
        {
            return;
        }

        UpscalerStatusText.Text = inspection.Summary;
        ApplyOptiScalerCompatBanner(inspection.OptiScalerCompatibility, inspection.OptiScalerGuidance);
        (_, bool showNvidia) = GetUpscalerControlVisibility(current);
        ApplyDlssSwapPreview(showNvidia ? dlssPreview : null, showWhenEmpty: showNvidia && current.EnableDlssSwap);

        if (verify.HasManagedDeployment || verify.Health != UpscalerVerificationHealth.NotConfigured)
        {
            List<string> lines = [verify.Headline];
            if (!string.IsNullOrWhiteSpace(verify.Detail) && verify.Files.Count == 0)
            {
                lines.Add(verify.Detail);
            }
            foreach (UpscalerFileCheckResult file in verify.Files)
            {
                lines.Add(FormatVerificationFileLine(file));
            }
            UpscalerVerifyDetailText.Text = string.Join("\n", lines);
            UpscalerVerifyDetailText.Visibility = Visibility.Visible;
        }
        else
        {
            UpscalerVerifyDetailText.Text = string.Empty;
            UpscalerVerifyDetailText.Visibility = Visibility.Collapsed;
        }

        bool hasAntiCheat = inspection.DetectedAntiCheatFiles.Count > 0;
        ApplyUpscalerButton.Content = verify.NeedsRepair && verify.HasManagedDeployment
            ? "Repair / Re-apply Files"
            : "Apply Upscaler Files";
        ApplyUpscalerButton.IsEnabled = inspection.HasGameDirectory && !hasAntiCheat;
        VerifyUpscalerButton.IsEnabled = inspection.HasGameDirectory;
        RestoreUpscalerButton.IsEnabled = inspection.HasManagedDeployment;
    }

    private void ApplyDlssSwapPreview(DlssSwapPreview? preview, bool showWhenEmpty)
    {
        if (DlssPreviewBanner is null ||
            DlssPreviewHeaderText is null ||
            DlssPreviewItemsText is null ||
            DlssPreviewWarningsText is null ||
            DlssPreviewCompatNoteText is null)
        {
            return;
        }

        if (preview is null || (preview.Items.Count == 0 && !showWhenEmpty))
        {
            DlssPreviewBanner.Visibility = Visibility.Collapsed;
            return;
        }

        DlssPreviewHeaderText.Text = preview.Headline;
        if (preview.Items.Count > 0)
        {
            DlssPreviewItemsText.Text = string.Join("\n", preview.Items.Select(FormatDlssSwapPreviewItem));
            DlssPreviewItemsText.Visibility = Visibility.Visible;
        }
        else
        {
            DlssPreviewItemsText.Text = string.Empty;
            DlssPreviewItemsText.Visibility = Visibility.Collapsed;
        }

        if (preview.Warnings.Count > 0)
        {
            DlssPreviewWarningsText.Text = string.Join("\n", preview.Warnings.Select(w => $"⚠ {w}"));
            DlssPreviewWarningsText.Visibility = Visibility.Visible;
        }
        else
        {
            DlssPreviewWarningsText.Text = string.Empty;
            DlssPreviewWarningsText.Visibility = Visibility.Collapsed;
        }

        DlssPreviewCompatNoteText.Text = preview.CompatibilityNote;
        DlssPreviewBanner.BorderBrush = (Brush)FindResource(
            preview.BlockedByAntiCheat || preview.Warnings.Count > 0 ? "WarningBrush" : "BorderSubtleBrush");
        DlssPreviewBanner.Visibility = Visibility.Visible;
    }

    internal static string FormatDlssSwapPreviewItem(DlssSwapPlanItem item)
    {
        string badge = item.VersionComparison switch
        {
            DlssVersionComparison.Upgrade => "↑",
            DlssVersionComparison.Same => "=",
            DlssVersionComparison.Downgrade => "↓",
            DlssVersionComparison.MissingReplacement => "–",
            _ => "?"
        };
        return $"[{badge}] {item.ActionSummary}";
    }

    internal static string BuildDlssApplyConfirmationMessage(DlssSwapPreview preview)
    {
        List<string> lines =
        [
            preview.Headline,
            string.Empty,
            .. preview.Items.Select(FormatDlssSwapPreviewItem)
        ];

        if (preview.Warnings.Count > 0)
        {
            lines.Add(string.Empty);
            lines.Add("Warnings:");
            lines.AddRange(preview.Warnings.Select(w => $"• {w}"));
        }

        lines.Add(string.Empty);
        lines.Add(preview.CompatibilityNote);
        lines.Add(string.Empty);
        lines.Add("Apply these changes now?");
        return string.Join("\n", lines);
    }

    private void ApplyOptiScalerCompatBanner(OptiScalerCompatibility status, string guidance)
    {
        if (OptiScalerCompatBanner is null || OptiScalerCompatText is null)
        {
            return;
        }

        OptiScalerCompatText.Text = string.IsNullOrWhiteSpace(guidance)
            ? "Locate the game's .exe first to check if OptiScaler is likely to work."
            : guidance;

        (string borderKey, string textKey) = status switch
        {
            OptiScalerCompatibility.LikelySupported => ("SuccessBrush", "SuccessBrush"),
            OptiScalerCompatibility.Unlikely => ("WarningBrush", "WarningBrush"),
            OptiScalerCompatibility.Blocked => ("DangerBrush", "DangerBrush"),
            _ => ("BorderSubtleBrush", "TextSecondaryBrush")
        };

        if (TryFindResource(borderKey) is Brush borderBrush)
        {
            OptiScalerCompatBanner.BorderBrush = borderBrush;
        }

        if (TryFindResource(textKey) is Brush textBrush)
        {
            OptiScalerCompatText.Foreground = textBrush;
        }
    }

    private void OpenOptiScalerWikiButton_Click(object sender, RoutedEventArgs e)
    {
        const string wikiUrl = "https://github.com/optiscaler/OptiScaler/wiki";
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo(wikiUrl)
            {
                UseShellExecute = true
            });
        }
        catch (Exception ex)
        {
            _logger.Warn("Upscaler", $"Could not open OptiScaler wiki URL: {ex.Message}");
            MessageBox.Show(this, $"Could not open browser. Visit:\n{wikiUrl}", "OptiScaler Compatibility List", MessageBoxButton.OK, MessageBoxImage.Information);
        }
    }

    private static string FormatVerificationFileLine(UpscalerFileCheckResult file)
    {
        string icon = file.Status switch
        {
            UpscalerFileVerificationStatus.Ok => "✓",
            UpscalerFileVerificationStatus.Outdated => "!",
            UpscalerFileVerificationStatus.Modified when file.IsUserConfig => "!",
            _ => "✕"
        };
        return $"{icon} {file.RelativePath}: {file.Detail}";
    }

    private void Fsr4GpuTierCombo_SelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_suppressUiEvents || Fsr4GpuTierCombo is null || Fsr4GpuTierCombo.SelectedIndex < 0)
        {
            return;
        }

        _config.Global.PreferredFsr4GpuTier = (Fsr4GpuTier)Math.Clamp(Fsr4GpuTierCombo.SelectedIndex, 0, 3);
        _configStore.SaveConfig(_config);
    }

    private async void DownloadUpscalersButton_Click(object sender, RoutedEventArgs e)
    {
        if (_downloadInProgress)
        {
            try { _downloadCts?.Cancel(); } catch (ObjectDisposedException) { }
            return;
        }

        _downloadInProgress = true;
        using var cts = new CancellationTokenSource();
        _downloadCts = cts;
        CancellationToken ct = cts.Token;

        (bool showAmd, bool showNvidia) = GetUpscalerControlVisibility(SelectedProfile);
        bool downloadFsr4 = showAmd;
        bool downloadDlss = showNvidia;
        if (!downloadFsr4 && !downloadDlss)
        {
            downloadFsr4 = true;
        }

        int totalSteps = 1 + (downloadFsr4 ? 1 : 0) + (downloadDlss ? 1 : 0);
        int currentStep = 1;

        DownloadUpscalersButton.Content = "Cancel Download";
        DownloadProgressBar.Value = 0;
        DownloadProgressBar.Visibility = Visibility.Visible;
        DownloadStatusText.Text = "Starting official GitHub downloads...";
        DownloadStatusText.Visibility = Visibility.Visible;

        UpscalerDownloadResult? optiResult = null;
        UpscalerDownloadResult? fsrResult = null;
        UpscalerDownloadResult? dlssResult = null;

        try
        {
            string baseDir = !string.IsNullOrWhiteSpace(_configStore.DataDirectory)
                ? _configStore.DataDirectory
                : System.IO.Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "ConsoleModePro");

            double stepSlice = 100.0 / totalSteps;
            int stepIndex = 0;

            var optiProgress = new Progress<UpscalerDownloadProgress>(p =>
            {
                if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                DownloadProgressBar.Value = Math.Clamp(p.Percent * stepSlice / 100.0, 0, 100);
                DownloadStatusText.Text = $"[1/{totalSteps} {p.Stage}] {p.Detail}";
            });

            optiResult = await _upscalerDownloader.DownloadOptiScalerAsync(baseDir, optiProgress, ct);
            if (optiResult.Succeeded)
            {
                _config.Global.OptiScalerLibraryDirectory = optiResult.InstalledDirectory;
                _configStore.SaveConfig(_config);
                if (!Dispatcher.HasShutdownStarted && IsLoaded)
                {
                    LoadLibraryStatusUi();
                }
                _logger.Info("Upscaler", $"Downloaded OptiScaler ({optiResult.VersionTag}) from {optiResult.SourceName}.");
            }
            else if (!ct.IsCancellationRequested)
            {
                _logger.Warn("Upscaler", optiResult.Message);
            }

            if (downloadFsr4 && !ct.IsCancellationRequested)
            {
                stepIndex++;
                currentStep++;
                int capturedStep = currentStep;
                double capturedOffset = stepIndex * stepSlice;
                var fsrProgress = new Progress<UpscalerDownloadProgress>(p =>
                {
                    if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                    DownloadProgressBar.Value = Math.Clamp(capturedOffset + (p.Percent * stepSlice / 100.0), 0, 100);
                    DownloadStatusText.Text = $"[{capturedStep}/{totalSteps} {p.Stage}] {p.Detail}";
                });

                fsrResult = await _upscalerDownloader.DownloadFsr4OverridesAsync(
                    baseDir,
                    _config.Global.PreferredFsr4GpuTier,
                    fsrProgress,
                    ct);

                if (fsrResult.Succeeded)
                {
                    _config.Global.Fsr4OverrideLibraryDirectory = fsrResult.InstalledDirectory;
                    _configStore.SaveConfig(_config);
                    if (!Dispatcher.HasShutdownStarted && IsLoaded)
                    {
                        LoadLibraryStatusUi();
                    }
                    _logger.Info("Upscaler", $"Downloaded FSR 4 overrides ({fsrResult.VersionTag}) from {fsrResult.SourceName}.");
                }
                else if (!ct.IsCancellationRequested)
                {
                    _logger.Warn("Upscaler", fsrResult.Message);
                }
            }

            if (downloadDlss && !ct.IsCancellationRequested)
            {
                stepIndex++;
                currentStep++;
                int capturedStep = currentStep;
                double capturedOffset = stepIndex * stepSlice;
                var dlssProgress = new Progress<UpscalerDownloadProgress>(p =>
                {
                    if (Dispatcher.HasShutdownStarted || !IsLoaded) return;
                    DownloadProgressBar.Value = Math.Clamp(capturedOffset + (p.Percent * stepSlice / 100.0), 0, 100);
                    DownloadStatusText.Text = $"[{capturedStep}/{totalSteps} {p.Stage}] {p.Detail}";
                });

                dlssResult = await _upscalerDownloader.DownloadNvidiaDlssAsync(baseDir, dlssProgress, ct);
                if (dlssResult.Succeeded)
                {
                    _config.Global.DlssLibraryDirectory = dlssResult.InstalledDirectory;
                    _configStore.SaveConfig(_config);
                    if (!Dispatcher.HasShutdownStarted && IsLoaded)
                    {
                        LoadLibraryStatusUi();
                    }
                    _logger.Info("Upscaler", $"Downloaded NVIDIA DLSS ({dlssResult.VersionTag}) from {dlssResult.SourceName}.");
                }
                else if (!ct.IsCancellationRequested)
                {
                    _logger.Warn("Upscaler", dlssResult.Message);
                }
            }

            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                if (ct.IsCancellationRequested)
                {
                    DownloadStatusText.Text = "Download canceled.";
                }
                else
                {
                    bool allOk = optiResult.Succeeded &&
                                 (!downloadFsr4 || fsrResult is { Succeeded: true }) &&
                                 (!downloadDlss || dlssResult is { Succeeded: true });

                    if (allOk)
                    {
                        var parts = new List<string> { $"OptiScaler {optiResult.VersionTag} ({optiResult.SourceName})" };
                        if (downloadFsr4 && fsrResult is not null)
                        {
                            parts.Add($"FSR 4 overrides ({fsrResult.VersionTag})");
                        }
                        if (downloadDlss && dlssResult is not null)
                        {
                            parts.Add($"NVIDIA DLSS ({dlssResult.VersionTag})");
                        }
                        DownloadStatusText.Text = $"Ready! Downloaded {string.Join(" + ", parts)}.";
                    }
                    else
                    {
                        var messages = new List<string>();
                        if (!string.IsNullOrWhiteSpace(optiResult.Message)) messages.Add(optiResult.Message);
                        if (downloadFsr4 && fsrResult is not null && !string.IsNullOrWhiteSpace(fsrResult.Message)) messages.Add(fsrResult.Message);
                        if (downloadDlss && dlssResult is not null && !string.IsNullOrWhiteSpace(dlssResult.Message)) messages.Add(dlssResult.Message);
                        string summary = string.Join(" ", messages).Trim();
                        DownloadStatusText.Text = summary;
                        MessageBox.Show(this, summary, "Upscaler Download", MessageBoxButton.OK, MessageBoxImage.Warning);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadStatusText.Text = "Download canceled.";
            }
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", "Unexpected download error.", ex);
            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadStatusText.Text = $"Download error: {ex.Message}";
                MessageBox.Show(this, ex.Message, "Upscaler Download", MessageBoxButton.OK, MessageBoxImage.Warning);
            }
        }
        finally
        {
            if (ReferenceEquals(_downloadCts, cts))
            {
                _downloadCts = null;
            }
            _downloadInProgress = false;

            if (!Dispatcher.HasShutdownStarted && IsLoaded)
            {
                DownloadProgressBar.Visibility = Visibility.Collapsed;
                DownloadUpscalersButton.Content = GetDownloadUpscalersButtonLabel(SelectedProfile);
                LoadLibraryStatusUi();
                RefreshUpscalerInspection();
            }
        }
    }
}
