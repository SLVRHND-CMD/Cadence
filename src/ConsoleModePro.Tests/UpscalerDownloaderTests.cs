using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using ConsoleModePro.Models;
using ConsoleModePro.Services;
using Xunit;

namespace ConsoleModePro.Tests;

public sealed class UpscalerDownloaderTests : IDisposable
{
    private readonly string _tempRoot;

    public UpscalerDownloaderTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cmpro-dl-{Guid.NewGuid():N}");
        Directory.CreateDirectory(_tempRoot);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_tempRoot))
            {
                Directory.Delete(_tempRoot, recursive: true);
            }
        }
        catch
        {
            // Ignore temp cleanup failure.
        }
    }

    private sealed class FakeHttpMessageHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        public List<string> RequestedUrls { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            RequestedUrls.Add(request.RequestUri?.ToString() ?? string.Empty);
            HttpResponseMessage response = _responder(request);
            response.RequestMessage ??= request;
            return Task.FromResult(response);
        }
    }

    private static byte[] CreateZipBytes(params (string EntryPath, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string entryPath, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(entryPath);
                using Stream s = entry.Open();
                using var writer = new StreamWriter(s, Encoding.UTF8);
                writer.Write(content);
            }
        }
        return ms.ToArray();
    }

    private static string Sha256Hex(byte[] bytes) => Convert.ToHexString(SHA256.HashData(bytes)).ToLowerInvariant();

    private static HttpResponseMessage JsonResponse(string json) =>
        new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage BytesResponse(byte[] bytes) =>
        new(HttpStatusCode.OK) { Content = new ByteArrayContent(bytes) };

    [Theory]
    [InlineData("https://api.github.com/repos/optiscaler/OptiScaler/releases/latest", true)]
    [InlineData("https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/v1/a.zip", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/123/a.zip", true)]
    [InlineData("https://release-assets.githubusercontent.com/a.zip", true)]
    [InlineData("https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/nvngx_dlss.dll", true)]
    [InlineData("http://github.com/insecure.zip", false)]
    [InlineData("https://evil.example.com/a.zip", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    public void IsAllowedDownloadUri_EnforcesHttpsAndGitHubHosts(string url, bool expected)
    {
        bool actual = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) && UpscalerDownloader.IsAllowedDownloadUri(uri);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void ParseChecksumForFile_HandlesSha256SumsAndSingleHashFiles()
    {
        const string shaSums =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  fsr4.1.2-cyboman-rx7000-2026-11-22.zip\n" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb *fsr4.1.2-cyboman-rx6000-2026-11-22.zip\r\n";

        Assert.Equal(
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            UpscalerDownloader.ParseChecksumForFile(shaSums, "fsr4.1.2-cyboman-rx6000-2026-11-22.zip"));
        Assert.Null(UpscalerDownloader.ParseChecksumForFile(shaSums, "missing.zip"));

        const string singleFile = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC\n";
        Assert.Equal(
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            UpscalerDownloader.ParseChecksumForFile(singleFile, "OptiScaler_BC250_v1.0.0-beta.1.zip"));
    }

    [Fact]
    public void ExtractZipSafely_BlocksZipSlipPathTraversal()
    {
        string evilZip = Path.Combine(_tempRoot, "evil.zip");
        File.WriteAllBytes(evilZip, CreateZipBytes(("../../escaped.dll", "evil")));

        string outDir = Path.Combine(_tempRoot, "extract_out");
        Assert.Throws<InvalidDataException>(() => UpscalerDownloader.ExtractZipSafely(evilZip, outDir));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "escaped.dll")));
    }

    [Theory]
    [InlineData(Fsr4GpuTier.Rx6000, "fsr4.1.2-cyboman-rx6000-2026-11-22.zip", "RX6000-EXACT", "RX6000-LOSSY")]
    [InlineData(Fsr4GpuTier.Rx7000, "fsr4.1.2-cyboman-rx7000-2026-11-22.zip", "RX7000-EXACT", "RX7000-LOSSY")]
    [InlineData(Fsr4GpuTier.Rdna2Igpu, "fsr4.1.2-igpu-cyboman-rdna2-2026-11-22.zip", "RDNA2I-EXACT", "RDNA2I-LOSSY")]
    [InlineData(Fsr4GpuTier.Rdna3Igpu, "fsr4.1.2-igpu-cyboman-rdna3-2026-11-22.zip", "RDNA3I-EXACT", "RDNA3I-LOSSY")]
    public async Task DownloadFsr4OverridesAsync_MatchesTier_VerifiesSha256_AndIntegratesWithUpscalerManager(
        Fsr4GpuTier tier,
        string expectedAssetName,
        string exactBytes,
        string lossyBytes)
    {
        byte[] rx6Zip = CreateZipBytes(
            ("exact/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rx6000 ? exactBytes : "other"),
            ("lossy/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rx6000 ? lossyBytes : "other"));
        byte[] rx7Zip = CreateZipBytes(
            ("exact/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rx7000 ? exactBytes : "other"),
            ("lossy/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rx7000 ? lossyBytes : "other"));
        byte[] igpu2Zip = CreateZipBytes(
            ("exact/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rdna2Igpu ? exactBytes : "other"),
            ("lossy/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rdna2Igpu ? lossyBytes : "other"));
        byte[] igpu3Zip = CreateZipBytes(
            ("exact/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rdna3Igpu ? exactBytes : "other"),
            ("lossy/" + UpscalerManager.FidelityFxUpscalerDllName, tier == Fsr4GpuTier.Rdna3Igpu ? lossyBytes : "other"));

        string shaSums =
            $"{Sha256Hex(rx6Zip)}  fsr4.1.2-cyboman-rx6000-2026-11-22.zip\n" +
            $"{Sha256Hex(rx7Zip)}  fsr4.1.2-cyboman-rx7000-2026-11-22.zip\n" +
            $"{Sha256Hex(igpu2Zip)}  fsr4.1.2-igpu-cyboman-rdna2-2026-11-22.zip\n" +
            $"{Sha256Hex(igpu3Zip)}  fsr4.1.2-igpu-cyboman-rdna3-2026-11-22.zip\n";

        const string releaseJson = """
        {
          "tag_name": "dll-2026-11-22",
          "assets": [
            { "name": "fsr4.1.2-cyboman-rx6000-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-cyboman-rx6000-2026-11-22.zip" },
            { "name": "fsr4.1.2-cyboman-rx7000-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-cyboman-rx7000-2026-11-22.zip" },
            { "name": "fsr4.1.2-igpu-cyboman-rdna2-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-igpu-cyboman-rdna2-2026-11-22.zip" },
            { "name": "fsr4.1.2-igpu-cyboman-rdna3-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-igpu-cyboman-rdna3-2026-11-22.zip" },
            { "name": "SHA256SUMS", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/SHA256SUMS" }
          ]
        }
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest")) return JsonResponse(releaseJson);
            if (url.EndsWith("rx6000-2026-11-22.zip")) return BytesResponse(rx6Zip);
            if (url.EndsWith("rx7000-2026-11-22.zip")) return BytesResponse(rx7Zip);
            if (url.EndsWith("rdna2-2026-11-22.zip")) return BytesResponse(igpu2Zip);
            if (url.EndsWith("rdna3-2026-11-22.zip")) return BytesResponse(igpu3Zip);
            if (url.EndsWith("SHA256SUMS")) return BytesResponse(Encoding.UTF8.GetBytes(shaSums));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var downloader = new UpscalerDownloader(httpClient: http);

        UpscalerDownloadResult res = await downloader.DownloadFsr4OverridesAsync(_tempRoot, tier);

        Assert.True(res.Succeeded, res.Message);
        Assert.Equal("dll-2026-11-22", res.VersionTag);
        Assert.Contains(handler.RequestedUrls, u => u.EndsWith(expectedAssetName));

        // Verify UpscalerManager immediately resolves exact & lossy presets from downloaded folder
        var mgr = new UpscalerManager(amdDriverFsr4Probe: () => true);
        var global = new GlobalSettings { Fsr4OverrideLibraryDirectory = res.InstalledDirectory };
        string? resolvedLossy = mgr.ResolveOverrideDllPath(
            new GameProfile { ExeName = "game.exe", Fsr4OverrideVariant = Fsr4OverrideVariant.R2Lossy },
            global);
        Assert.NotNull(resolvedLossy);
        Assert.Equal(lossyBytes, File.ReadAllText(resolvedLossy!));
    }

    [Fact]
    public async Task DownloadFsr4OverridesAsync_FailsCleanlyOnChecksumMismatch()
    {
        byte[] zipBytes = CreateZipBytes(("exact/" + UpscalerManager.FidelityFxUpscalerDllName, "payload"));
        const string badShaSums = "0000000000000000000000000000000000000000000000000000000000000000  fsr4.1.2-cyboman-rx6000-2026-11-22.zip\n";
        const string releaseJson = """
        {
          "tag_name": "dll-2026-11-22",
          "assets": [
            { "name": "fsr4.1.2-cyboman-rx6000-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-cyboman-rx6000-2026-11-22.zip" },
            { "name": "SHA256SUMS", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/SHA256SUMS" }
          ]
        }
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest")) return JsonResponse(releaseJson);
            if (url.EndsWith(".zip")) return BytesResponse(zipBytes);
            if (url.EndsWith("SHA256SUMS")) return BytesResponse(Encoding.UTF8.GetBytes(badShaSums));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var downloader = new UpscalerDownloader(httpClient: http);

        UpscalerDownloadResult res = await downloader.DownloadFsr4OverridesAsync(_tempRoot, Fsr4GpuTier.Rx6000);
        Assert.False(res.Succeeded);
        Assert.Contains("SHA-256", res.Message);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "Upscalers", "FSR4Overrides-Rx6000")));
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    [Fact]
    public async Task DownloadOptiScalerAsync_UsesOfficial7zWhenSupported_AndFallsBackToBc250ZipWhenNot()
    {
        byte[] official7z = Encoding.UTF8.GetBytes("FAKE-7Z-ARCHIVE");
        string officialSha = $"{Sha256Hex(official7z)}  Optiscaler_0.9.5-final.20261116.7z\n";
        const string officialJson = """
        {
          "tag_name": "v0.9.5",
          "assets": [
            { "name": "Optiscaler_0.9.5-final.20261116.7z", "browser_download_url": "https://github.com/optiscaler/OptiScaler/releases/download/v0.9.5/Optiscaler_0.9.5-final.20261116.7z" },
            { "name": "Optiscaler_0.9.5-final.20261116.7z.sha256", "browser_download_url": "https://github.com/optiscaler/OptiScaler/releases/download/v0.9.5/Optiscaler_0.9.5-final.20261116.7z.sha256" }
          ]
        }
        """;

        byte[] bc250Zip = CreateZipBytes(
            ("OptiScaler.dll", "BC250-OPTISCALER"),
            ("OptiScaler.ini", "[Upscalers]\r\nDx12Upscaler=fsr31\r\n"));
        string bc250Sha = $"{Sha256Hex(bc250Zip)}  OptiScaler_BC250_v1.0.0-beta.1.zip\n";
        const string bc250Json = """
        [
          {
            "tag_name": "v1.0.0-beta.1",
            "assets": [
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip" },
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip.sha256", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip.sha256" }
            ]
          }
        ]
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest")) return JsonResponse(officialJson);
            if (url.Contains("api.github.com/repos/tuncer-scout24/OptiScaler-BC250/releases")) return JsonResponse(bc250Json);
            if (url.EndsWith(".7z.sha256")) return BytesResponse(Encoding.UTF8.GetBytes(officialSha));
            if (url.EndsWith(".7z")) return BytesResponse(official7z);
            if (url.EndsWith(".zip.sha256")) return BytesResponse(Encoding.UTF8.GetBytes(bc250Sha));
            if (url.EndsWith(".zip")) return BytesResponse(bc250Zip);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);

        // Case A: 7z extraction unavailable -> seamless fallback to OptiScaler-BC250 verified ZIP
        var dlNo7z = new UpscalerDownloader(httpClient: http, canExtractSevenZip: () => false);
        UpscalerDownloadResult resFallback = await dlNo7z.DownloadOptiScalerAsync(_tempRoot);
        Assert.True(resFallback.Succeeded, resFallback.Message);
        Assert.Equal("tuncer-scout24/OptiScaler-BC250", resFallback.SourceName);
        Assert.Equal("BC250-OPTISCALER", File.ReadAllText(Path.Combine(resFallback.InstalledDirectory, "OptiScaler.dll")));

        // Case B: 7z extraction supported -> installs official OptiScaler release directly
        var dlWith7z = new UpscalerDownloader(
            httpClient: http,
            canExtractSevenZip: () => true,
            sevenZipExtractor: (_, destDir, _) =>
            {
                string inner = Path.Combine(destDir, "Optiscaler_0.9.5");
                Directory.CreateDirectory(inner);
                File.WriteAllText(Path.Combine(inner, "OptiScaler.dll"), "OFFICIAL-0.9.5");
                return Task.FromResult(true);
            });

        UpscalerDownloadResult resOfficial = await dlWith7z.DownloadOptiScalerAsync(_tempRoot);
        Assert.True(resOfficial.Succeeded, resOfficial.Message);
        Assert.Equal("optiscaler/OptiScaler", resOfficial.SourceName);
        Assert.Equal("v0.9.5", resOfficial.VersionTag);
        Assert.Equal("OFFICIAL-0.9.5", File.ReadAllText(Path.Combine(resOfficial.InstalledDirectory, "OptiScaler.dll")));
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    [Fact]
    public async Task DownloadOptiScalerAsync_FallsBackWhenOfficialReleaseOmitsSha256AndDigest()
    {
        const string officialJson = """
        {
          "tag_name": "v0.9.6",
          "assets": [
            { "name": "Optiscaler_0.9.6.7z", "browser_download_url": "https://github.com/optiscaler/OptiScaler/releases/download/v0.9.6/Optiscaler_0.9.6.7z" }
          ]
        }
        """;

        // Case A: BC250 fallback is unavailable -> fails cleanly without leaving temp files.
        var handlerNoFallback = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest")) return JsonResponse(officialJson);
            if (url.EndsWith(".7z")) return BytesResponse(Encoding.UTF8.GetBytes("FAKE-7Z-ARCHIVE"));
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var http = new HttpClient(handlerNoFallback))
        {
            var dl = new UpscalerDownloader(httpClient: http, canExtractSevenZip: () => true, sevenZipExtractor: (_, _, _) => Task.FromResult(true));
            UpscalerDownloadResult result = await dl.DownloadOptiScalerAsync(_tempRoot);
            Assert.False(result.Succeeded);
            AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
        }

        // Case B: BC250 fallback provides a verified ZIP -> falls back seamlessly.
        byte[] bc250Zip = CreateZipBytes(("OptiScaler.dll", "BC250-FALLBACK-DLL"));
        string bc250Sha = $"{Sha256Hex(bc250Zip)}  OptiScaler_BC250_v1.0.0-beta.1.zip\n";
        const string bc250Json = """
        [
          {
            "tag_name": "v1.0.0-beta.1",
            "assets": [
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip" },
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip.sha256", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip.sha256" }
            ]
          }
        ]
        """;

        var handlerWithFallback = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest")) return JsonResponse(officialJson);
            if (url.Contains("api.github.com/repos/tuncer-scout24/OptiScaler-BC250/releases")) return JsonResponse(bc250Json);
            if (url.EndsWith(".7z")) return BytesResponse(Encoding.UTF8.GetBytes("FAKE-7Z-ARCHIVE"));
            if (url.EndsWith(".zip.sha256")) return BytesResponse(Encoding.UTF8.GetBytes(bc250Sha));
            if (url.EndsWith(".zip")) return BytesResponse(bc250Zip);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using (var http = new HttpClient(handlerWithFallback))
        {
            var dl = new UpscalerDownloader(httpClient: http, canExtractSevenZip: () => true, sevenZipExtractor: (_, _, _) => Task.FromResult(true));
            UpscalerDownloadResult result = await dl.DownloadOptiScalerAsync(_tempRoot);
            Assert.True(result.Succeeded, result.Message);
            Assert.Equal("tuncer-scout24/OptiScaler-BC250", result.SourceName);
            Assert.Equal("BC250-FALLBACK-DLL", File.ReadAllText(Path.Combine(result.InstalledDirectory, "OptiScaler.dll")));
            AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
        }
    }

    [Fact]
    public async Task DownloadOptiScalerAsync_VerifiesOfficialReleaseUsingGitHubAssetDigest()
    {
        byte[] archiveBytes = Encoding.UTF8.GetBytes("OFFICIAL-7Z-WITH-DIGEST");
        string digest = $"sha256:{Sha256Hex(archiveBytes)}";
        string officialJson = $$"""
        {
          "tag_name": "v0.9.5",
          "assets": [
            {
              "name": "Optiscaler_0.9.5-final.20261116.7z",
              "digest": "{{digest}}",
              "browser_download_url": "https://github.com/optiscaler/OptiScaler/releases/download/v0.9.5/Optiscaler_0.9.5-final.20261116.7z"
            }
          ]
        }
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest")) return JsonResponse(officialJson);
            if (url.EndsWith(".7z")) return BytesResponse(archiveBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var dl = new UpscalerDownloader(
            httpClient: http,
            canExtractSevenZip: () => true,
            sevenZipExtractor: (_, destDir, _) =>
            {
                Directory.CreateDirectory(destDir);
                File.WriteAllText(Path.Combine(destDir, "OptiScaler.dll"), "OFFICIAL-DIGEST-VERIFIED");
                return Task.FromResult(true);
            });

        UpscalerDownloadResult result = await dl.DownloadOptiScalerAsync(_tempRoot);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("optiscaler/OptiScaler", result.SourceName);
        Assert.Equal("v0.9.5", result.VersionTag);
        Assert.Equal("OFFICIAL-DIGEST-VERIFIED", File.ReadAllText(Path.Combine(result.InstalledDirectory, "OptiScaler.dll")));
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    [Fact]
    public async Task DownloadOptiScalerAsync_RejectsMismatchedGitHubAssetDigest()
    {
        byte[] archiveBytes = Encoding.UTF8.GetBytes("TAMPERED-7Z-ARCHIVE");
        string badDigest = $"sha256:{new string('0', 64)}";
        string officialJson = $$"""
        {
          "tag_name": "v0.9.5",
          "assets": [
            {
              "name": "Optiscaler_0.9.5-final.20261116.7z",
              "digest": "{{badDigest}}",
              "browser_download_url": "https://github.com/optiscaler/OptiScaler/releases/download/v0.9.5/Optiscaler_0.9.5-final.20261116.7z"
            }
          ]
        }
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest")) return JsonResponse(officialJson);
            if (url.EndsWith(".7z")) return BytesResponse(archiveBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var dl = new UpscalerDownloader(
            httpClient: http,
            canExtractSevenZip: () => true,
            sevenZipExtractor: (_, _, _) => Task.FromResult(true));

        UpscalerDownloadResult result = await dl.DownloadOptiScalerAsync(_tempRoot);
        Assert.False(result.Succeeded);
        Assert.Contains("SHA-256", result.Message, StringComparison.OrdinalIgnoreCase);
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    private static string GitBlobSha1Hex(byte[] bytes)
    {
        byte[] header = Encoding.ASCII.GetBytes($"blob {bytes.Length}\0");
        byte[] combined = new byte[header.Length + bytes.Length];
        Buffer.BlockCopy(header, 0, combined, 0, header.Length);
        Buffer.BlockCopy(bytes, 0, combined, header.Length, bytes.Length);
        return Convert.ToHexString(SHA1.HashData(combined)).ToLowerInvariant();
    }

    [Fact]
    public async Task DownloadNvidiaDlssAsync_DownloadsAndVerifiesGitBlobSha1()
    {
        byte[] dlssBytes = Encoding.UTF8.GetBytes("FAKE-NVNGX-DLSS");
        byte[] dlssgBytes = Encoding.UTF8.GetBytes("FAKE-NVNGX-DLSSG");
        byte[] dlssdBytes = Encoding.UTF8.GetBytes("FAKE-NVNGX-DLSSD");

        const string tagsJson = """[{"name":"v310.9.16"}]""";
        string contentsJson = $$"""
        [
          { "name": "nvngx_dlss.dll", "sha": "{{GitBlobSha1Hex(dlssBytes)}}", "download_url": "https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/nvngx_dlss.dll" },
          { "name": "nvngx_dlssg.dll", "sha": "{{GitBlobSha1Hex(dlssgBytes)}}", "download_url": "https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/nvngx_dlssg.dll" },
          { "name": "nvngx_dlssd.dll", "sha": "{{GitBlobSha1Hex(dlssdBytes)}}", "download_url": "https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/nvngx_dlssd.dll" },
          { "name": "README.txt", "sha": "0000000000000000000000000000000000000000", "download_url": "https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/README.txt" }
        ]
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("repos/NVIDIA/DLSS/tags")) return JsonResponse(tagsJson);
            if (url.Contains("repos/NVIDIA/DLSS/contents/lib/Windows_x86_64/rel")) return JsonResponse(contentsJson);
            if (url.EndsWith("/nvngx_dlss.dll")) return BytesResponse(dlssBytes);
            if (url.EndsWith("/nvngx_dlssg.dll")) return BytesResponse(dlssgBytes);
            if (url.EndsWith("/nvngx_dlssd.dll")) return BytesResponse(dlssdBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var downloader = new UpscalerDownloader(httpClient: http);

        UpscalerDownloadResult result = await downloader.DownloadNvidiaDlssAsync(_tempRoot);
        Assert.True(result.Succeeded, result.Message);
        Assert.Equal("v310.9.16", result.VersionTag);
        Assert.Equal("NVIDIA/DLSS", result.SourceName);
        Assert.Equal(Path.Combine(_tempRoot, "Upscalers", "DLSS"), result.InstalledDirectory);
        Assert.Equal(dlssBytes, File.ReadAllBytes(Path.Combine(result.InstalledDirectory, "nvngx_dlss.dll")));
        Assert.Equal(dlssgBytes, File.ReadAllBytes(Path.Combine(result.InstalledDirectory, "nvngx_dlssg.dll")));
        Assert.Equal(dlssdBytes, File.ReadAllBytes(Path.Combine(result.InstalledDirectory, "nvngx_dlssd.dll")));
        Assert.False(File.Exists(Path.Combine(result.InstalledDirectory, "README.txt")));
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    [Fact]
    public async Task DownloadNvidiaDlssAsync_RejectsTamperedDllAndCleansUp()
    {
        byte[] tamperedBytes = Encoding.UTF8.GetBytes("TAMPERED-NVNGX-DLSS");
        const string tagsJson = """[{"name":"v310.9.16"}]""";
        string contentsJson = $$"""
        [
          { "name": "nvngx_dlss.dll", "sha": "{{new string('a', 40)}}", "download_url": "https://raw.githubusercontent.com/NVIDIA/DLSS/main/lib/Windows_x86_64/rel/nvngx_dlss.dll" }
        ]
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("repos/NVIDIA/DLSS/tags")) return JsonResponse(tagsJson);
            if (url.Contains("repos/NVIDIA/DLSS/contents/lib/Windows_x86_64/rel")) return JsonResponse(contentsJson);
            if (url.EndsWith("/nvngx_dlss.dll")) return BytesResponse(tamperedBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var downloader = new UpscalerDownloader(httpClient: http);

        UpscalerDownloadResult result = await downloader.DownloadNvidiaDlssAsync(_tempRoot);
        Assert.False(result.Succeeded);
        Assert.Contains("SHA-1", result.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(_tempRoot, "Upscalers", "DLSS")));
        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    [Fact]
    public async Task SendWithValidatedRedirectsAsync_BlocksDisallowedRedirectHostBeforeFollowing()
    {
        int calls = 0;
        var handler = new FakeHttpMessageHandler(req =>
        {
            calls++;
            var redirect = new HttpResponseMessage(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://evil.example/payload.zip");
            return redirect;
        });

        using var http = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UpscalerDownloader.SendWithValidatedRedirectsAsync(
                http,
                new Uri("https://github.com/SLVRHND-CMD/Cadence/releases/latest"),
                "Cadence/1.6.1",
                acceptJson: false,
                HttpCompletionOption.ResponseContentRead,
                CancellationToken.None));

        Assert.Equal(1, calls);
    }

    [Fact]
    public async Task DownloadFsr4OverridesAsync_FailedOrCancelledDownload_CleansUpTempAndStagingFiles()
    {
        const string releaseJson = """
        {
          "tag_name": "dll-2026-11-22",
          "assets": [
            { "name": "fsr4.1.2-cyboman-rx6000-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-cyboman-rx6000-2026-11-22.zip" }
          ]
        }
        """;

        string upscalersRoot = Path.Combine(_tempRoot, "Upscalers");

        // Case 1: Mid-stream cancellation cleans up partial .tmp archive and staging directory.
        using var cts = new CancellationTokenSource();
        var cancelHandler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest")) return JsonResponse(releaseJson);
            if (url.EndsWith(".zip"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StreamContent(new CancelingStream(cts))
                };
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var cancelHttp = new HttpClient(cancelHandler);
        var cancelDownloader = new UpscalerDownloader(httpClient: cancelHttp);

        UpscalerDownloadResult cancelRes = await cancelDownloader.DownloadFsr4OverridesAsync(
            _tempRoot,
            Fsr4GpuTier.Rx6000,
            cancellationToken: cts.Token);

        Assert.False(cancelRes.Succeeded);
        Assert.Contains("canceled", cancelRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(upscalersRoot, "FSR4Overrides-Rx6000")));
        AssertNoTempOrStagingLeftovers(upscalersRoot);

        // Case 2: HTTP server failure returns user-friendly error and leaves no .tmp or .staging files.
        var errorHandler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("/releases/latest")) return JsonResponse(releaseJson);
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        using var errorHttp = new HttpClient(errorHandler);
        var errorDownloader = new UpscalerDownloader(httpClient: errorHttp);

        UpscalerDownloadResult errorRes = await errorDownloader.DownloadFsr4OverridesAsync(_tempRoot, Fsr4GpuTier.Rx6000);

        Assert.False(errorRes.Succeeded);
        Assert.Contains("network error", errorRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.False(Directory.Exists(Path.Combine(upscalersRoot, "FSR4Overrides-Rx6000")));
        AssertNoTempOrStagingLeftovers(upscalersRoot);
    }

    [Fact]
    public async Task DownloadOptiScalerAsync_CorruptArchiveOrCancellation_CleansUpStagingAndPreservesExistingInstall()
    {
        string upscalersRoot = Path.Combine(_tempRoot, "Upscalers");
        string existingOptiDir = Path.Combine(upscalersRoot, "OptiScaler");
        Directory.CreateDirectory(existingOptiDir);
        File.WriteAllText(Path.Combine(existingOptiDir, "OptiScaler.dll"), "EXISTING-GOOD-OPTISCALER");

        byte[] corruptBytes = Encoding.UTF8.GetBytes("NOT-A-VALID-ZIP-ARCHIVE");
        string corruptSha = $"{Sha256Hex(corruptBytes)}  OptiScaler_BC250_v1.0.0-beta.1.zip\n";
        const string bc250Json = """
        [
          {
            "tag_name": "v1.0.0-beta.1",
            "assets": [
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip" },
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip.sha256", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip.sha256" }
            ]
          }
        ]
        """;

        var corruptHandler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("api.github.com/repos/optiscaler/OptiScaler/releases/latest"))
            {
                return new HttpResponseMessage(HttpStatusCode.NotFound);
            }
            if (url.Contains("api.github.com/repos/tuncer-scout24/OptiScaler-BC250/releases"))
            {
                return JsonResponse(bc250Json);
            }
            if (url.EndsWith(".zip.sha256"))
            {
                return BytesResponse(Encoding.UTF8.GetBytes(corruptSha));
            }
            if (url.EndsWith(".zip"))
            {
                return BytesResponse(corruptBytes);
            }
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(corruptHandler);
        var downloader = new UpscalerDownloader(httpClient: http, canExtractSevenZip: () => false);

        UpscalerDownloadResult corruptRes = await downloader.DownloadOptiScalerAsync(_tempRoot);

        Assert.False(corruptRes.Succeeded);
        Assert.Contains("corrupted", corruptRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("EXISTING-GOOD-OPTISCALER", File.ReadAllText(Path.Combine(existingOptiDir, "OptiScaler.dll")));
        AssertNoTempOrStagingLeftovers(upscalersRoot);

        // Pre-canceled token returns cleanly without touching existing files or leaving temp artifacts.
        using var preCanceled = new CancellationTokenSource();
        preCanceled.Cancel();
        UpscalerDownloadResult canceledRes = await downloader.DownloadOptiScalerAsync(_tempRoot, cancellationToken: preCanceled.Token);
        Assert.False(canceledRes.Succeeded);
        Assert.Contains("canceled", canceledRes.Message, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("EXISTING-GOOD-OPTISCALER", File.ReadAllText(Path.Combine(existingOptiDir, "OptiScaler.dll")));
        AssertNoTempOrStagingLeftovers(upscalersRoot);
    }

    [Fact]
    public async Task DownloadMissingChecksumAssets_FailClosedForFsr4AndBc250()
    {
        byte[] dummyZip = CreateZipBytes(("exact/" + UpscalerManager.FidelityFxUpscalerDllName, "EXACT"));
        const string fsr4NoSumsJson = """
        {
          "tag_name": "dll-2026-11-22",
          "assets": [
            { "name": "fsr4.1.2-cyboman-rx6000-2026-11-22.zip", "browser_download_url": "https://github.com/zgauthier2000/fsr4-shader-performance-overrides/releases/download/dll-2026-11-22/fsr4.1.2-cyboman-rx6000-2026-11-22.zip" }
          ]
        }
        """;
        const string bc250NoShaJson = """
        [
          {
            "tag_name": "v1.0.0-beta.1",
            "assets": [
              { "name": "OptiScaler_BC250_v1.0.0-beta.1.zip", "browser_download_url": "https://github.com/tuncer-scout24/OptiScaler-BC250/releases/download/v1.0.0-beta.1/OptiScaler_BC250_v1.0.0-beta.1.zip" }
            ]
          }
        ]
        """;

        var handler = new FakeHttpMessageHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.Contains("zgauthier2000/fsr4-shader-performance-overrides/releases/latest")) return JsonResponse(fsr4NoSumsJson);
            if (url.Contains("optiscaler/OptiScaler/releases/latest")) return new HttpResponseMessage(HttpStatusCode.NotFound);
            if (url.Contains("tuncer-scout24/OptiScaler-BC250/releases")) return JsonResponse(bc250NoShaJson);
            if (url.EndsWith(".zip")) return BytesResponse(dummyZip);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        using var http = new HttpClient(handler);
        var downloader = new UpscalerDownloader(httpClient: http, canExtractSevenZip: () => false);

        UpscalerDownloadResult fsr4Res = await downloader.DownloadFsr4OverridesAsync(_tempRoot, Fsr4GpuTier.Rx6000);
        Assert.False(fsr4Res.Succeeded);
        Assert.Contains("SHA256SUMS", fsr4Res.Message, StringComparison.OrdinalIgnoreCase);

        UpscalerDownloadResult bc250Res = await downloader.DownloadOptiScalerAsync(_tempRoot);
        Assert.False(bc250Res.Succeeded);
        Assert.Contains("SHA-256", bc250Res.Message, StringComparison.OrdinalIgnoreCase);

        AssertNoTempOrStagingLeftovers(Path.Combine(_tempRoot, "Upscalers"));
    }

    private static void AssertNoTempOrStagingLeftovers(string upscalersRoot)
    {
        if (!Directory.Exists(upscalersRoot))
        {
            return;
        }

        string[] entries = Directory.GetFileSystemEntries(upscalersRoot);
        Assert.DoesNotContain(entries, p =>
        {
            string name = Path.GetFileName(p);
            return name.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains(".staging-", StringComparison.OrdinalIgnoreCase) ||
                   name.Contains(".old-", StringComparison.OrdinalIgnoreCase);
        });
    }

    private sealed class CancelingStream : Stream
    {
        private readonly CancellationTokenSource _cts;
        private int _reads;

        public CancelingStream(CancellationTokenSource cts)
        {
            _cts = cts;
        }

        public override bool CanRead => true;
        public override bool CanSeek => false;
        public override bool CanWrite => false;
        public override long Length => throw new NotSupportedException();
        public override long Position
        {
            get => throw new NotSupportedException();
            set => throw new NotSupportedException();
        }

        public override void Flush() { }

        public override int Read(byte[] buffer, int offset, int count)
        {
            if (_reads++ == 0)
            {
                byte[] chunk = Encoding.UTF8.GetBytes("PARTIAL-ARCHIVE-BYTES");
                int toCopy = Math.Min(chunk.Length, count);
                Buffer.BlockCopy(chunk, 0, buffer, offset, toCopy);
                return toCopy;
            }

            _cts.Cancel();
            throw new OperationCanceledException(_cts.Token);
        }

        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            if (_reads++ == 0)
            {
                byte[] chunk = Encoding.UTF8.GetBytes("PARTIAL-ARCHIVE-BYTES");
                int toCopy = Math.Min(chunk.Length, buffer.Length);
                chunk.AsSpan(0, toCopy).CopyTo(buffer.Span);
                return ValueTask.FromResult(toCopy);
            }

            _cts.Cancel();
            return ValueTask.FromCanceled<int>(_cts.Token);
        }

        public override long Seek(long offset, SeekOrigin origin) => throw new NotSupportedException();
        public override void SetLength(long value) => throw new NotSupportedException();
        public override void Write(byte[] buffer, int offset, int count) => throw new NotSupportedException();
    }

    [Fact]
    public void ValidateSevenZipListing_BlocksTraversalSymlinksAndBombs()
    {
        // Valid 7z -slt listing
        const string valid7z = """
            Listing archive: optiscaler.7z
            ----------
            Path = OptiScaler.dll
            Size = 1024
            Attributes = A
            Mode = -rw-r--r--

            Path = nvngx_dlss.dll
            Size = 2048
            Attributes = A
            """;
        Assert.True(UpscalerDownloader.ValidateSevenZipListing(valid7z, isTar: false, maxEntries: 10, maxTotalBytes: 8192, out _));

        // 7z traversal
        const string traversal7z = """
            ----------
            Path = ../outside.dll
            Size = 128
            Attributes = A
            """;
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(traversal7z, isTar: false, maxEntries: 10, maxTotalBytes: 8192, out _));

        // 7z Windows absolute path
        const string abs7z = """
            ----------
            Path = C:\Windows\evil.dll
            Size = 128
            Attributes = A
            """;
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(abs7z, isTar: false, maxEntries: 10, maxTotalBytes: 8192, out _));

        // 7z symlink via Mode / Symbolic Link
        const string symlink7z = """
            ----------
            Path = link.dll
            Size = 16
            Mode = lrwxrwxrwx
            Symbolic Link = C:\Windows\System32\kernel32.dll
            """;
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(symlink7z, isTar: false, maxEntries: 10, maxTotalBytes: 8192, out _));
        string symlink7zCrlf = symlink7z.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(symlink7zCrlf, isTar: false, maxEntries: 10, maxTotalBytes: 8192, out _));

        // 7z size bomb & entry-count bomb
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(valid7z, isTar: false, maxEntries: 10, maxTotalBytes: 2500, out _));
        string valid7zCrlf = valid7z.Replace("\r\n", "\n", StringComparison.Ordinal).Replace("\n", "\r\n", StringComparison.Ordinal);
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(valid7zCrlf, isTar: false, maxEntries: 10, maxTotalBytes: 2500, out _));
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(valid7z, isTar: false, maxEntries: 1, maxTotalBytes: 8192, out _));

        // Valid tar -tvf listing
        const string validTar = """
            -rw-r--r-- 0 user group 1024 Dec 25 12:00 OptiScaler.dll
            -rw-r--r-- 0 user group 2048 Dec 25 12:00 sub/helper.dll
            """;
        Assert.True(UpscalerDownloader.ValidateSevenZipListing(validTar, isTar: true, maxEntries: 10, maxTotalBytes: 8192, out _));

        // tar symlink
        const string symlinkTar = "lrwxrwxrwx 0 user group 0 Dec 25 12:00 link.dll -> /etc/passwd";
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(symlinkTar, isTar: true, maxEntries: 10, maxTotalBytes: 8192, out _));

        // tar traversal
        const string traversalTar = "-rw-r--r-- 0 user group 64 Dec 25 12:00 ../outside.dll";
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(traversalTar, isTar: true, maxEntries: 10, maxTotalBytes: 8192, out _));

        // tar size bomb & entry-count bomb
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(validTar, isTar: true, maxEntries: 10, maxTotalBytes: 2500, out _));
        Assert.False(UpscalerDownloader.ValidateSevenZipListing(validTar, isTar: true, maxEntries: 1, maxTotalBytes: 8192, out _));
    }
}
