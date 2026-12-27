using System.IO;
using System.IO.Compression;
using System.Net;
using System.Net.Http;

namespace Cadence.Services;

/// <summary>
/// Shared security-hardened HTTP download, redirect validation, SHA256SUMS parsing,
/// and Zip Slip-safe archive extraction helpers used by Cadence's auto-updater.
/// </summary>
public static class SecureDownloadHelper
{
    private const int MaxZipEntries = 512;
    private const long MaxZipUncompressedBytes = 512L * 1024 * 1024;

    private static readonly HashSet<string> AllowedHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "api.github.com",
        "github.com",
        "raw.githubusercontent.com",
        "objects.githubusercontent.com",
        "release-assets.githubusercontent.com",
        "github-releases.githubusercontent.com"
    };

    public static bool IsAllowedDownloadUri(Uri? uri)
    {
        return uri is not null &&
               string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
               !string.IsNullOrWhiteSpace(uri.Host) &&
               AllowedHosts.Contains(uri.Host);
    }

    internal static HttpClient CreateDefaultHttpClient(TimeSpan? timeout = null) =>
        new(new HttpClientHandler { AllowAutoRedirect = false })
        {
            Timeout = timeout ?? TimeSpan.FromMinutes(10)
        };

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

            if (resp.StatusCode is HttpStatusCode.MovedPermanently
                or HttpStatusCode.Found
                or HttpStatusCode.SeeOther
                or HttpStatusCode.TemporaryRedirect
                or HttpStatusCode.PermanentRedirect)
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
}
