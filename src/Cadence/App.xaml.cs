using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Threading;
using Cadence.Models;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Cadence.UI;
using Microsoft.Win32;
using Application = System.Windows.Application;
using Brush = System.Windows.Media.Brush;
using MessageBox = System.Windows.MessageBox;
using OpenFileDialog = Microsoft.Win32.OpenFileDialog;

namespace Cadence;

public partial class App : Application
{
    private const string SingleInstanceMutexName = @"Local\Cadence_SingleInstance_Mutex";
    private const string LegacySingleInstanceMutexName = @"Local\ConsoleModePro_SingleInstance_Mutex";
    private const string ShowWindowEventName = @"Local\Cadence_ShowWindow_Event";
    private const string LegacyShowWindowEventName = @"Local\ConsoleModePro_ShowWindow_Event";

    private Mutex? _singleInstanceMutex;
    private Mutex? _legacySingleInstanceMutex;
    private EventWaitHandle? _showWindowEvent;
    private EventWaitHandle? _legacyShowWindowEvent;
    private CancellationTokenSource? _shutdownCts;
    private Task? _showWindowListenerTask;
    private bool _ownsMutex;
    private bool _ownsLegacyMutex;
    private bool _isShuttingDown;

    private IAppLogger _logger = NullAppLogger.Instance;
    private IConfigStore? _configStore;
    private INativeEngineService? _nativeEngine;
    private IVrrProvider? _vrrProvider;
    private ProcessWatcher? _processWatcher;
    private IProcessOptimizer? _processOptimizer;
    private ISystemTelemetryProvider? _telemetryProvider;
    private StabilityGuardService? _stabilityGuard;
    private SessionOrchestrator? _orchestrator;
    private UpdateService? _updateService;
    private UpscalerDownloader? _upscalerDownloader;
    private TrayManager? _trayManager;
    private MainWindow? _mainWindow;
    private SessionState _lastObservedState = SessionState.Idle;

    protected override void OnStartup(StartupEventArgs e)
    {
        base.OnStartup(e);

        _singleInstanceMutex = new Mutex(initiallyOwned: true, SingleInstanceMutexName, out bool createdNew);
        _ownsMutex = createdNew;
        _legacySingleInstanceMutex = new Mutex(initiallyOwned: true, LegacySingleInstanceMutexName, out bool createdLegacyNew);
        _ownsLegacyMutex = createdLegacyNew;
        if (!createdNew || !createdLegacyNew)
        {
            if (_ownsMutex)
            {
                _singleInstanceMutex.ReleaseMutex();
                _ownsMutex = false;
            }
            if (_ownsLegacyMutex)
            {
                _legacySingleInstanceMutex.ReleaseMutex();
                _ownsLegacyMutex = false;
            }
            _singleInstanceMutex.Dispose();
            _singleInstanceMutex = null;
            _legacySingleInstanceMutex.Dispose();
            _legacySingleInstanceMutex = null;

            if (!TrySignalExistingInstance())
            {
                MessageBox.Show(
                    "Cadence is already running in the system tray.",
                    "Cadence",
                    MessageBoxButton.OK,
                    MessageBoxImage.Information);
            }

            Shutdown();
            return;
        }

        _showWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, ShowWindowEventName);
        _legacyShowWindowEvent = new EventWaitHandle(false, EventResetMode.AutoReset, LegacyShowWindowEventName);
        _shutdownCts = new CancellationTokenSource();
        _showWindowListenerTask = Task.Run(() => ListenForShowWindowSignal(_showWindowEvent, _legacyShowWindowEvent, _shutdownCts.Token));

        _logger = new AppLogger();
        string version = Assembly.GetExecutingAssembly().GetName().Version?.ToString() ?? "1.2";
        _logger.Info("App", $"Cadence v{version} starting on {Environment.OSVersion}. Log file: '{_logger.CurrentLogFilePath}'.");

        DispatcherUnhandledException += OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException += OnDomainUnhandledException;
        SystemEvents.SessionEnding += OnSystemSessionEnding;

