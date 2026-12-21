using System.IO;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using ConsoleModePro.Services.Interfaces;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class MultiStorefrontLibraryScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public MultiStorefrontLibraryScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"CadenceMultiStore_{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Best-effort cleanup of temp test directories.
        }
    }

    private sealed class FakeSteamScanner(IReadOnlyList<DiscoveredGame> games) : IGameLibraryScanner
    {
        public IReadOnlyList<DiscoveredGame> ScanInstalledSteamGames() => games;
    }

    private string CreateFile(params string[] relativeParts)
    {
        string path = Path.Combine([_tempRoot, .. relativeParts]);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "stub");
        return path;
    }

    [Fact]
    public void ScanInstalledGames_DiscoversEpicGogXboxPlaynite_AndPrefersSteamOnDuplicates()
    {
        // 1. Steam game (will also appear in Playnite — Steam must win to preserve SteamAppId).
        string steamDir = Path.Combine(_tempRoot, "SteamGame");
        string steamExe = CreateFile("SteamGame", "steamgame.exe");
        var steamGames = new List<DiscoveredGame>
        {
            new("Shared Steam Title", "steamgame.exe", steamExe, steamDir, "123456", false, null, "Steam")
        };

        // 2. Epic Games (one valid, one incomplete, one path traversal attempt in LaunchExecutable).
        string epicManifests = Path.Combine(_tempRoot, "EpicManifests");
        Directory.CreateDirectory(epicManifests);
        string epicDir = Path.Combine(_tempRoot, "EpicGame");
        string epicExe = CreateFile("EpicGame", "Binaries", "Win64", "AlanWake2.exe");
        CreateFile("EpicGame", "EasyAntiCheat", "EasyAntiCheat_EOS.exe");
        File.WriteAllText(Path.Combine(epicManifests, "valid.item"), JsonSerializer.Serialize(new
        {
            DisplayName = "Alan Wake 2",
            InstallLocation = epicDir,
            LaunchExecutable = "Binaries/Win64/AlanWake2.exe",
            bIsIncompleteInstall = false
        }));

        string incompleteDir = Path.Combine(_tempRoot, "IncompleteEpic");
        CreateFile("IncompleteEpic", "game.exe");
        File.WriteAllText(Path.Combine(epicManifests, "incomplete.item"), JsonSerializer.Serialize(new
        {
            DisplayName = "Incomplete Title",
            InstallLocation = incompleteDir,
            LaunchExecutable = "game.exe",
            bIsIncompleteInstall = true
        }));

        string traversalDir = Path.Combine(_tempRoot, "TraversalEpic");
        CreateFile("TraversalEpic", "SafeFallback.exe");
        File.WriteAllText(Path.Combine(epicManifests, "traversal.item"), JsonSerializer.Serialize(new
        {
            DisplayName = "Traversal Test",
            InstallLocation = traversalDir,
            LaunchExecutable = "../SteamGame/steamgame.exe",
            bIsIncompleteInstall = false
        }));

        // 3. GOG Galaxy
        string gogDir = Path.Combine(_tempRoot, "GogGame");
        string gogExe = CreateFile("GogGame", "Cyberpunk2077.exe");
        File.WriteAllText(Path.Combine(gogDir, "goggame-999.info"), """{"name":"Cyberpunk 2077"}""");

        // 4. Xbox / PC Game Pass (ms-resource: must fall back to folder name).
        string xboxRoot = Path.Combine(_tempRoot, "XboxGames");
        string xboxGameDir = Path.Combine(xboxRoot, "Forza Horizon 5", "Content");
        string xboxExe = CreateFile("XboxGames", "Forza Horizon 5", "Content", "ForzaHorizon5.exe");
        File.WriteAllText(Path.Combine(xboxGameDir, "MicrosoftGame.config"), """
            <Game configVersion="1">
              <ShellVisuals DefaultDisplayName="ms-resource:AppDisplayName" />
              <ExecutableList>
                <Executable Name="ForzaHorizon5.exe" />
              </ExecutableList>
            </Game>
            """);

        // 5. Playnite (one unique game, one duplicate of Steam, one uninstalled).
        string playniteDir = Path.Combine(_tempRoot, "PlayniteGames");
        Directory.CreateDirectory(playniteDir);
        string playniteUniqueDir = Path.Combine(_tempRoot, "IndieGame");
        string playniteUniqueExe = CreateFile("IndieGame", "HollowKnight.exe");
        File.WriteAllText(Path.Combine(playniteDir, "unique.json"), JsonSerializer.Serialize(new
        {
            Name = "Hollow Knight",
            IsInstalled = true,
            InstallDirectory = playniteUniqueDir
        }));
        File.WriteAllText(Path.Combine(playniteDir, "dup.json"), JsonSerializer.Serialize(new
        {
            Name = "Shared Duplicate From Playnite",
            IsInstalled = true,
            InstallDirectory = steamDir
        }));
        File.WriteAllText(Path.Combine(playniteDir, "uninstalled.json"), JsonSerializer.Serialize(new
        {
            Name = "Not Installed",
            IsInstalled = false,
            InstallDirectory = playniteUniqueDir
        }));

        var scanner = new MultiStorefrontLibraryScanner(
            steamScanner: new FakeSteamScanner(steamGames),
            epicManifestsDirResolver: () => epicManifests,
            gogInstallResolver: () => [(string.Empty, gogDir)],
            xboxGamesRootsResolver: () => [xboxRoot],
            playniteGamesDirResolver: () => playniteDir);

        IReadOnlyList<DiscoveredGame> discovered = scanner.ScanInstalledGames();

        Assert.Equal(6, discovered.Count);

        DiscoveredGame steamResult = Assert.Single(discovered, g => g.ExePath.Equals(steamExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Steam", steamResult.Storefront);
        Assert.Equal("123456", steamResult.SteamAppId);

        DiscoveredGame epicResult = Assert.Single(discovered, g => g.ExePath.Equals(epicExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Epic Games", epicResult.Storefront);
        Assert.Equal("Alan Wake 2", epicResult.DisplayName);
        Assert.True(epicResult.HasAntiCheatWarning);

        DiscoveredGame traversalResult = Assert.Single(discovered, g => g.DisplayName == "Traversal Test");
        Assert.Equal("SafeFallback.exe", traversalResult.ExeName);

        DiscoveredGame gogResult = Assert.Single(discovered, g => g.ExePath.Equals(gogExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("GOG", gogResult.Storefront);
        Assert.Equal("Cyberpunk 2077", gogResult.DisplayName);

        DiscoveredGame xboxResult = Assert.Single(discovered, g => g.ExePath.Equals(xboxExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Xbox", xboxResult.Storefront);
        Assert.Equal("Forza Horizon 5", xboxResult.DisplayName);

        DiscoveredGame playniteResult = Assert.Single(discovered, g => g.ExePath.Equals(playniteUniqueExe, StringComparison.OrdinalIgnoreCase));
        Assert.Equal("Playnite", playniteResult.Storefront);
    }

    [Fact]
    public void ScanInstalledGames_BlocksProtectedExecutablesAcrossAllStorefronts()
    {
        string epicManifests = Path.Combine(_tempRoot, "EpicBlocked");
        Directory.CreateDirectory(epicManifests);

        string blockedDir = Path.Combine(_tempRoot, "BlockedApp");
        CreateFile("BlockedApp", "explorer.exe");
        CreateFile("BlockedApp", "dwm.exe");
        CreateFile("BlockedApp", "LosslessScaling.exe");

        File.WriteAllText(Path.Combine(epicManifests, "explorer.item"), JsonSerializer.Serialize(new
        {
            DisplayName = "Explorer",
            InstallLocation = blockedDir,
            LaunchExecutable = "explorer.exe",
            bIsIncompleteInstall = false
        }));

        var scanner = new MultiStorefrontLibraryScanner(
            steamScanner: new FakeSteamScanner([]),
            epicManifestsDirResolver: () => epicManifests,
            gogInstallResolver: () => [("DWM", blockedDir)],
            xboxGamesRootsResolver: () => [],
            playniteGamesDirResolver: () => null);

        Assert.Empty(scanner.ScanInstalledGames());
    }

    [Fact]
    public void TryResolveContainedExe_RejectsTraversalAndRootedPaths()
    {
        string dir = Path.Combine(_tempRoot, "Contained");
        string exe = CreateFile("Contained", "game.exe");
        string outsideExe = CreateFile("Outside", "escape.exe");

        Assert.Equal(Path.GetFullPath(exe), MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "../other/game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, @"..\other\game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "C:game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "/game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, @"\\server\share\game.exe"));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, exe));
        Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "notes.txt"));

        string linkPath = Path.Combine(dir, "escape_link.exe");
        try
        {
            File.CreateSymbolicLink(linkPath, outsideExe);
            Assert.Null(MultiStorefrontLibraryScanner.TryResolveContainedExe(dir, "escape_link.exe"));
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or PlatformNotSupportedException)
        {
            // Non-admin Windows runners may disallow creating file symlinks.
        }
    }

    [Fact]
    public void ScanInstalledGames_IgnoresMalformedJsonAndXml()
    {
        string epicManifests = Path.Combine(_tempRoot, "EpicBad");
        Directory.CreateDirectory(epicManifests);
        File.WriteAllText(Path.Combine(epicManifests, "array.item"), "[]");
        File.WriteAllText(Path.Combine(epicManifests, "broken.item"), "{not json");

        string playniteDir = Path.Combine(_tempRoot, "PlayniteBad");
        Directory.CreateDirectory(playniteDir);
        File.WriteAllText(Path.Combine(playniteDir, "prim.json"), "42");

        string xboxRoot = Path.Combine(_tempRoot, "XboxBad");
        string badXmlDir = Path.Combine(xboxRoot, "BadGame");
        Directory.CreateDirectory(badXmlDir);
        File.WriteAllText(Path.Combine(badXmlDir, "MicrosoftGame.config"), "<!DOCTYPE foo><broken");

        var scanner = new MultiStorefrontLibraryScanner(
            steamScanner: new FakeSteamScanner([]),
            epicManifestsDirResolver: () => epicManifests,
            gogInstallResolver: () => [],
            xboxGamesRootsResolver: () => [xboxRoot],
            playniteGamesDirResolver: () => playniteDir);

        Assert.Empty(scanner.ScanInstalledGames());
    }
}
