using System.Diagnostics;
using System.IO;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerManager : IUpscalerManager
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
}
