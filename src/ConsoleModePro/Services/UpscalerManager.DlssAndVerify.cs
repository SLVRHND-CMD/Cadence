using System.IO;
using System.Text;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerManager
{
    private const string DlssCompatibilityNote =
        "Matching filenames do not prove compatibility with this specific game build or its paired DLSS components. Originals are backed up as .cmpro.orig before swapping.";

    public DlssSwapPreview PreviewDlssSwap(GameProfile profile, GlobalSettings global)
    {
        string? gameDir = GetValidGameDirectory(profile);
        if (string.IsNullOrEmpty(gameDir))
        {
            return new DlssSwapPreview(
                HasGameDirectory: false,
                HasDlssLibraryDirectory: false,
                BlockedByAntiCheat: false,
                IsIncompleteSet: false,
                MatchedSwapCount: 0,
                MissingReplacementCount: 0,
                Headline: "Locate the game's .exe first to preview NVIDIA DLSS swaps.",
                CompatibilityNote: DlssCompatibilityNote,
                Items: [],
                Warnings: []);
        }

        GameUpscalerInspection inspection = InspectGame(profile);
        bool hasLibraryDir = !string.IsNullOrWhiteSpace(global.DlssLibraryDirectory) &&
                             Directory.Exists(global.DlssLibraryDirectory);
        bool blockedByAntiCheat = inspection.DetectedAntiCheatFiles.Count > 0;
        IReadOnlyList<DlssDllInfo> gameDlss = inspection.DetectedDlssDlls ?? [];

        if (gameDlss.Count == 0)
        {
            return new DlssSwapPreview(
                HasGameDirectory: true,
                HasDlssLibraryDirectory: hasLibraryDir,
                BlockedByAntiCheat: blockedByAntiCheat,
                IsIncompleteSet: false,
                MatchedSwapCount: 0,
                MissingReplacementCount: 0,
                Headline: "No NVIDIA DLSS DLLs detected in this game folder.",
                CompatibilityNote: DlssCompatibilityNote,
                Items: [],
                Warnings: blockedByAntiCheat
                    ? ["Blocked: anti-cheat files were detected in this game folder. Do not swap DLLs."]
                    : []);
        }

        List<DlssSwapPlanItem> items = [];
        List<string> warnings = [];
        int matchedCount = 0;
        int missingCount = 0;

        if (blockedByAntiCheat)
        {
            warnings.Add($"Blocked: anti-cheat files detected ({string.Join(", ", inspection.DetectedAntiCheatFiles.Take(2))}). Do not swap DLLs.");
        }

        foreach (DlssDllInfo gameDll in gameDlss)
        {
            string installedVersion = string.IsNullOrWhiteSpace(gameDll.FileVersion) ? "unknown" : gameDll.FileVersion;
            bool hasExistingBackup =
                TryResolveSafeGamePath(gameDir, gameDll.RelativePath + BackupSuffix, requireRelativeInput: true, out string backupPath, out _) &&
                File.Exists(backupPath);
            string backupAction = hasExistingBackup
                ? "keep existing .cmpro.orig backup"
                : "create .cmpro.orig backup";

            if (!hasLibraryDir)
            {
                missingCount++;
                items.Add(new DlssSwapPlanItem(
                    FileName: gameDll.FileName,
                    TargetRelativePath: gameDll.RelativePath,
                    InstalledVersion: installedVersion,
                    ReplacementVersion: "none",
                    SourcePath: string.Empty,
                    HasExistingBackup: hasExistingBackup,
                    WillSwap: false,
                    VersionComparison: DlssVersionComparison.MissingReplacement,
                    ActionSummary: $"Keep installed {gameDll.FileName} (v{installedVersion}) — no local DLSS library folder selected",
                    Warning: "Select a local NVIDIA DLSS library folder to preview replacement versions."));
                continue;
            }

            string candidate = Path.Combine(global.DlssLibraryDirectory, gameDll.FileName);
            if (!File.Exists(candidate))
            {
                missingCount++;
                string missingWarn = $"No replacement '{gameDll.FileName}' found in your local DLSS library folder.";
                warnings.Add(missingWarn);
                items.Add(new DlssSwapPlanItem(
                    FileName: gameDll.FileName,
                    TargetRelativePath: gameDll.RelativePath,
                    InstalledVersion: installedVersion,
                    ReplacementVersion: "missing",
                    SourcePath: string.Empty,
                    HasExistingBackup: hasExistingBackup,
                    WillSwap: false,
                    VersionComparison: DlssVersionComparison.MissingReplacement,
                    ActionSummary: $"Skip {gameDll.RelativePath} (v{installedVersion}) — missing from library",
                    Warning: missingWarn));
                continue;
            }

            string? sourceError = ValidateSourceFile(candidate, $"NVIDIA DLSS DLL '{gameDll.FileName}'");
            if (sourceError is not null)
            {
                missingCount++;
                warnings.Add(sourceError);
                items.Add(new DlssSwapPlanItem(
                    FileName: gameDll.FileName,
                    TargetRelativePath: gameDll.RelativePath,
                    InstalledVersion: installedVersion,
                    ReplacementVersion: "unreadable",
                    SourcePath: candidate,
                    HasExistingBackup: hasExistingBackup,
                    WillSwap: false,
                    VersionComparison: DlssVersionComparison.Unknown,
                    ActionSummary: $"Skip {gameDll.RelativePath} — replacement file invalid",
                    Warning: sourceError));
                continue;
            }

            string replacementVersion = _fileVersionReader(candidate);
            if (string.IsNullOrWhiteSpace(replacementVersion))
            {
                replacementVersion = "unknown";
            }

            DlssVersionComparison comparison = CompareDlssVersions(installedVersion, replacementVersion);
            string itemWarning = comparison switch
            {
                DlssVersionComparison.Downgrade =>
                    $"Downgrade warning: '{gameDll.FileName}' replacement (v{replacementVersion}) is older than installed (v{installedVersion}).",
                DlssVersionComparison.Unknown =>
                    $"Version warning: could not compare '{gameDll.FileName}' version (installed: {installedVersion}, replacement: {replacementVersion}).",
                _ => string.Empty
            };

            if (!string.IsNullOrEmpty(itemWarning))
            {
                warnings.Add(itemWarning);
            }

            matchedCount++;
            bool willSwap = !blockedByAntiCheat;
            string verb = willSwap ? "Swap" : "Blocked";
            string actionSummary = $"{verb} {gameDll.RelativePath}: v{installedVersion} → v{replacementVersion} ({backupAction})";

            items.Add(new DlssSwapPlanItem(
                FileName: gameDll.FileName,
                TargetRelativePath: gameDll.RelativePath,
                InstalledVersion: installedVersion,
                ReplacementVersion: replacementVersion,
                SourcePath: candidate,
                HasExistingBackup: hasExistingBackup,
                WillSwap: willSwap,
                VersionComparison: comparison,
                ActionSummary: actionSummary,
                Warning: itemWarning));
        }

        bool isIncompleteSet = matchedCount > 0 && missingCount > 0;
        if (isIncompleteSet)
        {
            warnings.Add(
                $"Incomplete DLSS DLL set: {matchedCount} of {gameDlss.Count} detected DLL(s) will be swapped. Mixing mismatched DLSS component versions can cause crashes or graphical artifacts.");
        }

        string headline = blockedByAntiCheat
            ? "DLSS swap blocked — anti-cheat files detected"
            : !hasLibraryDir
                ? $"Detected {gameDlss.Count} DLSS DLL(s) — set your local DLSS library folder to preview swaps"
                : matchedCount == 0
                    ? $"Detected {gameDlss.Count} DLSS DLL(s), but no matching files were found in your library"
                    : isIncompleteSet
                        ? $"Partial preview: {matchedCount} of {gameDlss.Count} DLSS DLL(s) matched (incomplete set)"
                        : $"Ready to swap {matchedCount} DLSS DLL(s)";

        return new DlssSwapPreview(
            HasGameDirectory: true,
            HasDlssLibraryDirectory: hasLibraryDir,
            BlockedByAntiCheat: blockedByAntiCheat,
            IsIncompleteSet: isIncompleteSet,
            MatchedSwapCount: matchedCount,
            MissingReplacementCount: missingCount,
            Headline: headline,
            CompatibilityNote: DlssCompatibilityNote,
            Items: items,
            Warnings: warnings);
    }

    internal static DlssVersionComparison CompareDlssVersions(string? installedVersion, string? replacementVersion)
    {
        if (!TryParseDlssVersion(installedVersion, out int[] installed) ||
            !TryParseDlssVersion(replacementVersion, out int[] replacement))
        {
            return DlssVersionComparison.Unknown;
        }

        for (int i = 0; i < 4; i++)
        {
            int instPart = i < installed.Length ? installed[i] : 0;
            int replPart = i < replacement.Length ? replacement[i] : 0;
            if (replPart > instPart)
            {
                return DlssVersionComparison.Upgrade;
            }
            if (replPart < instPart)
            {
                return DlssVersionComparison.Downgrade;
            }
        }

        return DlssVersionComparison.Same;
    }

    private static bool TryParseDlssVersion(string? raw, out int[] parts)
    {
        parts = [];
        if (string.IsNullOrWhiteSpace(raw) ||
            string.Equals(raw.Trim(), "unknown", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        // Handle dot or comma-separated PE version strings (e.g. "3.7.20.0" or "3, 7, 20, 0")
        // and strip any trailing build suffixes after whitespace/parenthesis.
        string cleaned = raw.Trim();
        int cut = cleaned.IndexOfAny(['(', '[']);
        if (cut >= 0)
        {
            cleaned = cleaned[..cut].Trim();
        }

        string[] tokens = cleaned.Split(['.', ',', ' '], StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0)
        {
            return false;
        }

        List<int> parsed = [];
        foreach (string token in tokens)
        {
            if (parsed.Count >= 4)
            {
                break;
            }

            if (int.TryParse(token, out int val) && val >= 0)
            {
                parsed.Add(val);
            }
            else if (parsed.Count == 0)
            {
                return false;
            }
            else
            {
                break;
            }
        }

        if (parsed.Count == 0)
        {
            return false;
        }

        parts = [.. parsed];
        return true;
    }

    public UpscalerVerificationReport VerifyGame(GameProfile profile, GlobalSettings global)
    {
        string? gameDir = GetValidGameDirectory(profile);
        if (string.IsNullOrEmpty(gameDir))
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.NotConfigured,
                false,
                false,
                "Locate the game's folder first",
                "Choose the game's .exe so Cadence can check its upscaler files.",
                []);
        }

        if (!TryResolveSafeGamePath(gameDir, ManifestFileName, requireRelativeInput: true, out string manifestPath, out string? manifestPathError))
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.Broken,
                true,
                true,
                "Backup manifest path is unsafe",
                manifestPathError ?? $"The tracking file ({ManifestFileName}) redirects outside the game folder.",
                []);
        }

        if (!File.Exists(manifestPath))
        {
            if (profile.EnableOptiScaler || profile.EnableDlssSwap || profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None)
            {
                return new UpscalerVerificationReport(
                    UpscalerVerificationHealth.NotInstalled,
                    false,
                    true,
                    "Upscaler files aren't installed in this game yet",
                    "Click 'Apply Upscaler Files' to copy your selected OptiScaler / FSR 4 / DLSS files into the game folder.",
                    []);
            }

            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.NotConfigured,
                false,
                false,
                "No upscaler mods configured for this game",
                "Enable OptiScaler, NVIDIA DLSS swap, or pick an FSR 4 mode if you want to use it here.",
                []);
        }

        UpscalerDeploymentManifest? manifest = TryLoadManifest(manifestPath, out string? manifestError);
        if (manifest is null || manifest.Files is null)
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.Broken,
                true,
                true,
                "Backup manifest is unreadable",
                $"The tracking file ({ManifestFileName}) is corrupted ({manifestError ?? "invalid JSON"}). Click 'Repair / Re-apply Files' or verify game files in your launcher.",
                []);
        }

        string? libraryOptiSha = null;
        string? libraryFsr4Sha = null;
        try
        {
            if (profile.EnableOptiScaler &&
                !string.IsNullOrWhiteSpace(global.OptiScalerLibraryDirectory) &&
                Directory.Exists(global.OptiScalerLibraryDirectory))
            {
                (_, string? mainFile) = ResolveOptiScalerSource(global.OptiScalerLibraryDirectory);
                if (!string.IsNullOrEmpty(mainFile) && File.Exists(mainFile) && new FileInfo(mainFile).Length > 0)
                {
                    libraryOptiSha = ComputeSha256Hex(mainFile);
                }
            }
        }
        catch
        {
            libraryOptiSha = null;
        }

        try
        {
            if (profile.Fsr4OverrideVariant != Fsr4OverrideVariant.None)
            {
                string? overridePath = ResolveOverrideDllPath(profile, global);
                if (!string.IsNullOrEmpty(overridePath) && File.Exists(overridePath) && new FileInfo(overridePath).Length > 0)
                {
                    libraryFsr4Sha = ComputeSha256Hex(overridePath);
                }
            }
        }
        catch
        {
            libraryFsr4Sha = null;
        }

        List<UpscalerFileCheckResult> results = [];
        foreach (UpscalerManagedFileEntry? entry in manifest.Files)
        {
            if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath))
            {
                results.Add(new UpscalerFileCheckResult(
                    "(unknown)",
                    UpscalerFileVerificationStatus.Corrupt,
                    "Manifest entry is missing a file path.",
                    false));
                continue;
            }

            string fileName = Path.GetFileName(entry.RelativePath);
            bool isUserConfig = string.Equals(fileName, "OptiScaler.ini", StringComparison.OrdinalIgnoreCase);

            if (!TryResolveSafeGamePath(gameDir, entry.RelativePath, requireRelativeInput: true, out string targetPath, out string? targetPathError))
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Corrupt,
                    targetPathError ?? "Unsafe file path outside game folder.",
                    isUserConfig));
                continue;
            }

            if ((entry.HadOriginal || !string.IsNullOrWhiteSpace(entry.BackupRelativePath)) &&
                !string.IsNullOrWhiteSpace(entry.BackupRelativePath) &&
                !TryResolveSafeGamePath(gameDir, entry.BackupRelativePath, requireRelativeInput: true, out _, out string? backupPathError))
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Corrupt,
                    backupPathError ?? "Unsafe backup path outside game folder.",
                    isUserConfig));
                continue;
            }

            if (!File.Exists(targetPath))
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Missing,
                    "Missing from game folder (may have been removed by a game update).",
                    isUserConfig));
                continue;
            }

            long length;
            try
            {
                length = new FileInfo(targetPath).Length;
            }
            catch (Exception ex)
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Corrupt,
                    $"Could not inspect file: {ex.Message}",
                    isUserConfig));
                continue;
            }

            if (length <= 0)
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Corrupt,
                    "File is empty (0 bytes) or corrupted.",
                    isUserConfig));
                continue;
            }

            string currentSha;
            try
            {
                currentSha = ComputeSha256Hex(targetPath);
            }
            catch (Exception ex)
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Corrupt,
                    $"Could not read file: {ex.Message}",
                    isUserConfig));
                continue;
            }

            if (!string.IsNullOrWhiteSpace(entry.DeployedSha256) &&
                !string.Equals(currentSha, entry.DeployedSha256, StringComparison.OrdinalIgnoreCase))
            {
                if (isUserConfig)
                {
                    results.Add(new UpscalerFileCheckResult(
                        entry.RelativePath,
                        UpscalerFileVerificationStatus.Modified,
                        "Custom OptiScaler.ini edits detected (kept safely).",
                        true));
                }
                else if (!string.IsNullOrWhiteSpace(entry.OriginalSha256) &&
                         string.Equals(currentSha, entry.OriginalSha256, StringComparison.OrdinalIgnoreCase))
                {
                    results.Add(new UpscalerFileCheckResult(
                        entry.RelativePath,
                        UpscalerFileVerificationStatus.Modified,
                        "Replaced by the original game file (likely after a game update or file verify).",
                        false));
                }
                else
                {
                    results.Add(new UpscalerFileCheckResult(
                        entry.RelativePath,
                        UpscalerFileVerificationStatus.Modified,
                        "Changed on disk since Cadence installed it (likely overwritten by a game update).",
                        false));
                }
            }
            else if (string.Equals(fileName, "dxgi.dll", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrEmpty(libraryOptiSha) &&
                     !string.Equals(currentSha, libraryOptiSha, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Outdated,
                    "Intact, but a newer OptiScaler version is in your downloaded folder.",
                    false));
            }
            else if (string.Equals(fileName, FidelityFxUpscalerDllName, StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrEmpty(libraryFsr4Sha) &&
                     !string.Equals(currentSha, libraryFsr4Sha, StringComparison.OrdinalIgnoreCase))
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Outdated,
                    "Intact, but a newer FSR 4 file is in your downloaded folder.",
                    false));
            }
            else
            {
                results.Add(new UpscalerFileCheckResult(
                    entry.RelativePath,
                    UpscalerFileVerificationStatus.Ok,
                    "Verified OK",
                    isUserConfig));
            }
        }

        bool profileMismatch = manifest.OptiScalerDeployed != profile.EnableOptiScaler ||
                               manifest.DlssDeployed != profile.EnableDlssSwap ||
                               manifest.OverrideVariant != profile.Fsr4OverrideVariant;

        int brokenCount = results.Count(r =>
            r.Status is UpscalerFileVerificationStatus.Missing or UpscalerFileVerificationStatus.Corrupt ||
            (r.Status == UpscalerFileVerificationStatus.Modified && !r.IsUserConfig));
        int outdatedCount = results.Count(r => r.Status == UpscalerFileVerificationStatus.Outdated);
        bool userEditedIni = results.Any(r => r.Status == UpscalerFileVerificationStatus.Modified && r.IsUserConfig);

        if (brokenCount > 0)
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.Broken,
                true,
                true,
                $"{brokenCount} upscaler file(s) missing or overwritten",
                "A game update or file verification likely changed your game folder. Click 'Repair / Re-apply Files' to restore OptiScaler / FSR 4.",
                results);
        }

        if (profileMismatch)
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.NeedsAttention,
                true,
                true,
                "Game folder doesn't match your current profile settings",
                "Click 'Repair / Re-apply Files' to update the game folder to match your selected OptiScaler / FSR 4 options.",
                results);
        }

        if (outdatedCount > 0)
        {
            return new UpscalerVerificationReport(
                UpscalerVerificationHealth.NeedsAttention,
                true,
                true,
                "Newer upscaler files available in your library",
                "Your current game files are intact, or click 'Repair / Re-apply Files' to update them to your latest downloaded version.",
                results);
        }

        string okHeadline = userEditedIni
            ? "All upscaler DLLs verified OK (custom OptiScaler.ini preserved)"
            : $"All {results.Count} upscaler file(s) verified OK";

        return new UpscalerVerificationReport(
            UpscalerVerificationHealth.Healthy,
            true,
            false,
            okHeadline,
            "Files match Cadence's backup record — no reinstall needed.",
            results);
    }

    public string? ResolveOverrideDllPath(GameProfile profile, GlobalSettings global)
    {
        if (profile.Fsr4OverrideVariant == Fsr4OverrideVariant.None)
        {
            return null;
        }

        if (profile.Fsr4OverrideVariant == Fsr4OverrideVariant.CustomFile)
        {
            return !string.IsNullOrWhiteSpace(profile.CustomFsr4DllPath) &&
                   File.Exists(profile.CustomFsr4DllPath) &&
                   profile.CustomFsr4DllPath.EndsWith(".dll", StringComparison.OrdinalIgnoreCase)
                ? profile.CustomFsr4DllPath
                : null;
        }

        if (string.IsNullOrWhiteSpace(global.Fsr4OverrideLibraryDirectory) ||
            !Directory.Exists(global.Fsr4OverrideLibraryDirectory))
        {
            return null;
        }

        string root = global.Fsr4OverrideLibraryDirectory;
        List<string> candidates = EnumerateFilesBounded(root, MaxScanDepth)
            .Where(p => string.Equals(Path.GetFileName(p), FidelityFxUpscalerDllName, StringComparison.OrdinalIgnoreCase))
            .ToList();

        foreach (string candidate in candidates)
        {
            string relDir = Path.GetDirectoryName(Path.GetRelativePath(root, candidate)) ?? string.Empty;
            if (MatchesVariantFolder(relDir, profile.Fsr4OverrideVariant))
            {
                return candidate;
            }
        }

        return null;
    }

    private static bool MatchesVariantFolder(string relDir, Fsr4OverrideVariant variant)
    {
        bool isLite = relDir.Contains("4.1.2l", StringComparison.OrdinalIgnoreCase) ||
                      relDir.Contains("lite", StringComparison.OrdinalIgnoreCase);
        bool isExact = relDir.Contains("exact", StringComparison.OrdinalIgnoreCase);
        bool isLossy = relDir.Contains("lossy", StringComparison.OrdinalIgnoreCase);

        return variant switch
        {
            Fsr4OverrideVariant.R2Exact => isExact && !isLite,
            Fsr4OverrideVariant.R2Lossy => isLossy && !isLite,
            Fsr4OverrideVariant.LiteExact => isExact && isLite,
            Fsr4OverrideVariant.LiteLossy => isLossy && isLite,
            _ => false
        };
    }

    private static (string? SourceDir, string? MainDllPath) ResolveOptiScalerSource(string libraryDir)
    {
        string dllRoot = Path.Combine(libraryDir, "OptiScaler.dll");
        if (File.Exists(dllRoot))
        {
            return (libraryDir, dllRoot);
        }

        string dxgiRoot = Path.Combine(libraryDir, "dxgi.dll");
        if (File.Exists(dxgiRoot))
        {
            return (libraryDir, dxgiRoot);
        }

        List<string> nested = EnumerateFilesBounded(libraryDir, 2)
            .Where(p => string.Equals(Path.GetFileName(p), "OptiScaler.dll", StringComparison.OrdinalIgnoreCase) ||
                        string.Equals(Path.GetFileName(p), "dxgi.dll", StringComparison.OrdinalIgnoreCase))
            .OrderBy(p => p.Length)
            .ToList();

        if (nested.Count == 0)
        {
            return (null, null);
        }

        return (Path.GetDirectoryName(nested[0]), nested[0]);
    }
}
