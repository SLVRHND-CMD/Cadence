namespace Cadence.LegacyUpscalerRestore;

public static class SafePathValidator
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
            // Conservatively treat unreadable existing entries as unsafe.
            return true;
        }
    }

    public static bool TryResolveSafeGamePath(
        string gameRoot,
        string candidateRelativePath,
        out string fullPath,
        out string? error)
    {
        fullPath = string.Empty;
        error = null;

        if (string.IsNullOrWhiteSpace(gameRoot))
        {
            error = "Game directory path is empty.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(candidateRelativePath))
        {
            error = "Unsafe empty path.";
            return false;
        }

        if (!Directory.Exists(gameRoot))
        {
            error = $"Game directory does not exist: '{gameRoot}'.";
            return false;
        }

        if (candidateRelativePath.StartsWith('/') ||
            candidateRelativePath.StartsWith('\\') ||
            Path.IsPathRooted(candidateRelativePath) ||
            candidateRelativePath.Contains(':'))
        {
            error = $"Unsafe rooted or drive/stream path '{candidateRelativePath}'.";
            return false;
        }

        string[] inputSegments = candidateRelativePath.Split(['/', '\\'], StringSplitOptions.None);
        foreach (string seg in inputSegments)
        {
            if (seg == "..")
            {
                error = $"Unsafe traversal path '{candidateRelativePath}'.";
                return false;
            }
        }

        string normalizedRelative = string.Join(
            Path.DirectorySeparatorChar,
            inputSegments.Where(s => s.Length > 0 && s != "."));

        if (string.IsNullOrWhiteSpace(normalizedRelative))
        {
            error = $"Unsafe empty relative path '{candidateRelativePath}'.";
            return false;
        }

        string normalizedRoot;
        string resolvedCandidate;
        try
        {
            normalizedRoot = Path.GetFullPath(gameRoot)
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar) + Path.DirectorySeparatorChar;
            resolvedCandidate = Path.GetFullPath(Path.Combine(normalizedRoot, normalizedRelative));
        }
        catch (Exception ex)
        {
            error = $"Invalid path '{candidateRelativePath}': {ex.Message}";
            return false;
        }

        if (!resolvedCandidate.StartsWith(normalizedRoot, PathComparison) ||
            resolvedCandidate.Length <= normalizedRoot.Length)
        {
            error = $"Unsafe path outside game folder: '{candidateRelativePath}'.";
            return false;
        }

        string relTail = resolvedCandidate[normalizedRoot.Length..];
        if (relTail.Contains(':'))
        {
            error = $"Unsafe alternate data stream path: '{candidateRelativePath}'.";
            return false;
        }

        // Resolve root target once so legitimate symlinked library roots above gameRoot keep working.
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

        // Walk strictly inside gameRoot and reject any symlink/junction/reparse-point component.
        string current = normalizedRoot.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string[] relSegments = relTail.Split(
            [Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar],
            StringSplitOptions.RemoveEmptyEntries);

        foreach (string segment in relSegments)
        {
            current = Path.Combine(current, segment);
            if (IsReparsePointOrSymlink(current))
            {
                error = $"Unsafe link or reparse point inside game folder: '{candidateRelativePath}'.";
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
                    if (!targetFull.StartsWith(finalRoot, PathComparison))
                    {
                        error = $"Unsafe link target outside game folder: '{candidateRelativePath}'.";
                        return false;
                    }
                }
            }
            catch
            {
                error = $"Could not safely verify path inside game folder: '{candidateRelativePath}'.";
                return false;
            }
        }

        fullPath = resolvedCandidate;
        return true;
    }

    public static IReadOnlyList<string> FindBackupFilesBounded(string gameRoot, int maxDepth = 3)
    {
        var found = new List<string>();
        if (string.IsNullOrWhiteSpace(gameRoot) || !Directory.Exists(gameRoot))
        {
            return found;
        }

        var stack = new Stack<(string Dir, int Depth)>();
        stack.Push((gameRoot, 0));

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
                // Skip unreadable directories cleanly.
            }

            foreach (string file in files)
            {
                if (IsReparsePointOrSymlink(file))
                {
                    continue;
                }

                if (file.EndsWith(LegacyManifestConstants.BackupSuffix, StringComparison.OrdinalIgnoreCase))
                {
                    found.Add(Path.GetRelativePath(gameRoot, file));
                }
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

        found.Sort(StringComparer.OrdinalIgnoreCase);
        return found;
    }
}
