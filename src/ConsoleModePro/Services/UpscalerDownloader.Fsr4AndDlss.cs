using System.IO;
using System.Net.Http;
using System.Text.Json;
using ConsoleModePro.Models;
using ConsoleModePro.Services.Interfaces;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerDownloader
{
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
}
