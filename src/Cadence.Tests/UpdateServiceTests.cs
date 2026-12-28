using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using Cadence.Services;
using Cadence.Services.Interfaces;
using Xunit;

namespace Cadence.Tests;

public sealed class UpdateServiceTests : IDisposable
{
    private readonly string _tempRoot;

    public UpdateServiceTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cadence-upd-test-{Guid.NewGuid():N}");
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

    private sealed class FakeHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public FakeHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        {
            _responder = responder;
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            HttpResponseMessage resp = _responder(request);
            resp.RequestMessage ??= request;
            return Task.FromResult(resp);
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

    [Theory]
    [InlineData("v1.3.0", true)]
    [InlineData("v1.2.1", true)]
    [InlineData("v2.0.0", true)]
    [InlineData("v1.2.0", false)]
    [InlineData("v1.1.0", false)]
    [InlineData("v1.3.0-beta.1", false)]
    [InlineData("invalid", false)]
    public void IsNewerVersion_ComparesSemVerAndSkipsPrereleases(string tag, bool expected)
    {
        Assert.Equal(expected, UpdateService.IsNewerVersion(tag, new Version(1, 2, 0)));
    }

    [Fact]
    public void IsNewerVersion_ReturnsFalseForDevZeroVersion()
    {
        Assert.False(UpdateService.IsNewerVersion("v1.7.0", new Version(0, 0, 0)));
    }

    [Fact]
    public async Task CheckForUpdateAsync_FindsCadencePackageAndSha256Sums()
    {
        const string releaseJson = """
        {
          "tag_name": "v1.3.0",
          "html_url": "https://github.com/SLVRHND-CMD/Cadence/releases/tag/v1.3.0",
          "prerelease": false,
          "assets": [
            { "name": "Cadence-v1.3.0-win-x64.zip", "browser_download_url": "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip" },
            { "name": "SHA256SUMS.txt", "browser_download_url": "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/SHA256SUMS.txt" }
          ]
        }
        """;

        using var http = new HttpClient(new FakeHandler(_ =>
            new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(releaseJson, Encoding.UTF8, "application/json")
            }));

        var updater = new UpdateService(httpClient: http, currentVersion: new Version(1, 2, 0));
        UpdateCheckResult available = await updater.CheckForUpdateAsync();
        Assert.True(available.UpdateAvailable);
        Assert.Equal("v1.3.0", available.LatestVersion);
        Assert.Equal("Cadence-v1.3.0-win-x64.zip", available.AssetName);
        Assert.Contains("SHA256SUMS.txt", available.Sha256SumsUrl, StringComparison.Ordinal);

