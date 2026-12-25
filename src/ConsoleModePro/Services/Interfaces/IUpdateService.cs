namespace ConsoleModePro.Services.Interfaces;

public sealed record UpdateCheckResult(
    bool UpdateAvailable,
    string CurrentVersion,
    string LatestVersion,
    string DownloadUrl,
    string Sha256SumsUrl,
    string AssetName,
    string ReleaseNotesUrl,
    string Message);

public sealed record UpdateDownloadProgress(
    int Percent,
    string StatusText);

public sealed record UpdateApplyResult(
    bool Succeeded,
    string StagedDirectory,
    string Message);

public interface IUpdateService
{
    Task<UpdateCheckResult> CheckForUpdateAsync(CancellationToken cancellationToken = default);

    Task<UpdateApplyResult> DownloadAndStageUpdateAsync(
        UpdateCheckResult update,
        IProgress<UpdateDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    bool LaunchStagedUpdateAndRequestExit(
        string stagingDir,
        string installDir,
        int currentPid,
        bool restartMinimizedToTray,
        out string error,
        string? targetVersionTag = null);
}
