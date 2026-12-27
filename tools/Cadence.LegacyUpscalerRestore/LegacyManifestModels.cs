using System.Text.Json;

namespace Cadence.LegacyUpscalerRestore;

public static class LegacyManifestConstants
{
    public const string ManifestFileName = ".consolemode-upscaler-manifest.json";
    public const string BackupSuffix = ".cmpro.orig";
}

public sealed class LegacyManagedFileEntry
{
    public string RelativePath { get; set; } = string.Empty;
    public string DeployedSha256 { get; set; } = string.Empty;
    public bool HadOriginal { get; set; }
    public string BackupRelativePath { get; set; } = string.Empty;
    public string OriginalSha256 { get; set; } = string.Empty;
}

public sealed class LegacyUpscalerManifest
{
    public int Version { get; set; } = 1;
    public DateTime InstalledAtUtc { get; set; }
    public bool OptiScalerDeployed { get; set; }
    public bool DlssDeployed { get; set; }
    public JsonElement? OverrideVariant { get; set; }
    public List<LegacyManagedFileEntry>? Files { get; set; }
}

public enum LegacyRestoreAction
{
    RestoreFromBackup,
    RemoveDeployedFile,
    Skip
}

public enum LegacyRestoreOutcome
{
    Planned,
    Restored,
    Removed,
    AlreadyRestored,
    Skipped,
    Failed
}

public enum LegacyRestoreOverallStatus
{
    NoManifestFound,
    MalformedManifest,
    UnsafeManifestPath,
    DryRunReady,
    CompletedCleanly,
    PartiallyRestored,
    FailedOrNoChanges
}

public sealed record LegacyRestoreFileResult(
    string RelativePath,
    LegacyRestoreAction PlannedAction,
    LegacyRestoreOutcome Outcome,
    string Reason);

public sealed record LegacyRestoreReport(
    string GameDirectory,
    string ManifestPath,
    bool IsDryRun,
    LegacyRestoreOverallStatus Status,
    IReadOnlyList<LegacyRestoreFileResult> Files,
    IReadOnlyList<string> Warnings);
