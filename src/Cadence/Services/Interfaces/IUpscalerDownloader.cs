using Cadence.Models;

namespace Cadence.Services.Interfaces;

public interface IUpscalerDownloader
{
    Task<UpscalerDownloadResult> DownloadOptiScalerAsync(
        string baseDirectory,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<UpscalerDownloadResult> DownloadFsr4OverridesAsync(
        string baseDirectory,
        Fsr4GpuTier gpuTier,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);

    Task<UpscalerDownloadResult> DownloadNvidiaDlssAsync(
        string baseDirectory,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default);
}
