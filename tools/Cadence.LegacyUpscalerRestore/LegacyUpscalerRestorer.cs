using System.Security.Cryptography;
using System.Text.Json;

namespace Cadence.LegacyUpscalerRestore;

public sealed class LegacyUpscalerRestorer
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true
    };

    private static StringComparer PathComparer =>
        OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal;

    public LegacyRestoreReport InspectDryRun(string gameDirectory) =>
        RunInternal(gameDirectory, isDryRun: true, allowFileRemoval: false, keepBackups: true);

    public LegacyRestoreReport ExecuteRestore(
        string gameDirectory,
        bool allowFileRemoval,
        bool keepBackups = false) =>
        RunInternal(gameDirectory, isDryRun: false, allowFileRemoval: allowFileRemoval, keepBackups: keepBackups);

    private static LegacyRestoreReport RunInternal(
        string gameDirectory,
        bool isDryRun,
        bool allowFileRemoval,
        bool keepBackups)
    {
        var fileResults = new List<LegacyRestoreFileResult>();
        var warnings = new List<string>();

        if (string.IsNullOrWhiteSpace(gameDirectory) || !Directory.Exists(gameDirectory))
        {
            warnings.Add($"Game directory does not exist: '{gameDirectory}'.");
            return new LegacyRestoreReport(
                gameDirectory ?? string.Empty,
                string.Empty,
                isDryRun,
                LegacyRestoreOverallStatus.FailedOrNoChanges,
                fileResults,
                warnings);
        }

        string fullGameDir = Path.GetFullPath(gameDirectory);

        if (!SafePathValidator.TryResolveSafeGamePath(
                fullGameDir,
                LegacyManifestConstants.ManifestFileName,
                out string manifestPath,
                out string? manifestPathError))
        {
            warnings.Add(manifestPathError ?? "Manifest path failed safety validation.");
            return new LegacyRestoreReport(
                fullGameDir,
                Path.Combine(fullGameDir, LegacyManifestConstants.ManifestFileName),
                isDryRun,
                LegacyRestoreOverallStatus.UnsafeManifestPath,
                fileResults,
                warnings);
        }

        if (!File.Exists(manifestPath))
        {
            IReadOnlyList<string> orphaned = SafePathValidator.FindBackupFilesBounded(fullGameDir);
            if (orphaned.Count > 0)
            {
                warnings.Add(
                    $"No '{LegacyManifestConstants.ManifestFileName}' found, but {orphaned.Count} '{LegacyManifestConstants.BackupSuffix}' backup file(s) exist: {string.Join(", ", orphaned)}. Restore manually or verify game files in your launcher.");
            }
            else
            {
                warnings.Add($"No '{LegacyManifestConstants.ManifestFileName}' found in '{fullGameDir}'.");
            }

            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                isDryRun,
                LegacyRestoreOverallStatus.NoManifestFound,
                fileResults,
                warnings);
        }

        LegacyUpscalerManifest? manifest = TryLoadManifest(manifestPath, out string? manifestError);
        if (manifest is null || manifest.Files is null)
        {
            IReadOnlyList<string> intact = SafePathValidator.FindBackupFilesBounded(fullGameDir);
            string reason = string.IsNullOrWhiteSpace(manifestError) ? "invalid or truncated JSON" : manifestError;
            warnings.Add($"Manifest '{LegacyManifestConstants.ManifestFileName}' is malformed or unreadable: {reason}.");
            if (intact.Count > 0)
            {
                warnings.Add(
                    $"Preserved {intact.Count} '{LegacyManifestConstants.BackupSuffix}' backup file(s): {string.Join(", ", intact)}. Restore manually or verify game files in your launcher.");
            }

            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                isDryRun,
                LegacyRestoreOverallStatus.MalformedManifest,
                fileResults,
                warnings);
        }

        if (manifest.Files.Count == 0)
        {
            warnings.Add("Manifest contains zero file entries; manifest was preserved untouched.");
            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                isDryRun,
                LegacyRestoreOverallStatus.FailedOrNoChanges,
                fileResults,
                warnings);
        }

        var consumedBackups = new HashSet<string>(PathComparer);
        bool allClean = true;
        bool anyModified = false;

        // Process in reverse deployment order to mirror v1.7.0 restore semantics.
        for (int i = manifest.Files.Count - 1; i >= 0; i--)
        {
            LegacyManagedFileEntry? entry = manifest.Files[i];
            if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath))
            {
                allClean = false;
                fileResults.Add(new LegacyRestoreFileResult(
                    "(missing path)",
                    LegacyRestoreAction.Skip,
                    LegacyRestoreOutcome.Skipped,
                    "Malformed manifest entry: missing RelativePath."));
                continue;
            }

            LegacyRestoreFileResult result = ProcessEntry(
                fullGameDir,
                entry,
                isDryRun,
                allowFileRemoval,
                consumedBackups);

            fileResults.Add(result);

            if (result.Outcome is LegacyRestoreOutcome.Restored or LegacyRestoreOutcome.Removed)
            {
                anyModified = true;
            }
            else if (result.Outcome != LegacyRestoreOutcome.Planned)
            {
                allClean = false;
            }
        }

        if (isDryRun)
        {
            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                IsDryRun: true,
                LegacyRestoreOverallStatus.DryRunReady,
                fileResults,
                warnings);
        }

        if (!allClean)
        {
            warnings.Add(
                "One or more entries were skipped, failed, or already restored. All remaining .cmpro.orig backups and the manifest were preserved untouched.");

            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                IsDryRun: false,
                anyModified ? LegacyRestoreOverallStatus.PartiallyRestored : LegacyRestoreOverallStatus.FailedOrNoChanges,
                fileResults,
                warnings);
        }

        // All entries ended in Restored or Removed cleanly.
        if (!keepBackups)
        {
            foreach (string backupPath in consumedBackups)
            {
                try
                {
                    if (!SafePathValidator.IsReparsePointOrSymlink(backupPath) && File.Exists(backupPath))
                    {
                        File.Delete(backupPath);
                    }
                }
                catch (Exception ex)
                {
                    warnings.Add($"Could not delete consumed backup '{Path.GetRelativePath(fullGameDir, backupPath)}': {ex.Message}");
                    allClean = false;
                }
            }
        }
        else if (consumedBackups.Count > 0)
        {
            warnings.Add($"Preserved {consumedBackups.Count} backup file(s) as requested (--keep-backups).");
        }

        if (!allClean)
        {
            warnings.Add("Preserved manifest because one or more backup files could not be removed.");
            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                IsDryRun: false,
                LegacyRestoreOverallStatus.PartiallyRestored,
                fileResults,
                warnings);
        }

        try
        {
            if (!SafePathValidator.IsReparsePointOrSymlink(manifestPath) && File.Exists(manifestPath))
            {
                File.Delete(manifestPath);
            }
        }
        catch (Exception ex)
        {
            warnings.Add($"All files were restored, but could not remove '{LegacyManifestConstants.ManifestFileName}': {ex.Message}");
            return new LegacyRestoreReport(
                fullGameDir,
                manifestPath,
                IsDryRun: false,
                LegacyRestoreOverallStatus.PartiallyRestored,
                fileResults,
                warnings);
        }

        return new LegacyRestoreReport(
            fullGameDir,
            manifestPath,
            IsDryRun: false,
            LegacyRestoreOverallStatus.CompletedCleanly,
            fileResults,
            warnings);
    }

    private static LegacyRestoreFileResult ProcessEntry(
        string fullGameDir,
        LegacyManagedFileEntry entry,
        bool isDryRun,
        bool allowFileRemoval,
        HashSet<string> consumedBackups)
    {
        if (!SafePathValidator.TryResolveSafeGamePath(
                fullGameDir,
                entry.RelativePath,
                out string targetPath,
                out string? targetError))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                targetError ?? "Unsafe target path outside game folder.");
        }

        try
        {
            return entry.HadOriginal
                ? ProcessRestoreFromBackup(fullGameDir, entry, targetPath, isDryRun, consumedBackups)
                : ProcessRemoveDeployedFile(entry, targetPath, isDryRun, allowFileRemoval);
        }
        catch (Exception ex)
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Failed,
                $"I/O error: {ex.Message}");
        }
    }

    private static LegacyRestoreFileResult ProcessRestoreFromBackup(
        string fullGameDir,
        LegacyManagedFileEntry entry,
        string targetPath,
        bool isDryRun,
        HashSet<string> consumedBackups)
    {
        if (string.IsNullOrWhiteSpace(entry.BackupRelativePath) ||
            string.IsNullOrWhiteSpace(entry.OriginalSha256) ||
            string.IsNullOrWhiteSpace(entry.DeployedSha256))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "Manifest entry missing required backup path or SHA-256 hash; refusing to guess.");
        }

        if (!SafePathValidator.TryResolveSafeGamePath(
                fullGameDir,
                entry.BackupRelativePath,
                out string backupPath,
                out string? backupError))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                backupError ?? "Unsafe backup path outside game folder.");
        }

        if (!File.Exists(backupPath))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                $"Backup file is missing: '{entry.BackupRelativePath}'.");
        }

        string backupSha = ComputeSha256Hex(backupPath);
        if (!string.Equals(backupSha, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "Backup SHA-256 mismatch — backup may be corrupt or modified.");
        }

        if (!File.Exists(targetPath))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "Deployed file is missing; verify game files or restore backup manually.");
        }

        string targetSha = ComputeSha256Hex(targetPath);
        if (string.Equals(targetSha, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase) &&
            !string.Equals(targetSha, entry.DeployedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.AlreadyRestored,
                "Target file already matches original SHA-256; skipped and backup preserved.");
        }

        if (!string.Equals(targetSha, entry.DeployedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "Target file was modified after Cadence deployment (SHA-256 mismatch); refusing to overwrite.");
        }

        if (isDryRun)
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.RestoreFromBackup,
                LegacyRestoreOutcome.Planned,
                $"Verified backup '{entry.BackupRelativePath}' matches OriginalSha256; target matches DeployedSha256.");
        }

        string tempPath = $"{targetPath}.cadence-restore-{Guid.NewGuid():N}.tmp";
        if (SafePathValidator.IsReparsePointOrSymlink(tempPath))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.RestoreFromBackup,
                LegacyRestoreOutcome.Failed,
                "Blocked unsafe symlink or reparse point at temporary restore path.");
        }

        try
        {
            File.Copy(backupPath, tempPath, overwrite: false);
            string tempSha = ComputeSha256Hex(tempPath);
            if (!string.Equals(tempSha, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteNonSymlink(tempPath);
                return new LegacyRestoreFileResult(
                    entry.RelativePath,
                    LegacyRestoreAction.RestoreFromBackup,
                    LegacyRestoreOutcome.Failed,
                    "Copied restore temp file failed SHA-256 verification; target left unchanged.");
            }

            File.Move(tempPath, targetPath, overwrite: true);
            consumedBackups.Add(backupPath);
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.RestoreFromBackup,
                LegacyRestoreOutcome.Restored,
                $"Restored from verified backup '{entry.BackupRelativePath}'.");
        }
        catch
        {
            TryDeleteNonSymlink(tempPath);
            throw;
        }
    }

    private static LegacyRestoreFileResult ProcessRemoveDeployedFile(
        LegacyManagedFileEntry entry,
        string targetPath,
        bool isDryRun,
        bool allowFileRemoval)
    {
        if (string.IsNullOrWhiteSpace(entry.DeployedSha256))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "Manifest entry missing DeployedSha256; refusing to remove unknown file.");
        }

        if (!File.Exists(targetPath))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.AlreadyRestored,
                "Deployed file is already absent.");
        }

        string targetSha = ComputeSha256Hex(targetPath);
        if (!string.Equals(targetSha, entry.DeployedSha256, StringComparison.OrdinalIgnoreCase))
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.Skip,
                LegacyRestoreOutcome.Skipped,
                "File was modified after Cadence deployment (SHA-256 mismatch); preserved.");
        }

        if (isDryRun)
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.RemoveDeployedFile,
                LegacyRestoreOutcome.Planned,
                "Matches DeployedSha256 (HadOriginal=false); eligible for removal with explicit confirmation.");
        }

        if (!allowFileRemoval)
        {
            return new LegacyRestoreFileResult(
                entry.RelativePath,
                LegacyRestoreAction.RemoveDeployedFile,
                LegacyRestoreOutcome.Skipped,
                "Removal requires explicit confirmation (--confirm-remove or interactive confirmation).");
        }

        File.Delete(targetPath);
        return new LegacyRestoreFileResult(
            entry.RelativePath,
            LegacyRestoreAction.RemoveDeployedFile,
            LegacyRestoreOutcome.Removed,
            "Removed verified Cadence-deployed file (HadOriginal=false).");
    }

    private static LegacyUpscalerManifest? TryLoadManifest(string manifestPath, out string? error)
    {
        error = null;
        try
        {
            string json = File.ReadAllText(manifestPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "file is empty";
                return null;
            }

            LegacyUpscalerManifest? manifest = JsonSerializer.Deserialize<LegacyUpscalerManifest>(json, JsonOptions);
            if (manifest is null || manifest.Files is null)
            {
                error = "manifest payload is missing file entries";
                return null;
            }

            return manifest;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }

    internal static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static void TryDeleteNonSymlink(string path)
    {
        try
        {
            if (!SafePathValidator.IsReparsePointOrSymlink(path) && File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Best-effort temp cleanup.
        }
    }
}
