using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using ConsoleModePro.Models;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerManager
{
    private static bool IsReparsePointOrSymlink(string path)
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
            // Conservatively treat unreadable existing entries as unsafe.
            return true;
        }
    }

    internal static bool TryResolveSafeGamePath(
        string gameRoot,
        string candidatePath,
        bool requireRelativeInput,
        out string fullPath,
        out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(gameRoot) || string.IsNullOrWhiteSpace(candidatePath))
        {
            error = "Unsafe empty path.";
            return false;
        }

        if (requireRelativeInput)
        {
            if (Path.IsPathRooted(candidatePath) || candidatePath.Contains(':'))
            {
                error = $"Unsafe rooted or stream path '{candidatePath}'.";
                return false;
            }

            string[] inputSegments = candidatePath.Split(['/', '\\'], StringSplitOptions.None);
            foreach (string seg in inputSegments)
            {
                if (seg == "..")
                {
                    error = $"Unsafe traversal path '{candidatePath}'.";
                    return false;
                }
            }
        }

        string normalizedRoot;
        string resolvedCandidate;
        try
        {
            normalizedRoot = Path.GetFullPath(gameRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            string combined = requireRelativeInput ? Path.Combine(gameRoot, candidatePath) : candidatePath;
            resolvedCandidate = Path.GetFullPath(combined);
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{candidatePath}': {ex.Message}";
            return false;
        }

        if (!resolvedCandidate.StartsWith(normalizedRoot, StringComparison.OrdinalIgnoreCase) ||
            resolvedCandidate.Length <= normalizedRoot.Length)
        {
            error = $"Unsafe path outside game folder: '{candidatePath}'.";
            return false;
        }

        string relTail = resolvedCandidate[normalizedRoot.Length..];
        if (relTail.Contains(':'))
        {
            error = $"Unsafe alternate data stream path: '{candidatePath}'.";
            return false;
        }

        // Resolve root target once so legitimate symlinked library roots outside gameDir keep working.
        string finalRoot;
        try
        {
            var rootInfo = new DirectoryInfo(normalizedRoot);
            finalRoot = (rootInfo.ResolveLinkTarget(returnFinalTarget: true)?.FullName ?? normalizedRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
        }
        catch
        {
            finalRoot = normalizedRoot;
        }

        // Walk strictly inside gameRoot and reject any reparse point / symlink component.
        string current = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] relSegments = relTail.Split([Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar], StringSplitOptions.RemoveEmptyEntries);
        foreach (string segment in relSegments)
        {
            current = Path.Combine(current, segment);
            if (IsReparsePointOrSymlink(current))
            {
                error = $"Unsafe link or junction inside game folder: '{candidatePath}'.";
                return false;
            }

            try
            {
                FileSystemInfo? target = File.Exists(current)
                    ? new FileInfo(current).ResolveLinkTarget(returnFinalTarget: true)
                    : (Directory.Exists(current) ? new DirectoryInfo(current).ResolveLinkTarget(returnFinalTarget: true) : null);

                if (target is not null)
                {
                    string targetFull = Path.GetFullPath(target.FullName);
                    if (!targetFull.StartsWith(finalRoot, StringComparison.OrdinalIgnoreCase))
                    {
                        error = $"Unsafe link target outside game folder: '{candidatePath}'.";
                        return false;
                    }
                }
            }
            catch
            {
                error = $"Could not safely verify path inside game folder: '{candidatePath}'.";
                return false;
            }
        }

        fullPath = resolvedCandidate;
        return true;
    }

    private static IEnumerable<string> EnumerateFilesBounded(string rootDir, int maxDepth)
    {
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
                if (IsReparsePointOrSymlink(file))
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
                // Skip unreadable subdirectories cleanly.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePointOrSymlink(sub))
                {
                    continue;
                }

                stack.Push((sub, depth + 1));
            }
        }
    }

    private static void WriteManifestAtomically(string manifestPath, string json)
    {
        string tmpPath = manifestPath + ".tmp";
        if (IsReparsePointOrSymlink(tmpPath))
        {
            throw new IOException($"Blocked unsafe symlink or reparse point at temporary manifest path '{tmpPath}'.");
        }

        if (File.Exists(tmpPath))
        {
            File.Delete(tmpPath);
        }

        try
        {
            using (var fs = new FileStream(tmpPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (var writer = new StreamWriter(fs, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false)))
            {
                writer.Write(json);
                writer.Flush();
                fs.Flush(flushToDisk: true);
            }

            File.Move(tmpPath, manifestPath, overwrite: true);
        }
        catch
        {
            if (!IsReparsePointOrSymlink(tmpPath))
            {
                TryDeleteFile(tmpPath);
            }
            throw;
        }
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

    private static string ComputeSha256Hex(string filePath)
    {
        using FileStream stream = File.OpenRead(filePath);
        byte[] hash = SHA256.HashData(stream);
        return Convert.ToHexString(hash);
    }

    private static UpscalerDeploymentManifest? TryLoadManifest(string manifestPath, out string? error)
    {
        error = null;
        try
        {
            string json = File.ReadAllText(manifestPath);
            if (string.IsNullOrWhiteSpace(json))
            {
                error = "file is empty";
                return null;
            }

            UpscalerDeploymentManifest? manifest = JsonSerializer.Deserialize<UpscalerDeploymentManifest>(json, JsonOptions);
            if (manifest is null || manifest.Files is null)
            {
                error = "manifest payload is missing file entries";
                return null;
            }

            return manifest;
        }
        catch (Exception ex)
        {
            error = ex.Message;
            return null;
        }
    }
}
