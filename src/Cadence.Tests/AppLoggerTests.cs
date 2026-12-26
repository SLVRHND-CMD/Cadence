using System;
using System.IO;
using System.Linq;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class AppLoggerTests : IDisposable
{
    private readonly string _tempDir;

    public AppLoggerTests()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), $"cadence-log-{Guid.NewGuid():N}");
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
            // Ignore transient file lock cleanup issues in temp test directory.
        }
    }

    [Fact]
    public void Log_WritesLogFileAndRaisesEntryLogged()
    {
        var logger = new AppLogger(_tempDir, retentionDays: 7, maxRecentEntries: 50);
        LogEntry? observed = null;
        logger.EntryLogged += (_, entry) => observed = entry;

        logger.Log(LogLevel.Info, "VRR", "Primary monitor switched to 120 Hz");

        Assert.NotNull(observed);
        Assert.Equal(LogLevel.Info, observed!.Level);
        Assert.Equal("VRR", observed.Category);
        Assert.Equal("Primary monitor switched to 120 Hz", observed.Message);

        Assert.True(File.Exists(logger.CurrentLogFilePath));
        string fileContents = File.ReadAllText(logger.CurrentLogFilePath);
        Assert.Contains("[INFO] [VRR] Primary monitor switched to 120 Hz", fileContents, StringComparison.Ordinal);

        var recent = logger.GetRecentEntries();
        Assert.Single(recent);
        Assert.Equal(observed.Message, recent[0].Message);
    }

    [Fact]
    public void Log_CapsRecentEntriesAtMaxRecentEntries()
    {
        var logger = new AppLogger(_tempDir, retentionDays: 7, maxRecentEntries: 10);

        for (int i = 0; i < 15; i++)
        {
            logger.Log(LogLevel.Warn, "Pacer", $"Entry {i}");
        }

        var recent = logger.GetRecentEntries();
        Assert.Equal(10, recent.Count);
        Assert.Equal(
            Enumerable.Range(5, 10).Select(i => $"Entry {i}").ToArray(),
            recent.Select(e => e.Message).ToArray());
    }

    [Fact]
    public void CleanupOldLogs_DeletesExpiredLogsWhileKeepingRecentAndUnrelatedFiles()
    {
        DateTime expiredTimestamp = DateTime.UtcNow.AddDays(-20);
        DateTime recentTimestamp = DateTime.UtcNow.AddDays(-2);

        string expiredLog = Path.Combine(
            _tempDir,
            $"cadence-{DateOnly.FromDateTime(DateTime.Now.AddDays(-20)):yyyy-MM-dd}.log");
        string expiredLegacyLog = Path.Combine(
            _tempDir,
            $"consolemode-{DateOnly.FromDateTime(DateTime.Now.AddDays(-20)):yyyy-MM-dd}.log");
        string recentLog = Path.Combine(
            _tempDir,
            $"cadence-{DateOnly.FromDateTime(DateTime.Now.AddDays(-2)):yyyy-MM-dd}.log");
        string recentLegacyLog = Path.Combine(
            _tempDir,
            $"consolemode-{DateOnly.FromDateTime(DateTime.Now.AddDays(-2)):yyyy-MM-dd}.log");
        string unrelatedFile = Path.Combine(_tempDir, "notes.txt");

        File.WriteAllText(expiredLog, "old entry");
        File.SetCreationTimeUtc(expiredLog, expiredTimestamp);
        File.SetLastWriteTimeUtc(expiredLog, expiredTimestamp);

        File.WriteAllText(expiredLegacyLog, "old legacy entry");
        File.SetCreationTimeUtc(expiredLegacyLog, expiredTimestamp);
        File.SetLastWriteTimeUtc(expiredLegacyLog, expiredTimestamp);

        File.WriteAllText(recentLog, "recent entry");
        File.SetCreationTimeUtc(recentLog, recentTimestamp);
        File.SetLastWriteTimeUtc(recentLog, recentTimestamp);

        File.WriteAllText(recentLegacyLog, "recent legacy entry");
        File.SetCreationTimeUtc(recentLegacyLog, recentTimestamp);
        File.SetLastWriteTimeUtc(recentLegacyLog, recentTimestamp);

        File.WriteAllText(unrelatedFile, "keep me");
        File.SetCreationTimeUtc(unrelatedFile, expiredTimestamp);
        File.SetLastWriteTimeUtc(unrelatedFile, expiredTimestamp);

        var logger = new AppLogger(_tempDir, retentionDays: 7, maxRecentEntries: 20);
        logger.Log(LogLevel.Info, "Startup", "Retention check");

        Assert.False(File.Exists(expiredLog));
        Assert.False(File.Exists(expiredLegacyLog));
        Assert.True(File.Exists(recentLog));
        Assert.True(File.Exists(recentLegacyLog));
        Assert.True(File.Exists(unrelatedFile));
    }
}
