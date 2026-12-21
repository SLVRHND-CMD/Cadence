using System.Diagnostics;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class ProcessWatcherTests
{
    private static readonly DateTimeOffset BaseTime = new(2026, 12, 14, 12, 0, 0, TimeSpan.Zero);

    [Fact]
    public void SingleInstance_StartAndExitAfterDebounce_FiresStartOnceAndExitAfterDebounce()
    {
        DateTimeOffset now = BaseTime;
        List<ProcessInstanceInfo> snapshot = [];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(3),
            runningProcessInstancesProvider: () => snapshot,
            clock: () => now);

        List<string> started = [];
        List<string> exited = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["eldenring.exe"]);

        // Process starts
        snapshot = [new ProcessInstanceInfo(1001u, 100_000L, "eldenring.exe")];
        watcher.PollOnce();
        Assert.Equal(["eldenring.exe"], started);
        Assert.Empty(exited);

        // Still running on next poll -> no duplicate start
        now = now.AddSeconds(1);
        watcher.PollOnce();
        Assert.Single(started);
        Assert.Empty(exited);

        // Process exits -> debounce begins, exit must NOT fire yet
        now = now.AddSeconds(1);
        snapshot = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        // 2.9s later -> still inside debounce window
        now = now.AddMilliseconds(2900);
        watcher.PollOnce();
        Assert.Empty(exited);

        // 3.0s elapsed -> confirmed exit fires once
        now = now.AddMilliseconds(100);
        watcher.PollOnce();
        Assert.Equal(["eldenring.exe"], exited);

        // Subsequent poll -> no duplicate exit
        now = now.AddSeconds(5);
        watcher.PollOnce();
        Assert.Single(exited);
    }

    [Fact]
    public void MultiInstanceExe_FirstInstanceExitsWhileSecondAlive_DoesNotFireExitUntilAllExitPlusDebounce()
    {
        DateTimeOffset now = BaseTime;
        List<ProcessInstanceInfo> snapshot = [];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(3),
            runningProcessInstancesProvider: () => snapshot,
            clock: () => now);

        List<string> started = [];
        List<string> exited = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["cyberpunk2077.exe"]);

        // Two instances of the same watched executable are running
        snapshot =
        [
            new ProcessInstanceInfo(2001u, 500_000L, "cyberpunk2077.exe"),
            new ProcessInstanceInfo(2002u, 500_500L, "cyberpunk2077.exe")
        ];
        watcher.PollOnce();
        Assert.Equal(["cyberpunk2077.exe"], started);
        Assert.Empty(exited);

        // Instance 1 exits while instance 2 remains alive -> NO exit event, even well past debounce
        now = now.AddSeconds(1);
        snapshot = [new ProcessInstanceInfo(2002u, 500_500L, "cyberpunk2077.exe")];
        watcher.PollOnce();
        Assert.Empty(exited);

        now = now.AddSeconds(10);
        watcher.PollOnce();
        Assert.Single(started);
        Assert.Empty(exited);

        // Instance 2 exits -> debounce starts
        now = now.AddSeconds(1);
        snapshot = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        // Before debounce -> still no exit
        now = now.AddSeconds(2);
        watcher.PollOnce();
        Assert.Empty(exited);

        // After debounce -> confirmed exit fires once
        now = now.AddSeconds(1);
        watcher.PollOnce();
        Assert.Equal(["cyberpunk2077.exe"], exited);
    }

    [Fact]
    public void LauncherToGamePidHandoff_WithinDebounceWindow_AdoptsNewPidWithoutSpuriousExitOrDuplicateStart()
    {
        DateTimeOffset now = BaseTime;
        List<ProcessInstanceInfo> snapshot = [];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(3),
            runningProcessInstancesProvider: () => snapshot,
            clock: () => now);

        List<string> started = [];
        List<string> exited = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["game.exe"]);

        // Bootstrapper / launcher process starts
        snapshot = [new ProcessInstanceInfo(3001u, 700_000L, "game.exe")];
        watcher.PollOnce();
        Assert.Equal(["game.exe"], started);
        Assert.Empty(exited);

        // Launcher exits; brief gap before real game process appears
        now = now.AddSeconds(1);
        snapshot = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        // 2s later (within 3s debounce), real game process spawns with a new PID and StartTime
        now = now.AddSeconds(2);
        snapshot = [new ProcessInstanceInfo(4500u, 703_000L, "game.exe")];
        watcher.PollOnce();

        Assert.Single(started);
        Assert.Empty(exited);

        // Stays alive well past the original debounce deadline -> still no spurious exit or duplicate start
        now = now.AddSeconds(10);
        watcher.PollOnce();
        Assert.Single(started);
        Assert.Empty(exited);

        // Direct PID swap between consecutive polls (no empty poll in between) -> also seamless
        now = now.AddSeconds(1);
        snapshot = [new ProcessInstanceInfo(4501u, 714_000L, "game.exe")];
        watcher.PollOnce();
        Assert.Single(started);
        Assert.Empty(exited);

        // Real game finally exits -> debounce then single exit
        now = now.AddSeconds(1);
        snapshot = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        now = now.AddSeconds(3);
        watcher.PollOnce();
        Assert.Equal(["game.exe"], exited);
    }

    [Fact]
    public void StartTimeFallbackZero_TracksProcessByPidWithoutThrowing()
    {
        DateTimeOffset now = BaseTime;
        List<ProcessInstanceInfo> snapshot = [];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(2),
            runningProcessInstancesProvider: () => snapshot,
            clock: () => now);

        List<string> started = [];
        List<string> exited = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["elevatedgame.exe"]);

        // StartTimeUtcTicks = 0L simulates PROCESS_QUERY_LIMITED_INFORMATION access denied fallback
        snapshot = [new ProcessInstanceInfo(8888u, 0L, "elevatedgame.exe")];
        watcher.PollOnce();
        Assert.Equal(["elevatedgame.exe"], started);
        Assert.Empty(exited);

        now = now.AddSeconds(1);
        snapshot = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        now = now.AddSeconds(2);
        watcher.PollOnce();
        Assert.Equal(["elevatedgame.exe"], exited);
    }

    [Fact]
    public void ProtectedExecutables_AreIgnoredInUpdateWatchedExecutablesAndPolling()
    {
        DateTimeOffset now = BaseTime;
        List<ProcessInstanceInfo> snapshot =
        [
            new ProcessInstanceInfo(10u, 100L, "LosslessScaling.exe"),
            new ProcessInstanceInfo(11u, 101L, "ConsoleModePro.exe"),
            new ProcessInstanceInfo(12u, 102L, "ConsoleMode.exe"),
            new ProcessInstanceInfo(13u, 103L, "explorer.exe"),
            new ProcessInstanceInfo(14u, 104L, "Global"),
            new ProcessInstanceInfo(15u, 105L, "hades2.exe")
        ];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(2),
            runningProcessInstancesProvider: () => snapshot,
            clock: () => now);

        List<string> started = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);

        watcher.UpdateWatchedExecutables(
        [
            "",
            "   ",
            "Global",
            "LosslessScaling.exe",
            @"C:\Program Files\Lossless Scaling\LosslessScaling.exe",
            "ConsoleModePro.exe",
            "ConsoleMode.exe",
            "explorer.exe",
            "dwm.exe",
            "hades2.exe"
        ]);

        watcher.PollOnce();

        Assert.Equal(["hades2.exe"], started);
    }

    [Fact]
    public void LegacyStringProviderConstructor_RemainsBackwardCompatible()
    {
        DateTimeOffset now = BaseTime;
        List<string> runningNames = ["doom.exe"];

        using var watcher = new ProcessWatcher(
            pollInterval: TimeSpan.FromMilliseconds(350),
            exitDebounce: TimeSpan.FromSeconds(2),
            runningProcessNamesProvider: () => runningNames,
            clock: () => now);

        List<string> started = [];
        List<string> exited = [];
        watcher.ProfileProcessStarted += (_, exe) => started.Add(exe);
        watcher.ProfileProcessExited += (_, exe) => exited.Add(exe);

        watcher.UpdateWatchedExecutables(["doom.exe"]);
        watcher.PollOnce();
        Assert.Equal(["doom.exe"], started);

        now = now.AddSeconds(1);
        runningNames = [];
        watcher.PollOnce();
        Assert.Empty(exited);

        now = now.AddSeconds(2);
        watcher.PollOnce();
        Assert.Equal(["doom.exe"], exited);
    }

    [Theory]
    [InlineData("LosslessScaling.exe", @"C:\Tools\LosslessScaling.exe")]
    [InlineData("ConsoleModePro.exe", @"C:\Apps\ConsoleModePro.exe")]
    [InlineData("ConsoleMode.exe", @"C:\Apps\ConsoleMode.exe")]
    [InlineData("explorer.exe", @"C:\Windows\explorer.exe")]
    [InlineData("Global", @"C:\Games\Global")]
    [InlineData("game.exe", @"C:\Tools\LosslessScaling.exe")]
    public void GameLauncher_BlocksProtectedExecutables_AndNeverStartsProcess(string exeName, string exePath)
    {
        bool started = false;
        var launcher = new GameLauncher(
            logger: null,
            fileExists: _ => true,
            directoryExists: _ => true,
            processStarter: _ =>
            {
                started = true;
                return 1234;
            });

        var profile = new GameProfile
        {
            DisplayName = "Blocked App",
            ExeName = exeName,
            ExePath = exePath
        };

        GameLaunchResult result = launcher.Launch(profile);

        Assert.False(result.Succeeded);
        Assert.Equal(0, result.ProcessId);
        Assert.Contains("protected", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(started);
    }

    [Fact]
    public void GameLauncher_ReportsClearActionableErrors_ForMissingAndInvalidPathsAndSteamIds()
    {
        // Missing ExePath and no SteamAppId
        var missingPathProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = string.Empty
        };
        (bool okMissing, string msgMissing) = GameLauncher.ValidateLaunchPath(missingPathProfile, _ => false);
        Assert.False(okMissing);
        Assert.Contains("Locate Game", msgMissing, StringComparison.OrdinalIgnoreCase);

        // Non-existent file on disk
        var notFoundProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = @"C:\Games\EldenRing\eldenring.exe"
        };
        (bool okNotFound, string msgNotFound) = GameLauncher.ValidateLaunchPath(notFoundProfile, _ => false);
        Assert.False(okNotFound);
        Assert.Contains("not found", msgNotFound, StringComparison.OrdinalIgnoreCase);
        Assert.Contains(@"C:\Games\EldenRing\eldenring.exe", msgNotFound);

        // Relative path rejected
        var relativeProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = @"EldenRing\eldenring.exe"
        };
        (bool okRelative, string msgRelative) = GameLauncher.ValidateLaunchPath(relativeProfile, _ => true);
        Assert.False(okRelative);
        Assert.Contains("absolute path", msgRelative, StringComparison.OrdinalIgnoreCase);

        // Non-.exe path rejected
        var nonExeProfile = new GameProfile
        {
            DisplayName = "Bad Script",
            ExeName = "game.bat",
            ExePath = @"C:\Games\game.bat"
        };
        (bool okNonExe, string msgNonExe) = GameLauncher.ValidateLaunchPath(nonExeProfile, _ => true);
        Assert.False(okNonExe);
        Assert.Contains(".exe", msgNonExe, StringComparison.OrdinalIgnoreCase);

        // Invalid Steam App ID ("0" and non-numeric) rejected with clear message
        Assert.False(GameLauncher.IsValidSteamAppId("0"));
        Assert.False(GameLauncher.IsValidSteamAppId("-10"));
        Assert.False(GameLauncher.IsValidSteamAppId("12345; calc.exe"));
        Assert.False(GameLauncher.TryBuildSteamLaunchUri("0", out _));

        var badSteamProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = @"C:\Games\EldenRing\eldenring.exe",
            SteamAppId = "abc123"
        };
        (bool okBadSteam, string msgBadSteam) = GameLauncher.ValidateLaunchPath(badSteamProfile, _ => true);
        Assert.False(okBadSteam);
        Assert.Contains("Invalid Steam App ID", msgBadSteam);
    }

    [Fact]
    public void GameLauncher_Launch_ConfiguresWorkingDirectoryAndSteamUri()
    {
        ProcessStartInfo? captured = null;
        var launcher = new GameLauncher(
            logger: null,
            fileExists: _ => true,
            directoryExists: dir => string.Equals(dir, @"C:\Games\EldenRing", StringComparison.OrdinalIgnoreCase),
            processStarter: psi =>
            {
                captured = psi;
                return 4242;
            },
            isReparsePoint: _ => false);

        // Direct executable launch sets WorkingDirectory to parent folder
        var directProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = "\"C:\\Games\\EldenRing\\eldenring.exe\""
        };

        GameLaunchResult directResult = launcher.Launch(directProfile);
        Assert.True(directResult.Succeeded);
        Assert.Equal(4242, directResult.ProcessId);
        Assert.NotNull(captured);
        Assert.Equal(@"C:\Games\EldenRing\eldenring.exe", captured!.FileName);
        Assert.Equal(@"C:\Games\EldenRing", captured.WorkingDirectory);
        Assert.True(captured.UseShellExecute);

        // Steam launch constructs validated steam://rungameid/<id> URI
        captured = null;
        var steamProfile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            SteamAppId = " 1245620 "
        };

        GameLaunchResult steamResult = launcher.Launch(steamProfile);
        Assert.True(steamResult.Succeeded);
        Assert.NotNull(captured);
        Assert.Equal("steam://rungameid/1245620", captured!.FileName);
        Assert.True(captured.UseShellExecute);
    }

    [Fact]
    public void GameLauncher_Launch_RejectsSymlinkOrReparsePointExecutable()
    {
        bool started = false;
        var launcher = new GameLauncher(
            logger: null,
            fileExists: _ => true,
            directoryExists: _ => true,
            processStarter: _ =>
            {
                started = true;
                return 9999;
            },
            isReparsePoint: _ => true);

        var profile = new GameProfile
        {
            DisplayName = "Elden Ring",
            ExeName = "eldenring.exe",
            ExePath = @"C:\Games\EldenRing\eldenring.exe"
        };

        GameLaunchResult result = launcher.Launch(profile);
        Assert.False(result.Succeeded);
        Assert.Contains("symlink", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(started);
    }

    [Fact]
    public void GameLauncher_Launch_RejectsUncExecutablePath()
    {
        bool started = false;
        var launcher = new GameLauncher(
            logger: null,
            fileExists: _ => true,
            directoryExists: _ => true,
            processStarter: _ =>
            {
                started = true;
                return 7777;
            },
            isReparsePoint: _ => false);

        var profile = new GameProfile
        {
            DisplayName = "Remote Share",
            ExeName = "game.exe",
            ExePath = @"\\server\share\game.exe"
        };

        GameLaunchResult result = launcher.Launch(profile);
        Assert.False(result.Succeeded);
        Assert.False(started);
    }
}
