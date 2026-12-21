using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class UpscalerManager : IUpscalerManager
{
    public const string ManifestFileName = ".consolemode-upscaler-manifest.json";
    public const string BackupSuffix = ".cmpro.orig";
    public const string FidelityFxUpscalerDllName = "amd_fidelityfx_upscaler_dx12.dll";
    public static readonly string[] DlssDllNames =
    [
        "nvngx_dlss.dll",
        "nvngx_dlssg.dll",
        "nvngx_dlssd.dll"
    ];
    private const int MaxScanDepth = 3;

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private static readonly string[] AntiCheatTokens =
    [
        "easyanticheat",
        "battleye",
        "beservice",
        "beclient",
        "gameguard",
        "pnkbstr",
        "xigncode",
        "vgk",
        "vgc",
        "equ8",
        "anticheat"
    ];

    private static readonly string[] OptionalOptiScalerFiles =
    [
        "OptiScaler.ini",
        "nvngx_dlssg.dll",
        "dlssg_to_fsr3_amd_is_better.dll",
        "fakenvapi.dll"
    ];

    private readonly IAppLogger _logger;
    private readonly Func<bool> _amdDriverFsr4Probe;
    private readonly Action<string, string, bool> _fileCopyAction;
    private readonly Action<string, string> _manifestWriteAction;
    private readonly Func<string, string> _fileVersionReader;

    public UpscalerManager(IAppLogger? logger = null, Func<bool>? amdDriverFsr4Probe = null)
        : this(logger, amdDriverFsr4Probe, fileCopyAction: null, manifestWriteAction: null, fileVersionReader: null)
    {
    }

    internal UpscalerManager(
        IAppLogger? logger,
        Func<bool>? amdDriverFsr4Probe,
        Action<string, string, bool>? fileCopyAction,
        Action<string, string>? manifestWriteAction = null,
        Func<string, string>? fileVersionReader = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _amdDriverFsr4Probe = amdDriverFsr4Probe ?? ProbeSystemAmdFsr4Driver;
        _fileCopyAction = fileCopyAction ?? ((src, dst, overwrite) => File.Copy(src, dst, overwrite));
        _manifestWriteAction = manifestWriteAction ?? WriteManifestAtomically;
        _fileVersionReader = fileVersionReader ?? TryReadFileVersion;
    }

    public GameUpscalerInspection InspectGame(GameProfile profile)
    {
        bool amdFsr4 = _amdDriverFsr4Probe();
        string? gameDir = GetValidGameDirectory(profile);
        if (string.IsNullOrEmpty(gameDir))
        {
            string driverNote = amdFsr4
                ? "AMD FSR 4.1 driver detected."
                : "No AMD FSR 4.1 driver file found.";
            (OptiScalerCompatibility unknownStatus, string unknownGuidance) = EvaluateOptiScalerCompatibility(
                hasGameDir: false, hasNativeFfx: false, hasDlss: false, hasXeSs: false, antiCheat: []);
            return new GameUpscalerInspection(
                false,
                string.Empty,
                amdFsr4,
                string.Empty,
                false,
                false,
                false,
                [],
                false,
                $"Locate the game's .exe first to check upscaler files ({driverNote}).",
                DetectedDlssDlls: [],
                OptiScalerCompatibility: unknownStatus,
                OptiScalerGuidance: unknownGuidance);
        }

        string upscalerDll = string.Empty;
        string altFfxDll = string.Empty;
        bool hasDlss = false;
        bool hasXeSs = false;
        bool optiInstalled = false;
        List<string> antiCheat = [];
        HashSet<string> antiCheatSeen = new(StringComparer.OrdinalIgnoreCase);
        List<DlssDllInfo> detectedDlss = [];
        Dictionary<string, int> dlssIndexByName = new(StringComparer.OrdinalIgnoreCase);

        foreach (string filePath in EnumerateFilesBounded(gameDir, MaxScanDepth))
        {
            string name = Path.GetFileName(filePath);
            if (name.EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(name, ManifestFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            string rel = Path.GetRelativePath(gameDir, filePath);

            if (string.Equals(name, FidelityFxUpscalerDllName, StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(upscalerDll) || filePath.Length < upscalerDll.Length)
                {
                    upscalerDll = filePath;
                }
            }
            else if (string.Equals(name, "amd_fidelityfx_dx12.dll", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "amd_fidelityfx_loader_dx12.dll", StringComparison.OrdinalIgnoreCase))
            {
                if (string.IsNullOrEmpty(altFfxDll) || filePath.Length < altFfxDll.Length)
                {
                    altFfxDll = filePath;
                }
            }
            else if (DlssDllNames.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                hasDlss = true;
                var info = new DlssDllInfo(name, rel, _fileVersionReader(filePath));
                if (!dlssIndexByName.TryGetValue(name, out int existingIdx))
                {
                    dlssIndexByName[name] = detectedDlss.Count;
                    detectedDlss.Add(info);
                }
                else if (rel.Length < detectedDlss[existingIdx].RelativePath.Length)
                {
                    detectedDlss[existingIdx] = info;
                }
            }
            else if (string.Equals(name, "libxess.dll", StringComparison.OrdinalIgnoreCase))
            {
                hasXeSs = true;
            }
            else if (string.Equals(name, "OptiScaler.ini", StringComparison.OrdinalIgnoreCase) ||
                     string.Equals(name, "OptiScaler.dll", StringComparison.OrdinalIgnoreCase))
            {
                optiInstalled = true;
            }

            if (ContainsAntiCheatToken(rel) && antiCheatSeen.Add(rel))
            {
                antiCheat.Add(rel);
            }
        }

        bool hasManagedDeployment =
            TryResolveSafeGamePath(gameDir, ManifestFileName, requireRelativeInput: true, out string manifestPath, out _) &&
            File.Exists(manifestPath);
        bool hasManagedFrameGenDll = false;
        if (hasManagedDeployment && TryLoadManifest(manifestPath, out _) is { OptiScalerDeployed: true } manifest)
        {
            if (File.Exists(Path.Combine(gameDir, "dxgi.dll")) ||
                File.Exists(Path.Combine(gameDir, "OptiScaler.dll")))
            {
                optiInstalled = true;
            }

            if (manifest.Files is not null)
            {
                hasManagedFrameGenDll = manifest.Files.Any(entry =>
                {
                    if (entry is null || string.IsNullOrWhiteSpace(entry.RelativePath))
                    {
                        return false;
                    }

                    if (!TryResolveSafeGamePath(gameDir, entry.RelativePath, requireRelativeInput: true, out _, out _))
                    {
                        return false;
                    }

                    string fileName = Path.GetFileName(entry.RelativePath);
                    return string.Equals(fileName, "dlssg_to_fsr3_amd_is_better.dll", StringComparison.OrdinalIgnoreCase) ||
                           string.Equals(fileName, "nvngx_dlssg.dll", StringComparison.OrdinalIgnoreCase);
                });
            }
        }

        string nativeFfx = !string.IsNullOrEmpty(upscalerDll) ? upscalerDll : altFfxDll;
        bool hasNativeFfx = !string.IsNullOrEmpty(nativeFfx);
        string summary = BuildSummary(
            amdFsr4,
            hasNativeFfx,
            hasDlss,
            detectedDlss,
            hasXeSs,
            optiInstalled,
            antiCheat,
            hasManagedDeployment);
        (OptiScalerCompatibility compatStatus, string compatGuidance) = EvaluateOptiScalerCompatibility(
            hasGameDir: true,
            hasNativeFfx: hasNativeFfx,
            hasDlss: hasDlss,
            hasXeSs: hasXeSs,
            antiCheat: antiCheat);

        return new GameUpscalerInspection(
            true,
            gameDir,
            amdFsr4,
            nativeFfx,
            hasDlss,
            hasXeSs,
            optiInstalled,
            antiCheat,
            hasManagedDeployment,
            summary,
            hasManagedFrameGenDll,
            detectedDlss,
            compatStatus,
            compatGuidance);
    }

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

    private static bool ProbeSystemAmdFsr4Driver()
    {
        try
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            return !string.IsNullOrEmpty(sysDir) && File.Exists(Path.Combine(sysDir, "amdxcffx64.dll"));
        }
        catch
        {
            return false;
        }
    }

    private static string? GetValidGameDirectory(GameProfile? profile)
    {
        if (profile is null || string.IsNullOrWhiteSpace(profile.ExePath))
        {
            return null;
        }

        try
        {
            string? dir = Path.GetDirectoryName(profile.ExePath);
            return !string.IsNullOrEmpty(dir) && Directory.Exists(dir) ? dir : null;
        }
        catch
        {
            return null;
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

    private static List<string> FindBackupFiles(string gameDir)
    {
        return EnumerateFilesBounded(gameDir, MaxScanDepth)
            .Where(p => Path.GetFileName(p).EndsWith(BackupSuffix, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static bool ContainsAntiCheatToken(string relativePath)
    {
        foreach (string token in AntiCheatTokens)
        {
            if (relativePath.Contains(token, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }
        return false;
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

    internal static (OptiScalerCompatibility Status, string Guidance) EvaluateOptiScalerCompatibility(
        bool hasGameDir,
        bool hasNativeFfx,
        bool hasDlss,
        bool hasXeSs,
        IReadOnlyList<string> antiCheat)
    {
        if (!hasGameDir)
        {
            return (
                OptiScalerCompatibility.Unknown,
                "Locate the game's .exe first to check if OptiScaler is likely to work.");
        }

        if (antiCheat.Count > 0)
        {
            return (
                OptiScalerCompatibility.Blocked,
                "Not supported — anti-cheat files detected. Do not use OptiScaler or DLL swaps in this game.");
        }

        List<string> inputs = [];
        if (hasDlss) inputs.Add("DLSS");
        if (hasXeSs) inputs.Add("XeSS");
        if (hasNativeFfx) inputs.Add("FSR 3.1");
        if (inputs.Count > 0)
        {
            string list = string.Join(" / ", inputs);
            return (
                OptiScalerCompatibility.LikelySupported,
                $"Likely supported — found {list}. Enable DLSS, XeSS, or FSR in the game's graphics settings after applying (undo anytime with Restore Original Files).");
        }

        return (
            OptiScalerCompatibility.Unlikely,
            "No DLSS, XeSS, or FSR 3.1 files found — OptiScaler probably won't work here (or the game keeps its DLLs in another subfolder).");
    }

    private static string TryReadFileVersion(string filePath)
    {
        try
        {
            FileVersionInfo info = FileVersionInfo.GetVersionInfo(filePath);
            if (!string.IsNullOrWhiteSpace(info.FileVersion))
            {
                return info.FileVersion.Trim();
            }

            if (info.FileMajorPart > 0 || info.FileMinorPart > 0 || info.FileBuildPart > 0)
            {
                return $"{info.FileMajorPart}.{info.FileMinorPart}.{info.FileBuildPart}.{info.FilePrivatePart}";
            }
        }
        catch
        {
            // Ignore unreadable PE version headers (e.g., unit test stubs).
        }

        return "unknown";
    }

    private static string BuildSummary(
        bool amdDriverFsr4,
        bool hasNativeFfx,
        bool hasDlss,
        IReadOnlyList<DlssDllInfo> detectedDlss,
        bool hasXeSs,
        bool optiInstalled,
        List<string> antiCheat,
        bool hasManaged)
    {
        if (antiCheat.Count > 0)
        {
            return $"Warning: Anti-cheat detected ({string.Join(", ", antiCheat.Take(2))}). Do not use DLL mods online.";
        }

        List<string> detected = [];
        if (hasNativeFfx) detected.Add("FSR 3.1/4 DLL");
        if (hasDlss)
        {
            if (detectedDlss.Count > 0)
            {
                string dlssDetails = string.Join(", ", detectedDlss.Select(d =>
                    d.FileVersion == "unknown" ? d.FileName : $"{d.FileName} v{d.FileVersion}"));
                detected.Add($"DLSS ({dlssDetails})");
            }
            else
            {
                detected.Add("DLSS");
            }
        }
        if (hasXeSs) detected.Add("XeSS");
        string upscalerText = detected.Count > 0 ? $"Found: {string.Join(", ", detected)}" : "No game upscaler DLL found";

        string driverText = amdDriverFsr4 ? "AMD FSR 4.1 driver ready" : "AMD FSR 4.1 driver not detected";
        string statusText = hasManaged
            ? "Managed upscaler active (backup saved)"
            : (optiInstalled ? "OptiScaler detected" : "Ready to configure");

        return $"{driverText} • {upscalerText} • {statusText}";
    }

    private static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            // Conservatively treat unreadable existing entries as unsafe.
            return true;
        }
    }

    internal static bool TryResolveSafeGamePath(
        string gameRoot,
        string candidatePath,
        bool requireRelativeInput,
        out string fullPath,
        out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(candidatePath))
        {
            error = "Unsafe empty path.";
            return false;
        }

        if (requireRelativeInput)
        {
            if (Path.IsPathRooted(candidatePath) || candidatePath.Contains(':'))
            {
                error = $"Unsafe rooted or stream path '{candidatePath}'.";
                return false;
            }

            string[] inputSegments = candidatePath.Split(['/', '\\'], StringSplitOptions.None);
            foreach (string seg in inputSegments)
            {
                if (seg == "..")
                {
                    error = $"Unsafe traversal path '{candidatePath}'.";
                    return false;
                }
            }
        }

        string normalizedRoot;
        string resolvedCandidate;
        try
        {
            normalizedRoot = Path.GetFullPath(gameRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string combined = requireRelativeInput ? Path.Combine(gameRoot, candidatePath) : candidatePath;
            resolvedCandidate = Path.GetFullPath(combined);
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{candidatePath}': {ex.Message}";
            return false;
        }

        if (!resolvedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
            resolvedCandidate.Length <= normalizedRoot.Length)
        {
            error = $"Unsafe path outside game folder: '{candidatePath}'.";
            return false;
        }

        string relTail = resolvedCandidate[normalizedRoot.Length..];
        if (relTail.Contains(':'))
        {
            error = $"Unsafe alternate data stream path: '{candidatePath}'.";
            return false;
        }

        // Resolve root target once so legitimate symlinked library roots outside gameDir keep working.
        string finalRoot;
        try
        {
            var rootInfo = new DirectoryInfo(normalizedRoot);
            finalRoot = (rootInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? normalizedRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch
        {
            finalRoot = normalizedRoot;
        }

        // Walk strictly inside gameRoot and reject any reparse point / symlink component.
        string current = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] relSegments = relTail.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in relSegments)
        {
            current = Path.Combine(current, segment);
            if (IsReparsePointOrSymlink(current))
            {
                error = $"Unsafe link or junction inside game folder: '{candidatePath}'.";
                return false;
            }

            try
            {
                FileSystemInfo? target = File.Exists(current)
                    ? new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                    : (Directory.Exists(current) ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) : null);

                if (target is not null)
                {
                    string targetFull = Path.GetFullPath(target.FullName);
                    if (!targetFull.StartsWith(finalRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Unsafe link target outside game folder: '{candidatePath}'.";
                        return false;
                    }
                }
            }
            catch
            {
                error = $"Could not safely verify path inside game folder: '{candidatePath}'.";
                return false;
            }
        }

        fullPath = resolvedCandidate;
        return true;
    }

    private static IEnumerable<string> EnumerateFilesBounded(string rootDir, int maxDepth)
    {
        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((rootDir, 0));

        while (stack.Count > 0)
        {
            (string currentDir, int depth) = stack.Pop();

            string[] files = [];
            try
            {
                files = Directory.GetFiles(currentDir);
            }
            catch
            {
                // Skip unreadable folders cleanly.
            }

            foreach (string file in files)
            {
                if (IsReparsePointOrSymlink(file))
                {
                    continue;
                }

                yield return file;
            }

            if (depth >= maxDepth)
            {
                continue;
            }

            string[] subDirs = [];
            try
            {
                subDirs = Directory.GetDirectories(currentDir);
            }
            catch
            {
                // Skip unreadable subdirectories cleanly.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePointOrSymlink(sub))
                {
                    continue;
                }

                stack.Push((sub, depth + 1));
            }
        }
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

    private static void WriteManifestAtomically(string manifestPath, string json)
    {
        string tmpPath = manifestPath + ".tmp";
        if (IsReparsePointOrSymlink(tmpPath))
        {
            throw new IOException($"Blocked unsafe symlink or reparse point at temporary manifest path '{tmpPath}'.");
        }

        if (File.Exists(tmpPath))
        {
            File.Delete(tmpPath);
        }

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, manifestPath, overwrite: true);
        }
        catch
        {
            if (!IsReparsePointOrSymlink(tmpPath))
            {
                TryDeleteFile(tmpPath);
            }
            throw;
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static UpscalerDeploymentManifest? TryLoadManifest(string manifestPath, out string? error)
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

            UpscalerDeploymentManifest? manifest = JsonSerializer.Deserialize<UpscalerDeploymentManifest>(json, JsonOptions);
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
