using System.Diagnostics;
using System.Globalization;
using System.IO;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class GameLauncher : IGameLauncher
{
    private const string SteamRunGameIdPrefix = "steam://rungameid/";

    private readonly IAppLogger _logger;
    private readonly Func<string, bool> _fileExists;
    private readonly Func<string, bool> _directoryExists;
    private readonly Func<ProcessStartInfo, int> _processStarter;
    private readonly Func<string, bool> _isReparsePoint;

    public GameLauncher(IAppLogger? logger = null)
        : this(logger, File.Exists, Directory.Exists, StartProcess, NativeEngineService.IsReparsePointPath)
    {
    }

    internal GameLauncher(
        IAppLogger? logger,
        Func<string, bool> fileExists,
        Func<string, bool>? directoryExists = null,
        Func<ProcessStartInfo, int>? processStarter = null,
        Func<string, bool>? isReparsePoint = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _fileExists = fileExists ?? File.Exists;
        _directoryExists = directoryExists ?? Directory.Exists;
        _processStarter = processStarter ?? StartProcess;
        _isReparsePoint = isReparsePoint ?? NativeEngineService.IsReparsePointPath;
    }

    public static bool IsValidSteamAppId(string? appId)
    {
        if (string.IsNullOrWhiteSpace(appId))
        {
            return false;
        }

        string trimmed = appId.Trim();
        return trimmed.All(char.IsAsciiDigit) &&
               uint.TryParse(trimmed, NumberStyles.None, CultureInfo.InvariantCulture, out uint parsed) &&
               parsed > 0;
    }

    public static bool TryBuildSteamLaunchUri(string? appId, out string steamUri)
    {
        if (!IsValidSteamAppId(appId))
        {
            steamUri = string.Empty;
            return false;
        }

        string trimmed = appId!.Trim();
        steamUri = $"{SteamRunGameIdPrefix}{trimmed}";
        return true;
    }

    /// <summary>
    /// Validates a profile's executable path or Steam App ID without touching the file system beyond an existence probe.
    /// </summary>
    public static (bool IsValid, string Message) ValidateLaunchPath(
        GameProfile profile,
        Func<string, bool> fileExists)
    {
        ArgumentNullException.ThrowIfNull(profile);
        ArgumentNullException.ThrowIfNull(fileExists);

        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (string.IsNullOrWhiteSpace(exeName))
        {
            return (false, "Profile executable name is missing. Set a valid game executable name (for example, game.exe).");
        }

        if (NativeEngineService.CheckProtectedExecutable(exeName))
        {
            return (false, $"'{exeName}' is a protected executable and cannot be launched by Cadence.");
        }

        string exePath = NormalizePathInput(profile.ExePath);
        if (!string.IsNullOrWhiteSpace(exePath))
        {
            string pathExeName = NativeEngineService.NormalizeExeName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(pathExeName))
            {
                return (false, $"'{pathExeName}' is a protected executable and cannot be launched by Cadence.");
            }
        }

        if (!string.IsNullOrWhiteSpace(profile.SteamAppId))
        {
            if (!IsValidSteamAppId(profile.SteamAppId))
            {
                return (false, $"Invalid Steam App ID '{profile.SteamAppId.Trim()}'. Expected a positive numeric Steam App ID (for example, 1245620).");
            }

            string appId = profile.SteamAppId.Trim();
            if (!string.IsNullOrWhiteSpace(exePath))
            {
                (bool pathValid, string pathError) = ValidateExecutableFilePath(exePath, exeName, fileExists);
                if (!pathValid)
                {
                    return (false, pathError);
                }

                return (true, $"Game found — launches via Steam (App {appId}).");
            }

            return (true, $"Launches via Steam (App {appId}).");
        }

        if (string.IsNullOrWhiteSpace(exePath))
        {
            return (false, "No game path set. Use 'Locate Game…' or add via Steam to enable Launch Game.");
        }

        (bool directPathValid, string directPathError) = ValidateExecutableFilePath(exePath, exeName, fileExists);
        if (!directPathValid)
        {
            return (false, directPathError);
        }

        return (true, "Game executable found.");
    }

    public GameLaunchResult Launch(GameProfile profile)
    {
        ArgumentNullException.ThrowIfNull(profile);

        (bool isValid, string message) = ValidateLaunchPath(profile, _fileExists);
        if (!isValid)
        {
            return new GameLaunchResult(false, 0, message);
        }

        if (TryBuildSteamLaunchUri(profile.SteamAppId, out string steamUri))
        {
            try
            {
                var steamStartInfo = new ProcessStartInfo
                {
                    FileName = steamUri,
                    UseShellExecute = true
                };

                _processStarter(steamStartInfo);
                _logger.Info("Launcher", $"Launching '{profile.DisplayName}' via '{steamUri}'.");
                return new GameLaunchResult(true, 0, $"Launching {profile.DisplayName} via Steam...");
            }
            catch (Exception ex)
            {
                _logger.Error("Launcher", $"Failed to launch '{steamUri}'.", ex);
                return new GameLaunchResult(false, 0, $"Failed to launch via Steam ({steamUri}): {ex.Message}");
            }
        }

        string exePath = NormalizePathInput(profile.ExePath);
        if (Path.IsPathRooted(exePath))
        {
            try
            {
                exePath = Path.GetFullPath(exePath);
            }
            catch (Exception ex)
            {
                return new GameLaunchResult(false, 0, $"Invalid game executable path '{exePath}': {ex.Message}");
            }
        }

        string canonicalExeName = Path.GetFileName(exePath);
        if (NativeEngineService.CheckProtectedExecutable(canonicalExeName))
        {
            return new GameLaunchResult(false, 0, $"'{canonicalExeName}' is a protected executable and cannot be launched by Cadence.");
        }

        if (_isReparsePoint(exePath))
        {
            _logger.Warn("Launcher", $"Refusing to launch executable through symlink or reparse point: '{exePath}'.");
            return new GameLaunchResult(false, 0, "Refusing to launch executable through a symlink or reparse point.");
        }

        string workingDirectory = ResolveWorkingDirectory(exePath, _directoryExists);

        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = exePath,
                WorkingDirectory = workingDirectory,
                UseShellExecute = true
            };

            int pid = _processStarter(startInfo);
            _logger.Info("Launcher", $"Launched '{exePath}' (PID {pid}, WorkDir='{workingDirectory}').");
            return new GameLaunchResult(true, pid, $"Launched {profile.DisplayName}.");
        }
        catch (Exception ex)
        {
            _logger.Error("Launcher", $"Failed to launch '{exePath}'.", ex);
            return new GameLaunchResult(false, 0, $"Failed to launch '{exePath}': {ex.Message}");
        }
    }

    public bool IsProcessRunning(string exeName)
    {
        string normalized = NativeEngineService.NormalizeExeName(exeName);
        if (string.IsNullOrWhiteSpace(normalized) || NativeEngineService.CheckProtectedExecutable(normalized))
        {
            return false;
        }

        Process[] procs = [];
        try
        {
            procs = Process.GetProcessesByName(Path.GetFileNameWithoutExtension(normalized));
            return procs.Length > 0;
        }
        catch
        {
            return false;
        }
        finally
        {
            foreach (Process p in procs)
            {
                p.Dispose();
            }
        }
    }

    internal static string ResolveWorkingDirectory(string exePath, Func<string, bool> directoryExists)
    {
        string dir = GetParentDirectory(exePath);
        return !string.IsNullOrWhiteSpace(dir) && directoryExists(dir) ? dir : string.Empty;
    }

    private static (bool IsValid, string ErrorMessage) ValidateExecutableFilePath(
        string exePath,
        string expectedExeName,
        Func<string, bool> fileExists)
    {
        if (ContainsInvalidPathCharacters(exePath))
        {
            return (false, $"Game path '{exePath}' contains invalid path characters. Use 'Locate Game…' to select a valid executable.");
        }

        if (!IsAbsolutePath(exePath))
        {
            return (false, $"Game path '{exePath}' must be an absolute path to the executable.");
        }

        if (!exePath.EndsWith(".exe", StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Game path '{exePath}' must point to a Windows executable (.exe).");
        }

        string pathFileName = NativeEngineService.NormalizeExeName(exePath);
        if (!string.Equals(pathFileName, expectedExeName, StringComparison.OrdinalIgnoreCase))
        {
            return (false, $"Game path '{pathFileName}' does not match profile executable '{expectedExeName}'. Use 'Locate Game…' to select '{expectedExeName}'.");
        }

        if (!fileExists(exePath))
        {
            return (false, $"Game executable not found at '{exePath}'. Verify the file exists or use 'Locate Game…' to update the path.");
        }

        return (true, string.Empty);
    }

    private static string NormalizePathInput(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return string.Empty;
        }

        return path.Trim().Trim('"').Trim();
    }

    private static bool ContainsInvalidPathCharacters(string path)
    {
        if (path.IndexOfAny(Path.GetInvalidPathChars()) >= 0)
        {
            return true;
        }

        foreach (char ch in path)
        {
            if (char.IsControl(ch) || ch is '"' or '<' or '>' or '|' or '*' or '?')
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsAbsolutePath(string path)
    {
        if (path.StartsWith(@"\\", StringComparison.Ordinal) ||
            path.StartsWith("//", StringComparison.Ordinal))
        {
            return false;
        }

        if (Path.IsPathFullyQualified(path))
        {
            return true;
        }

        // Recognize Windows drive-letter paths (C:\... or C:/...) consistently even when
        // unit tests execute on Linux. Reject UNC paths (\\server\share\...) to prevent remote binary launch.
        return path.Length >= 3 &&
               char.IsAsciiLetter(path[0]) &&
               path[1] == ':' &&
               (path[2] == '\\' || path[2] == '/');
    }

    private static string GetParentDirectory(string path)
    {
        int lastSep = path.LastIndexOfAny(['\\', '/']);
        if (lastSep <= 0)
        {
            return string.Empty;
        }

        if (lastSep == 2 && path.Length > 2 && char.IsAsciiLetter(path[0]) && path[1] == ':')
        {
            return path[..(lastSep + 1)];
        }

        return path[..lastSep];
    }

    private static int StartProcess(ProcessStartInfo startInfo)
    {
        using Process? proc = Process.Start(startInfo);
        if (proc is null)
        {
            return 0;
        }

        try
        {
            return proc.Id;
        }
        catch (InvalidOperationException)
        {
            // Process may have exited immediately (e.g. launcher stubs that re-spawn via Steam).
            return 0;
        }
    }
}
