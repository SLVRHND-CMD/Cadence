using System.IO;
using System.Text.Json;
using System.Xml.Linq;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;
using Microsoft.Win32;

namespace ConsoleModePro.Services;

/// <summary>
/// Aggregates installed games across Steam, Epic Games, GOG Galaxy, Xbox / PC Game Pass, and Playnite
/// without launching processes or modifying system state.
/// </summary>
public sealed class MultiStorefrontLibraryScanner : IGameLibraryScanner
{
    private readonly IAppLogger _logger;
    private readonly IGameLibraryScanner _steamScanner;
    private readonly Func<string?> _epicManifestsDirResolver;
    private readonly Func<IReadOnlyList<(string DisplayName, string InstallDir)>> _gogInstallResolver;
    private readonly Func<IReadOnlyList<string>> _xboxGamesRootsResolver;
    private readonly Func<string?> _playniteGamesDirResolver;

    public MultiStorefrontLibraryScanner(
        IAppLogger? logger = null,
        IGameLibraryScanner? steamScanner = null,
        Func<string?>? epicManifestsDirResolver = null,
        Func<IReadOnlyList<(string DisplayName, string InstallDir)>>? gogInstallResolver = null,
        Func<IReadOnlyList<string>>? xboxGamesRootsResolver = null,
        Func<string?>? playniteGamesDirResolver = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _steamScanner = steamScanner ?? new SteamLibraryScanner(_logger);
        _epicManifestsDirResolver = epicManifestsDirResolver ?? DefaultEpicManifestsDir;
        _gogInstallResolver = gogInstallResolver ?? DefaultGogInstalls;
        _xboxGamesRootsResolver = xboxGamesRootsResolver ?? DefaultXboxGamesRoots;
        _playniteGamesDirResolver = playniteGamesDirResolver ?? DefaultPlayniteGamesDir;
    }

    public IReadOnlyList<DiscoveredGame> ScanInstalledSteamGames()
        => _steamScanner.ScanInstalledSteamGames();

    public IReadOnlyList<DiscoveredGame> ScanInstalledGames()
    {
        var results = new List<DiscoveredGame>();
        var seenExePaths = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfUnique(DiscoveredGame game)
        {
            if (string.IsNullOrWhiteSpace(game.ExePath) || string.IsNullOrWhiteSpace(game.ExeName))
            {
                return;
            }

            if (NativeEngineService.CheckProtectedExecutable(game.ExeName))
            {
                return;
            }

            string normalizedKey = NormalizePathKey(game.ExePath);
            if (seenExePaths.Add(normalizedKey))
            {
                results.Add(game);
            }
        }

        // Priority order: Steam -> Epic Games -> GOG -> Xbox -> Playnite.
        // Steam wins on duplicate exe paths so SteamAppId is preserved for steam:// launches.
        SafeScan("Steam", () =>
        {
            foreach (DiscoveredGame game in _steamScanner.ScanInstalledSteamGames())
            {
                AddIfUnique(game);
            }
        });

        SafeScan("Epic Games", () =>
        {
            foreach (DiscoveredGame game in ScanEpicGames())
            {
                AddIfUnique(game);
            }
        });

        SafeScan("GOG", () =>
        {
            foreach (DiscoveredGame game in ScanGogGames())
            {
                AddIfUnique(game);
            }
        });

        SafeScan("Xbox", () =>
        {
            foreach (DiscoveredGame game in ScanXboxGames())
            {
                AddIfUnique(game);
            }
        });

        SafeScan("Playnite", () =>
        {
            foreach (DiscoveredGame game in ScanPlayniteGames())
            {
                AddIfUnique(game);
            }
        });

        return results
            .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    private void SafeScan(string storefront, Action scan)
    {
        try
        {
            scan();
        }
        catch (Exception ex)
        {
            _logger.Warn("Library", $"Failed scanning {storefront} library: {ex.Message}");
        }
    }

    private IEnumerable<DiscoveredGame> ScanEpicGames()
    {
        string? manifestsDir = _epicManifestsDirResolver();
        if (string.IsNullOrWhiteSpace(manifestsDir) || !Directory.Exists(manifestsDir))
        {
            yield break;
        }

        string[] items;
        try
        {
            items = Directory.GetFiles(manifestsDir, "*.item", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            yield break;
        }

        foreach (string itemPath in items)
        {
            DiscoveredGame? game = TryParseEpicItem(itemPath);
            if (game is not null)
            {
                yield return game;
            }
        }
    }

    private DiscoveredGame? TryParseEpicItem(string itemPath)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(itemPath));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (TryGetBool(root, "bIsIncompleteInstall") == true)
            {
                return null;
            }

            string? installLocation = TryGetString(root, "InstallLocation");
            if (string.IsNullOrWhiteSpace(installLocation) || !Directory.Exists(installLocation))
            {
                return null;
            }

            string fullInstallDir = Path.GetFullPath(installLocation);
            string folderName = Path.GetFileName(fullInstallDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string displayName = TryGetString(root, "DisplayName")?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = folderName;
            }

            string? launchExeRel = TryGetString(root, "LaunchExecutable");
            string? exePath = TryResolveContainedExe(fullInstallDir, launchExeRel);
            if (exePath is null)
            {
                exePath = SteamLibraryScanner.SelectBestExecutable(fullInstallDir, displayName, folderName);
            }

            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            string exeName = Path.GetFileName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(exeName))
            {
                return null;
            }

