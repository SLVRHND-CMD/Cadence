using System.IO;
using System.Net.Http;
using Cadence.Models;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed partial class UpscalerDownloader : IUpscalerDownloader, IDisposable
{
    public delegate Task<bool> SevenZipExtractFunc(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken);

    private const string OfficialOptiScalerLatestUrl = "https://api.github.com/repos/optiscaler/OptiScaler/releases/latest";
    private const string Bc250OptiScalerReleasesUrl = "https://api.github.com/repos/tuncer-scout24/OptiScaler-BC250/releases?per_page=10";
    private const string Fsr4OverridesLatestUrl = "https://api.github.com/repos/zgauthier2000/fsr4-shader-performance-overrides/releases/latest";
    private const string NvidiaDlssTagsUrl = "https://api.github.com/repos/NVIDIA/DLSS/tags?per_page=1";
    private const string NvidiaDlssRelContentsUrl = "https://api.github.com/repos/NVIDIA/DLSS/contents/lib/Windows_x86_64/rel";

    private readonly IAppLogger _logger;
    private readonly HttpClient _httpClient;
    private readonly bool _ownsHttpClient;
    private readonly SevenZipExtractFunc _sevenZipExtractor;
    private readonly Func<bool> _canExtractSevenZip;
    private bool _disposed;

    public UpscalerDownloader(
        IAppLogger? logger = null,
        HttpClient? httpClient = null,
        SevenZipExtractFunc? sevenZipExtractor = null,
        Func<bool>? canExtractSevenZip = null)
    {
        _logger = logger ?? NullAppLogger.Instance;
        _ownsHttpClient = httpClient is null;
        _httpClient = httpClient ?? CreateDefaultHttpClient();
        _sevenZipExtractor = sevenZipExtractor ?? TryExtractSevenZipDefaultAsync;
        _canExtractSevenZip = canExtractSevenZip ?? CanExtractSevenZipOnSystem;
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        if (_ownsHttpClient)
        {
            _httpClient.Dispose();
        }
    }

    public static bool IsAllowedDownloadUri(Uri? uri) =>
        SecureDownloadHelper.IsAllowedDownloadUri(uri);

    internal static Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient httpClient,
        Uri initialUri,
        string userAgent,
        bool acceptJson,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        int maxRedirects = 5) =>
        SecureDownloadHelper.SendWithValidatedRedirectsAsync(
            httpClient,
            initialUri,
            userAgent,
            acceptJson,
            completionOption,
            ct,
            maxRedirects);

    private async Task<string> FetchTextAsync(string url, bool acceptJson, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked non-GitHub URL: '{url}'.");
        }

        using HttpResponseMessage resp = await SendWithValidatedRedirectsAsync(
            _httpClient,
            uri,
            AppVersionInfo.HttpUserAgent,
            acceptJson,
            HttpCompletionOption.ResponseContentRead,
            ct).ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();
        return await resp.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
    }

    private async Task DownloadFileAsync(
        string url,
        string destinationFilePath,
        string stage,
        int startPct,
        int endPct,
        IProgress<UpscalerDownloadProgress>? progress,
        CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked download URL: '{url}'.");
        }

        using HttpResponseMessage resp = await SendWithValidatedRedirectsAsync(
            _httpClient,
            uri,
            AppVersionInfo.HttpUserAgent,
            acceptJson: false,
            HttpCompletionOption.ResponseHeadersRead,
            ct).ConfigureAwait(false);

        resp.EnsureSuccessStatusCode();

        long? totalBytes = resp.Content.Headers.ContentLength;
        long downloaded = 0;

        try
        {
            await using Stream src = await resp.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
            await using FileStream dst = new(destinationFilePath, FileMode.Create, FileAccess.Write, FileShare.None, 81920, useAsync: true);

            byte[] buffer = new byte[81920];
            int lastPct = startPct;

            progress?.Report(new UpscalerDownloadProgress(stage, startPct, "Downloading release archive..."));

            int read;
            while ((read = await src.ReadAsync(buffer, ct).ConfigureAwait(false)) > 0)
            {
                await dst.WriteAsync(buffer.AsMemory(0, read), ct).ConfigureAwait(false);
                downloaded += read;

                if (totalBytes is > 0)
                {
                    double frac = Math.Clamp((double)downloaded / totalBytes.Value, 0.0, 1.0);
                    int pct = startPct + (int)Math.Round(frac * (endPct - startPct));
                    if (pct > lastPct)
                    {
                        lastPct = pct;
                        double mbDone = downloaded / (1024.0 * 1024.0);
                        double mbTotal = totalBytes.Value / (1024.0 * 1024.0);
                        progress?.Report(new UpscalerDownloadProgress(stage, pct, $"Downloading ({mbDone:0.0} / {mbTotal:0.0} MB)..."));
                    }
                }
            }

            await dst.FlushAsync(ct).ConfigureAwait(false);
        }
        catch
        {
            TryDeleteFile(destinationFilePath);
            throw;
        }

        if (downloaded == 0)
        {
            TryDeleteFile(destinationFilePath);
            throw new InvalidDataException("Downloaded archive was empty (0 bytes).");
        }

        if (totalBytes is > 0 && downloaded < totalBytes.Value)
        {
            TryDeleteFile(destinationFilePath);
            throw new IOException($"Download was interrupted ({downloaded} of {totalBytes.Value} bytes received).");
        }
    }

    private static string FormatHttpError(string component, HttpRequestException ex)
    {
        if (ex.StatusCode is System.Net.HttpStatusCode.Forbidden or System.Net.HttpStatusCode.TooManyRequests)
        {
            return $"{component} download was rate-limited by GitHub ({(int)ex.StatusCode}). Wait a few minutes and try again.";
        }

        return $"{component} download failed due to a network error: {ex.Message} Check your internet connection and try again.";
    }

    internal static HttpClient CreateDefaultHttpClient(TimeSpan? timeout = null) =>
        SecureDownloadHelper.CreateDefaultHttpClient(timeout);
}
