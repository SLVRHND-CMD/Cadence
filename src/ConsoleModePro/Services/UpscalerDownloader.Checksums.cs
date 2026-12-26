using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerDownloader
{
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
}