        _configStore = new ConfigStore(_logger);
        IDisplayService displayService = new DisplayService(_logger);
        _nativeEngine = new NativeEngineService(_logger);
        _vrrProvider = new NativeVrrProvider(_logger);
        IStartupService startupService = new StartupService(_logger);
        try
        {
            startupService.RefreshStartupPathIfNeeded();
        }
        catch (Exception ex)
        {
            _logger.Warn("Startup", $"Failed to refresh startup entry path: {ex.Message}");
        }
        _processWatcher = new ProcessWatcher(_logger);
        _processOptimizer = new WindowsProcessOptimizer(_logger);
        _telemetryProvider = new WindowsSystemTelemetryProvider(_logger);
        _updateService = new UpdateService(_logger);
        _upscalerDownloader = new UpscalerDownloader(_logger);
        IAudioEndpointService audioService = new WindowsAudioEndpointService(_logger);
        IGamepadInputService gamepadService = new XInputGamepadInputService(_logger);

        _orchestrator = new SessionOrchestrator(
            displayService,
            _nativeEngine,
            _processWatcher,
            _vrrProvider,
            _configStore,
            _logger,
            processOptimizer: _processOptimizer,
            audioService: audioService);

        _stabilityGuard = new StabilityGuardService(
            _orchestrator,
            _nativeEngine,
            displayService,
            _telemetryProvider,
            _logger);

        _orchestrator.RecoverIfNeeded();
        _orchestrator.SyncWatchedProcesses();
        _processWatcher.Start();

        _trayManager = new TrayManager(
            onOpenRequested: () => SafeBeginInvoke(ShowMainWindow),
            onDeactivateRequested: () => SafeBeginInvoke(() => _orchestrator?.Deactivate()),
            onOpenLogsRequested: () => SafeBeginInvoke(OpenLogsFolder),
            onExitRequested: () => SafeBeginInvoke(ShutdownApplication));

        _lastObservedState = _orchestrator.State;
        _orchestrator.StateChanged += OnOrchestratorStateChanged;

        _mainWindow = new MainWindow(
            displayService,
            _nativeEngine,
            _processWatcher,
            _vrrProvider,
            _configStore,
            startupService,
            _orchestrator,
            _logger,
            new GameLauncher(_logger),
            new UpscalerManager(_logger),
            _upscalerDownloader,
            OpenLogsFolder,
            new MultiStorefrontLibraryScanner(_logger),
            _stabilityGuard,
            _updateService,
            audioService,
            gamepadService);

        AppConfig config = _configStore.LoadConfig();
        bool startInTrayArg = e.Args.Any(arg =>
            string.Equals(arg, StartupService.TrayArgument, StringComparison.OrdinalIgnoreCase));