            (bool hasAntiCheat, string? antiCheatNote) = SteamLibraryScanner.DetectAntiCheat(fullInstallDir);
            return new DiscoveredGame(
                displayName,
                exeName,
                exePath,
                fullInstallDir,
                SteamAppId: null,
                hasAntiCheat,
                antiCheatNote,
                Storefront: "Epic Games");
        }
        catch (Exception ex)
        {
            _logger.Warn("Library", $"Skipping Epic manifest '{itemPath}': {ex.Message}");
            return null;
        }
    }

    private IEnumerable<DiscoveredGame> ScanGogGames()
    {
        IReadOnlyList<(string DisplayName, string InstallDir)> installs = _gogInstallResolver();
        foreach ((string rawName, string rawDir) in installs)
        {
            if (string.IsNullOrWhiteSpace(rawDir) || !Directory.Exists(rawDir))
            {
                continue;
            }

            string fullInstallDir = Path.GetFullPath(rawDir);
            string folderName = Path.GetFileName(fullInstallDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string displayName = rawName?.Trim() ?? string.Empty;

            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = TryReadGogInfoName(fullInstallDir) ?? folderName;
            }

            string? exePath = SteamLibraryScanner.SelectBestExecutable(fullInstallDir, displayName, folderName);
            if (string.IsNullOrWhiteSpace(exePath))
            {
                continue;
            }

            string exeName = Path.GetFileName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(exeName))
            {
                continue;
            }

            (bool hasAntiCheat, string? antiCheatNote) = SteamLibraryScanner.DetectAntiCheat(fullInstallDir);
            yield return new DiscoveredGame(
                displayName,
                exeName,
                exePath,
                fullInstallDir,
                SteamAppId: null,
                hasAntiCheat,
                antiCheatNote,
                Storefront: "GOG");
        }
    }

    private static string? TryReadGogInfoName(string installDir)
    {
        try
        {
            string[] infos = Directory.GetFiles(installDir, "goggame-*.info", SearchOption.TopDirectoryOnly);
            if (infos.Length == 0)
            {
                return null;
            }

            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(infos[0]));
            return doc.RootElement.ValueKind == JsonValueKind.Object
                ? TryGetString(doc.RootElement, "name")?.Trim()
                : null;
        }
        catch
        {
            return null;
        }
    }

    private IEnumerable<DiscoveredGame> ScanXboxGames()
    {
        IReadOnlyList<string> roots = _xboxGamesRootsResolver();
        foreach (string root in roots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root))
            {
                continue;
            }

            string[] gameDirs;
            try
            {
                gameDirs = Directory.GetDirectories(root);
            }
            catch
            {
                continue;
            }

            foreach (string gameDir in gameDirs)
            {
                DiscoveredGame? game = TryParseXboxGameDir(gameDir);
                if (game is not null)
                {
                    yield return game;
                }
            }
        }
    }

    private DiscoveredGame? TryParseXboxGameDir(string gameDir)
    {
        try
        {
            string contentConfig = Path.Combine(gameDir, "Content", "MicrosoftGame.config");
            string rootConfig = Path.Combine(gameDir, "MicrosoftGame.config");
            string configPath = File.Exists(contentConfig)
                ? contentConfig
                : File.Exists(rootConfig) ? rootConfig : string.Empty;

            if (string.IsNullOrEmpty(configPath))
            {
                return null;
            }

            string configDir = Path.GetFullPath(Path.GetDirectoryName(configPath)!);
            string folderName = Path.GetFileName(Path.GetFullPath(gameDir).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));

            var xmlSettings = new System.Xml.XmlReaderSettings
            {
                DtdProcessing = System.Xml.DtdProcessing.Prohibit,
                XmlResolver = null
            };
            using System.Xml.XmlReader reader = System.Xml.XmlReader.Create(configPath, xmlSettings);
            XDocument xdoc = XDocument.Load(reader);
            XElement? shellVisuals = xdoc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "ShellVisuals", StringComparison.OrdinalIgnoreCase));
            string? rawDisplayName = shellVisuals?.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "DefaultDisplayName", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            string displayName = string.IsNullOrWhiteSpace(rawDisplayName) ||
                                 rawDisplayName.StartsWith("ms-resource:", StringComparison.OrdinalIgnoreCase)
                ? folderName
                : rawDisplayName;

            XElement? exeElement = xdoc.Descendants()
                .FirstOrDefault(e => string.Equals(e.Name.LocalName, "Executable", StringComparison.OrdinalIgnoreCase));
            string? exeRel = exeElement?.Attributes()
                .FirstOrDefault(a => string.Equals(a.Name.LocalName, "Name", StringComparison.OrdinalIgnoreCase))
                ?.Value?.Trim();

            string? exePath = TryResolveContainedExe(configDir, exeRel);
            if (exePath is null)
            {
                exePath = SteamLibraryScanner.SelectBestExecutable(configDir, displayName, folderName);
            }

            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            string exeName = Path.GetFileName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(exeName))
            {
                return null;
            }

            (bool hasAntiCheat, string? antiCheatNote) = SteamLibraryScanner.DetectAntiCheat(configDir);
            return new DiscoveredGame(
                displayName,
                exeName,
                exePath,
                configDir,
                SteamAppId: null,
                hasAntiCheat,
                antiCheatNote,
                Storefront: "Xbox");
        }
        catch (Exception ex)
        {
            _logger.Warn("Library", $"Skipping Xbox game folder '{gameDir}': {ex.Message}");
            return null;
        }
    }

    private IEnumerable<DiscoveredGame> ScanPlayniteGames()
    {
        string? gamesDir = _playniteGamesDirResolver();
        if (string.IsNullOrWhiteSpace(gamesDir) || !Directory.Exists(gamesDir))
        {
            yield break;
        }

        string[] jsonFiles;
        try
        {
            jsonFiles = Directory.GetFiles(gamesDir, "*.json", SearchOption.TopDirectoryOnly);
        }
        catch
        {
            yield break;
        }

        foreach (string jsonPath in jsonFiles)
        {
            DiscoveredGame? game = TryParsePlayniteGame(jsonPath);
            if (game is not null)
            {
                yield return game;
            }
        }
    }

    private DiscoveredGame? TryParsePlayniteGame(string jsonPath)
    {
        try
        {
            using JsonDocument doc = JsonDocument.Parse(File.ReadAllText(jsonPath));
            JsonElement root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            if (TryGetBool(root, "IsInstalled") != true)
            {
                return null;
            }

            string? installDir = TryGetString(root, "InstallDirectory");
            if (string.IsNullOrWhiteSpace(installDir) || !Directory.Exists(installDir))
            {
                return null;
            }

            string fullInstallDir = Path.GetFullPath(installDir);
            string folderName = Path.GetFileName(fullInstallDir.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar));
            string displayName = TryGetString(root, "Name")?.Trim() ?? string.Empty;
            if (string.IsNullOrWhiteSpace(displayName))
            {
                displayName = folderName;
            }

            string? exePath = SteamLibraryScanner.SelectBestExecutable(fullInstallDir, displayName, folderName);
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return null;
            }

            string exeName = Path.GetFileName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(exeName))
            {
                return null;
            }

            (bool hasAntiCheat, string? antiCheatNote) = SteamLibraryScanner.DetectAntiCheat(fullInstallDir);
            return new DiscoveredGame(
                displayName,
                exeName,
                exePath,
                fullInstallDir,
                SteamAppId: null,
                hasAntiCheat,
                antiCheatNote,
                Storefront: "Playnite");
        }
        catch
        {
            // Ignore malformed or incompatible Playnite metadata files gracefully.
            return null;
        }
    }

    internal static string? TryResolveContainedExe(string baseDir, string? relativeExe)
    {
        if (string.IsNullOrWhiteSpace(baseDir) || string.IsNullOrWhiteSpace(relativeExe))
        {
            return null;
        }

        string trimmed = relativeExe.Trim();
        if (trimmed.Contains("..", StringComparison.Ordinal) ||
            trimmed.Contains(':') ||
            trimmed.StartsWith('/') ||
            trimmed.StartsWith('\\') ||
            Path.IsPathRooted(trimmed))
        {
            return null;
        }

        try
        {
            string normalizedBase = Path.GetFullPath(baseDir);
            string prefix = normalizedBase.EndsWith(Path.DirectorySeparatorChar)
                ? normalizedBase
                : normalizedBase + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(normalizedBase, trimmed.Replace('/', Path.DirectorySeparatorChar).Replace('\\', Path.DirectorySeparatorChar)));
            if (!combined.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return null;
            }

            if (!combined.EndsWith(".exe", StringComparison.OrdinalIgnoreCase) || !File.Exists(combined))
            {
                return null;
            }

            // Ensure neither the executable nor any subdirectory inside baseDir is a link escaping baseDir.
            var exeInfo = new FileInfo(combined);
            FileSystemInfo? resolvedExe = exeInfo.ResolveLinkTarget(returnFinalTarget: true);
            if (resolvedExe is not null)
            {
                string resolvedExePath = Path.GetFullPath(resolvedExe.FullName);
                if (!resolvedExePath.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    return null;
                }
            }

            DirectoryInfo? walk = exeInfo.Directory;
            while (walk is not null &&
                   walk.FullName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                if ((walk.Attributes & FileAttributes.ReparsePoint) != 0)
                {
                    FileSystemInfo? resolvedDir = walk.ResolveLinkTarget(returnFinalTarget: true);
                    if (resolvedDir is null)
                    {
                        return null;
                    }

                    string resolvedDirFull = Path.GetFullPath(resolvedDir.FullName);
                    if (!string.Equals(resolvedDirFull, normalizedBase, StringComparison.OrdinalIgnoreCase) &&
                        !resolvedDirFull.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        return null;
                    }
                }

                walk = walk.Parent;
            }

            string fileName = Path.GetFileName(combined);
            if (NativeEngineService.CheckProtectedExecutable(fileName) ||
                SteamLibraryScanner.IsIgnoredUtilityExe(fileName))
            {
                return null;
            }

            return combined;
        }
        catch
        {
            return null;
        }
    }

    private static string NormalizePathKey(string path)
    {
        try
        {
            return Path.GetFullPath(path);
        }
        catch
        {
            return path.Trim();
        }
    }

    private static string? TryGetString(JsonElement obj, string propName)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase) &&
                prop.Value.ValueKind == JsonValueKind.String)
            {
                return prop.Value.GetString();
            }
        }

        return null;
    }

    private static bool? TryGetBool(JsonElement obj, string propName)
    {
        foreach (JsonProperty prop in obj.EnumerateObject())
        {
            if (string.Equals(prop.Name, propName, StringComparison.OrdinalIgnoreCase))
            {
                if (prop.Value.ValueKind == JsonValueKind.True) return true;
                if (prop.Value.ValueKind == JsonValueKind.False) return false;
            }
        }

        return null;
    }

    private static string? DefaultEpicManifestsDir()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string programData = Environment.GetFolderPath(Environment.SpecialFolder.CommonApplicationData);
        if (string.IsNullOrWhiteSpace(programData))
        {
            return null;
        }

        return Path.Combine(programData, "Epic", "EpicGamesLauncher", "Data", "Manifests");
    }

    private static IReadOnlyList<(string DisplayName, string InstallDir)> DefaultGogInstalls()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var installs = new List<(string DisplayName, string InstallDir)>();
        var seenDirs = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void ReadKey(string subKey)
        {
            string[] childNames;
            try
            {
                using RegistryKey baseKey = RegistryKey.OpenBaseKey(RegistryHive.LocalMachine, RegistryView.Default);
                using RegistryKey? gamesKey = baseKey.OpenSubKey(subKey);
                if (gamesKey is null)
                {
                    return;
                }

                childNames = gamesKey.GetSubKeyNames();
                foreach (string childName in childNames)
                {
                    try
                    {
                        using RegistryKey? gameKey = gamesKey.OpenSubKey(childName);
                        string? path = gameKey?.GetValue("path") as string;
                        if (string.IsNullOrWhiteSpace(path))
                        {
                            continue;
                        }

                        string normalized = Path.GetFullPath(path);
                        if (seenDirs.Add(normalized))
                        {
                            string name = (gameKey?.GetValue("gameName") as string)?.Trim() ?? string.Empty;
                            installs.Add((name, normalized));
                        }
                    }
                    catch
                    {
                        // Skip malformed or inaccessible individual GOG registry entries.
                    }
                }
            }
            catch
            {
                // Ignore missing or inaccessible registry keys.
            }
        }

        ReadKey(@"SOFTWARE\WOW6432Node\GOG.com\Games");
        ReadKey(@"SOFTWARE\GOG.com\Games");

        string commonGog = @"C:\GOG Games";
        if (Directory.Exists(commonGog))
        {
            string[] dirs;
            try
            {
                dirs = Directory.GetDirectories(commonGog);
            }
            catch
            {
                dirs = [];
            }

            foreach (string dir in dirs)
            {
                try
                {
                    if (Directory.GetFiles(dir, "goggame-*.info", SearchOption.TopDirectoryOnly).Length > 0)
                    {
                        string normalized = Path.GetFullPath(dir);
                        if (seenDirs.Add(normalized))
                        {
                            installs.Add((string.Empty, normalized));
                        }
                    }
                }
                catch
                {
                    // Skip inaccessible individual GOG subfolders.
                }
            }
        }

        return installs;
    }

    private static IReadOnlyList<string> DefaultXboxGamesRoots()
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var roots = new List<string>();
        try
        {
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                if (drive.DriveType == DriveType.Fixed && drive.IsReady)
                {
                    string candidate = Path.Combine(drive.RootDirectory.FullName, "XboxGames");
                    if (Directory.Exists(candidate))
                    {
                        roots.Add(candidate);
                    }
                }
            }
        }
        catch
        {
            // Ignore drive enumeration failures.
        }

        return roots;
    }

    private static string? DefaultPlayniteGamesDir()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
        if (string.IsNullOrWhiteSpace(appData))
        {
            return null;
        }

        return Path.Combine(appData, "Playnite", "library", "games");
    }
}
