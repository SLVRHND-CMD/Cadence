using System.IO;
using System.Net.Http;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerDownloader
{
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
}
