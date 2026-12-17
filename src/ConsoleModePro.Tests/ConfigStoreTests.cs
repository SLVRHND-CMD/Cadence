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
}
