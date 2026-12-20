using System.IO;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using Xunit;

namespace ConsoleModePro.Tests;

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
}
