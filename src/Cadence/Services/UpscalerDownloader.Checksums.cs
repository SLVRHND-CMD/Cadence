using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace Cadence.Services;

public sealed partial class UpscalerDownloader
{
    public static string? ParseChecksumForFile(string checksumText, string assetFileName) =>
        SecureDownloadHelper.ParseChecksumForFile(checksumText, assetFileName);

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
}
