using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed class UpscalerDownloader : IUpscalerDownloader, IDisposable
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

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "raw.githubusercontent.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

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

    public static bool IsAllowedDownloadUri(Uri? uri)
    {
        return uri is not null &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(uri.Host) &&
               AllowedHosts.Contains(uri.Host);
    }

    public static string? ParseChecksumForFile(string checksumText, string assetFileName)
    {
        if (string.IsNullOrWhiteSpace(checksumText) || string.IsNullOrWhiteSpace(assetFileName))
        {
            return null;
        }

        string[] lines = checksumText
            .Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

        if (lines.Length == 0)
        {
            return null;
        }

        foreach (string line in lines)
        {
            if (TryParseHashAndName(line, out string hash, out string? entryName) &&
                !string.IsNullOrWhiteSpace(entryName))
            {
                string cleaned = entryName.TrimStart('*').Trim();
                string fileOnly = Path.GetFileName(cleaned.Replace('\\', '/'));
                if (string.Equals(cleaned, assetFileName, StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(fileOnly, assetFileName, StringComparison.OrdinalIgnoreCase))
                {
                    return hash;
                }
            }
        }

        if (lines.Length == 1 &&
            TryParseHashAndName(lines[0], out string singleHash, out string? singleName) &&
            string.IsNullOrWhiteSpace(singleName))
        {
            return singleHash;
        }

        return null;
    }

    private const int MaxZipEntries = 512;
    private const long MaxZipUncompressedBytes = 512L * 1024 * 1024;

    public static void ExtractZipSafely(string zipPath, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        string destFull = Path.GetFullPath(destinationDirectory);
        string destPrefix = destFull.EndsWith(Path.DirectorySeparatorChar)
            ? destFull
            : destFull + Path.DirectorySeparatorChar;

        using ZipArchive archive = ZipFile.OpenRead(zipPath);
        if (archive.Entries.Count > MaxZipEntries)
        {
            throw new InvalidDataException($"Zip archive contains {archive.Entries.Count} entries (limit is {MaxZipEntries}).");
        }

        long totalBytes = 0;
        byte[] buffer = new byte[81920];

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (string.IsNullOrEmpty(entry.FullName))
            {
                continue;
            }

            string normalizedRel = entry.FullName
                .Replace('/', Path.DirectorySeparatorChar)
                .Replace('\\', Path.DirectorySeparatorChar);
            string targetFull = Path.GetFullPath(Path.Combine(destFull, normalizedRel));

            if (!targetFull.StartsWith(destPrefix, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException($"Blocked unsafe zip entry path: '{entry.FullName}'.");
            }

            if (entry.FullName.EndsWith('/') || entry.FullName.EndsWith('\\'))
            {
                Directory.CreateDirectory(targetFull);
                continue;
            }

            if (entry.Length > MaxZipUncompressedBytes || totalBytes + entry.Length > MaxZipUncompressedBytes)
            {
                throw new InvalidDataException($"Zip archive exceeds maximum uncompressed size limit ({MaxZipUncompressedBytes / (1024 * 1024)} MB).");
            }

            string? parent = Path.GetDirectoryName(targetFull);
            if (!string.IsNullOrEmpty(parent))
            {
                Directory.CreateDirectory(parent);
            }

            using Stream src = entry.Open();
            using var dst = new FileStream(targetFull, FileMode.Create, FileAccess.Write, FileShare.None);
            int read;
            while ((read = src.Read(buffer, 0, buffer.Length)) > 0)
            {
                totalBytes += read;
                if (totalBytes > MaxZipUncompressedBytes)
                {
                    throw new InvalidDataException($"Zip archive exceeds maximum uncompressed size limit ({MaxZipUncompressedBytes / (1024 * 1024)} MB).");
                }
                dst.Write(buffer, 0, read);
            }
        }
    }

    public async Task<UpscalerDownloadResult> DownloadOptiScalerAsync(
        string baseDirectory,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "App data folder path is empty.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "OptiScaler download was canceled.");
        }

        string upscalersRoot = Path.Combine(baseDirectory, "Upscalers");
        Directory.CreateDirectory(upscalersRoot);

        string targetDir = Path.Combine(upscalersRoot, "OptiScaler");
        string stagingDir = Path.Combine(upscalersRoot, $"OptiScaler.staging-{Guid.NewGuid():N}");
        string tempArchive = Path.Combine(upscalersRoot, $"OptiScaler.download-{Guid.NewGuid():N}.tmp");

        try
        {
            // 1. Try official optiscaler/OptiScaler latest release (.zip preferred, or .7z if system has 7z/modern tar)
            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 5, "Checking latest OptiScaler release on GitHub..."));
            string? officialFailureReason = null;

            try
            {
                string releaseJson = await FetchTextAsync(OfficialOptiScalerLatestUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
                using JsonDocument doc = JsonDocument.Parse(releaseJson);
                if (TryExtractOptiScalerFromReleaseElement(
                        doc.RootElement,
                        preferZipOnly: false,
                        out string tag,
                        out string assetName,
                        out string assetUrl,
                        out string? shaUrl,
                        out string? assetDigest))
                {
                    bool isZip = assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase);
                    bool is7z = assetName.EndsWith(".7z", StringComparison.OrdinalIgnoreCase);

                    if (isZip || (is7z && _canExtractSevenZip()))
                    {
                        await DownloadFileAsync(assetUrl, tempArchive, "OptiScaler", 10, 75, progress, cancellationToken)
                            .ConfigureAwait(false);

                        string? expectedSha256 = null;
                        if (!string.IsNullOrWhiteSpace(shaUrl))
                        {
                            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 78, "Verifying OptiScaler checksum..."));
                            string shaText = await FetchTextAsync(shaUrl, acceptJson: false, cancellationToken).ConfigureAwait(false);
                            expectedSha256 = ParseChecksumForFile(shaText, assetName);
                            if (string.IsNullOrEmpty(expectedSha256) && !string.IsNullOrWhiteSpace(assetDigest))
                            {
                                expectedSha256 = assetDigest;
                            }
                            else if (string.IsNullOrEmpty(expectedSha256))
                            {
                                return new UpscalerDownloadResult(
                                    false,
                                    string.Empty,
                                    tag,
                                    "optiscaler/OptiScaler",
                                    $"SHA-256 checksum entry for '{assetName}' could not be parsed. Temporary files were cleaned up.");
                            }
                        }
                        else if (!string.IsNullOrWhiteSpace(assetDigest))
                        {
                            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 78, "Verifying OptiScaler checksum..."));
                            expectedSha256 = assetDigest;
                        }

                        if (!string.IsNullOrEmpty(expectedSha256))
                        {
                            if (!VerifyFileSha256(tempArchive, expectedSha256))
                            {
                                return new UpscalerDownloadResult(
                                    false,
                                    string.Empty,
                                    tag,
                                    "optiscaler/OptiScaler",
                                    $"Downloaded '{assetName}' failed SHA-256 checksum verification. Temporary files were discarded.");
                            }

                            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 85, $"Extracting {assetName}..."));
                            ResetDirectory(stagingDir);

                            bool extracted = false;
                            if (isZip)
                            {
                                ExtractZipSafely(tempArchive, stagingDir);
                                extracted = true;
                            }
                            else
                            {
                                extracted = await _sevenZipExtractor(tempArchive, stagingDir, cancellationToken).ConfigureAwait(false);
                            }

                            if (extracted)
                            {
                                string? payloadRoot = ResolveOptiScalerPayloadDirectory(stagingDir);
                                if (payloadRoot is not null)
                                {
                                    SwapDirectoryAtomically(payloadRoot, targetDir);
                                    progress?.Report(new UpscalerDownloadProgress("OptiScaler", 100, $"Installed OptiScaler {tag}."));
                                    _logger.Info("Upscaler", $"Downloaded official OptiScaler {tag} to '{targetDir}'.");
                                    return new UpscalerDownloadResult(
                                        true,
                                        targetDir,
                                        tag,
                                        "optiscaler/OptiScaler",
                                        $"Downloaded OptiScaler {tag}.");
                                }

                                officialFailureReason = "Official archive did not contain a valid non-empty OptiScaler.dll or dxgi.dll.";
                            }
                            else
                            {
                                officialFailureReason = "System extractor could not unpack .7z archive; trying ZIP mirror...";
                            }
                        }
                        else
                        {
                            officialFailureReason = $"Official OptiScaler release '{tag}' did not publish a SHA-256 checksum; trying ZIP fallback...";
                            _logger.Warn("Upscaler", officialFailureReason);
                        }
                    }
                    else
                    {
                        officialFailureReason = "Official OptiScaler release uses .7z and no 7-Zip extractor was found; trying ZIP build...";
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                officialFailureReason = ex.Message;
                _logger.Warn("Upscaler", $"Official OptiScaler check fell back to ZIP release: {ex.Message}");
            }
            finally
            {
                // Clean any partial artifacts from the official attempt before attempting fallback.
                TryDeleteFile(tempArchive);
                TryDeleteDirectory(stagingDir);
            }

            // 2. Fallback: ZIP release from OptiScaler-BC250 (no extra tools required)
            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 25, officialFailureReason ?? "Fetching OptiScaler ZIP release..."));
            string bc250Json = await FetchTextAsync(Bc250OptiScalerReleasesUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
            using JsonDocument bcDoc = JsonDocument.Parse(bc250Json);

            string? fallbackTag = null;
            string? fallbackName = null;
            string? fallbackUrl = null;
            string? fallbackShaUrl = null;
            string? fallbackAssetDigest = null;

            if (bcDoc.RootElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement release in bcDoc.RootElement.EnumerateArray())
                {
                    if (TryExtractOptiScalerFromReleaseElement(
                            release,
                            preferZipOnly: true,
                            out string tag,
                            out string name,
                            out string url,
                            out string? sha,
                            out string? digest))
                    {
                        fallbackTag = tag;
                        fallbackName = name;
                        fallbackUrl = url;
                        fallbackShaUrl = sha;
                        fallbackAssetDigest = digest;
                        break;
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(fallbackUrl) || string.IsNullOrWhiteSpace(fallbackName))
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    string.Empty,
                    string.Empty,
                    "Could not find an extractable OptiScaler release archive on GitHub.");
            }

            await DownloadFileAsync(fallbackUrl, tempArchive, "OptiScaler", 35, 78, progress, cancellationToken)
                .ConfigureAwait(false);

            string? fallbackExpectedSha256 = null;
            if (!string.IsNullOrWhiteSpace(fallbackShaUrl))
            {
                progress?.Report(new UpscalerDownloadProgress("OptiScaler", 82, $"Verifying SHA-256 for {fallbackName}..."));
                string shaText = await FetchTextAsync(fallbackShaUrl, acceptJson: false, cancellationToken).ConfigureAwait(false);
                fallbackExpectedSha256 = ParseChecksumForFile(shaText, fallbackName);
                if (string.IsNullOrEmpty(fallbackExpectedSha256) && !string.IsNullOrWhiteSpace(fallbackAssetDigest))
                {
                    fallbackExpectedSha256 = fallbackAssetDigest;
                }
                else if (string.IsNullOrEmpty(fallbackExpectedSha256))
                {
                    return new UpscalerDownloadResult(
                        false,
                        string.Empty,
                        fallbackTag ?? string.Empty,
                        "tuncer-scout24/OptiScaler-BC250",
                        $"SHA-256 entry for '{fallbackName}' could not be parsed. Temporary files were cleaned up.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(fallbackAssetDigest))
            {
                progress?.Report(new UpscalerDownloadProgress("OptiScaler", 82, $"Verifying SHA-256 for {fallbackName}..."));
                fallbackExpectedSha256 = fallbackAssetDigest;
            }
            else
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    fallbackTag ?? string.Empty,
                    "tuncer-scout24/OptiScaler-BC250",
                    $"Release '{fallbackTag}' did not publish a SHA-256 checksum for '{fallbackName}'. Temporary files were cleaned up.");
            }

            if (!VerifyFileSha256(tempArchive, fallbackExpectedSha256))
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    fallbackTag ?? string.Empty,
                    "tuncer-scout24/OptiScaler-BC250",
                    $"Downloaded '{fallbackName}' failed SHA-256 checksum verification. Temporary files were discarded.");
            }

            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 90, $"Extracting {fallbackName}..."));
            ResetDirectory(stagingDir);
            ExtractZipSafely(tempArchive, stagingDir);

            string? fallbackPayload = ResolveOptiScalerPayloadDirectory(stagingDir);
            if (fallbackPayload is null)
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    fallbackTag ?? string.Empty,
                    "tuncer-scout24/OptiScaler-BC250",
                    "Downloaded ZIP did not contain a valid non-empty OptiScaler.dll or dxgi.dll.");
            }

            SwapDirectoryAtomically(fallbackPayload, targetDir);
            progress?.Report(new UpscalerDownloadProgress("OptiScaler", 100, $"Installed OptiScaler {fallbackTag}."));
            _logger.Info("Upscaler", $"Downloaded OptiScaler ({fallbackTag}) from OptiScaler-BC250 to '{targetDir}'.");

            return new UpscalerDownloadResult(
                true,
                targetDir,
                fallbackTag ?? string.Empty,
                "tuncer-scout24/OptiScaler-BC250",
                $"Downloaded OptiScaler {fallbackTag}.");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "OptiScaler download was canceled.");
        }
        catch (OperationCanceledException)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "OptiScaler download timed out. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error("Upscaler", "OptiScaler download failed with HTTP error.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, FormatHttpError("OptiScaler", ex));
        }
        catch (InvalidDataException ex)
        {
            _logger.Error("Upscaler", "OptiScaler archive validation failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, $"OptiScaler archive is invalid or corrupted: {ex.Message}");
        }
        catch (JsonException ex)
        {
            _logger.Error("Upscaler", "OptiScaler GitHub metadata parsing failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, $"Could not read OptiScaler release metadata from GitHub: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", "OptiScaler download failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, $"OptiScaler download failed: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(stagingDir);
        }
    }

    public async Task<UpscalerDownloadResult> DownloadFsr4OverridesAsync(
        string baseDirectory,
        Fsr4GpuTier gpuTier,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "App data folder path is empty.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "FSR 4 overrides download was canceled.");
        }

        string upscalersRoot = Path.Combine(baseDirectory, "Upscalers");
        Directory.CreateDirectory(upscalersRoot);

        string targetDir = Path.Combine(upscalersRoot, $"FSR4Overrides-{gpuTier}");
        string stagingDir = Path.Combine(upscalersRoot, $"FSR4Overrides-{gpuTier}.staging-{Guid.NewGuid():N}");
        string tempArchive = Path.Combine(upscalersRoot, $"FSR4Overrides-{gpuTier}.download-{Guid.NewGuid():N}.tmp");

        try
        {
            progress?.Report(new UpscalerDownloadProgress("FSR 4 Overrides", 5, "Checking latest FSR 4 shader overrides on GitHub..."));
            string releaseJson = await FetchTextAsync(Fsr4OverridesLatestUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
            using JsonDocument doc = JsonDocument.Parse(releaseJson);
            JsonElement root = doc.RootElement;

            string tag = root.TryGetProperty("tag_name", out JsonElement tagEl)
                ? tagEl.GetString() ?? string.Empty
                : string.Empty;

            string? zipName = null;
            string? zipUrl = null;
            string? zipDigest = null;
            string? shaSumsUrl = null;

            if (root.TryGetProperty("assets", out JsonElement assetsEl) && assetsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement asset in assetsEl.EnumerateArray())
                {
                    string name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                    string url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                    if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
                    {
                        continue;
                    }

                    if (string.Equals(name, "SHA256SUMS", StringComparison.OrdinalIgnoreCase))
                    {
                        shaSumsUrl = url;
                        continue;
                    }

                    if (MatchesFsr4TierZipAsset(name, gpuTier))
                    {
                        zipName = name;
                        zipUrl = url;
                        zipDigest = TryGetAssetSha256Digest(asset);
                    }
                }
            }

            if (string.IsNullOrWhiteSpace(zipName) || string.IsNullOrWhiteSpace(zipUrl))
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    tag,
                    "zgauthier2000/fsr4-shader-performance-overrides",
                    $"Could not find a matching ZIP asset for {gpuTier} in release '{tag}'.");
            }

            await DownloadFileAsync(zipUrl, tempArchive, "FSR 4 Overrides", 10, 75, progress, cancellationToken)
                .ConfigureAwait(false);

            string? expectedSha256 = null;
            if (!string.IsNullOrWhiteSpace(shaSumsUrl))
            {
                progress?.Report(new UpscalerDownloadProgress("FSR 4 Overrides", 80, $"Verifying SHA-256 for {zipName}..."));
                string shaText = await FetchTextAsync(shaSumsUrl, acceptJson: false, cancellationToken).ConfigureAwait(false);
                expectedSha256 = ParseChecksumForFile(shaText, zipName);
                if (string.IsNullOrEmpty(expectedSha256) && !string.IsNullOrWhiteSpace(zipDigest))
                {
                    expectedSha256 = zipDigest;
                }
                else if (string.IsNullOrEmpty(expectedSha256))
                {
                    return new UpscalerDownloadResult(
                        false,
                        string.Empty,
                        tag,
                        "zgauthier2000/fsr4-shader-performance-overrides",
                        $"SHA256SUMS did not list a checksum for '{zipName}'. Temporary files were cleaned up.");
                }
            }
            else if (!string.IsNullOrWhiteSpace(zipDigest))
            {
                progress?.Report(new UpscalerDownloadProgress("FSR 4 Overrides", 80, $"Verifying SHA-256 for {zipName}..."));
                expectedSha256 = zipDigest;
            }
            else
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    tag,
                    "zgauthier2000/fsr4-shader-performance-overrides",
                    $"Release '{tag}' did not publish a SHA256SUMS file for '{zipName}'. Temporary files were cleaned up.");
            }

            if (!VerifyFileSha256(tempArchive, expectedSha256))
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    tag,
                    "zgauthier2000/fsr4-shader-performance-overrides",
                    $"Downloaded '{zipName}' failed SHA-256 checksum verification. Temporary files were discarded.");
            }

            progress?.Report(new UpscalerDownloadProgress("FSR 4 Overrides", 90, $"Extracting {zipName}..."));
            ResetDirectory(stagingDir);
            ExtractZipSafely(tempArchive, stagingDir);

            bool hasOverrideDll = EnumerateFilesBounded(stagingDir, 3)
                .Any(p => string.Equals(Path.GetFileName(p), UpscalerManager.FidelityFxUpscalerDllName, StringComparison.OrdinalIgnoreCase) &&
                          IsNonEmptyFile(p));
            if (!hasOverrideDll)
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    tag,
                    "zgauthier2000/fsr4-shader-performance-overrides",
                    $"Extracted archive '{zipName}' did not contain a valid non-empty {UpscalerManager.FidelityFxUpscalerDllName}.");
            }

            SwapDirectoryAtomically(stagingDir, targetDir);
            progress?.Report(new UpscalerDownloadProgress("FSR 4 Overrides", 100, $"Installed FSR 4 overrides ({tag})."));
            _logger.Info("Upscaler", $"Downloaded FSR 4 overrides ({tag}, {gpuTier}) to '{targetDir}'.");

            return new UpscalerDownloadResult(
                true,
                targetDir,
                tag,
                "zgauthier2000/fsr4-shader-performance-overrides",
                $"Downloaded FSR 4 overrides ({tag}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "FSR 4 overrides download was canceled.");
        }
        catch (OperationCanceledException)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, string.Empty, "FSR 4 overrides download timed out. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error("Upscaler", "FSR 4 overrides download failed with HTTP error.", ex);
            return new UpscalerDownloadResult(
                false,
                string.Empty,
                string.Empty,
                "zgauthier2000/fsr4-shader-performance-overrides",
                FormatHttpError("FSR 4 overrides", ex));
        }
        catch (InvalidDataException ex)
        {
            _logger.Error("Upscaler", "FSR 4 overrides archive validation failed.", ex);
            return new UpscalerDownloadResult(
                false,
                string.Empty,
                string.Empty,
                "zgauthier2000/fsr4-shader-performance-overrides",
                $"FSR 4 overrides archive is invalid or corrupted: {ex.Message}");
        }
        catch (JsonException ex)
        {
            _logger.Error("Upscaler", "FSR 4 overrides GitHub metadata parsing failed.", ex);
            return new UpscalerDownloadResult(
                false,
                string.Empty,
                string.Empty,
                "zgauthier2000/fsr4-shader-performance-overrides",
                $"Could not read FSR 4 overrides release metadata from GitHub: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", "FSR 4 overrides download failed.", ex);
            return new UpscalerDownloadResult(
                false,
                string.Empty,
                string.Empty,
                "zgauthier2000/fsr4-shader-performance-overrides",
                $"FSR 4 overrides download failed: {ex.Message}");
        }
        finally
        {
            TryDeleteFile(tempArchive);
            TryDeleteDirectory(stagingDir);
        }
    }

    public async Task<UpscalerDownloadResult> DownloadNvidiaDlssAsync(
        string baseDirectory,
        IProgress<UpscalerDownloadProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(baseDirectory))
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", "App data folder path is empty.");
        }

        if (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", "NVIDIA DLSS download was canceled.");
        }

        string upscalersRoot = Path.Combine(baseDirectory, "Upscalers");
        Directory.CreateDirectory(upscalersRoot);

        string targetDir = Path.Combine(upscalersRoot, "DLSS");
        string stagingDir = Path.Combine(upscalersRoot, $"DLSS.staging-{Guid.NewGuid():N}");

        try
        {
            progress?.Report(new UpscalerDownloadProgress("NVIDIA DLSS", 5, "Checking latest NVIDIA DLSS release on GitHub..."));

            string versionTag = "latest";
            try
            {
                string tagsJson = await FetchTextAsync(NvidiaDlssTagsUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
                using JsonDocument tagsDoc = JsonDocument.Parse(tagsJson);
                if (tagsDoc.RootElement.ValueKind == JsonValueKind.Array && tagsDoc.RootElement.GetArrayLength() > 0)
                {
                    JsonElement firstTag = tagsDoc.RootElement[0];
                    if (firstTag.TryGetProperty("name", out JsonElement tagNameEl) &&
                        !string.IsNullOrWhiteSpace(tagNameEl.GetString()))
                    {
                        versionTag = tagNameEl.GetString()!;
                    }
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                _logger.Warn("Upscaler", $"Could not fetch NVIDIA DLSS tag metadata; continuing with contents API: {ex.Message}");
            }

            string contentsJson = await FetchTextAsync(NvidiaDlssRelContentsUrl, acceptJson: true, cancellationToken).ConfigureAwait(false);
            using JsonDocument contentsDoc = JsonDocument.Parse(contentsJson);
            if (contentsDoc.RootElement.ValueKind != JsonValueKind.Array)
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    versionTag,
                    "NVIDIA/DLSS",
                    "Could not read NVIDIA DLSS file listing from GitHub.");
            }

            var targets = new List<(string Name, string DownloadUrl, string GitBlobSha1)>();
            foreach (JsonElement entry in contentsDoc.RootElement.EnumerateArray())
            {
                string name = entry.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
                if (!UpscalerManager.DlssDllNames.Contains(name, StringComparer.OrdinalIgnoreCase))
                {
                    continue;
                }

                string downloadUrl = entry.TryGetProperty("download_url", out JsonElement uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
                string sha = entry.TryGetProperty("sha", out JsonElement sEl) ? sEl.GetString() ?? string.Empty : string.Empty;
                if (string.IsNullOrWhiteSpace(downloadUrl) || !IsHexLen(sha, 40))
                {
                    return new UpscalerDownloadResult(
                        false,
                        string.Empty,
                        versionTag,
                        "NVIDIA/DLSS",
                        $"NVIDIA DLSS entry '{name}' is missing a valid download URL or Git blob SHA-1.");
                }

                targets.Add((name, downloadUrl, sha));
            }

            if (targets.Count == 0)
            {
                return new UpscalerDownloadResult(
                    false,
                    string.Empty,
                    versionTag,
                    "NVIDIA/DLSS",
                    "No NVIDIA DLSS DLL files were found in NVIDIA/DLSS repository.");
            }

            ResetDirectory(stagingDir);

            int downloadedCount = 0;
            for (int i = 0; i < targets.Count; i++)
            {
                (string name, string downloadUrl, string expectedSha1) = targets[i];
                int startPct = 10 + (int)Math.Round((i / (double)targets.Count) * 80.0);
                int endPct = 10 + (int)Math.Round(((i + 1) / (double)targets.Count) * 80.0);
                string destPath = Path.Combine(stagingDir, name);

                progress?.Report(new UpscalerDownloadProgress("NVIDIA DLSS", startPct, $"Downloading {name} ({i + 1}/{targets.Count})..."));
                await DownloadFileAsync(downloadUrl, destPath, "NVIDIA DLSS", startPct, endPct, progress, cancellationToken)
                    .ConfigureAwait(false);

                if (!IsNonEmptyFile(destPath))
                {
                    return new UpscalerDownloadResult(
                        false,
                        string.Empty,
                        versionTag,
                        "NVIDIA/DLSS",
                        $"Downloaded '{name}' was empty. Temporary files were cleaned up.");
                }

                progress?.Report(new UpscalerDownloadProgress("NVIDIA DLSS", endPct, $"Verifying {name}..."));
                if (!VerifyGitBlobSha1(destPath, expectedSha1))
                {
                    return new UpscalerDownloadResult(
                        false,
                        string.Empty,
                        versionTag,
                        "NVIDIA/DLSS",
                        $"Downloaded '{name}' failed Git blob SHA-1 verification. Temporary files were discarded.");
                }

                downloadedCount++;
            }

            SwapDirectoryAtomically(stagingDir, targetDir);
            progress?.Report(new UpscalerDownloadProgress("NVIDIA DLSS", 100, $"Installed {downloadedCount} NVIDIA DLSS DLL(s) ({versionTag})."));
            _logger.Info("Upscaler", $"Downloaded {downloadedCount} NVIDIA DLSS DLL(s) ({versionTag}) from NVIDIA/DLSS to '{targetDir}'.");

            return new UpscalerDownloadResult(
                true,
                targetDir,
                versionTag,
                "NVIDIA/DLSS",
                $"Downloaded {downloadedCount} NVIDIA DLSS DLL(s) ({versionTag}).");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", "NVIDIA DLSS download was canceled.");
        }
        catch (OperationCanceledException)
        {
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", "NVIDIA DLSS download timed out. Check your internet connection and try again.");
        }
        catch (HttpRequestException ex)
        {
            _logger.Error("Upscaler", "NVIDIA DLSS download failed with HTTP error.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", FormatHttpError("NVIDIA DLSS", ex));
        }
        catch (InvalidDataException ex)
        {
            _logger.Error("Upscaler", "NVIDIA DLSS file validation failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", $"NVIDIA DLSS file is invalid: {ex.Message}");
        }
        catch (JsonException ex)
        {
            _logger.Error("Upscaler", "NVIDIA DLSS GitHub metadata parsing failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", $"Could not read NVIDIA DLSS metadata from GitHub: {ex.Message}");
        }
        catch (Exception ex)
        {
            _logger.Error("Upscaler", "NVIDIA DLSS download failed.", ex);
            return new UpscalerDownloadResult(false, string.Empty, string.Empty, "NVIDIA/DLSS", $"NVIDIA DLSS download failed: {ex.Message}");
        }
        finally
        {
            TryDeleteDirectory(stagingDir);
        }
    }

    internal static async Task<HttpResponseMessage> SendWithValidatedRedirectsAsync(
        HttpClient httpClient,
        Uri initialUri,
        string userAgent,
        bool acceptJson,
        HttpCompletionOption completionOption,
        CancellationToken ct,
        int maxRedirects = 5)
    {
        Uri currentUri = initialUri;
        for (int hop = 0; hop <= maxRedirects; hop++)
        {
            if (!IsAllowedDownloadUri(currentUri))
            {
                throw new InvalidOperationException($"Blocked disallowed redirect host: '{currentUri}'.");
            }

            using var req = new HttpRequestMessage(HttpMethod.Get, currentUri);
            req.Headers.UserAgent.ParseAdd(userAgent);
            if (acceptJson)
            {
                req.Headers.Accept.ParseAdd("application/vnd.github+json");
            }

            HttpResponseMessage resp = await httpClient.SendAsync(req, completionOption, ct).ConfigureAwait(false);
            if (resp.RequestMessage?.RequestUri is Uri finalUri && !IsAllowedDownloadUri(finalUri))
            {
                resp.Dispose();
                throw new InvalidOperationException($"Redirected to untrusted host: '{finalUri}'.");
            }

            if (resp.StatusCode is System.Net.HttpStatusCode.MovedPermanently
                or System.Net.HttpStatusCode.Found
                or System.Net.HttpStatusCode.SeeOther
                or System.Net.HttpStatusCode.TemporaryRedirect
                or System.Net.HttpStatusCode.PermanentRedirect)
            {
                Uri? location = resp.Headers.Location;
                resp.Dispose();
                if (location is null)
                {
                    throw new InvalidOperationException($"Redirect response from '{currentUri}' was missing a Location header.");
                }

                currentUri = location.IsAbsoluteUri ? location : new Uri(currentUri, location);
                if (!IsAllowedDownloadUri(currentUri))
                {
                    throw new InvalidOperationException($"Redirected to untrusted host: '{currentUri}'.");
                }
                continue;
            }

            return resp;
        }

        throw new InvalidOperationException($"Too many redirects while fetching '{initialUri}'.");
    }

    private async Task<string> FetchTextAsync(string url, bool acceptJson, CancellationToken ct)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || !IsAllowedDownloadUri(uri))
        {
            throw new InvalidOperationException($"Blocked non-GitHub URL: '{url}'.");
        }

        using HttpResponseMessage resp = await SendWithValidatedRedirectsAsync(
            _httpClient,
            uri,
            "Cadence/1.6.2",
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
            "Cadence/1.6.2",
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

    private static bool IsNonEmptyFile(string path)
    {
        try
        {
            return File.Exists(path) && new FileInfo(path).Length > 0;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryExtractOptiScalerFromReleaseElement(
        JsonElement release,
        bool preferZipOnly,
        out string tag,
        out string chosenName,
        out string chosenUrl,
        out string? shaUrl,
        out string? assetSha256Digest)
    {
        tag = release.TryGetProperty("tag_name", out JsonElement tagEl) ? tagEl.GetString() ?? string.Empty : string.Empty;
        chosenName = string.Empty;
        chosenUrl = string.Empty;
        shaUrl = null;
        assetSha256Digest = null;

        if (!release.TryGetProperty("assets", out JsonElement assetsEl) || assetsEl.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        string? zipName = null;
        string? zipUrl = null;
        string? zipDigest = null;
        string? sevenZipName = null;
        string? sevenZipUrl = null;
        string? sevenZipDigest = null;
        Dictionary<string, string> shaMap = new(StringComparer.OrdinalIgnoreCase);

        foreach (JsonElement asset in assetsEl.EnumerateArray())
        {
            string name = asset.TryGetProperty("name", out JsonElement nEl) ? nEl.GetString() ?? string.Empty : string.Empty;
            string url = asset.TryGetProperty("browser_download_url", out JsonElement uEl) ? uEl.GetString() ?? string.Empty : string.Empty;
            if (string.IsNullOrWhiteSpace(name) || string.IsNullOrWhiteSpace(url))
            {
                continue;
            }

            if (name.EndsWith(".sha256", StringComparison.OrdinalIgnoreCase))
            {
                shaMap[name] = url;
            }
            else if (name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase) &&
                     name.Contains("optiscaler", StringComparison.OrdinalIgnoreCase) &&
                     zipUrl is null)
            {
                zipName = name;
                zipUrl = url;
                zipDigest = TryGetAssetSha256Digest(asset);
            }
            else if (!preferZipOnly &&
                     name.EndsWith(".7z", StringComparison.OrdinalIgnoreCase) &&
                     name.Contains("optiscaler", StringComparison.OrdinalIgnoreCase) &&
                     sevenZipUrl is null)
            {
                sevenZipName = name;
                sevenZipUrl = url;
                sevenZipDigest = TryGetAssetSha256Digest(asset);
            }
        }

        if (zipUrl is not null && zipName is not null)
        {
            chosenName = zipName;
            chosenUrl = zipUrl;
            shaMap.TryGetValue(zipName + ".sha256", out shaUrl);
            assetSha256Digest = zipDigest;
            return true;
        }

        if (!preferZipOnly && sevenZipUrl is not null && sevenZipName is not null)
        {
            chosenName = sevenZipName;
            chosenUrl = sevenZipUrl;
            shaMap.TryGetValue(sevenZipName + ".sha256", out shaUrl);
            assetSha256Digest = sevenZipDigest;
            return true;
        }

        return false;
    }

    private static bool MatchesFsr4TierZipAsset(string assetName, Fsr4GpuTier tier)
    {
        if (!assetName.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            return false;
        }

        return tier switch
        {
            Fsr4GpuTier.Rx6000 => assetName.Contains("rx6000", StringComparison.OrdinalIgnoreCase),
            Fsr4GpuTier.Rx7000 => assetName.Contains("rx7000", StringComparison.OrdinalIgnoreCase),
            Fsr4GpuTier.Rdna2Igpu => assetName.Contains("igpu", StringComparison.OrdinalIgnoreCase) &&
                                     assetName.Contains("rdna2", StringComparison.OrdinalIgnoreCase),
            Fsr4GpuTier.Rdna3Igpu => assetName.Contains("igpu", StringComparison.OrdinalIgnoreCase) &&
                                     assetName.Contains("rdna3", StringComparison.OrdinalIgnoreCase),
            _ => false
        };
    }

    private static string? ResolveOptiScalerPayloadDirectory(string stagingDir)
    {
        List<string> matches = EnumerateFilesBounded(stagingDir, 3)
            .Where(p => (string.Equals(Path.GetFileName(p), "OptiScaler.dll", StringComparison.OrdinalIgnoreCase) ||
                         string.Equals(Path.GetFileName(p), "dxgi.dll", StringComparison.OrdinalIgnoreCase)) &&
                        IsNonEmptyFile(p))
            .OrderBy(p => p.Length)
            .ToList();

        if (matches.Count == 0)
        {
            return null;
        }

        return Path.GetDirectoryName(matches[0]);
    }

    private static bool TryParseHashAndName(string line, out string hash, out string? name)
    {
        hash = string.Empty;
        name = null;

        string trimmed = line.Trim();
        if (trimmed.Length < 64)
        {
            return false;
        }

        string prefix = trimmed[..64];
        if (!IsHex64(prefix))
        {
            return false;
        }

        if (trimmed.Length == 64)
        {
            hash = prefix.ToLowerInvariant();
            return true;
        }

        if (!char.IsWhiteSpace(trimmed[64]))
        {
            return false;
        }

        hash = prefix.ToLowerInvariant();
        string rest = trimmed[64..].Trim();
        name = string.IsNullOrEmpty(rest) ? null : rest;
        return true;
    }

    internal static string? TryParseSha256Digest(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            return null;
        }

        string trimmed = raw.Trim();
        const string prefix = "sha256:";
        if (!trimmed.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string hex = trimmed[prefix.Length..].Trim();
        return IsHex64(hex) ? hex.ToLowerInvariant() : null;
    }

    private static string? TryGetAssetSha256Digest(JsonElement asset)
    {
        if (!asset.TryGetProperty("digest", out JsonElement digestEl) ||
            digestEl.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        return TryParseSha256Digest(digestEl.GetString());
    }

    private static bool IsHex64(string value) => IsHexLen(value, 64);

    private static bool IsHexLen(string value, int expectedLength)
    {
        if (value.Length != expectedLength)
        {
            return false;
        }

        foreach (char c in value)
        {
            bool isHex = (c >= '0' && c <= '9') ||
                         (c >= 'a' && c <= 'f') ||
                         (c >= 'A' && c <= 'F');
            if (!isHex)
            {
                return false;
            }
        }

        return true;
    }

    private static bool VerifyFileSha256(string filePath, string expectedHex)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        string actual = Convert.ToHexString(hash);
        return string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool VerifyGitBlobSha1(string filePath, string expectedHex)
    {
        using FileStream stream = File.OpenRead(filePath);
        using var hasher = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
        byte[] header = System.Text.Encoding.ASCII.GetBytes($"blob {stream.Length}\0");
        hasher.AppendData(header);

        byte[] buffer = new byte[81920];
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            hasher.AppendData(buffer.AsSpan(0, read));
        }

        byte[] hash = hasher.GetHashAndReset();
        string actual = Convert.ToHexString(hash);
        return string.Equals(actual, expectedHex, StringComparison.OrdinalIgnoreCase);
    }

    internal static HttpClient CreateDefaultHttpClient(TimeSpan? timeout = null) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };

    private static bool CanExtractSevenZipOnSystem() => FindSevenZipOrTarTool() is not null;

    private static bool IsSafeRelativeArchivePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        if (rawPath.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = rawPath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(normalized))
        {
            return false;
        }

        string[] segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "..")
            {
                return false;
            }
        }

        try
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cadence-archive-check"));
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(root, normalized));
            return combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool ValidateSevenZipListing(
        string listingOutput,
        bool isTar,
        int maxEntries,
        long maxTotalBytes,
        out string error)
    {
        error = string.Empty;
        if (listingOutput is null)
        {
            error = "Archive listing was null.";
            return false;
        }

        int entryCount = 0;
        long totalBytes = 0;
        string[] lines = listingOutput
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.None);

        if (isTar)
        {
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 9)
                {
                    continue;
                }

                string mode = parts[0];
                if (mode.StartsWith('l') || mode.StartsWith('h'))
                {
                    error = $"Archive contains blocked link entry ({mode}).";
                    return false;
                }

                if (!long.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long size))
                {
                    error = $"Archive listing contained invalid size token '{parts[4]}'.";
                    return false;
                }

                // Locate the 9th token start inside rawLine to preserve spaces in paths.
                int pos = 0;
                for (int t = 0; t < 8; t++)
                {
                    while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
                    while (pos < line.Length && !char.IsWhiteSpace(line[pos])) pos++;
                }
                while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
                string path = pos < line.Length ? line[pos..] : string.Empty;

                if (path.Contains(" -> ", StringComparison.Ordinal))
                {
                    error = $"Archive contains blocked link target: '{path}'.";
                    return false;
                }

                if (!IsSafeRelativeArchivePath(path))
                {
                    error = $"Blocked unsafe archive entry path: '{path}'.";
                    return false;
                }

                entryCount++;
                if (entryCount > maxEntries)
                {
                    error = $"Archive contains more than {maxEntries} entries.";
                    return false;
                }

                if (size > 0)
                {
                    if (size > maxTotalBytes || totalBytes > maxTotalBytes - size)
                    {
                        error = $"Archive exceeds maximum uncompressed size limit ({maxTotalBytes / (1024 * 1024)} MB).";
                        return false;
                    }
                    totalBytes += size;
                }
            }

            return true;
        }

        // 7z l -slt parser
        bool pastHeader = false;
        string? curPath = null;
        long curSize = 0;
        string? curAttrs = null;
        string? curMode = null;
        bool curHasLink = false;

        bool FlushEntry(out string flushError)
        {
            flushError = string.Empty;
            if (curPath is null)
            {
                return true;
            }

            if (curHasLink ||
                (!string.IsNullOrEmpty(curMode) && curMode.StartsWith('l')) ||
                (!string.IsNullOrEmpty(curAttrs) && curAttrs.Contains('L', StringComparison.Ordinal)))
            {
                flushError = $"Archive contains blocked symlink/reparse entry: '{curPath}'.";
                return false;
            }

            if (!IsSafeRelativeArchivePath(curPath))
            {
                flushError = $"Blocked unsafe archive entry path: '{curPath}'.";
                return false;
            }

            entryCount++;
            if (entryCount > maxEntries)
            {
                flushError = $"Archive contains more than {maxEntries} entries.";
                return false;
            }

            if (curSize > 0)
            {
                if (curSize > maxTotalBytes || totalBytes > maxTotalBytes - curSize)
                {
                    flushError = $"Archive exceeds maximum uncompressed size limit ({maxTotalBytes / (1024 * 1024)} MB).";
                    return false;
                }
                totalBytes += curSize;
            }

            curPath = null;
            curSize = 0;
            curAttrs = null;
            curMode = null;
            curHasLink = false;
            return true;
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (!pastHeader)
            {
                if (line.StartsWith("----------", StringComparison.Ordinal))
                {
                    pastHeader = true;
                }
                continue;
            }

            if (string.IsNullOrEmpty(line))
            {
                if (!FlushEntry(out error))
                {
                    return false;
                }
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            if (string.Equals(key, "Path", StringComparison.OrdinalIgnoreCase))
            {
                curPath = val;
            }
            else if (string.Equals(key, "Size", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long parsed))
                {
                    curSize = parsed;
                }
            }
            else if (string.Equals(key, "Attributes", StringComparison.OrdinalIgnoreCase))
            {
                curAttrs = val;
            }
            else if (string.Equals(key, "Mode", StringComparison.OrdinalIgnoreCase))
            {
                curMode = val;
            }
            else if ((string.Equals(key, "Symbolic Link", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(key, "Hard Link", StringComparison.OrdinalIgnoreCase)) &&
                     !string.IsNullOrWhiteSpace(val))
            {
                curHasLink = true;
            }
        }

        return FlushEntry(out error);
    }

    private static async Task<(bool Succeeded, string Output)> TryRunToolCaptureStdoutAsync(
        string exePath,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        const int maxStdoutChars = 8 * 1024 * 1024;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, string.Empty);
        }

        var sb = new StringBuilder();
        var buffer = new char[4096];
        bool exceeded = false;

        try
        {
            Task<string> drainErrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            while (true)
            {
                int read = await proc.StandardOutput.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (sb.Length + read > maxStdoutChars)
                {
                    exceeded = true;
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }
                    break;
                }

                sb.Append(buffer, 0, read);
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await drainErrTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore stderr drain errors after process exit.
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort child cleanup on cancellation.
            }

            throw;
        }

        if (exceeded || proc.ExitCode != 0)
        {
            return (false, string.Empty);
        }

        return (true, sb.ToString());
    }

    private static bool ValidateExtractedDirectorySafe(string rootDir, int maxEntries, long maxTotalBytes)
    {
        if (!Directory.Exists(rootDir))
        {
            return false;
        }

        int fileCount = 0;
        long totalBytes = 0;
        var stack = new Stack<string>();
        stack.Push(rootDir);

        try
        {
            while (stack.Count > 0)
            {
                string current = stack.Pop();
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                foreach (string file in Directory.GetFiles(current))
                {
                    FileAttributes attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    fileCount++;
                    if (fileCount > maxEntries)
                    {
                        return false;
                    }

                    long len = new FileInfo(file).Length;
                    if (len > maxTotalBytes || totalBytes > maxTotalBytes - len)
                    {
                        return false;
                    }
                    totalBytes += len;
                }

                foreach (string dir in Directory.GetDirectories(current))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    stack.Push(dir);
                }
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static async Task<bool> TryExtractSevenZipDefaultAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        (string exePath, bool isTar)? tool = FindSevenZipOrTarTool();
        if (!tool.HasValue)
        {
            return false;
        }

        // Pre-validate archive contents (traversal, symlinks, entry count, uncompressed size) before extracting.
        IReadOnlyList<string> listArgs = tool.Value.isTar
            ? ["-tvf", archivePath]
            : ["l", "-slt", archivePath];
        (bool listOk, string listing) = await TryRunToolCaptureStdoutAsync(tool.Value.exePath, listArgs, cancellationToken).ConfigureAwait(false);
        if (!listOk || !ValidateSevenZipListing(listing, tool.Value.isTar, MaxZipEntries, MaxZipUncompressedBytes, out _))
        {
            return false;
        }

        Directory.CreateDirectory(destinationDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = tool.Value.exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        if (tool.Value.isTar)
        {
            psi.ArgumentList.Add("-xf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(destinationDirectory);
        }
        else
        {
            psi.ArgumentList.Add("x");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add($"-o{destinationDirectory}");
            psi.ArgumentList.Add("-y");
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return false;
        }

        try
        {
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort child cleanup on cancellation.
            }

            throw;
        }

        if (proc.ExitCode != 0)
        {
            return false;
        }

        // Post-extraction verification: reject any reparse points, excess files, or size-bomb output.
        if (!ValidateExtractedDirectorySafe(destinationDirectory, MaxZipEntries, MaxZipUncompressedBytes))
        {
            TryDeleteDirectory(destinationDirectory);
            return false;
        }

        return true;
    }

    private static (string ExePath, bool IsTar)? FindSevenZipOrTarTool()
    {
        string[] fixed7z =
        [
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe"
        ];
        foreach (string p in fixed7z)
        {
            if (File.Exists(p))
            {
                return (p, false);
            }
        }

        // Windows 11 23H2+ (build 22631) includes libarchive bsdtar supporting .7z
        if (OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22631)
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string tar = Path.Combine(sysDir, "tar.exe");
            if (File.Exists(tar))
            {
                return (tar, true);
            }
        }

        return null;
    }

    private static void SwapDirectoryAtomically(string sourceDir, string targetDir)
    {
        string backupOld = $"{targetDir}.old-{Guid.NewGuid():N}";
        bool movedOld = false;

        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupOld);
                movedOld = true;
            }

            Directory.Move(sourceDir, targetDir);
            movedOld = false;
            TryDeleteDirectory(backupOld);
        }
        catch
        {
            if (movedOld && Directory.Exists(backupOld) && !Directory.Exists(targetDir))
            {
                try
                {
                    Directory.Move(backupOld, targetDir);
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
            throw;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // Treat unreadable entries as unsafe to traverse.
            return true;
        }
    }

    private static IEnumerable<string> EnumerateFilesBounded(string rootDir, int maxDepth)
    {
        if (IsReparsePoint(rootDir))
        {
            yield break;
        }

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
                if (IsReparsePoint(file))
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
                // Skip unreadable folders cleanly.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePoint(sub))
                {
                    continue;
                }

                stack.Push((sub, depth + 1));
            }
        }
    }

    private static void ResetDirectory(string path)
    {
        TryDeleteDirectory(path);
        Directory.CreateDirectory(path);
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