        var upToDate = new UpdateService(httpClient: http, currentVersion: new Version(1, 3, 0));
        UpdateCheckResult none = await upToDate.CheckForUpdateAsync();
        Assert.False(none.UpdateAvailable);
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_VerifiesHashAndExtractsPayload()
    {
        byte[] zipBytes = CreateZipBytes(
            ("Cadence.exe", "NEW-CADENCE-EXE"),
            ("Cadence.Hook.x64.dll", "NEW-HOOK-DLL"));
        string shaSums = $"{Sha256Hex(zipBytes)}  Cadence-v1.3.0-win-x64.zip\n";

        using var http = new HttpClient(new FakeHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("SHA256SUMS.txt"))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(shaSums, Encoding.UTF8, "text/plain") };
            }
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        }));

        using var updater = new UpdateService(
            httpClient: http,
            currentVersion: new Version(1, 2, 0),
            tempRootDirectory: _tempRoot);
        var update = new UpdateCheckResult(
            true,
            "v1.2.0",
            "v1.3.0",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/SHA256SUMS.txt",
            "Cadence-v1.3.0-win-x64.zip",
            "https://github.com/SLVRHND-CMD/Cadence/releases/tag/v1.3.0",
            "Update available");

        UpdateApplyResult result = await updater.DownloadAndStageUpdateAsync(update);
        try
        {
            Assert.True(result.Succeeded, result.Message);
            Assert.True(File.Exists(Path.Combine(result.StagedDirectory, "Cadence.exe")));
            Assert.True(File.Exists(Path.Combine(result.StagedDirectory, "Cadence.Hook.x64.dll")));
        }
        finally
        {
            if (!string.IsNullOrWhiteSpace(result.StagedDirectory))
            {
                string? root = Path.GetDirectoryName(result.StagedDirectory);
                if (!string.IsNullOrWhiteSpace(root) && Directory.Exists(root))
                {
                    Directory.Delete(root, recursive: true);
                }
            }
        }
    }

    [Fact]
    public async Task DownloadAndStageUpdateAsync_FailsClosedOnMissingChecksumMismatchOrZipSlip()
    {
        using var unusedHttp = new HttpClient(new FakeHandler(_ => throw new InvalidOperationException("Unexpected HTTP request")));
        using var updaterNoSha = new UpdateService(
            httpClient: unusedHttp,
            currentVersion: new Version(1, 2, 0),
            tempRootDirectory: _tempRoot);
        UpdateApplyResult missingSha = await updaterNoSha.DownloadAndStageUpdateAsync(new UpdateCheckResult(
            true, "v1.2.0", "v1.3.0",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip",
            string.Empty,
            "Cadence-v1.3.0-win-x64.zip",
            string.Empty,
            "Update"));
        Assert.False(missingSha.Succeeded);

        byte[] zipBytes = CreateZipBytes(("Cadence.exe", "TAMPERED"));
        string wrongSums = $"{new string('0', 64)}  Cadence-v1.3.0-win-x64.zip\n";
        using var badHashHttp = new HttpClient(new FakeHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(wrongSums) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(zipBytes) };
        }));

        using var updaterBadHash = new UpdateService(
            httpClient: badHashHttp,
            currentVersion: new Version(1, 2, 0),
            tempRootDirectory: _tempRoot);
        UpdateApplyResult badHash = await updaterBadHash.DownloadAndStageUpdateAsync(new UpdateCheckResult(
            true, "v1.2.0", "v1.3.0",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/SHA256SUMS.txt",
            "Cadence-v1.3.0-win-x64.zip",
            string.Empty,
            "Update"));
        Assert.False(badHash.Succeeded);
        Assert.Contains("SHA-256", badHash.Message, StringComparison.OrdinalIgnoreCase);

        byte[] evilZip = CreateZipBytes(("../../escaped.exe", "EVIL"));
        string evilSums = $"{Sha256Hex(evilZip)}  Cadence-v1.3.0-win-x64.zip\n";
        using var evilHttp = new HttpClient(new FakeHandler(req =>
        {
            string url = req.RequestUri!.ToString();
            if (url.EndsWith("SHA256SUMS.txt"))
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(evilSums) };
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new ByteArrayContent(evilZip) };
        }));

        using var updaterEvil = new UpdateService(
            httpClient: evilHttp,
            currentVersion: new Version(1, 2, 0),
            tempRootDirectory: _tempRoot);
        UpdateApplyResult zipSlip = await updaterEvil.DownloadAndStageUpdateAsync(new UpdateCheckResult(
            true, "v1.2.0", "v1.3.0",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/SHA256SUMS.txt",
            "Cadence-v1.3.0-win-x64.zip",
            string.Empty,
            "Update"));
        Assert.False(zipSlip.Succeeded);
        Assert.Contains("unsafe", zipSlip.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void ResolveValidatedCleanupRoot_HandlesNestedStagingAndRejectsOutsideTemp()
    {
        string fakeTemp = Path.Combine(Path.GetTempPath(), "cadence-test-root-" + Guid.NewGuid().ToString("N"));
        string updateRoot = Path.Combine(fakeTemp, "cadence-update-abc123");
        string nestedStaging = Path.Combine(updateRoot, "payload", "Cadence-v1.6.1");

        Assert.Equal(updateRoot, UpdateService.ResolveValidatedCleanupRoot(nestedStaging, fakeTemp));
        Assert.Null(UpdateService.ResolveValidatedCleanupRoot(Path.Combine(fakeTemp, "other-folder", "sub"), fakeTemp));
        Assert.Null(UpdateService.ResolveValidatedCleanupRoot(Path.Combine(Path.GetTempPath(), "unrelated-dir"), fakeTemp));
    }

    [Fact]
    public void BuildUpdaterScript_StagesRecursivelyToNewWithOldRollbackAndValidatedCleanup()
    {
        string staging = Path.Combine(Path.GetTempPath(), "cadence-update-test", "payload");
        string install = Path.Combine(Path.GetTempPath(), "cadence-install-test");
        string cleanupRoot = Path.Combine(Path.GetTempPath(), "cadence-update-test");

        string script = UpdateService.BuildUpdaterScript(
            staging,
            install,
            Path.Combine(install, "Cadence.exe"),
            string.Empty,
            1234,
            cleanupRoot);

        Assert.Contains("-Recurse", script, StringComparison.Ordinal);
        Assert.Contains(".new", script, StringComparison.Ordinal);
        Assert.Contains(".old", script, StringComparison.Ordinal);
        Assert.Contains("catch {", script, StringComparison.Ordinal);
        Assert.Contains(cleanupRoot, script, StringComparison.Ordinal);
        Assert.Contains("Cadence.Hook.x64.dll", script, StringComparison.Ordinal);
        Assert.Contains("ConsoleModePro.Hook.x64.dll", script, StringComparison.Ordinal);
        Assert.Contains("Cadence.Drivers.x64.dll", script, StringComparison.Ordinal);
        Assert.Contains("ConsoleModePro.Drivers.x64.dll", script, StringComparison.Ordinal);
    }

    [Fact]
    public void ResolveRenamedVersionedInstallDir_RenamesVersionedFoldersAndSkipsCustomOrSameVersion()
    {
        string parent = Path.Combine(_tempRoot, "apps");
        string oldWithSuffix = Path.Combine(parent, "Cadence-v1.6.0-win-x64");
        string expectedWithSuffix = Path.Combine(parent, "Cadence-v1.6.2-win-x64");
        Assert.Equal(expectedWithSuffix, UpdateService.ResolveRenamedVersionedInstallDir(oldWithSuffix, "v1.6.2"));

        string oldNoSuffix = Path.Combine(parent, "Cadence-v1.6.0");
        string expectedNoSuffix = Path.Combine(parent, "Cadence-v1.6.2");
        Assert.Equal(expectedNoSuffix, UpdateService.ResolveRenamedVersionedInstallDir(oldNoSuffix, "1.6.2"));

        string customDir = Path.Combine(parent, "Cadence");
        Assert.Null(UpdateService.ResolveRenamedVersionedInstallDir(customDir, "v1.6.2"));

        string sameVersionDir = Path.Combine(parent, "Cadence-v1.6.2-win-x64");
        Assert.Null(UpdateService.ResolveRenamedVersionedInstallDir(sameVersionDir, "v1.6.2"));
    }

    [Fact]
    public void BuildUpdaterScript_IncludesSafeRenameBlockWhenRenamedInstallDirIsProvided()
    {
        string staging = Path.Combine(Path.GetTempPath(), "cadence-update-test", "payload");
        string install = Path.Combine(_tempRoot, "Cadence-v1.6.0-win-x64");
        string renamed = Path.Combine(_tempRoot, "Cadence-v1.6.2-win-x64");

        string script = UpdateService.BuildUpdaterScript(
            staging,
            install + Path.DirectorySeparatorChar,
            Path.Combine(install, "Cadence.exe"),
            string.Empty,
            1234,
            cleanupRoot: null,
            renamedInstallDir: renamed);

        Assert.Contains($"$install = '{install}'", script, StringComparison.Ordinal);
        Assert.Contains("$renamedInstall =", script, StringComparison.Ordinal);
        Assert.Contains(renamed, script, StringComparison.Ordinal);
        Assert.Contains("Set-Location -LiteralPath ([System.IO.Path]::GetTempPath())", script, StringComparison.Ordinal);
        Assert.Contains("Move-Item -LiteralPath $install -Destination $renamedInstall -Force", script, StringComparison.Ordinal);
        Assert.Contains("Join-Path $renamedInstall 'Cadence.exe'", script, StringComparison.Ordinal);
    }

    [Theory]
    [InlineData("../evil.zip")]
    [InlineData(@"..\evil.zip")]
    [InlineData(@"C:\evil.zip")]
    [InlineData(@"sub\update.zip")]
    [InlineData("sub/update.zip")]
    public async Task DownloadAndStageUpdateAsync_RejectsPathTraversalAssetName(string badAssetName)
    {
        bool httpCalled = false;
        using var http = new HttpClient(new FakeHandler(_ =>
        {
            httpCalled = true;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        }));

        using var updater = new UpdateService(
            httpClient: http,
            currentVersion: new Version(1, 2, 0),
            tempRootDirectory: _tempRoot);
        UpdateApplyResult result = await updater.DownloadAndStageUpdateAsync(new UpdateCheckResult(
            true,
            "v1.2.0",
            "v1.3.0",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/Cadence-v1.3.0-win-x64.zip",
            "https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.3.0/SHA256SUMS.txt",
            badAssetName,
            string.Empty,
            "Update"));

        Assert.False(result.Succeeded);
        Assert.False(httpCalled);
        Assert.Contains("unsafe", result.Message, StringComparison.OrdinalIgnoreCase);
    }
}
