using System.IO;
using System.Security.Principal;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public enum PrerequisiteStatus
{
    Pass,
    Warn,
    Fail
}

public sealed record PrerequisiteCheck(string Name, PrerequisiteStatus Status, string Detail);

public sealed record PrerequisiteReport(IReadOnlyList<PrerequisiteCheck> Checks)
{
    /// <summary>True when no check is a hard failure (warnings are allowed).</summary>
    public bool IsReady => Checks.All(c => c.Status != PrerequisiteStatus.Fail);
    public int WarningCount => Checks.Count(c => c.Status == PrerequisiteStatus.Warn);
    public int FailureCount => Checks.Count(c => c.Status == PrerequisiteStatus.Fail);
}

/// <summary>
/// Pre-Flight readiness checks shown in the Control Center before launching or attaching to a game.
/// All environment probes are injectable so tests never touch real hardware, files, or processes.
/// </summary>
public sealed class PrerequisiteChecker
{
    private readonly INativeEngineService _nativeEngine;
    private readonly IDisplayService _displayService;
    private readonly IVrrProvider _vrrProvider;
    private readonly IGameLauncher _launcher;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<bool> _isElevated;
    private readonly string _driversDllPath;

    public PrerequisiteChecker(
        INativeEngineService nativeEngine,
        IDisplayService displayService,
        IVrrProvider vrrProvider,
        IGameLauncher launcher,
        Func<string, bool>? fileExists = null,
        Func<bool>? isElevated = null,
        string? driversDllPath = null)
    {
        _nativeEngine = nativeEngine;
        _displayService = displayService;
        _vrrProvider = vrrProvider;
        _launcher = launcher;
        _fileExists = fileExists ?? File.Exists;
        _isElevated = isElevated ?? IsCurrentProcessElevated;
        _driversDllPath = driversDllPath ?? Path.Combine(AppContext.BaseDirectory, NativeVrrProvider.DriversDllFileName);
    }

    public PrerequisiteReport Run(GameProfile? profile)
    {
        List<PrerequisiteCheck> checks = [];
        NativeEngineStatus status = _nativeEngine.GetStatus();

        // 1. Frame pacer engine DLL (required for frame rate limits and overlay).
        checks.Add(status.HookDllPresent
            ? new("Frame Pacer Engine", PrerequisiteStatus.Pass, "Ready to lock frame rates cleanly.")
            : new("Frame Pacer Engine", PrerequisiteStatus.Fail, $"{NativeEngineService.HookDllFileName} is missing next to Cadence.exe."));

        // 2. GPU VRR driver helper (optional — only needed to auto-toggle FreeSync/G-Sync).
        checks.Add(_fileExists(_driversDllPath)
            ? new("GPU VRR Driver", PrerequisiteStatus.Pass, "Driver helper found.")
            : new("GPU VRR Driver", PrerequisiteStatus.Warn, $"{NativeVrrProvider.DriversDllFileName} is missing — FreeSync / G-Sync won't auto-toggle."));

        // 3. App-to-game connection channel.
        checks.Add(status.IpcInitialized
            ? new("App Connection", PrerequisiteStatus.Pass, "Live link ready.")
            : new("App Connection", PrerequisiteStatus.Warn, "Standby — connects automatically when you launch a game."));

        // 4. Windows permissions.
        checks.Add(_isElevated()
            ? new("Admin Permissions", PrerequisiteStatus.Pass, "Running as Administrator (works with elevated games).")
            : new("Admin Permissions", PrerequisiteStatus.Warn, "Standard user mode — only elevate if a specific game runs as Administrator."));

        // 5. Monitor refresh rate capability.
        DisplayCapabilities caps = _displayService.GetPrimaryDisplayCapabilities();
        checks.Add(caps.MaxRefreshRateHz >= 119
            ? new("Monitor Refresh Rate", PrerequisiteStatus.Pass, $"{caps.Width}×{caps.Height}, up to {caps.MaxRefreshRateHz}Hz — 60 / 40 / 30 FPS ready.")
            : new("Monitor Refresh Rate", PrerequisiteStatus.Warn, $"Up to {caps.MaxRefreshRateHz}Hz — 120Hz+ needed for smooth 40 FPS."));

        // 6. FreeSync / G-Sync capability.
        bool wantsVrr = profile?.SyncStrategy == SyncStrategy.Vrr;
        if (_vrrProvider.IsSupported)
        {
            checks.Add(new("FreeSync / G-Sync", PrerequisiteStatus.Pass,
                $"{_vrrProvider.ProviderSummary} ({(_vrrProvider.IsVrrEnabled() ? "On" : "Off")})."));
        }
        else
        {
            checks.Add(new("FreeSync / G-Sync",
                wantsVrr ? PrerequisiteStatus.Warn : PrerequisiteStatus.Pass,
                wantsVrr
                    ? $"{_vrrProvider.ProviderSummary} — profile wants FreeSync / G-Sync; enable it in your GPU app."
                    : $"{_vrrProvider.ProviderSummary} — not needed when matching monitor Hz."));
        }

        if (profile is null)
        {
            checks.Add(new("Game Profile", PrerequisiteStatus.Warn, "Select or add a game first."));
            return new PrerequisiteReport(checks);
        }

        // 7. Profile check.
        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (_nativeEngine.IsProtectedExecutable(exeName))
        {
            checks.Add(new("Game Profile", PrerequisiteStatus.Fail, $"'{exeName}' is a protected Windows/system app."));
        }
        else if (profile.TargetFpsMode == TargetFpsMode.Off)
        {
            checks.Add(new("Game Profile", PrerequisiteStatus.Warn, "Target FPS is Off — nothing will be changed."));
        }
        else if (!caps.IsModeSupported(profile.TargetFpsMode, profile.SyncStrategy))
        {
            checks.Add(new("Game Profile", PrerequisiteStatus.Fail,
                $"Your monitor doesn't support {profile.TargetFpsMode} with {profile.SyncStrategy}."));
        }
        else
        {
            checks.Add(new("Game Profile", PrerequisiteStatus.Pass, $"{profile.DisplayName} is ready."));
        }

        // 8. Game executable location (needed for Launch Game).
        if (string.IsNullOrWhiteSpace(profile.ExePath) && !GameLauncher.IsValidSteamAppId(profile.SteamAppId))
        {
            checks.Add(new("Game Location", PrerequisiteStatus.Warn, "Not set — start the game yourself or click 'Locate Game…'."));
        }
        else
        {
            (bool pathOk, string pathMessage) = GameLauncher.ValidateLaunchPath(profile, _fileExists);
            checks.Add(new("Game Location", pathOk ? PrerequisiteStatus.Pass : PrerequisiteStatus.Fail, pathMessage));
        }

        // 9. Running status.
        bool running = _launcher.IsProcessRunning(exeName);
        bool attached = running && status.IsReceivingTelemetry;
        checks.Add(new("Game Status", PrerequisiteStatus.Pass,
            attached ? $"{exeName} running — connected ({status.DetectedApi})."
            : running ? $"{exeName} running — click Apply Now to connect."
            : $"{exeName} not running — ready to launch."));

        return new PrerequisiteReport(checks);
    }

    public static bool IsCurrentProcessElevated()
    {
        try
        {
            using WindowsIdentity identity = WindowsIdentity.GetCurrent();
            return new WindowsPrincipal(identity).IsInRole(WindowsBuiltInRole.Administrator);
        }
        catch
        {
            return false;
        }
    }
}