        if (!startInTrayArg && !config.Global.StartMinimizedToTray)
        {
            _mainWindow.Show();
        }
    }

    private static bool TrySignalExistingInstance()
    {
        const int maxAttempts = 10;
        const int retryDelayMs = 50;

        for (int attempt = 0; attempt < maxAttempts; attempt++)
        {
            foreach (string eventName in (string[])[ShowWindowEventName, LegacyShowWindowEventName])
            {
                try
                {
                    using var existingEvent = EventWaitHandle.OpenExisting(eventName);
                    if (existingEvent.Set())
                    {
                        return true;
                    }
                }
                catch
                {
                    // Event may not be created yet or cannot be opened; try fallback / retry.
                }
            }

            if (attempt + 1 < maxAttempts)
            {
                Thread.Sleep(retryDelayMs);
            }
        }

        return false;
    }

    private void ListenForShowWindowSignal(EventWaitHandle showEvent, EventWaitHandle legacyShowEvent, CancellationToken token)
    {
        WaitHandle[] handles = [showEvent, legacyShowEvent, token.WaitHandle];
        while (!token.IsCancellationRequested)
        {
            int signaledIndex = WaitHandle.WaitAny(handles);
            if ((signaledIndex == 0 || signaledIndex == 1) && !token.IsCancellationRequested)
            {
                SafeBeginInvoke(ShowMainWindow);
            }
            else
            {
                break;
            }
        }
    }

    private void OnSystemSessionEnding(object sender, SessionEndingEventArgs e)
    {
        _orchestrator?.Deactivate();
    }

    private void OnOrchestratorStateChanged(SessionState state, string statusMessage)
    {
        SafeBeginInvoke(() =>
        {
            _trayManager?.UpdateStatus(state, statusMessage);

            bool shouldNotify = _configStore?.LoadConfig().Global.ShowTrayNotifications ?? true;
            if (shouldNotify && _trayManager is not null && state != _lastObservedState)
            {
                if (state != SessionState.Idle)
                {
                    _trayManager.ShowNotification("Cadence Active", statusMessage, isWarning: false);
                }
                else
                {
                    _trayManager.ShowNotification("Cadence", "Restored desktop refresh rate and cleared native frame cap.");
                }
            }

            _lastObservedState = state;
        });
    }

    private void ShowMainWindow()
    {
        if (_mainWindow is null)
        {
            return;
        }

        if (!_mainWindow.IsVisible)
        {
            _mainWindow.Show();
        }

        if (_mainWindow.WindowState == WindowState.Minimized)
        {
            _mainWindow.WindowState = WindowState.Normal;
        }

        _mainWindow.Activate();
    }

    private void OpenLogsFolder()
    {
        try
        {
            string logDir = _logger.LogDirectory;
            if (!string.IsNullOrWhiteSpace(logDir))
            {
                Directory.CreateDirectory(logDir);
                Process.Start(new ProcessStartInfo
                {
                    FileName = logDir,
                    UseShellExecute = true
                });
            }
        }
        catch (Exception ex)
        {
            _logger.Error("App", "Failed to open logs folder.", ex);
        }
    }

    private void ShutdownApplication()
    {
        if (_isShuttingDown)
        {
            return;
        }

        _isShuttingDown = true;
        _mainWindow?.AllowRealClose();
        Shutdown();
    }

    protected override void OnExit(ExitEventArgs e)
    {
        DispatcherUnhandledException -= OnDispatcherUnhandledException;
        AppDomain.CurrentDomain.UnhandledException -= OnDomainUnhandledException;
        SystemEvents.SessionEnding -= OnSystemSessionEnding;
        _shutdownCts?.Cancel();
        _showWindowEvent?.Set();
        _legacyShowWindowEvent?.Set();
        _mainWindow?.CleanupResources();

        if (_orchestrator is not null)
        {
            _orchestrator.StateChanged -= OnOrchestratorStateChanged;
            _orchestrator.Deactivate();
            _orchestrator.Dispose();
        }

        _stabilityGuard?.Dispose();
        _processWatcher?.Dispose();
        _nativeEngine?.Dispose();
        _vrrProvider?.Dispose();
        _updateService?.Dispose();
        _upscalerDownloader?.Dispose();
        _trayManager?.Dispose();
        _showWindowEvent?.Dispose();
        _legacyShowWindowEvent?.Dispose();
        _shutdownCts?.Dispose();

        if (_ownsMutex)
        {
            _singleInstanceMutex?.ReleaseMutex();
        }
        if (_ownsLegacyMutex)
        {
            _legacySingleInstanceMutex?.ReleaseMutex();
        }

        _singleInstanceMutex?.Dispose();
        _legacySingleInstanceMutex?.Dispose();
        base.OnExit(e);
    }

    private void OnDispatcherUnhandledException(object sender, DispatcherUnhandledExceptionEventArgs e)
    {
        _logger?.Error("App", "Unhandled UI exception.", e.Exception);
        TryEmergencyHardwareAndTrayCleanup();
    }

    private void OnDomainUnhandledException(object sender, UnhandledExceptionEventArgs e)
    {
        if (e.ExceptionObject is Exception ex)
        {
            _logger?.Error("App", "Unhandled AppDomain exception.", ex);
        }
        else
        {
            _logger?.Error("App", $"Unhandled non-Exception crash object: {e.ExceptionObject}");
        }

        TryEmergencyHardwareAndTrayCleanup();
    }

    private void TryEmergencyHardwareAndTrayCleanup()
    {
        try { _orchestrator?.Deactivate(); } catch { }
        try { _trayManager?.Dispose(); } catch { }
    }

    private void SafeBeginInvoke(Action action)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
        {
            return;
        }

        Dispatcher.BeginInvoke(DispatcherPriority.Normal, action);
    }
}
