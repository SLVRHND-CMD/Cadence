using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Text;
using Cadence.Services;
using Xunit;

namespace Cadence.Tests;

public sealed class SecureDownloadHelperTests : IDisposable
{
    private readonly string _tempRoot;

    public SecureDownloadHelperTests()
    {
        _tempRoot = Path.Combine(Path.GetTempPath(), $"cadence-sec-dl-{Guid.NewGuid():N}");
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
            // Best-effort temp cleanup.
        }
    }

    [Theory]
    [InlineData("https://api.github.com/repos/SLVRHND-CMD/Cadence/releases/latest", true)]
    [InlineData("https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.7.0/Cadence.zip", true)]
    [InlineData("https://objects.githubusercontent.com/github-production-release-asset/123/a.zip", true)]
    [InlineData("https://release-assets.githubusercontent.com/a.zip", true)]
    [InlineData("https://github-releases.githubusercontent.com/a.zip", true)]
    [InlineData("https://raw.githubusercontent.com/SLVRHND-CMD/Cadence/main/README.md", true)]
    [InlineData("http://github.com/insecure.zip", false)]
    [InlineData("https://evil.example.com/a.zip", false)]
    [InlineData("file:///C:/Windows/System32/calc.exe", false)]
    [InlineData("", false)]
    public void IsAllowedDownloadUri_EnforcesHttpsAndGitHubHosts(string url, bool expected)
    {
        bool actual = Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) &&
                      SecureDownloadHelper.IsAllowedDownloadUri(uri);
        Assert.Equal(expected, actual);
    }

    [Fact]
    public void IsAllowedDownloadUri_NullReturnsFalse()
    {
        Assert.False(SecureDownloadHelper.IsAllowedDownloadUri(null));
    }

    [Fact]
    public void ParseChecksumForFile_HandlesSha256SumsAndSingleHashFiles()
    {
        const string shaSums =
            "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa  Cadence-v1.7.0-other.zip\n" +
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb *Cadence-v1.7.0-win-x64.zip\r\n";

        Assert.Equal(
            "bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb",
            SecureDownloadHelper.ParseChecksumForFile(shaSums, "Cadence-v1.7.0-win-x64.zip"));
        Assert.Null(SecureDownloadHelper.ParseChecksumForFile(shaSums, "missing.zip"));

        const string singleFile = "CCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCCC\n";
        Assert.Equal(
            "cccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccccc",
            SecureDownloadHelper.ParseChecksumForFile(singleFile, "Cadence-v1.7.0-win-x64.zip"));
    }

    [Fact]
    public void ExtractZipSafely_ExtractsValidArchiveAndBlocksZipSlipPathTraversal()
    {
        string goodZip = Path.Combine(_tempRoot, "good.zip");
        File.WriteAllBytes(goodZip, CreateZipBytes(("nested/Cadence.exe", "BINARY-DATA")));

        string goodOut = Path.Combine(_tempRoot, "good_out");
        SecureDownloadHelper.ExtractZipSafely(goodZip, goodOut);
        Assert.Equal("BINARY-DATA", File.ReadAllText(Path.Combine(goodOut, "nested", "Cadence.exe")));

        string evilZip = Path.Combine(_tempRoot, "evil.zip");
        File.WriteAllBytes(evilZip, CreateZipBytes(("../../escaped.dll", "evil")));

        string evilOut = Path.Combine(_tempRoot, "evil_out");
        Assert.Throws<InvalidDataException>(() => SecureDownloadHelper.ExtractZipSafely(evilZip, evilOut));
        Assert.False(File.Exists(Path.Combine(_tempRoot, "escaped.dll")));
    }

    [Fact]
    public async Task SendWithValidatedRedirectsAsync_BlocksDisallowedRedirectHostBeforeFollowing()
    {
        int requests = 0;
        var handler = new StubHttpMessageHandler(req =>
        {
            requests++;
            if (req.RequestUri?.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://evil.example.com/payload.zip");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("SHOULD-NOT-FOLLOW")
            };
        });

        using var client = new HttpClient(handler);
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            SecureDownloadHelper.SendWithValidatedRedirectsAsync(
                client,
                new Uri("https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.7.0/Cadence.zip"),
                "Cadence-Tests/1.0",
                acceptJson: false,
                HttpCompletionOption.ResponseContentRead,
                CancellationToken.None));
        Assert.Equal(1, requests);

        int allowedRequests = 0;
        var allowedHandler = new StubHttpMessageHandler(req =>
        {
            allowedRequests++;
            if (req.RequestUri?.Host == "github.com")
            {
                var redirect = new HttpResponseMessage(HttpStatusCode.Found);
                redirect.Headers.Location = new Uri("https://objects.githubusercontent.com/assets/Cadence.zip");
                return redirect;
            }

            return new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent("OK-PAYLOAD")
            };
        });

        using var allowedClient = new HttpClient(allowedHandler);
        using HttpResponseMessage resp = await SecureDownloadHelper.SendWithValidatedRedirectsAsync(
            allowedClient,
            new Uri("https://github.com/SLVRHND-CMD/Cadence/releases/download/v1.7.0/Cadence.zip"),
            "Cadence-Tests/1.0",
            acceptJson: false,
            HttpCompletionOption.ResponseContentRead,
            CancellationToken.None);

        Assert.Equal(HttpStatusCode.OK, resp.StatusCode);
        Assert.Equal("OK-PAYLOAD", await resp.Content.ReadAsStringAsync());
        Assert.Equal(2, allowedRequests);
    }

    private static byte[] CreateZipBytes(params (string EntryName, string Content)[] entries)
    {
        using var ms = new MemoryStream();
        using (var archive = new ZipArchive(ms, ZipArchiveMode.Create, leaveOpen: true))
        {
            foreach ((string name, string content) in entries)
            {
                ZipArchiveEntry entry = archive.CreateEntry(name);
                using Stream stream = entry.Open();
                byte[] bytes = Encoding.UTF8.GetBytes(content);
                stream.Write(bytes, 0, bytes.Length);
            }
        }
        return ms.ToArray();
    }

    private sealed class StubHttpMessageHandler(Func<HttpRequestMessage, HttpResponseMessage> responder)
        : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken) =>
            Task.FromResult(responder(request));
    }
}
