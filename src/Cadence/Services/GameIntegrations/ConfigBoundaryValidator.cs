using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace Cadence.Services.GameIntegrations;

public static class ConfigBoundaryValidator
{
    private static StringComparison PathComparison =>
        OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal;

    public static bool IsReparsePointOrSymlink(string path)
    {
        try
        {
            var fileInfo = new FileInfo(path);
            if (fileInfo.LinkTarget is not null)
            {
                return true;
            }

            var dirInfo = new DirectoryInfo(path);
            if (dirInfo.LinkTarget is not null)
            {
                return true;
            }

            FileAttributes attrs = File.GetAttributes(path);
            return (attrs & FileAttributes.ReparsePoint) != 0;
        }
        catch (FileNotFoundException)
        {
            return false;
        }
        catch (DirectoryNotFoundException)
        {
            return false;
        }
        catch
        {
            return true;
        }
    }

    public static bool TryResolveSafeConfigPath(
        string boundaryRoot,
        string candidateRelativePath,
        out string fullPath,
        out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(boundaryRoot))
        {
            error = "Config boundary directory path is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidateRelativePath))
        {
            error = "Config relative path is empty.";
            return false;
        }

        if (!Directory.Exists(boundaryRoot))
        {
            error = $"Config boundary directory does not exist: '{boundaryRoot}'.";
            return false;
        }

        if (IsReparsePointOrSymlink(boundaryRoot))
        {
            error = "Config boundary directory cannot be a symlink or reparse point.";
            return false;
        }

        if (candidateRelativePath.StartsWith('/') ||
            candidateRelativePath.StartsWith('\\') ||
            Path.IsPathRooted(candidateRelativePath) ||
            candidateRelativePath.Contains(':'))
        {
            error = $"Unsafe rooted, drive, or stream path '{candidateRelativePath}'.";
            return false;
        }

        string[] segments = candidateRelativePath.Split(['/', '\\'], StringSplitOptions.None);
        foreach (string seg in segments)
        {
            if (seg == "..")
            {
                error = $"Unsafe path traversal '{candidateRelativePath}'.";
                return false;
            }
        }

        string normalizedRelative = string.Join(
            Path.DirectorySeparatorChar,
            segments.Where(s => s.Length > 0 && s != "."));

        if (string.IsNullOrWhiteSpace(normalizedRelative))
        {
            error = $"Unsafe empty relative path '{candidateRelativePath}'.";
            return false;
        }

        string normalizedRoot;
        string resolvedCandidate;
        try
        {
            normalizedRoot = Path.GetFullPath(boundaryRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            resolvedCandidate = Path.GetFullPath(Path.Combine(normalizedRoot, normalizedRelative));
        }
        catch (Exception ex)
        {
            error = $"Invalid config path '{candidateRelativePath}': {ex.Message}";
            return false;
        }

        if (!resolvedCandidate.StartsWith(normalizedRoot, PathComparison) ||
            resolvedCandidate.Length <= normalizedRoot.Length)
        {
            error = $"Resolved path escapes config boundary: '{candidateRelativePath}'.";
            return false;
        }

        string tail = resolvedCandidate[normalizedRoot.Length..];
        if (tail.Contains(':'))
        {
            error = $"Alternate data stream path rejected: '{candidateRelativePath}'.";
            return false;
        }

        // Check every intermediate directory and the target file for symlinks/reparse points.
        string current = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar);
        foreach (string part in tail.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries))
        {
            current = Path.Combine(current, part);
            if ((File.Exists(current) || Directory.Exists(current)) && IsReparsePointOrSymlink(current))
            {
                error = $"Symlink or reparse point rejected inside config boundary: '{candidateRelativePath}'.";
                return false;
            }
        }

        fullPath = resolvedCandidate;
        return true;
    }

    public static string? ComputeFileSha256(string filePath)
    {
        if (!File.Exists(filePath) || IsReparsePointOrSymlink(filePath))
        {
            return null;
        }

        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    public static bool HasExternalFileModification(string filePath, string? expectedSha256)
    {
        if (expectedSha256 is null)
        {
            return File.Exists(filePath);
        }

        string? actual = ComputeFileSha256(filePath);
        return !string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase);
    }

    public static void WriteAllTextAtomic(string boundaryRoot, string relativePath, string content)
    {
        if (!TryResolveSafeConfigPath(boundaryRoot, relativePath, out string fullPath, out string? error))
        {
            throw new InvalidOperationException(error ?? "Unsafe config write path.");
        }

        string? dir = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrWhiteSpace(dir))
        {
            Directory.CreateDirectory(dir);
        }

        string tempPath = fullPath + $".cadence-{Guid.NewGuid():N}.tmp";
        try
        {
            File.WriteAllText(tempPath, content, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
            if (File.Exists(fullPath) && IsReparsePointOrSymlink(fullPath))
            {
                throw new InvalidOperationException($"Refusing to replace symlink or reparse point '{relativePath}'.");
            }

            File.Move(tempPath, fullPath, overwrite: true);
        }
        finally
        {
            if (File.Exists(tempPath))
            {
                try { File.Delete(tempPath); } catch { /* best-effort temp cleanup */ }
            }
        }
    }
}
