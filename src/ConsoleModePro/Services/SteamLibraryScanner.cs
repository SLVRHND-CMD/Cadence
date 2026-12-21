using System.IO;
using System.Text.RegularExpressions;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;
using Microsoft.Win32;

namespace ConsoleModePro.Services;

/// <summary>
/// Discovers installed Steam games by reading Steam's libraryfolders.vdf and appmanifest_*.acf files.
/// </summary>
public sealed partial class SteamLibraryScanner : IGameLibraryScanner
{
    private const int MaxExeScanDepth = 4;
    private const int MaxAntiCheatScanDepth = 2;

    private static readonly HashSet<string> SkippedDirectories = new(StringComparer.OrdinalIgnoreCase)
    {
        "Content",
        "Paks",
        "Assets",
        "Data",
        "Media",
        "Movies",
        "Videos",
        "Shaders",
        "Textures",
        "Audio",
        "Sound",
        "Saves",
        "Logs",
        "Locales",
        "Languages",
        "Docs",
        "_CommonRedist",
        "Redist",
        "DirectX",
        "Installers",
        "Support",
        "EasyAntiCheat",
        "BattlEye"
    };

    private static readonly string[] IgnoredExeTokens =
    [
        "unins",
        "setup",
        "vcredist",
        "vc_redist",
        "dxsetup",
        "dxwebsetup",
        "dotnet",
        "crash",
        "ue4prereq",
        "ueprereq",
        "unrealcef",
        "cefprocess",
        "easyanticheat",
        "beservice",
        "belauncher",
        "battleye",
        "physx",
        "openal",
        "oalinst",
        "ndp",
        "7z",
        "updater",
        "unitycrashhandler",
        "redist",
        "installscript"
    ];

    private static readonly string[] DemotedExeTokens =
    [
        "launcher",
        "start_protected_game",
        "bootstrap",
        "config",
        "benchmark",
        "editor",
        "dedicated",
        "server",
        "modmanager",
        "tool"
    ];

    private static readonly (string Token, string Label)[] AntiCheatSignatures =
    [
        ("easyanticheat", "EasyAntiCheat"),
        ("start_protected_game", "EasyAntiCheat"),
        ("battleye", "BattlEye"),
        ("beservice", "BattlEye"),
        ("beclient", "BattlEye"),
        ("gameguard", "GameGuard"),
        ("vgk", "Vanguard"),
        ("vgc", "Vanguard"),
        ("xigncode", "XIGNCODE3"),
        ("anticheat", "Anti-Cheat")
    ];

    private readonly IAppLogger _logger;
    private readonly Func<string?> _steamRootResolver;

    public SteamLibraryScanner(IAppLogger? logger = null, Func<string?>? steamRootResolver = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _steamRootResolver = steamRootResolver ?? ResolveSteamRoot;
    }

