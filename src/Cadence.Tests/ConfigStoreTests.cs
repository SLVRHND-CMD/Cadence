using System.IO;
using Cadence.Models;
using Cadence.Services;
using Xunit;

namespace Cadence.Tests;

public sealed class ConfigStoreTests : IDisposable
{
    private readonly string _tempDir;

    public ConfigStoreTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cmpro-cfg-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempDir);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempDir))
            {
                Directory.Delete(_tempDir, recursive: true);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }

    [Fact]
    public void SaveAndLoadConfig_RoundTripsAndFiltersProtectedExecutables()
    {
        var store = new ConfigStore(_tempDir);
        var config = new AppConfig
        {
            Profiles =
            [
                new GameProfile { ExeName = "eldenring.exe", DisplayName = "Elden Ring", TargetFpsMode = TargetFpsMode.Balanced40 },
                new GameProfile { ExeName = "explorer", DisplayName = "Blocked Explorer", TargetFpsMode = TargetFpsMode.Performance60 }
            ]
        };

        store.SaveConfig(config);
        AppConfig loaded = store.LoadConfig();

        Assert.NotNull(loaded.Global);
        Assert.Single(loaded.Profiles);
        Assert.Equal("eldenring.exe", loaded.Profiles[0].ExeName);
        Assert.Equal(TargetFpsMode.Balanced40, loaded.Profiles[0].TargetFpsMode);
    }

    [Fact]
    public void LoadConfig_WhenCorruptJson_BacksUpCorruptFileAndReturnsDefaults()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, "{ invalid json");

        var store = new ConfigStore(_tempDir);
        AppConfig loaded = store.LoadConfig();

        Assert.NotNull(loaded.Global);
        Assert.Empty(loaded.Profiles);
        Assert.False(File.Exists(configPath));
        Assert.Single(Directory.GetFiles(_tempDir, "config.corrupt-*.json"));
    }

    [Fact]
    public void LoadConfig_WhenTemporarilyLocked_PreservesValidConfigWithoutMovingToCorrupt()
    {
        var store = new ConfigStore(_tempDir);
        store.SaveConfig(new AppConfig
        {
            Profiles = [new GameProfile { ExeName = "hades2.exe", DisplayName = "Hades II" }]
        });

        string configPath = Path.Combine(_tempDir, "config.json");
        using (var exclusiveLock = new FileStream(configPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            AppConfig duringLock = store.LoadConfig();
            Assert.NotNull(duringLock);
        }

        Assert.True(File.Exists(configPath));
        Assert.Empty(Directory.GetFiles(_tempDir, "config.corrupt-*.json"));

        AppConfig afterUnlock = store.LoadConfig();
        Assert.Single(afterUnlock.Profiles);
        Assert.Equal("hades2.exe", afterUnlock.Profiles[0].ExeName);
    }

    [Fact]
    public void LoadConfig_SanitizesProtectedExePathRangesAndInvalidEnums()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, """
        {
          "Global": {
            "QuickActivateDelaySeconds": 999,
            "PreferredFsr4GpuTier": 99,
            "DefaultSyncStrategy": 88
          },
          "Profiles": [
            {
              "ExeName": "fakegame.exe",
              "ExePath": "C:\\Windows\\System32\\services.exe",
              "DisplayName": "Spoofed Protected Path"
            },
            {
              "ExeName": "cyberpunk2077.exe",
              "ExePath": "C:\\Games\\Cyberpunk\\cyberpunk2077.exe",
              "DisplayName": "Cyberpunk 2077",
              "CustomTargetFps": 9999,
              "TargetFpsMode": 42,
              "SyncStrategy": 43,
              "PacingMode": 44,
              "DefaultOverlayHudMode": 45,
              "Fsr4OverrideVariant": 46
            }
          ]
        }
        """);

        var store = new ConfigStore(_tempDir);
        AppConfig loaded = store.LoadConfig();

        Assert.Equal(60, loaded.Global.QuickActivateDelaySeconds);
        Assert.Equal(Fsr4GpuTier.Rx6000, loaded.Global.PreferredFsr4GpuTier);
        Assert.Equal(SyncStrategy.FixedIntegerRefresh, loaded.Global.DefaultSyncStrategy);

        Assert.Single(loaded.Profiles);
        GameProfile profile = loaded.Profiles[0];
        Assert.Equal("cyberpunk2077.exe", profile.ExeName);
        Assert.Equal(360, profile.CustomTargetFps);
        Assert.Equal(TargetFpsMode.Balanced40, profile.TargetFpsMode);
        Assert.Equal(SyncStrategy.FixedIntegerRefresh, profile.SyncStrategy);
        Assert.Equal(NativePacingMode.HybridWait, profile.PacingMode);
        Assert.Equal(NativeOverlayHudMode.Mini, profile.DefaultOverlayHudMode);
        Assert.Equal(Fsr4OverrideVariant.None, profile.Fsr4OverrideVariant);
    }

    [Fact]
    public void ProfilePortability_ExportStripsLocalPathsAndDeviceIds()
    {
        var source = new GameProfile
        {
            ExeName = @"C:\Games\EldenRing\eldenring.exe",
            DisplayName = "Elden Ring",
            ExePath = @"C:\Games\EldenRing\eldenring.exe",
            CustomFsr4DllPath = @"C:\Mods\custom_fsr4.dll",
            TargetDisplayDeviceName = @"\\.\DISPLAY2",
            TargetAudioDeviceId = "audio-tv-hdmi",
            TargetFpsMode = TargetFpsMode.Balanced40,
            EnableDlssSwap = true
        };

        string json = ProfilePortabilityService.ExportProfilesToJson([source]);
        Assert.DoesNotContain(@"C:\\Games\\EldenRing\\eldenring.exe", json);
        Assert.DoesNotContain("custom_fsr4.dll", json);
        Assert.DoesNotContain("DISPLAY2", json);
        Assert.DoesNotContain("audio-tv-hdmi", json);
        Assert.Contains("eldenring.exe", json);
        Assert.Contains("EnableDlssSwap", json);
    }

    [Fact]
    public void ProfilePortability_ImportSkipsProtectedSanitizesEnumsAndPreservesLocalPaths()
    {
        List<GameProfile> target =
        [
            new GameProfile
            {
                Id = "existing-id",
                ExeName = "game.exe",
                DisplayName = "Old Name",
                ExePath = @"D:\MyGames\game.exe",
                TargetDisplayDeviceName = @"\\.\DISPLAY2",
                TargetAudioDeviceId = "my-headphones"
            }
        ];

        string json = """
        {
          "SchemaVersion": 1,
          "Profiles": [
            {
              "ExeName": "explorer.exe",
              "DisplayName": "Should Skip"
            },
            {
              "ExeName": "game.exe",
              "DisplayName": "Updated Game",
              "ExePath": "C:\\Untrusted\\game.exe",
              "CustomFsr4DllPath": "C:\\Untrusted\\evil.dll",
              "TargetDisplayDeviceName": "\\\\.\\DISPLAY9",
              "TargetAudioDeviceId": "other-audio",
              "CustomTargetFps": 999,
              "TargetFpsMode": 77,
              "SyncStrategy": 88,
              "PacingMode": 99,
              "Fsr4OverrideVariant": "CustomFile",
              "EnableDlssSwap": true
            },
            {
              "ExeName": "newgame.exe",
              "DisplayName": "New Game",
              "ExePath": "C:\\Untrusted\\newgame.exe",
              "CustomTargetFps": 5
            }
          ]
        }
        """;

        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, target);

        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, result.UpdatedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Single(result.Warnings);

        GameProfile updated = target.Single(p => p.ExeName == "game.exe");
        Assert.Equal("existing-id", updated.Id);
        Assert.Equal("Updated Game", updated.DisplayName);
        Assert.Equal(@"D:\MyGames\game.exe", updated.ExePath);
        Assert.Equal(@"\\.\DISPLAY2", updated.TargetDisplayDeviceName);
        Assert.Equal("my-headphones", updated.TargetAudioDeviceId);
        Assert.Equal(360, updated.CustomTargetFps);
        Assert.Equal(TargetFpsMode.Balanced40, updated.TargetFpsMode);
        Assert.Equal(SyncStrategy.FixedIntegerRefresh, updated.SyncStrategy);
        Assert.Equal(NativePacingMode.HybridWait, updated.PacingMode);
        Assert.Equal(Fsr4OverrideVariant.None, updated.Fsr4OverrideVariant);
        Assert.True(updated.EnableDlssSwap);

        GameProfile added = target.Single(p => p.ExeName == "newgame.exe");
        Assert.Equal(string.Empty, added.ExePath);
        Assert.Equal(15, added.CustomTargetFps);
        Assert.False(added.AutoApply);
    }

    [Fact]
    public void ProfilePortability_ImportDisablesAutoApplyForNewProfiles_AndPreservesExistingLocalAutoApply()
    {
        List<GameProfile> target =
        [
            new GameProfile { Id = "local-1", ExeName = "existing.exe", DisplayName = "Existing", AutoApply = false }
        ];

        const string json = """
        {
          "SchemaVersion": 1,
          "Profiles": [
            { "ExeName": "existing.exe", "DisplayName": "Existing", "AutoApply": true },
            { "ExeName": "shared.exe", "DisplayName": "Shared", "AutoApply": true }
          ]
        }
        """;

        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, target);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(1, result.UpdatedCount);
        Assert.False(target.Single(p => p.ExeName == "existing.exe").AutoApply);
        Assert.False(target.Single(p => p.ExeName == "shared.exe").AutoApply);
    }

    [Theory]
    [InlineData("""{ "SchemaVersion": 2, "Profiles": [ { "ExeName": "future.exe" } ] }""")]
    [InlineData("""{ "SchemaVersion": 0, "Profiles": [ { "ExeName": "zero.exe" } ] }""")]
    [InlineData("""{ "Profiles": [ { "ExeName": "missing_version.exe" } ] }""")]
    public void ProfilePortability_RejectsUnsupportedOrMissingSchemaVersionWithoutMutatingTarget(string json)
    {
        List<GameProfile> target =
        [
            new GameProfile { Id = "orig-id", ExeName = "keep.exe", DisplayName = "Keep" }
        ];

        Assert.Throws<InvalidDataException>(() => ProfilePortabilityService.ImportProfilesFromJson(json, target));
        Assert.Single(target);
        Assert.Equal("keep.exe", target[0].ExeName);
    }

    [Fact]
    public void ProfilePortability_LegacyRawArrayImportStillSupported()
    {
        List<GameProfile> target = [];
        string json = """[ { "ExeName": "legacy.exe", "DisplayName": "Legacy Game", "CustomTargetFps": 40 } ]""";

        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, target);
        Assert.Equal(1, result.ImportedCount);
        Assert.Single(target);
        Assert.Equal("legacy.exe", target[0].ExeName);
    }

    [Fact]
    public void ProfilePortability_RejectsOversizedPayloadAndTooManyProfiles()
    {
        List<GameProfile> target =
        [
            new GameProfile { Id = "orig-id", ExeName = "keep.exe", DisplayName = "Keep" }
        ];

        string oversizedJson = "{" + new string(' ', ProfilePortabilityService.MaxImportBytes) + "}";
        Assert.Throws<InvalidDataException>(() => ProfilePortabilityService.ImportProfilesFromJson(oversizedJson, target));

        var manyProfiles = Enumerable.Range(0, ProfilePortabilityService.MaxImportProfiles + 1)
            .Select(i => new GameProfile { ExeName = $"game{i}.exe", DisplayName = $"Game {i}" })
            .ToList();
        string tooManyJson = ProfilePortabilityService.ExportProfilesToJson(manyProfiles);
        Assert.Throws<InvalidDataException>(() => ProfilePortabilityService.ImportProfilesFromJson(tooManyJson, target));

        Assert.Single(target);
        Assert.Equal("keep.exe", target[0].ExeName);
    }

    [Fact]
    public void ProfilePortability_DeduplicatesExecutableEntriesWithinSingleImport()
    {
        List<GameProfile> target = [];
        string json = """
        {
          "SchemaVersion": 1,
          "Profiles": [
            { "ExeName": "dupe.exe", "DisplayName": "First Entry", "CustomTargetFps": 40 },
            { "ExeName": "DUPE.EXE", "DisplayName": "Second Entry", "CustomTargetFps": 60 }
          ]
        }
        """;

        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, target);
        Assert.Equal(1, result.ImportedCount);
        Assert.Equal(0, result.UpdatedCount);
        Assert.Equal(1, result.SkippedCount);
        Assert.Contains(result.Warnings, w => w.Contains("duplicate", StringComparison.OrdinalIgnoreCase));
        Assert.Single(target);
        Assert.Equal("First Entry", target[0].DisplayName);
        Assert.Equal(40, target[0].CustomTargetFps);
    }

    [Theory]
    [InlineData("\"hello\"")]
    [InlineData("123")]
    [InlineData("true")]
    public void ProfilePortability_RejectsInvalidRootJsonTypeWithoutMutatingTarget(string json)
    {
        List<GameProfile> target =
        [
            new GameProfile { Id = "orig-id", ExeName = "keep.exe", DisplayName = "Keep" }
        ];

        Assert.Throws<System.Text.Json.JsonException>(() => ProfilePortabilityService.ImportProfilesFromJson(json, target));
        Assert.Single(target);
        Assert.Equal("keep.exe", target[0].ExeName);
    }

    [Fact]
    public void LoadConfig_WhenLegacyUpscalerKeysPresent_CreatesOneTimeBackupAndPreservesSettings()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string backupPath = Path.Combine(_tempDir, LegacyConfigBackupHelper.LegacyUpscalerBackupFileName);
        const string originalJson = """
        {
          "Global": {
            "RestoreRefreshRateOnExit": true,
            "ShowAmdUpscalerTools": true,
            "OptiScalerLibraryDirectory": "C:\\Tools\\OptiScaler",
            "Fsr4OverrideLibraryDirectory": "C:\\Tools\\Fsr4",
            "DlssLibraryDirectory": "C:\\Tools\\Dlss",
            "PreferredFsr4GpuTier": "Rx6000"
          },
          "Profiles": [
            {
              "ExeName": "alanwake2.exe",
              "DisplayName": "Alan Wake 2",
              "TargetFpsMode": "Balanced40",
              "EnableFrameGenCoordination": true,
              "EnableOptiScaler": true,
              "EnableDlssSwap": false,
              "Fsr4OverrideVariant": "R2Exact",
              "CustomFsr4DllPath": "C:\\Mods\\custom.dll"
            }
          ]
        }
        """;
        File.WriteAllText(configPath, originalJson);

        var store = new ConfigStore(_tempDir);
        AppConfig loaded = store.LoadConfig();

        Assert.True(File.Exists(backupPath));
        Assert.Equal(originalJson, File.ReadAllText(backupPath));
        Assert.Single(loaded.Profiles);
        Assert.Equal("alanwake2.exe", loaded.Profiles[0].ExeName);
        Assert.Equal(TargetFpsMode.Balanced40, loaded.Profiles[0].TargetFpsMode);
        Assert.True(loaded.Profiles[0].EnableFrameGenCoordination);

        // Subsequent loads and saves must never overwrite the original one-time backup.
        loaded.Profiles[0].DisplayName = "Alan Wake 2 (Updated)";
        store.SaveConfig(loaded);
        _ = store.LoadConfig();
        Assert.Equal(originalJson, File.ReadAllText(backupPath));
    }

    [Fact]
    public void LoadConfig_WhenNoLegacyUpscalerKeysPresent_DoesNotCreateBackup()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        string backupPath = Path.Combine(_tempDir, LegacyConfigBackupHelper.LegacyUpscalerBackupFileName);
        File.WriteAllText(configPath, """
        {
          "Global": {
            "RestoreRefreshRateOnExit": true
          },
          "Profiles": [
            {
              "ExeName": "hades2.exe",
              "DisplayName": "Hades II",
              "EnableFrameGenCoordination": true
            }
          ]
        }
        """);

        var store = new ConfigStore(_tempDir);
        AppConfig loaded = store.LoadConfig();

        Assert.False(File.Exists(backupPath));
        Assert.Single(loaded.Profiles);
        Assert.True(loaded.Profiles[0].EnableFrameGenCoordination);
    }

    [Fact]
    public void LoadConfig_WithUnknownObsoleteUpscalerProperties_IgnoresUnknownKeysAndPreservesEnableFrameGenCoordination()
    {
        string configPath = Path.Combine(_tempDir, "config.json");
        File.WriteAllText(configPath, """
        {
          "Global": {
            "RestoreRefreshRateOnExit": true,
            "ObsoleteLegacyUpscalerFlag": true,
            "ObsoleteUpscalerCachePath": "C:\\Legacy\\Cache"
          },
          "Profiles": [
            {
              "ExeName": "returnal.exe",
              "DisplayName": "Returnal",
              "TargetFpsMode": "Balanced40",
              "EnableFrameGenCoordination": true,
              "ObsoleteRemovedOptiScalerSetting": "Enabled",
              "ObsoleteRemovedDlssVersion": "3.8.1"
            }
          ]
        }
        """);

        var store = new ConfigStore(_tempDir);
        AppConfig loaded = store.LoadConfig();

        Assert.Single(loaded.Profiles);
        Assert.Equal("returnal.exe", loaded.Profiles[0].ExeName);
        Assert.Equal(TargetFpsMode.Balanced40, loaded.Profiles[0].TargetFpsMode);
        Assert.True(loaded.Profiles[0].EnableFrameGenCoordination);
    }

    [Fact]
    public void ProfilePortability_ImportLegacyV170JsonWithObsoleteUpscalerProperties_PreservesEnableFrameGenCoordinationAndUnrelatedSettings()
    {
        List<GameProfile> target = [];
        const string json = """
        {
          "SchemaVersion": 1,
          "Profiles": [
            {
              "ExeName": "starfield.exe",
              "DisplayName": "Starfield",
              "TargetFpsMode": "Cinematic30",
              "SyncStrategy": "Vrr",
              "EnableFrameGenCoordination": true,
              "EnableSmartAutoTier": true,
              "EnableOptiScaler": true,
              "EnableDlssSwap": true,
              "Fsr4OverrideVariant": "R2Lossy",
              "CustomFsr4DllPath": "C:\\Legacy\\fsr4.dll",
              "FutureRemovedProperty": 42
            }
          ]
        }
        """;

        ProfileImportResult result = ProfilePortabilityService.ImportProfilesFromJson(json, target);

        Assert.Equal(1, result.ImportedCount);
        Assert.Single(target);
        GameProfile imported = target[0];
        Assert.Equal("starfield.exe", imported.ExeName);
        Assert.Equal(TargetFpsMode.Cinematic30, imported.TargetFpsMode);
        Assert.Equal(SyncStrategy.Vrr, imported.SyncStrategy);
        Assert.True(imported.EnableFrameGenCoordination);
        Assert.True(imported.EnableSmartAutoTier);
        Assert.Equal(string.Empty, imported.CustomFsr4DllPath);
    }
}
