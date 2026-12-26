using System.IO;
using Cadence.Models;
using Cadence.Services;
using Xunit;

namespace Cadence.Tests;

public sealed class SteamLibraryScannerTests : IDisposable
{
    private readonly string _tempRoot;

    public SteamLibraryScannerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cmpro-steam-test-{Guid.NewGuid():N}");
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
            // Ignore test cleanup errors.
        }
    }

    [Fact]
    public void ParseLibraryFoldersVdf_ParsesModernAndLegacyFormats_AndDeduplicates()
    {
        const string modernVdf = """
            "libraryfolders"
            {
                "0"
                {
                    "path"		"C:\\Program Files (x86)\\Steam"
                    "label"		""
                }
                "1"
                {
                    "path"		"D:\\SteamLibrary"
                }
                "2"
                {
                    "path"		"D:/SteamLibrary/"
                }
            }
            """;

        IReadOnlyList<string> modern = SteamLibraryScanner.ParseLibraryFoldersVdf(modernVdf, @"C:\Program Files (x86)\Steam");
        Assert.Equal([@"C:\Program Files (x86)\Steam", @"D:\SteamLibrary"], modern);

        const string legacyVdf = """
            "LibraryFolders"
            {
                "TimeNextStatsReport"		"1600000000"
                "1"		"E:\\Games\\Steam"
            }
            """;

        IReadOnlyList<string> legacy = SteamLibraryScanner.ParseLibraryFoldersVdf(legacyVdf, @"C:\Steam");
        Assert.Equal([@"C:\Steam", @"E:\Games\Steam"], legacy);
    }

    [Fact]
    public void ParseAppManifest_ExtractsAppIdNameAndInstallDir()
    {
        const string acf = """
            "AppState"
            {
                "appid"		"1245620"
                "Universe"		"1"
                "name"		"ELDEN RING"
                "installdir"		"ELDEN RING"
            }
            """;

        (string AppId, string Name, string InstallDir)? parsed = SteamLibraryScanner.ParseAppManifest(acf);
        Assert.NotNull(parsed);
        Assert.Equal("1245620", parsed!.Value.AppId);
        Assert.Equal("ELDEN RING", parsed.Value.Name);
        Assert.Equal("ELDEN RING", parsed.Value.InstallDir);
    }

    [Fact]
    public void ScanInstalledSteamGames_ResolvesStandardAndUnrealShippingExes_SkipsRedistAndUtilities_AndFlagsAntiCheat()
    {
        string steamRoot = Path.Combine(_tempRoot, "Steam");
        string libraryTwo = Path.Combine(_tempRoot, "SteamLibrary");
        string steamApps1 = Path.Combine(steamRoot, "steamapps");
        string steamApps2 = Path.Combine(libraryTwo, "steamapps");
        Directory.CreateDirectory(steamApps1);
        Directory.CreateDirectory(steamApps2);

        string escapedLib2 = libraryTwo.Replace(@"\", @"\\", StringComparison.Ordinal);
        File.WriteAllText(Path.Combine(steamApps1, "libraryfolders.vdf"), $$"""
            "libraryfolders"
            {
                "0" { "path" "{{steamRoot.Replace(@"\", @"\\", StringComparison.Ordinal)}}" }
                "1" { "path" "{{escapedLib2}}" }
            }
            """);

        // 1. Standard game with a launcher stub, CrashReportClient, and EAC
        File.WriteAllText(Path.Combine(steamApps1, "appmanifest_1245620.acf"), """
            "AppState"
            {
                "appid" "1245620"
                "name" "ELDEN RING"
                "installdir" "ELDEN RING"
            }
            """);
        string eldenDir = Path.Combine(steamApps1, "common", "ELDEN RING", "Game");
        Directory.CreateDirectory(eldenDir);
        Directory.CreateDirectory(Path.Combine(eldenDir, "EasyAntiCheat"));
        File.WriteAllBytes(Path.Combine(eldenDir, "eldenring.exe"), new byte[4096]);
        File.WriteAllBytes(Path.Combine(eldenDir, "start_protected_game.exe"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(eldenDir, "CrashReportClient.exe"), new byte[1024]);
        File.WriteAllBytes(Path.Combine(eldenDir, "EasyAntiCheat", "EasyAntiCheat_EOS_Setup.exe"), new byte[1024]);

        // 2. Unreal Engine game with root bootstrapper + deep Win64 Shipping binary
        File.WriteAllText(Path.Combine(steamApps2, "appmanifest_1903340.acf"), """
            "AppState"
            {
                "appid" "1903340"
                "name" "Sandfall Expedition"
                "installdir" "SandfallExpedition"
            }
            """);
        string ueRoot = Path.Combine(steamApps2, "common", "SandfallExpedition");
        string ueWin64 = Path.Combine(ueRoot, "Sandfall", "Binaries", "Win64");
        Directory.CreateDirectory(ueWin64);
        File.WriteAllBytes(Path.Combine(ueRoot, "SandfallLauncher.exe"), new byte[2048]);
        File.WriteAllBytes(Path.Combine(ueRoot, "UEPrereqSetup_x64.exe"), new byte[8192]);
        File.WriteAllBytes(Path.Combine(ueWin64, "Sandfall-Win64-Shipping.exe"), new byte[4096]);

        // 3. Steamworks Common Redistributables (228980) must be skipped
        File.WriteAllText(Path.Combine(steamApps1, "appmanifest_228980.acf"), """
            "AppState"
            {
                "appid" "228980"
                "name" "Steamworks Common Redistributables"
                "installdir" "Steamworks Shared"
            }
            """);
        string redistDir = Path.Combine(steamApps1, "common", "Steamworks Shared");
        Directory.CreateDirectory(redistDir);
        File.WriteAllBytes(Path.Combine(redistDir, "vcredist_x64.exe"), new byte[1024]);

        var scanner = new SteamLibraryScanner(steamRootResolver: () => steamRoot);
        IReadOnlyList<DiscoveredGame> games = scanner.ScanInstalledSteamGames();

        Assert.Equal(2, games.Count);

        DiscoveredGame elden = games[0];
        Assert.Equal("ELDEN RING", elden.DisplayName);
        Assert.Equal("eldenring.exe", elden.ExeName);
        Assert.Equal("1245620", elden.SteamAppId);
        Assert.True(elden.HasAntiCheatWarning);
        Assert.Contains("EasyAntiCheat", elden.AntiCheatNote);

        DiscoveredGame ueGame = games[1];
        Assert.Equal("Sandfall Expedition", ueGame.DisplayName);
        Assert.Equal("Sandfall-Win64-Shipping.exe", ueGame.ExeName);
        Assert.Equal("1903340", ueGame.SteamAppId);
        Assert.False(ueGame.HasAntiCheatWarning);
    }

    [Fact]
    public void ScanInstalledSteamGames_SkipsProtectedExecutables()
    {
        string steamRoot = Path.Combine(_tempRoot, "SteamProtected");
        string steamApps = Path.Combine(steamRoot, "steamapps");
        Directory.CreateDirectory(steamApps);

        File.WriteAllText(Path.Combine(steamApps, "appmanifest_999.acf"), """
            "AppState"
            {
                "appid" "999"
                "name" "Fake Protected"
                "installdir" "FakeProtected"
            }
            """);
        string gameDir = Path.Combine(steamApps, "common", "FakeProtected");
        Directory.CreateDirectory(gameDir);
        File.WriteAllBytes(Path.Combine(gameDir, "explorer.exe"), new byte[4096]);

        var scanner = new SteamLibraryScanner(steamRootResolver: () => steamRoot);
        IReadOnlyList<DiscoveredGame> games = scanner.ScanInstalledSteamGames();

        Assert.Empty(games);
    }
}
