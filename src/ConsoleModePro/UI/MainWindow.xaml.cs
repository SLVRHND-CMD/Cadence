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
}