    public IReadOnlyList<DiscoveredGame> ScanInstalledSteamGames()
    {
        string? steamRoot = _steamRootResolver();
        if (string.IsNullOrWhiteSpace(steamRoot) || !Directory.Exists(steamRoot))
        {
            return [];
        }

        string normalizedRoot = NormalizeFolderPath(steamRoot);
        List<string> libraries = [normalizedRoot];
        string vdfPath = Path.Combine(normalizedRoot, "steamapps", "libraryfolders.vdf");
        if (File.Exists(vdfPath))
        {
            try
            {
                string vdfContent = File.ReadAllText(vdfPath);
                libraries = ParseLibraryFoldersVdf(vdfContent, normalizedRoot).ToList();
            }
            catch (Exception ex)
            {
                _logger.Warn("Steam", $"Could not read '{vdfPath}': {ex.Message}");
            }
        }

        var results = new List<DiscoveredGame>();
        var seenAppIds = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string libraryPath in libraries)
        {
            string steamAppsDir = Path.Combine(libraryPath, "steamapps");
            if (!Directory.Exists(steamAppsDir))
            {
                continue;
            }

            string[] manifests;
            try
            {
                manifests = Directory.GetFiles(steamAppsDir, "appmanifest_*.acf", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                continue;
            }

            foreach (string manifestPath in manifests)
            {
                try
                {
                    string acf = File.ReadAllText(manifestPath);
                    (string appId, string name, string installDir)? parsed = ParseAppManifest(acf);
                    if (!parsed.HasValue)
                    {
                        continue;
                    }

                    (string appId, string name, string installDir) = parsed.Value;
                    if (ShouldSkipApp(appId, name) || !seenAppIds.Add(appId))
                    {
                        continue;
                    }

                    if (string.IsNullOrWhiteSpace(installDir) ||
                        installDir.IndexOfAny(['\\', '/', ':']) >= 0 ||
                        installDir.Contains("..", StringComparison.Ordinal))
                    {
                        continue;
                    }

                    string commonRoot = Path.GetFullPath(Path.Combine(steamAppsDir, "common"));
                    string commonPrefix = commonRoot.EndsWith(Path.DirectorySeparatorChar)
                        ? commonRoot
                        : commonRoot + Path.DirectorySeparatorChar;
                    string gameDir = Path.GetFullPath(Path.Combine(commonRoot, installDir));
                    if (!gameDir.StartsWith(commonPrefix, StringComparison.OrdinalIgnoreCase) ||
                        !Directory.Exists(gameDir))
                    {
                        continue;
                    }

                    string? exePath = SelectBestExecutable(gameDir, name, installDir);
                    if (string.IsNullOrWhiteSpace(exePath))
                    {
                        continue;
                    }

                    string exeName = Path.GetFileName(exePath);
                    if (NativeEngineService.CheckProtectedExecutable(exeName))
                    {
                        continue;
                    }

                    (bool hasAntiCheat, string? antiCheatNote) = DetectAntiCheat(gameDir);
                    results.Add(new DiscoveredGame(
                        name,
                        exeName,
                        exePath,
                        gameDir,
                        appId,
                        hasAntiCheat,
                        antiCheatNote));
                }
                catch (Exception ex)
                {
                    _logger.Warn("Steam", $"Skipping manifest '{manifestPath}': {ex.Message}");
                }
            }
        }

        return results
            .OrderBy(g => g.DisplayName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static IReadOnlyList<string> ParseLibraryFoldersVdf(string vdfContent, string steamRoot)
    {
        var libs = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        void AddIfValid(string? raw)
        {
            if (string.IsNullOrWhiteSpace(raw))
            {
                return;
            }

            string normalized = NormalizeFolderPath(raw);
            if (!string.IsNullOrWhiteSpace(normalized) && seen.Add(normalized))
            {
                libs.Add(normalized);
            }
        }

        AddIfValid(steamRoot);

        if (string.IsNullOrWhiteSpace(vdfContent))
        {
            return libs;
        }

        foreach (Match match in KeyValuePairRegex().Matches(vdfContent))
        {
            string key = match.Groups["key"].Value;
            string value = UnescapeVdfString(match.Groups["val"].Value);

            if (string.Equals(key, "path", StringComparison.OrdinalIgnoreCase))
            {
                AddIfValid(value);
            }
            else if (key.All(char.IsAsciiDigit) && LooksLikeLibraryPath(value))
            {
                AddIfValid(value);
            }
        }

        return libs;
    }

    public static (string AppId, string Name, string InstallDir)? ParseAppManifest(string acfContent)
    {
        if (string.IsNullOrWhiteSpace(acfContent))
        {
            return null;
        }

        string appId = string.Empty;
        string name = string.Empty;
        string installDir = string.Empty;

        foreach (Match match in KeyValuePairRegex().Matches(acfContent))
        {
            string key = match.Groups["key"].Value;
            string value = UnescapeVdfString(match.Groups["val"].Value).Trim();

            if (string.Equals(key, "appid", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(appId))
            {
                appId = value;
            }
            else if (string.Equals(key, "name", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(name))
            {
                name = value;
            }
            else if (string.Equals(key, "installdir", StringComparison.OrdinalIgnoreCase) && string.IsNullOrEmpty(installDir))
            {
                installDir = value;
            }
        }

        if (string.IsNullOrWhiteSpace(appId) ||
            string.IsNullOrWhiteSpace(name) ||
            string.IsNullOrWhiteSpace(installDir))
        {
            return null;
        }

        return (appId, name, installDir);
    }

    public static string? SelectBestExecutable(string gameDir, string gameName, string installDir)
    {
        if (string.IsNullOrWhiteSpace(gameDir) || !Directory.Exists(gameDir))
        {
            return null;
        }

        string normalizedGame = NormalizeIdentifier(gameName);
        string normalizedInstall = NormalizeIdentifier(installDir);
        HashSet<string> titleTokens = ExtractSignificantTokens(gameName, installDir);

        var candidates = new List<(string Path, int Score, long SizeBytes)>();
        foreach ((string exePath, int depth) in EnumerateExecutablesBounded(gameDir, MaxExeScanDepth))
        {
            string fileName = Path.GetFileName(exePath);
            if (NativeEngineService.CheckProtectedExecutable(fileName) || IsIgnoredUtilityExe(fileName))
            {
                continue;
            }

            string stem = Path.GetFileNameWithoutExtension(fileName);
            string normalizedStem = NormalizeIdentifier(stem);
            string relPath = Path.GetRelativePath(gameDir, exePath).Replace('/', '\\');

            int score = 0;

            if (fileName.EndsWith("-Win64-Shipping.exe", StringComparison.OrdinalIgnoreCase) ||
                fileName.EndsWith("-WinGDK-Shipping.exe", StringComparison.OrdinalIgnoreCase))
            {
                score += 60;
            }

            if (relPath.Contains(@"\Binaries\Win64\", StringComparison.OrdinalIgnoreCase) ||
                relPath.Contains(@"\x64\", StringComparison.OrdinalIgnoreCase) ||
                relPath.Contains(@"\Win64\", StringComparison.OrdinalIgnoreCase))
            {
                score += 25;
            }

            if (relPath.Contains(@"\Win32\", StringComparison.OrdinalIgnoreCase) ||
                relPath.Contains(@"\x86\", StringComparison.OrdinalIgnoreCase))
            {
                score -= 20;
            }

            if ((!string.IsNullOrEmpty(normalizedGame) && normalizedStem.Contains(normalizedGame, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(normalizedInstall) && normalizedStem.Contains(normalizedInstall, StringComparison.Ordinal)) ||
                (!string.IsNullOrEmpty(normalizedGame) && normalizedGame.Contains(normalizedStem, StringComparison.Ordinal) && normalizedStem.Length >= 4) ||
                SharesSignificantToken(stem, titleTokens))
            {
                score += 25;
            }

            if (depth <= 1)
            {
                score += 15;
            }

            foreach (string demoted in DemotedExeTokens)
            {
                if (fileName.Contains(demoted, StringComparison.OrdinalIgnoreCase))
                {
                    score -= 35;
                    break;
                }
            }

            long sizeBytes = 0;
            try
            {
                sizeBytes = new FileInfo(exePath).Length;
            }
            catch
            {
                // Ignore size read failures.
            }

            candidates.Add((exePath, score, sizeBytes));
        }

        if (candidates.Count == 0)
        {
            return null;
        }

        return candidates
            .OrderByDescending(c => c.Score)
            .ThenByDescending(c => c.SizeBytes)
            .ThenBy(c => c.Path.Length)
            .ThenBy(c => c.Path, StringComparer.OrdinalIgnoreCase)
            .First()
            .Path;
    }

    internal static (bool HasWarning, string? Note) DetectAntiCheat(string gameDir)
    {
        var labels = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string entry in EnumerateEntriesForAntiCheat(gameDir, MaxAntiCheatScanDepth))
        {
            string rel = Path.GetRelativePath(gameDir, entry);
            foreach ((string token, string label) in AntiCheatSignatures)
            {
                if (rel.Contains(token, StringComparison.OrdinalIgnoreCase) && seen.Add(label))
                {
                    labels.Add(label);
                }
            }
        }

        if (labels.Count == 0)
        {
            return (false, null);
        }

        return (true, $"Anti-cheat detected ({string.Join(", ", labels)}) — single-player / offline only");
    }

    private static IEnumerable<string> EnumerateEntriesForAntiCheat(string rootDir, int maxDepth)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((rootDir, 0));

        while (stack.Count > 0)
        {
            (string current, int depth) = stack.Pop();

            string[] files = [];
            try
            {
                files = Directory.GetFiles(current);
            }
            catch
            {
                // Ignore inaccessible folders.
            }

            foreach (string file in files)
            {
                if (IsReparsePointEntry(file))
                {
                    continue;
                }
                yield return file;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            string[] subDirs = [];
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch
            {
                // Ignore inaccessible folders.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePointEntry(sub))
                {
                    continue;
                }
                yield return sub;
                string dirName = Path.GetFileName(sub);
                if (!dirName.StartsWith('.') &&
                    (!SkippedDirectories.Contains(dirName) ||
                     string.Equals(dirName, "EasyAntiCheat", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(dirName, "BattlEye", StringComparison.OrdinalIgnoreCase)))
                {
                    stack.Push((sub, depth + 1));
                }
            }
        }
    }

    private static IEnumerable<(string ExePath, int Depth)> EnumerateExecutablesBounded(string rootDir, int maxDepth)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((rootDir, 0));

        while (stack.Count > 0)
        {
            (string current, int depth) = stack.Pop();

            string[] files = [];
            try
            {
                files = Directory.GetFiles(current, "*.exe", SearchOption.TopDirectoryOnly);
            }
            catch
            {
                // Ignore inaccessible folders.
            }

            foreach (string file in files)
            {
                if (IsReparsePointEntry(file))
                {
                    continue;
                }
                yield return (file, depth);
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            string[] subDirs = [];
            try
            {
                subDirs = Directory.GetDirectories(current);
            }
            catch
            {
                // Ignore inaccessible folders.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePointEntry(sub))
                {
                    continue;
                }
                string dirName = Path.GetFileName(sub);
                if (!dirName.StartsWith('.') && !SkippedDirectories.Contains(dirName))
                {
                    stack.Push((sub, depth + 1));
                }
            }
        }
    }

    private static bool IsReparsePointEntry(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            return true;
        }
    }

    internal static bool IsIgnoredUtilityExe(string fileName)
    {
        foreach (string token in IgnoredExeTokens)
        {
            if (fileName.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    private static bool ShouldSkipApp(string appId, string name) =>
        string.Equals(appId, "228980", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Proton ", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Steam Linux Runtime", StringComparison.OrdinalIgnoreCase) ||
        name.StartsWith("Steamworks", StringComparison.OrdinalIgnoreCase);

    private static bool LooksLikeLibraryPath(string value) =>
        value.Length >= 3 &&
        ((char.IsAsciiLetter(value[0]) && value[1] == ':' && (value[2] == '\\' || value[2] == '/')) ||
         value.StartsWith('/'));

    private static string UnescapeVdfString(string raw) =>
        raw.Replace(@"\\", @"\", StringComparison.Ordinal).Replace(@"\/", "/", StringComparison.Ordinal);

    private static string NormalizeFolderPath(string raw)
    {
        string replaced = raw.Trim().Replace('/', '\\');
        if (replaced.Length > 3)
        {
            replaced = replaced.TrimEnd('\\');
        }
        return replaced;
    }

    private static string NormalizeIdentifier(string input)
    {
        Span<char> buf = input.Length <= 256 ? stackalloc char[input.Length] : new char[input.Length];
        int len = 0;
        foreach (char c in input)
        {
            if (char.IsLetterOrDigit(c))
            {
                buf[len++] = char.ToLowerInvariant(c);
            }
        }
        return new string(buf[..len]);
    }

    private static HashSet<string> ExtractSignificantTokens(string gameName, string installDir)
    {
        var tokens = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string source in new[] { gameName, installDir })
        {
            foreach (string part in source.Split([' ', '-', '_', ':', '.', '\'', '™', '®'], StringSplitOptions.RemoveEmptyEntries))
            {
                if (part.Length >= 3 && !string.Equals(part, "the", StringComparison.OrdinalIgnoreCase))
                {
                    tokens.Add(part);
                }
            }
        }
        return tokens;
    }

    private static bool SharesSignificantToken(string stem, HashSet<string> titleTokens)
    {
        foreach (string token in titleTokens)
        {
            if (stem.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
    }

    private static string? ResolveSteamRoot()
    {
        if (!OperatingSystem.IsWindows())
        {
            return null;
        }

        string?[] regCandidates =
        [
            ReadRegistryString(RegistryHive.CurrentUser, @"Software\Valve\Steam", "SteamPath"),
            ReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\WOW6432Node\Valve\Steam", "InstallPath"),
            ReadRegistryString(RegistryHive.LocalMachine, @"SOFTWARE\Valve\Steam", "InstallPath")
        ];

        foreach (string? candidate in regCandidates)
        {
            if (!string.IsNullOrWhiteSpace(candidate))
            {
                string norm = NormalizeFolderPath(candidate);
                if (Directory.Exists(Path.Combine(norm, "steamapps")))
                {
                    return norm;
                }
            }
        }

        string[] diskCandidates =
        [
            @"C:\Program Files (x86)\Steam",
            @"C:\Program Files\Steam"
        ];

        foreach (string dir in diskCandidates)
        {
            if (Directory.Exists(Path.Combine(dir, "steamapps")))
            {
                return dir;
            }
        }

        return null;
    }

    private static string? ReadRegistryString(RegistryHive hive, string subKey, string valueName)
    {
        try
        {
            using RegistryKey baseKey = RegistryKey.OpenBaseKey(hive, RegistryView.Default);
            using RegistryKey? key = baseKey.OpenSubKey(subKey);
            return key?.GetValue(valueName) as string;
        }
        catch
        {
            return null;
        }
    }

    [GeneratedRegex("\"(?<key>[^\"]*)\"\\s+\"(?<val>[^\"]*)\"", RegexOptions.CultureInvariant)]
    private static partial Regex KeyValuePairRegex();
}
