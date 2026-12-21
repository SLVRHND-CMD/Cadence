namespace ConsoleModePro.Models;

public enum Fsr4OverrideVariant
{
    None,
    R2Exact,
    R2Lossy,
    LiteExact,
    LiteLossy,
    CustomFile
}

public sealed record GameUpscalerInspection(
    bool HasGameDirectory,
    string GameDirectory,
    bool AmdDriverFsr4Detected,
    string NativeFidelityFxDllPath,
    bool HasDlssDll,
    bool HasXeSsDll,
    bool OptiScalerInstalled,
    IReadOnlyList<string> DetectedAntiCheatFiles,
    bool HasManagedDeployment,
    string Summary,
    bool HasManagedFrameGenDll = false);

public sealed record UpscalerActionResult(bool Succeeded, string Message);

public enum Fsr4GpuTier
{
    Rx6000 = 0,
    Rx7000 = 1,
    Rdna2Igpu = 2,
    Rdna3Igpu = 3
}

public sealed record UpscalerDownloadProgress(string Stage, int Percent, string Detail);

public sealed record UpscalerDownloadResult(
    bool Succeeded,
    string InstalledDirectory,
    string VersionTag,
    string SourceName,
    string Message);

public sealed class UpscalerManagedFileEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string DeployedSha256 { get; set; } = string.Empty;
    public bool HadOriginal { get; set; }
    public string BackupRelativePath { get; set; } = string.Empty;
    public string OriginalSha256 { get; set; } = string.Empty;
}

public sealed class UpscalerDeploymentManifest
{
    public int Version { get; set; } = 1;
    public DateTime InstalledAtUtc { get; set; } = DateTime.UtcNow;
    public bool OptiScalerDeployed { get; set; }
    public Fsr4OverrideVariant OverrideVariant { get; set; } = Fsr4OverrideVariant.None;
    public List<UpscalerManagedFileEntry> Files { get; set; } = [];
}

public enum UpscalerFileVerificationStatus
{
    Ok,
    Missing,
    Modified,
    Corrupt,
    Outdated
}

public enum UpscalerVerificationHealth
{
    NotConfigured,
    NotInstalled,
    Healthy,
    NeedsAttention,
    Broken
}

public sealed record UpscalerFileCheckResult(
    string RelativePath,
    UpscalerFileVerificationStatus Status,
    string Detail,
    bool IsUserConfig = false);

public sealed record UpscalerVerificationReport(
    UpscalerVerificationHealth Health,
    bool HasManagedDeployment,
    bool NeedsRepair,
    string Headline,
    string Detail,
    IReadOnlyList<UpscalerFileCheckResult> Files);
