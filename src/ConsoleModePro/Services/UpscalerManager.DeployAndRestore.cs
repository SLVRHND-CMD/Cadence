using System.IO;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerManager
{
    public UpscalerActionResult ApplyToGame(GameProfile profile, GlobalSettings global)
    {
        if (profile is null)
        {
            return new UpscalerActionResult(false, "Select a game profile first.");
        }

        string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
        if (NativeEngineService.CheckProtectedExecutable(exeName) ||
            (!string.IsNullOrWhiteSpace(profile.ExePath) &&
             NativeEngineService.CheckProtectedExecutable(Path.GetFileName(profile.ExePath))))
        {
            return new UpscalerActionResult(false, $"Blocked: '{exeName}' cannot be modified.");
        }

        string? gameDir = GetValidGameDirectory(profile);
        if (string.IsNullOrEmpty(gameDir))
        {
            return new UpscalerActionResult(false, "Locate the game's .exe first before applying FSR 4 files.");
        }

        if (!profile.EnableOptiScaler && !profile.EnableDlssSwap && profile.Fsr4OverrideVariant == Fsr4OverrideVariant.None)
        {
            return new UpscalerActionResult(false, "Turn on OptiScaler, NVIDIA DLSS swap, or select an FSR 4 speed profile first.");
        }

        GameUpscalerInspection inspection = InspectGame(profile);
        if (inspection.DetectedAntiCheatFiles.Count > 0)
        {
            string sample = string.Join(", ", inspection.DetectedAntiCheatFiles.Take(2));
            return new UpscalerActionResult(
                false,
                $"Blocked: anti-cheat files were found in this game folder ({sample}). Only use upscaler DLL mods in offline or single-player games.");
        }

        // Pre-flight validation: verify all required and present optional source files exist and are non-empty
        // BEFORE modifying any file or restoring backups in the game directory.
        string? optiSourceDir = null;
        string? optiMainSourceFile = null;
        List<(string FileName, string SourcePath)> optiOptionalSources = [];
        if (profile.EnableOptiScaler)
        {
            if (string.IsNullOrWhiteSpace(global.OptiScalerLibraryDirectory) ||
                !Directory.Exists(global.OptiScalerLibraryDirectory))
            {
                return new UpscalerActionResult(false, "Choose your downloaded OptiScaler folder first.");
            }

            (string? resolvedOptiDir, string? mainFile) = ResolveOptiScalerSource(global.OptiScalerLibraryDirectory);
            optiSourceDir = resolvedOptiDir;
            optiMainSourceFile = mainFile;
            if (optiSourceDir is null || optiMainSourceFile is null)
            {
                return new UpscalerActionResult(
                    false,
                    $"Could not find OptiScaler.dll (or dxgi.dll) in '{global.OptiScalerLibraryDirectory}'.");
            }

            string? mainValidationError = ValidateSourceFile(optiMainSourceFile, "OptiScaler DLL");
            if (mainValidationError is not null)
            {
                return new UpscalerActionResult(false, mainValidationError);
            }

            foreach (string optionalFile in OptionalOptiScalerFiles)
            {
                string src = Path.Combine(optiSourceDir, optionalFile);
                if (File.Exists(src))
                {
                    string? optionalValidationError = ValidateSourceFile(src, $"OptiScaler companion '{optionalFile}'");
                    if (optionalValidationError is not null)
                    {
                        return new UpscalerActionResult(false, optionalValidationError);
                    }
                    optiOptionalSources.Add((optionalFile, src));
                }
            }
        }

        string? overrideDllSource = null;
        if (profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None)
        {
            overrideDllSource = ResolveOverrideDllPath(profile, global);
            if (string.IsNullOrEmpty(overrideDllSource))
            {
                return new UpscalerActionResult(
                    false,
                    profile.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile
                        ? "Custom FSR 4 DLL file was not found."
                        : "Could not find matching RX 6000 shader override DLL in your FSR 4 Overrides folder.");
            }

            string? overrideValidationError = ValidateSourceFile(overrideDllSource, "FSR 4 override DLL");
            if (overrideValidationError is not null)
            {
                return new UpscalerActionResult(false, overrideValidationError);
            }
        }

        List<(string SourcePath, string TargetRelativePath)> dlssSwaps = [];
        if (profile.EnableDlssSwap)
        {
            if (string.IsNullOrWhiteSpace(global.DlssLibraryDirectory) ||
                !Directory.Exists(global.DlssLibraryDirectory))
            {
                return new UpscalerActionResult(false, "Choose your local NVIDIA DLSS library folder first.");
            }

            IReadOnlyList<DlssDllInfo> gameDlss = inspection.DetectedDlssDlls ?? [];
            foreach (DlssDllInfo gameDll in gameDlss)
            {
                string candidate = Path.Combine(global.DlssLibraryDirectory, gameDll.FileName);
                if (!File.Exists(candidate))
                {
                    continue;
                }

                string? dlssValidationError = ValidateSourceFile(candidate, $"NVIDIA DLSS DLL '{gameDll.FileName}'");
                if (dlssValidationError is not null)
                {
                    return new UpscalerActionResult(false, dlssValidationError);
                }

                dlssSwaps.Add((candidate, gameDll.RelativePath));
            }

            if (dlssSwaps.Count == 0)
            {
                string gameList = gameDlss.Count > 0
                    ? string.Join(", ", gameDlss.Select(d => d.FileName))
                    : "none";
                return new UpscalerActionResult(
                    false,
                    $"No matching NVIDIA DLSS DLLs found in '{global.DlssLibraryDirectory}' (game contains: {gameList}).");
            }
        }

        if (inspection.HasManagedDeployment)
        {
            UpscalerActionResult restore = RestoreGame(profile);
            if (!restore.Succeeded)
            {
                return restore;
            }
            inspection = InspectGame(profile);
        }

        if (!TryResolveSafeGamePath(gameDir, ManifestFileName, requireRelativeInput: true, out string manifestPath, out string? manifestPathError))
        {
            _logger.Warn("Upscaler", $"Blocked unsafe manifest path for {profile.DisplayName}: {manifestPathError}");
            return new UpscalerActionResult(false, $"Blocked: {manifestPathError}");
        }

        var manifest = new UpscalerDeploymentManifest
        {
            InstalledAtUtc = DateTime.UtcNow,
            OptiScalerDeployed = profile.EnableOptiScaler,
            DlssDeployed = profile.EnableDlssSwap,
            OverrideVariant = profile.Fsr4OverrideVariant
        };

        List<DeployedFileJournalEntry> journal = [];

        try
        {
            if (profile.EnableOptiScaler && optiSourceDir is not null && optiMainSourceFile is not null)
            {
                DeployFileWithBackup(optiMainSourceFile, Path.Combine(gameDir, "dxgi.dll"), gameDir, manifest, journal);

                bool copiedIni = false;
                foreach ((string optionalFile, string src) in optiOptionalSources)
                {
                    if (!TryResolveSafeGamePath(gameDir, optionalFile, requireRelativeInput: true, out string optionalTarget, out string? optionalTargetError))
                    {
                        _logger.Warn("Upscaler", $"Blocked unsafe optional target '{optionalFile}': {optionalTargetError}");
                        throw new InvalidOperationException(optionalTargetError);
                    }

                    if (string.Equals(optionalFile, "OptiScaler.ini", StringComparison.OrdinalIgnoreCase))
                    {
                        if (File.Exists(optionalTarget))
                        {
                            // Preserve existing custom user OptiScaler.ini across repair/re-apply.
                            copiedIni = true;
                            continue;
                        }
                        copiedIni = true;
                    }

                    DeployFileWithBackup(src, optionalTarget, gameDir, manifest, journal);
                }

                if (!TryResolveSafeGamePath(gameDir, "OptiScaler.ini", requireRelativeInput: true, out string targetIni, out string? iniPathError))
                {
                    _logger.Warn("Upscaler", $"Blocked unsafe OptiScaler.ini path: {iniPathError}");
                    throw new InvalidOperationException(iniPathError);
                }

                if (!copiedIni && !File.Exists(targetIni))
                {
                    string iniBackupPath = targetIni + BackupSuffix;
                    if (!TryResolveSafeGamePath(gameDir, iniBackupPath, requireRelativeInput: false, out string safeIniBackupPath, out string? iniBackupErr))
                    {
                        _logger.Warn("Upscaler", $"Blocked unsafe OptiScaler.ini backup path: {iniBackupErr}");
                        throw new InvalidOperationException(iniBackupErr);
                    }

                    const string defaultIni = "[Upscalers]\r\nDx12Upscaler=fsr31\r\n[FSR]\r\nFsr4Update=true\r\n";
                    var iniJournalEntry = new DeployedFileJournalEntry
                    {
                        TargetPath = targetIni,
                        BackupPath = safeIniBackupPath,
                        TargetExistedBeforeAttempt = false,
                        BackupExistedBeforeAttempt = File.Exists(safeIniBackupPath),
                        TargetModified = true
                    };
                    journal.Add(iniJournalEntry);

                    File.WriteAllText(targetIni, defaultIni);
                    manifest.Files.Add(new UpscalerManagedFileEntry
                    {
                        RelativePath = "OptiScaler.ini",
                        HadOriginal = false,
                        DeployedSha256 = ComputeSha256Hex(targetIni)
                    });
                }
            }

            if (!string.IsNullOrEmpty(overrideDllSource))
            {
                string targetOverridePath =
                    !string.IsNullOrEmpty(inspection.NativeFidelityFxDllPath) &&
                    string.Equals(
                        Path.GetFileName(inspection.NativeFidelityFxDllPath),
                        FidelityFxUpscalerDllName,
                        StringComparison.OrdinalIgnoreCase)
                        ? inspection.NativeFidelityFxDllPath
                        : Path.Combine(gameDir, FidelityFxUpscalerDllName);

                DeployFileWithBackup(overrideDllSource, targetOverridePath, gameDir, manifest, journal);
            }

            if (profile.EnableDlssSwap)
            {
                foreach ((string sourcePath, string targetRelativePath) in dlssSwaps)
                {
                    if (!TryResolveSafeGamePath(gameDir, targetRelativePath, requireRelativeInput: true, out string targetPath, out string? targetError))
                    {
                        _logger.Warn("Upscaler", $"Blocked unsafe DLSS target '{targetRelativePath}': {targetError}");
                        throw new InvalidOperationException(targetError);
                    }

                    DeployFileWithBackup(sourcePath, targetPath, gameDir, manifest, journal);
                }
            }

            string manifestJson = JsonSerializer.Serialize(manifest, JsonOptions);
            _manifestWriteAction(manifestPath, manifestJson);

            CleanupPreAttemptSnapshots(journal);
            _logger.Info("Upscaler", $"Applied upscaler settings ({manifest.Files.Count} file(s)) to {profile.DisplayName}.");
            return new UpscalerActionResult(true, $"Applied upscaler settings ({manifest.Files.Count} file(s)) cleanly with backup.");
        }
        catch (Exception ex)
        {
            List<string> rollbackWarnings = RollbackDeployment(journal);
            string tmpManifestPath = manifestPath + ".tmp";
            if (!IsReparsePointOrSymlink(tmpManifestPath))
            {
                TryDeleteFile(tmpManifestPath);
            }

            _logger.Error("Upscaler", $"Failed while applying upscaler files for {profile.DisplayName}.", ex);
            string rollbackNote = rollbackWarnings.Count == 0
                ? "All partial changes from this attempt were rolled back."
                : $"Rollback attempted with warnings: {string.Join("; ", rollbackWarnings)}.";
            return new UpscalerActionResult(false, $"Could not apply upscaler files: {ex.Message} {rollbackNote}");
        }
    }

    public UpscalerActionResult RestoreGame(GameProfile profile)
    {
        try
        {
            string exeName = NativeEngineService.NormalizeExeName(profile.ExeName);
            if (NativeEngineService.CheckProtectedExecutable(exeName) ||
                (!string.IsNullOrWhiteSpace(profile.ExePath) &&
                 NativeEngineService.CheckProtectedExecutable(Path.GetFileName(profile.ExePath))))
            {
                return new UpscalerActionResult(false, $"Blocked: '{exeName}' cannot be modified.");
            }

            string? gameDir = GetValidGameDirectory(profile);
            if (string.IsNullOrEmpty(gameDir))
            {
                return new UpscalerActionResult(false, "Locate the game's .exe first before restoring files.");
            }

            if (!TryResolveSafeGamePath(gameDir, ManifestFileName, requireRelativeInput: true, out string manifestPath, out string? manifestPathError))
            {
                _logger.Warn("Upscaler", $"Blocked unsafe manifest path while restoring {profile.DisplayName}: {manifestPathError}");
                return new UpscalerActionResult(
                    false,
                    $"Blocked: {manifestPathError ?? "backup manifest redirects outside the game folder."}");
            }

            if (!File.Exists(manifestPath))
            {
                List<string> orphanedBackups = FindBackupFiles(gameDir);
                if (orphanedBackups.Count > 0)
                {
                    return new UpscalerActionResult(
                        false,
                        $"No backup manifest was found, but {orphanedBackups.Count} backup file(s) ({BackupSuffix}) exist in the game folder. Rename them back manually or verify game files in your launcher.");
                }

                return new UpscalerActionResult(true, "No Cadence FSR 4 changes found in this game folder.");
            }

            UpscalerDeploymentManifest? manifest = TryLoadManifest(manifestPath, out string? manifestError);
            if (manifest is null || manifest.Files is null)
            {
                List<string> intactBackups = FindBackupFiles(gameDir);
                string reason = string.IsNullOrWhiteSpace(manifestError) ? "invalid or truncated JSON" : manifestError;
                string backupGuidance = intactBackups.Count > 0
                    ? $"Found {intactBackups.Count} backup file(s) ({BackupSuffix}) still intact in the game folder; restore them manually by removing the '{BackupSuffix}' suffix or verify game files in your launcher."
                    : "Verify game files in your launcher to ensure original DLLs are intact.";

                _logger.Warn("Upscaler", $"Manifest '{manifestPath}' could not be read: {reason}");
                return new UpscalerActionResult(
                    false,
                    $"Saved backup manifest '{ManifestFileName}' is corrupted or unreadable ({reason}). {backupGuidance}");
            }

            List<string> restoredFiles = [];
            List<string> preservedModifiedFiles = [];
            List<string> failedItems = [];
            List<UpscalerManagedFileEntry> remainingEntries = [];

            for (int i = manifest.Files.Count - 1; i >= 0; i--)
            {
                UpscalerManagedFileEntry? entry = manifest.Files[i];
                if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath))
                {
                    failedItems.Add("(corrupt manifest entry with missing file path)");
                    continue;
                }

                try
                {
                    if (!TryResolveSafeGamePath(gameDir, entry.RelativePath, requireRelativeInput: true, out string targetPath, out string? targetPathError))
                    {
                        _logger.Warn("Upscaler", $"Blocked unsafe restore target '{entry.RelativePath}': {targetPathError}");
                        failedItems.Add($"{entry.RelativePath} ({targetPathError ?? "unsafe path outside game folder"})");
                        continue;
                    }

                    if (entry.HadOriginal)
                    {
                        if (string.IsNullOrWhiteSpace(entry.BackupRelativePath))
                        {
                            failedItems.Add($"{entry.RelativePath} (backup path missing in manifest)");
                            remainingEntries.Add(entry);
                            continue;
                        }

                        if (!TryResolveSafeGamePath(gameDir, entry.BackupRelativePath, requireRelativeInput: true, out string backupPath, out string? backupPathError))
                        {
                            _logger.Warn("Upscaler", $"Blocked unsafe restore backup '{entry.BackupRelativePath}': {backupPathError}");
                            failedItems.Add($"{entry.RelativePath} ({backupPathError ?? "unsafe backup path outside game folder"})");
                            continue;
                        }

                        if (!File.Exists(backupPath))
                        {
                            failedItems.Add($"{entry.RelativePath} (missing backup '{entry.BackupRelativePath}')");
                            remainingEntries.Add(entry);
                            continue;
                        }

                        File.Copy(backupPath, targetPath, overwrite: true);
                        File.Delete(backupPath);
                        restoredFiles.Add(entry.RelativePath);
                    }
                    else if (File.Exists(targetPath))
                    {
                        if (!string.IsNullOrWhiteSpace(entry.DeployedSha256))
                        {
                            string currentSha = ComputeSha256Hex(targetPath);
                            if (string.Equals(currentSha, entry.DeployedSha256, StringComparison.OrdinalIgnoreCase))
                            {
                                File.Delete(targetPath);
                                restoredFiles.Add(entry.RelativePath);
                            }
                            else
                            {
                                preservedModifiedFiles.Add(entry.RelativePath);
                            }
                        }
                        else
                        {
                            preservedModifiedFiles.Add(entry.RelativePath);
                        }
                    }
                }
                catch (Exception ex)
                {
                    failedItems.Add($"{entry.RelativePath} ({ex.Message})");
                    remainingEntries.Add(entry);
                }
            }

            if (failedItems.Count == 0)
            {
                try
                {
                    File.Delete(manifestPath);
                }
                catch (Exception ex)
                {
                    _logger.Error("Upscaler", $"Restored files but could not remove manifest for {profile.DisplayName}.", ex);
                    return new UpscalerActionResult(
                        false,
                        $"Restored {restoredFiles.Count} file(s) for {profile.DisplayName}, but could not remove '{ManifestFileName}': {ex.Message}");
                }

                string preservedNote = preservedModifiedFiles.Count > 0
                    ? $" Kept {preservedModifiedFiles.Count} user-modified file(s): {string.Join(", ", preservedModifiedFiles)}."
                    : string.Empty;

                _logger.Info("Upscaler", $"Restored original upscaler files for {profile.DisplayName}.");
                return new UpscalerActionResult(
                    true,
                    $"Restored original files for {profile.DisplayName} ({restoredFiles.Count} file(s)).{preservedNote}");
            }

            // Persist only remaining unresolved entries so a subsequent restore attempt does not
            // falsely report already-restored entries as missing backups.
            if (remainingEntries.Count > 0 && remainingEntries.Count < manifest.Files.Count)
            {
                try
                {
                    remainingEntries.Reverse();
                    manifest.Files = remainingEntries;
                    WriteManifestAtomically(manifestPath, JsonSerializer.Serialize(manifest, JsonOptions));
                }
                catch (Exception ex)
                {
                    _logger.Warn("Upscaler", $"Could not update manifest after partial restore: {ex.Message}");
                }
            }

            string partialMessage = restoredFiles.Count > 0
                ? $"Partially restored {profile.DisplayName}: restored {restoredFiles.Count} file(s) ({string.Join(", ", restoredFiles)}), but could not restore {failedItems.Count} file(s): {string.Join("; ", failedItems)}."
                : $"Could not restore {failedItems.Count} file(s) for {profile.DisplayName}: {string.Join("; ", failedItems)}.";

            _logger.Warn("Upscaler", partialMessage);
            return new UpscalerActionResult(false, partialMessage);
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", $"Failed restoring files for {profile?.DisplayName ?? "(unknown)"}.", ex);
            return new UpscalerActionResult(false, $"Could not restore all files: {ex.Message}");
        }
    }

    private static string? ValidateSourceFile(string? path, string label)
    {
        if (string.IsNullOrWhiteSpace(path) || !File.Exists(path))
        {
            return $"Required {label} file was not found.";
        }

        if (IsReparsePointOrSymlink(path))
        {
            return $"Source {label} file '{Path.GetFileName(path)}' is a symlink or reparse point and cannot be copied.";
        }

        try
        {
            var info = new FileInfo(path);
            if (info.Length <= 0)
            {
                return $"Source {label} file '{Path.GetFileName(path)}' is empty (0 bytes). Re-download or select a valid file before applying.";
            }
        }
        catch (Exception ex)
        {
            return $"Could not read source {label} file '{Path.GetFileName(path)}': {ex.Message}";
        }

        return null;
    }

    private void DeployFileWithBackup(
        string sourcePath,
        string targetPath,
        string gameDir,
        UpscalerDeploymentManifest manifest,
        List<DeployedFileJournalEntry> journal)
    {
        if (!TryResolveSafeGamePath(gameDir, targetPath, requireRelativeInput: false, out string safeTargetPath, out string? targetError))
        {
            _logger.Warn("Upscaler", $"Blocked unsafe deployment target '{targetPath}': {targetError}");
            throw new InvalidOperationException(targetError ?? "Unsafe deployment target outside game folder.");
        }

        string rawBackupPath = safeTargetPath + BackupSuffix;
        if (!TryResolveSafeGamePath(gameDir, rawBackupPath, requireRelativeInput: false, out string safeBackupPath, out string? backupError))
        {
            _logger.Warn("Upscaler", $"Blocked unsafe backup path '{rawBackupPath}': {backupError}");
            throw new InvalidOperationException(backupError ?? "Unsafe backup path outside game folder.");
        }

        string? parent = Path.GetDirectoryName(safeTargetPath);
        if (!string.IsNullOrEmpty(parent))
        {
            Directory.CreateDirectory(parent);
        }

        string relTarget = Path.GetRelativePath(gameDir, safeTargetPath);
        bool targetExisted = File.Exists(safeTargetPath);
        bool backupAlreadyExisted = File.Exists(safeBackupPath);
        bool hadOriginal = targetExisted || backupAlreadyExisted;

        var journalEntry = new DeployedFileJournalEntry
        {
            TargetPath = safeTargetPath,
            BackupPath = safeBackupPath,
            TargetExistedBeforeAttempt = targetExisted,
            BackupExistedBeforeAttempt = backupAlreadyExisted
        };
        journal.Add(journalEntry);

        string backupRel = string.Empty;
        string originalSha = string.Empty;

        if (hadOriginal)
        {
            if (!backupAlreadyExisted)
            {
                // Create the original backup once; never overwrite an existing .cmpro.orig.
                _fileCopyAction(safeTargetPath, safeBackupPath, false);
                journalEntry.CreatedNewBackup = true;
            }
            else if (targetExisted)
            {
                // Keep a temporary snapshot of the pre-attempt target for rollback without modifying .cmpro.orig.
                string snapshotPath = Path.Combine(Path.GetTempPath(), $"cmpro-rollback-{Guid.NewGuid():N}.tmp");
                File.Copy(safeTargetPath, snapshotPath, overwrite: true);
                journalEntry.PreAttemptSnapshotPath = snapshotPath;
            }

            backupRel = Path.GetRelativePath(gameDir, safeBackupPath);
            originalSha = ComputeSha256Hex(safeBackupPath);
        }

        journalEntry.TargetModified = true;
        _fileCopyAction(sourcePath, safeTargetPath, true);

        manifest.Files.Add(new UpscalerManagedFileEntry
        {
            RelativePath = relTarget,
            DeployedSha256 = ComputeSha256Hex(safeTargetPath),
            HadOriginal = hadOriginal,
            BackupRelativePath = backupRel,
            OriginalSha256 = originalSha
        });
    }

    private static List<string> RollbackDeployment(List<DeployedFileJournalEntry> journal)
    {
        List<string> warnings = [];

        for (int i = journal.Count - 1; i >= 0; i--)
        {
            DeployedFileJournalEntry entry = journal[i];
            try
            {
                if (entry.CreatedNewBackup)
                {
                    if (entry.TargetModified && File.Exists(entry.BackupPath))
                    {
                        File.Copy(entry.BackupPath, entry.TargetPath, overwrite: true);
                    }
                    TryDeleteFile(entry.BackupPath);
                }
                else if (entry.TargetExistedBeforeAttempt)
                {
                    if (entry.TargetModified &&
                        !string.IsNullOrEmpty(entry.PreAttemptSnapshotPath) &&
                        File.Exists(entry.PreAttemptSnapshotPath))
                    {
                        File.Copy(entry.PreAttemptSnapshotPath, entry.TargetPath, overwrite: true);
                    }
                }
                else if (entry.TargetModified)
                {
                    TryDeleteFile(entry.TargetPath);
                }
            }
            catch (Exception ex)
            {
                warnings.Add($"{Path.GetFileName(entry.TargetPath)} ({ex.Message})");
            }
            finally
            {
                if (!string.IsNullOrEmpty(entry.PreAttemptSnapshotPath))
                {
                    TryDeleteFile(entry.PreAttemptSnapshotPath);
                }
            }
        }

        return warnings;
    }

    private static void CleanupPreAttemptSnapshots(List<DeployedFileJournalEntry> journal)
    {
        foreach (DeployedFileJournalEntry entry in journal)
        {
            if (!string.IsNullOrEmpty(entry.PreAttemptSnapshotPath))
            {
                TryDeleteFile(entry.PreAttemptSnapshotPath);
            }
        }
    }

    private sealed class DeployedFileJournalEntry
    {
        public required string TargetPath { get; init; }
        public required string BackupPath { get; init; }
        public bool TargetExistedBeforeAttempt { get; init; }
        public bool BackupExistedBeforeAttempt { get; init; }
        public bool CreatedNewBackup { get; set; }
        public bool TargetModified { get; set; }
        public string? PreAttemptSnapshotPath { get; set; }
    }
}
