using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using Cadence.LegacyUpscalerRestore;
using Xunit;

namespace Cadence.LegacyUpscalerRestore.Tests;

public sealed class LegacyUpscalerRestorerTests : IDisposable
{
    private readonly string _tempRoot;
    private readonly string _gameDir;
    private readonly LegacyUpscalerRestorer _restorer = new();

    public LegacyUpscalerRestorerTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cadence-legacy-restore-{Guid.NewGuid():N}");
        _gameDir = Path.Combine(_tempRoot, "Game");
        Directory.CreateDirectory(_gameDir);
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
            // Best-effort temp cleanup.
        }
    }

    private static string Sha256Of(string content) =>
        Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(content)));

    private void WriteManifest(object manifestObj)
    {
        string json = JsonSerializer.Serialize(manifestObj, new JsonSerializerOptions { WriteIndented = true });
        File.WriteAllText(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName), json);
    }

    private string WriteGameFile(string relativePath, string content)
    {
        string normalized = relativePath.Replace('\\', Path.DirectorySeparatorChar).Replace('/', Path.DirectorySeparatorChar);
        string full = Path.Combine(_gameDir, normalized);
        string? dir = Path.GetDirectoryName(full);
        if (!string.IsNullOrEmpty(dir))
        {
            Directory.CreateDirectory(dir);
        }
        File.WriteAllText(full, content);
        return full;
    }

    [Fact]
    public void DryRun_ValidManifest_ReportsPlanWithoutModifyingFiles()
    {
        string origContent = "ORIGINAL-DXGI";
        string deployedContent = "OPTISCALER-DXGI";
        string iniContent = "[Upscalers]\nDx12Upscaler=fsr31";

        string targetPath = WriteGameFile("dxgi.dll", deployedContent);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", origContent);
        string iniPath = WriteGameFile("OptiScaler.ini", iniContent);

        WriteManifest(new
        {
            Version = 1,
            OptiScalerDeployed = true,
            OverrideVariant = "R2Exact",
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                },
                new
                {
                    RelativePath = "OptiScaler.ini",
                    DeployedSha256 = Sha256Of(iniContent),
                    HadOriginal = false,
                    BackupRelativePath = "",
                    OriginalSha256 = ""
                }
            }
        });

        LegacyRestoreReport report = _restorer.InspectDryRun(_gameDir);

        Assert.True(report.IsDryRun);
        Assert.Equal(LegacyRestoreOverallStatus.DryRunReady, report.Status);
        Assert.Equal(2, report.Files.Count);
        Assert.Contains(report.Files, f => f.RelativePath == "dxgi.dll" && f.PlannedAction == LegacyRestoreAction.RestoreFromBackup && f.Outcome == LegacyRestoreOutcome.Planned);
        Assert.Contains(report.Files, f => f.RelativePath == "OptiScaler.ini" && f.PlannedAction == LegacyRestoreAction.RemoveDeployedFile && f.Outcome == LegacyRestoreOutcome.Planned);

        // Verify nothing was touched.
        Assert.Equal(deployedContent, File.ReadAllText(targetPath));
        Assert.Equal(origContent, File.ReadAllText(backupPath));
        Assert.Equal(iniContent, File.ReadAllText(iniPath));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_FullValidManifest_RestoresOriginalRemovesDeployedAndCleansManifest()
    {
        string origContent = "ORIGINAL-DXGI";
        string deployedContent = "OPTISCALER-DXGI";
        string iniContent = "GENERATED-INI";

        string targetPath = WriteGameFile("dxgi.dll", deployedContent);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", origContent);
        string iniPath = WriteGameFile("OptiScaler.ini", iniContent);

        WriteManifest(new
        {
            Version = 1,
            OptiScalerDeployed = true,
            OverrideVariant = 0, // integer enum representation must also parse cleanly
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                },
                new
                {
                    RelativePath = "OptiScaler.ini",
                    DeployedSha256 = Sha256Of(iniContent),
                    HadOriginal = false,
                    BackupRelativePath = "",
                    OriginalSha256 = ""
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.False(report.IsDryRun);
        Assert.Equal(LegacyRestoreOverallStatus.CompletedCleanly, report.Status);
        Assert.Equal(origContent, File.ReadAllText(targetPath));
        Assert.False(File.Exists(iniPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_HadOriginalFalseWithoutConfirmation_SkipsRemovalAndPreservesBackupsAndManifest()
    {
        string origContent = "ORIGINAL-DXGI";
        string deployedContent = "OPTISCALER-DXGI";
        string iniContent = "GENERATED-INI";

        string targetPath = WriteGameFile("dxgi.dll", deployedContent);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", origContent);
        string iniPath = WriteGameFile("OptiScaler.ini", iniContent);

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                },
                new
                {
                    RelativePath = "OptiScaler.ini",
                    DeployedSha256 = Sha256Of(iniContent),
                    HadOriginal = false,
                    BackupRelativePath = "",
                    OriginalSha256 = ""
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: false);

        Assert.Equal(LegacyRestoreOverallStatus.PartiallyRestored, report.Status);
        Assert.Equal(origContent, File.ReadAllText(targetPath));
        Assert.True(File.Exists(iniPath));
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
        Assert.Contains(report.Files, f => f.RelativePath == "OptiScaler.ini" && f.Outcome == LegacyRestoreOutcome.Skipped);
    }

    [Fact]
    public void ExecuteRestore_UserModifiedDeployedFile_SkipsAndPreservesBackupsAndManifest()
    {
        string origContent = "ORIGINAL-DXGI";
        string deployedContent = "OPTISCALER-DXGI";
        string userModifiedDxgi = "USER-UPDATED-DXGI";
        string deployedIni = "GENERATED-INI";
        string userModifiedIni = "USER-EDITED-INI";

        string dxgiPath = WriteGameFile("dxgi.dll", userModifiedDxgi);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", origContent);
        string iniPath = WriteGameFile("OptiScaler.ini", userModifiedIni);

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                },
                new
                {
                    RelativePath = "OptiScaler.ini",
                    DeployedSha256 = Sha256Of(deployedIni),
                    HadOriginal = false,
                    BackupRelativePath = "",
                    OriginalSha256 = ""
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.FailedOrNoChanges, report.Status);
        Assert.All(report.Files, f => Assert.Equal(LegacyRestoreOutcome.Skipped, f.Outcome));
        Assert.Equal(userModifiedDxgi, File.ReadAllText(dxgiPath));
        Assert.Equal(userModifiedIni, File.ReadAllText(iniPath));
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_MissingBackup_SkipsAndPreservesManifestAndOtherBackups()
    {
        string origA = "ORIG-A";
        string deployedA = "DEP-A";
        string origB = "ORIG-B";
        string deployedB = "DEP-B";

        string pathA = WriteGameFile("a.dll", deployedA);
        string backupA = WriteGameFile("a.dll.cmpro.orig", origA);
        WriteGameFile("b.dll", deployedB);
        // intentionally omit b.dll.cmpro.orig

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "a.dll",
                    DeployedSha256 = Sha256Of(deployedA),
                    HadOriginal = true,
                    BackupRelativePath = "a.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origA)
                },
                new
                {
                    RelativePath = "b.dll",
                    DeployedSha256 = Sha256Of(deployedB),
                    HadOriginal = true,
                    BackupRelativePath = "b.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origB)
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.PartiallyRestored, report.Status);
        Assert.Equal(origA, File.ReadAllText(pathA));
        Assert.True(File.Exists(backupA));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
        Assert.Contains(report.Files, f => f.RelativePath == "b.dll" && f.Outcome == LegacyRestoreOutcome.Skipped);
    }

    [Fact]
    public void ExecuteRestore_CorruptBackupHashMismatch_SkipsAndPreservesAllFiles()
    {
        string origContent = "ORIGINAL-DXGI";
        string corruptBackup = "CORRUPT-BACKUP";
        string deployedContent = "OPTISCALER-DXGI";

        string targetPath = WriteGameFile("dxgi.dll", deployedContent);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", corruptBackup);

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.FailedOrNoChanges, report.Status);
        Assert.Equal(deployedContent, File.ReadAllText(targetPath));
        Assert.Equal(corruptBackup, File.ReadAllText(backupPath));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
        Assert.Contains(report.Files, f => f.Reason.Contains("Backup SHA-256 mismatch", StringComparison.OrdinalIgnoreCase));
    }

    [Theory]
    [InlineData("")]
    [InlineData("{ not valid json")]
    [InlineData("{\"Version\": 1}")]
    public void ExecuteRestore_MalformedOrEmptyManifest_ReportsErrorAndPreservesBackups(string rawManifest)
    {
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", "ORIGINAL-DXGI");
        string manifestPath = Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName);
        File.WriteAllText(manifestPath, rawManifest);

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.MalformedManifest, report.Status);
        Assert.True(File.Exists(backupPath));
        Assert.True(File.Exists(manifestPath));
        Assert.Contains(report.Warnings, w => w.Contains("dxgi.dll.cmpro.orig", StringComparison.OrdinalIgnoreCase));
    }

    [Fact]
    public void ExecuteRestore_PathTraversalAndRootedAndAdsPaths_BlockedWithoutTouchingExternalFiles()
    {
        string outsideFile = Path.Combine(_tempRoot, "outside.dll");
        File.WriteAllText(outsideFile, "OUTSIDE-DATA");
        string outsideBackup = Path.Combine(_tempRoot, "outside.dll.cmpro.orig");
        File.WriteAllText(outsideBackup, "OUTSIDE-ORIG");

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "../outside.dll",
                    DeployedSha256 = Sha256Of("OUTSIDE-DATA"),
                    HadOriginal = true,
                    BackupRelativePath = "../outside.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of("OUTSIDE-ORIG")
                },
                new
                {
                    RelativePath = @"C:\Windows\System32\foo.dll",
                    DeployedSha256 = Sha256Of("X"),
                    HadOriginal = false
                },
                new
                {
                    RelativePath = "/etc/passwd",
                    DeployedSha256 = Sha256Of("X"),
                    HadOriginal = false
                },
                new
                {
                    RelativePath = "dxgi.dll:ads",
                    DeployedSha256 = Sha256Of("X"),
                    HadOriginal = false
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.FailedOrNoChanges, report.Status);
        Assert.Equal(4, report.Files.Count);
        Assert.All(report.Files, f => Assert.Equal(LegacyRestoreOutcome.Skipped, f.Outcome));
        Assert.Equal("OUTSIDE-DATA", File.ReadAllText(outsideFile));
        Assert.Equal("OUTSIDE-ORIG", File.ReadAllText(outsideBackup));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_SymlinkTargetOrBackupOrManifest_BlockedWithoutModifyingLinkTarget()
    {
        string outsideTarget = Path.Combine(_tempRoot, "external-target.dll");
        File.WriteAllText(outsideTarget, "EXTERNAL-TARGET");
        string outsideBackup = Path.Combine(_tempRoot, "external-backup.orig");
        File.WriteAllText(outsideBackup, "EXTERNAL-ORIG");

        // 1. Symlinked manifest inside game dir
        string manifestSymlinkDir = Path.Combine(_tempRoot, "GameManifestLink");
        Directory.CreateDirectory(manifestSymlinkDir);
        string realManifest = Path.Combine(_tempRoot, "real-manifest.json");
        File.WriteAllText(realManifest, "{}");
        string linkedManifest = Path.Combine(manifestSymlinkDir, LegacyManifestConstants.ManifestFileName);
        if (!TryCreateFileSymlink(linkedManifest, realManifest))
        {
            return; // Environment does not permit symlinks.
        }

        LegacyRestoreReport manifestReport = _restorer.ExecuteRestore(manifestSymlinkDir, allowFileRemoval: true);
        Assert.Equal(LegacyRestoreOverallStatus.UnsafeManifestPath, manifestReport.Status);

        // 2. Symlinked target and backup inside game dir
        string targetLink = Path.Combine(_gameDir, "dxgi.dll");
        string backupLink = Path.Combine(_gameDir, "dxgi.dll.cmpro.orig");
        Assert.True(TryCreateFileSymlink(targetLink, outsideTarget));
        Assert.True(TryCreateFileSymlink(backupLink, outsideBackup));

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of("EXTERNAL-TARGET"),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of("EXTERNAL-ORIG")
                }
            }
        });

        LegacyRestoreReport targetReport = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);
        Assert.Equal(LegacyRestoreOverallStatus.FailedOrNoChanges, targetReport.Status);
        Assert.All(targetReport.Files, f => Assert.Equal(LegacyRestoreOutcome.Skipped, f.Outcome));
        Assert.Equal("EXTERNAL-TARGET", File.ReadAllText(outsideTarget));
        Assert.Equal("EXTERNAL-ORIG", File.ReadAllText(outsideBackup));

        // 3. Symlinked parent directory ABOVE gameRoot must still work cleanly.
        string realLibraryGameDir = Path.Combine(_tempRoot, "RealLib", "MyGame");
        Directory.CreateDirectory(realLibraryGameDir);
        string linkParent = Path.Combine(_tempRoot, "LinkedLib");
        if (TryCreateDirectorySymlink(linkParent, Path.Combine(_tempRoot, "RealLib")))
        {
            string throughParentGameDir = Path.Combine(linkParent, "MyGame");
            string orig = "ORIG-LIB";
            string dep = "DEP-LIB";
            File.WriteAllText(Path.Combine(realLibraryGameDir, "dxgi.dll"), dep);
            File.WriteAllText(Path.Combine(realLibraryGameDir, "dxgi.dll.cmpro.orig"), orig);
            string manifestJson = JsonSerializer.Serialize(new
            {
                Version = 1,
                Files = new object[]
                {
                    new
                    {
                        RelativePath = "dxgi.dll",
                        DeployedSha256 = Sha256Of(dep),
                        HadOriginal = true,
                        BackupRelativePath = "dxgi.dll.cmpro.orig",
                        OriginalSha256 = Sha256Of(orig)
                    }
                }
            });
            File.WriteAllText(Path.Combine(realLibraryGameDir, LegacyManifestConstants.ManifestFileName), manifestJson);

            LegacyRestoreReport libReport = _restorer.ExecuteRestore(throughParentGameDir, allowFileRemoval: true);
            Assert.Equal(LegacyRestoreOverallStatus.CompletedCleanly, libReport.Status);
            Assert.Equal(orig, File.ReadAllText(Path.Combine(realLibraryGameDir, "dxgi.dll")));
        }
    }

    [Fact]
    public void ExecuteRestore_PartialRestoreFollowedByRepeatedAttempt_HandlesAlreadyRestoredSafelyAndPreservesBackups()
    {
        string orig1 = "ORIG-1";
        string dep1 = "DEP-1";
        string orig2 = "ORIG-2";
        string dep2 = "DEP-2";
        string userMod2 = "USER-MOD-2";

        string file1 = WriteGameFile("one.dll", dep1);
        string backup1 = WriteGameFile("one.dll.cmpro.orig", orig1);
        string file2 = WriteGameFile("two.dll", userMod2);
        string backup2 = WriteGameFile("two.dll.cmpro.orig", orig2);

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "one.dll",
                    DeployedSha256 = Sha256Of(dep1),
                    HadOriginal = true,
                    BackupRelativePath = "one.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(orig1)
                },
                new
                {
                    RelativePath = "two.dll",
                    DeployedSha256 = Sha256Of(dep2),
                    HadOriginal = true,
                    BackupRelativePath = "two.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(orig2)
                }
            }
        });

        LegacyRestoreReport first = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);
        Assert.Equal(LegacyRestoreOverallStatus.PartiallyRestored, first.Status);
        Assert.Equal(orig1, File.ReadAllText(file1));
        Assert.Equal(userMod2, File.ReadAllText(file2));
        Assert.True(File.Exists(backup1));
        Assert.True(File.Exists(backup2));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));

        LegacyRestoreReport second = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);
        Assert.Equal(LegacyRestoreOverallStatus.FailedOrNoChanges, second.Status);
        Assert.Contains(second.Files, f => f.RelativePath == "one.dll" && f.Outcome == LegacyRestoreOutcome.AlreadyRestored);
        Assert.Contains(second.Files, f => f.RelativePath == "two.dll" && f.Outcome == LegacyRestoreOutcome.Skipped);
        Assert.Equal(orig1, File.ReadAllText(file1));
        Assert.Equal(userMod2, File.ReadAllText(file2));
        Assert.True(File.Exists(backup1));
        Assert.True(File.Exists(backup2));
        Assert.True(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_KeepBackupsFlag_PreservesBackupFilesOnCleanRestore()
    {
        string origContent = "ORIGINAL-DXGI";
        string deployedContent = "OPTISCALER-DXGI";

        string targetPath = WriteGameFile("dxgi.dll", deployedContent);
        string backupPath = WriteGameFile("dxgi.dll.cmpro.orig", origContent);

        WriteManifest(new
        {
            Version = 1,
            Files = new object[]
            {
                new
                {
                    RelativePath = "dxgi.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = "dxgi.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true, keepBackups: true);

        Assert.Equal(LegacyRestoreOverallStatus.CompletedCleanly, report.Status);
        Assert.Equal(origContent, File.ReadAllText(targetPath));
        Assert.True(File.Exists(backupPath));
        Assert.False(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    [Fact]
    public void ExecuteRestore_WindowsBackslashSubdirectoryInManifest_ResolvesSafelyCrossPlatform()
    {
        string origContent = "ORIG-DLSS";
        string deployedContent = "SWAPPED-DLSS";

        string targetPath = WriteGameFile("Engine/Binaries/nvngx_dlss.dll", deployedContent);
        string backupPath = WriteGameFile("Engine/Binaries/nvngx_dlss.dll.cmpro.orig", origContent);

        WriteManifest(new
        {
            Version = 1,
            DlssDeployed = true,
            Files = new object[]
            {
                new
                {
                    RelativePath = @"Engine\Binaries\nvngx_dlss.dll",
                    DeployedSha256 = Sha256Of(deployedContent),
                    HadOriginal = true,
                    BackupRelativePath = @"Engine\Binaries\nvngx_dlss.dll.cmpro.orig",
                    OriginalSha256 = Sha256Of(origContent)
                }
            }
        });

        LegacyRestoreReport report = _restorer.ExecuteRestore(_gameDir, allowFileRemoval: true);

        Assert.Equal(LegacyRestoreOverallStatus.CompletedCleanly, report.Status);
        Assert.Equal(origContent, File.ReadAllText(targetPath));
        Assert.False(File.Exists(backupPath));
        Assert.False(File.Exists(Path.Combine(_gameDir, LegacyManifestConstants.ManifestFileName)));
    }

    private static bool TryCreateFileSymlink(string linkPath, string targetPath)
    {
        try
        {
            File.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }

    private static bool TryCreateDirectorySymlink(string linkPath, string targetPath)
    {
        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
        catch (IOException)
        {
            return false;
        }
    }
}
