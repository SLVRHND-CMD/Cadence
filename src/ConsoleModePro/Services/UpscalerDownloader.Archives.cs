using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Text;

namespace ConsoleModePro.Services;

public sealed partial class UpscalerDownloader
{
    private const int MaxZipEntries = 512;
    private const long MaxZipUncompressedBytes = 512L * 1024 * 1024;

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

    private static bool CanExtractSevenZipOnSystem() => FindSevenZipOrTarTool() is not null;

    private static bool IsSafeRelativeArchivePath(string? rawPath)
    {
        if (string.IsNullOrWhiteSpace(rawPath))
        {
            return false;
        }

        if (rawPath.Contains(':', StringComparison.Ordinal))
        {
            return false;
        }

        string normalized = rawPath
            .Replace('/', Path.DirectorySeparatorChar)
            .Replace('\\', Path.DirectorySeparatorChar);

        if (Path.IsPathRooted(normalized))
        {
            return false;
        }

        string[] segments = normalized.Split(Path.DirectorySeparatorChar, StringSplitOptions.RemoveEmptyEntries);
        foreach (string seg in segments)
        {
            if (seg == "..")
            {
                return false;
            }
        }

        try
        {
            string root = Path.GetFullPath(Path.Combine(Path.GetTempPath(), "cadence-archive-check"));
            string rootPrefix = root.EndsWith(Path.DirectorySeparatorChar) ? root : root + Path.DirectorySeparatorChar;
            string combined = Path.GetFullPath(Path.Combine(root, normalized));
            return combined.StartsWith(rootPrefix, StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    internal static bool ValidateSevenZipListing(
        string listingOutput,
        bool isTar,
        int maxEntries,
        long maxTotalBytes,
        out string error)
    {
        error = string.Empty;
        if (listingOutput is null)
        {
            error = "Archive listing was null.";
            return false;
        }

        int entryCount = 0;
        long totalBytes = 0;
        string[] lines = listingOutput
            .Replace("\r\n", "\n", StringComparison.Ordinal)
            .Replace('\r', '\n')
            .Split('\n', StringSplitOptions.None);

        if (isTar)
        {
            foreach (string rawLine in lines)
            {
                string line = rawLine.Trim();
                if (string.IsNullOrEmpty(line))
                {
                    continue;
                }

                string[] parts = line.Split([' ', '\t'], StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 9)
                {
                    continue;
                }

                string mode = parts[0];
                if (mode.StartsWith('l') || mode.StartsWith('h'))
                {
                    error = $"Archive contains blocked link entry ({mode}).";
                    return false;
                }

                if (!long.TryParse(parts[4], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long size))
                {
                    error = $"Archive listing contained invalid size token '{parts[4]}'.";
                    return false;
                }

                // Locate the 9th token start inside rawLine to preserve spaces in paths.
                int pos = 0;
                for (int t = 0; t < 8; t++)
                {
                    while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
                    while (pos < line.Length && !char.IsWhiteSpace(line[pos])) pos++;
                }
                while (pos < line.Length && char.IsWhiteSpace(line[pos])) pos++;
                string path = pos < line.Length ? line[pos..] : string.Empty;

                if (path.Contains(" -> ", StringComparison.Ordinal))
                {
                    error = $"Archive contains blocked link target: '{path}'.";
                    return false;
                }

                if (!IsSafeRelativeArchivePath(path))
                {
                    error = $"Blocked unsafe archive entry path: '{path}'.";
                    return false;
                }

                entryCount++;
                if (entryCount > maxEntries)
                {
                    error = $"Archive contains more than {maxEntries} entries.";
                    return false;
                }

                if (size > 0)
                {
                    if (size > maxTotalBytes || totalBytes > maxTotalBytes - size)
                    {
                        error = $"Archive exceeds maximum uncompressed size limit ({maxTotalBytes / (1024 * 1024)} MB).";
                        return false;
                    }
                    totalBytes += size;
                }
            }

            return true;
        }

        // 7z l -slt parser
        bool pastHeader = false;
        string? curPath = null;
        long curSize = 0;
        string? curAttrs = null;
        string? curMode = null;
        bool curHasLink = false;

        bool FlushEntry(out string flushError)
        {
            flushError = string.Empty;
            if (curPath is null)
            {
                return true;
            }

            if (curHasLink ||
                (!string.IsNullOrEmpty(curMode) && curMode.StartsWith('l')) ||
                (!string.IsNullOrEmpty(curAttrs) && curAttrs.Contains('L', StringComparison.Ordinal)))
            {
                flushError = $"Archive contains blocked symlink/reparse entry: '{curPath}'.";
                return false;
            }

            if (!IsSafeRelativeArchivePath(curPath))
            {
                flushError = $"Blocked unsafe archive entry path: '{curPath}'.";
                return false;
            }

            entryCount++;
            if (entryCount > maxEntries)
            {
                flushError = $"Archive contains more than {maxEntries} entries.";
                return false;
            }

            if (curSize > 0)
            {
                if (curSize > maxTotalBytes || totalBytes > maxTotalBytes - curSize)
                {
                    flushError = $"Archive exceeds maximum uncompressed size limit ({maxTotalBytes / (1024 * 1024)} MB).";
                    return false;
                }
                totalBytes += curSize;
            }

            curPath = null;
            curSize = 0;
            curAttrs = null;
            curMode = null;
            curHasLink = false;
            return true;
        }

        foreach (string rawLine in lines)
        {
            string line = rawLine.Trim();
            if (!pastHeader)
            {
                if (line.StartsWith("----------", StringComparison.Ordinal))
                {
                    pastHeader = true;
                }
                continue;
            }

            if (string.IsNullOrEmpty(line))
            {
                if (!FlushEntry(out error))
                {
                    return false;
                }
                continue;
            }

            int eq = line.IndexOf('=');
            if (eq < 0)
            {
                continue;
            }

            string key = line[..eq].Trim();
            string val = line[(eq + 1)..].Trim();

            if (string.Equals(key, "Path", StringComparison.OrdinalIgnoreCase))
            {
                curPath = val;
            }
            else if (string.Equals(key, "Size", StringComparison.OrdinalIgnoreCase))
            {
                if (long.TryParse(val, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out long parsed))
                {
                    curSize = parsed;
                }
            }
            else if (string.Equals(key, "Attributes", StringComparison.OrdinalIgnoreCase))
            {
                curAttrs = val;
            }
            else if (string.Equals(key, "Mode", StringComparison.OrdinalIgnoreCase))
            {
                curMode = val;
            }
            else if ((string.Equals(key, "Symbolic Link", StringComparison.OrdinalIgnoreCase) ||
                      string.Equals(key, "Hard Link", StringComparison.OrdinalIgnoreCase)) &&
                     !string.IsNullOrWhiteSpace(val))
            {
                curHasLink = true;
            }
        }

        return FlushEntry(out error);
    }

    private static async Task<(bool Succeeded, string Output)> TryRunToolCaptureStdoutAsync(
        string exePath,
        IReadOnlyList<string> args,
        CancellationToken cancellationToken)
    {
        const int maxStdoutChars = 8 * 1024 * 1024;
        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true
        };
        foreach (string arg in args)
        {
            psi.ArgumentList.Add(arg);
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return (false, string.Empty);
        }

        var sb = new StringBuilder();
        var buffer = new char[4096];
        bool exceeded = false;

        try
        {
            Task<string> drainErrTask = proc.StandardError.ReadToEndAsync(cancellationToken);
            while (true)
            {
                int read = await proc.StandardOutput.ReadAsync(buffer.AsMemory(), cancellationToken).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                if (sb.Length + read > maxStdoutChars)
                {
                    exceeded = true;
                    try
                    {
                        if (!proc.HasExited)
                        {
                            proc.Kill(entireProcessTree: true);
                        }
                    }
                    catch
                    {
                        // Best-effort cleanup.
                    }
                    break;
                }

                sb.Append(buffer, 0, read);
            }

            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                await drainErrTask.ConfigureAwait(false);
            }
            catch
            {
                // Ignore stderr drain errors after process exit.
            }
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort child cleanup on cancellation.
            }

            throw;
        }

        if (exceeded || proc.ExitCode != 0)
        {
            return (false, string.Empty);
        }

        return (true, sb.ToString());
    }

    private static bool ValidateExtractedDirectorySafe(string rootDir, int maxEntries, long maxTotalBytes)
    {
        if (!Directory.Exists(rootDir))
        {
            return false;
        }

        int fileCount = 0;
        long totalBytes = 0;
        var stack = new Stack<string>();
        stack.Push(rootDir);

        try
        {
            while (stack.Count > 0)
            {
                string current = stack.Pop();
                if ((File.GetAttributes(current) & FileAttributes.ReparsePoint) != 0)
                {
                    return false;
                }

                foreach (string file in Directory.GetFiles(current))
                {
                    FileAttributes attrs = File.GetAttributes(file);
                    if ((attrs & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    fileCount++;
                    if (fileCount > maxEntries)
                    {
                        return false;
                    }

                    long len = new FileInfo(file).Length;
                    if (len > maxTotalBytes || totalBytes > maxTotalBytes - len)
                    {
                        return false;
                    }
                    totalBytes += len;
                }

                foreach (string dir in Directory.GetDirectories(current))
                {
                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    {
                        return false;
                    }

                    stack.Push(dir);
                }
            }
        }
        catch
        {
            return false;
        }

        return true;
    }

    private static async Task<bool> TryExtractSevenZipDefaultAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        (string exePath, bool isTar)? tool = FindSevenZipOrTarTool();
        if (!tool.HasValue)
        {
            return false;
        }

        // Pre-validate archive contents (traversal, symlinks, entry count, uncompressed size) before extracting.
        IReadOnlyList<string> listArgs = tool.Value.isTar
            ? ["-tvf", archivePath]
            : ["l", "-slt", archivePath];
        (bool listOk, string listing) = await TryRunToolCaptureStdoutAsync(tool.Value.exePath, listArgs, cancellationToken).ConfigureAwait(false);
        if (!listOk || !ValidateSevenZipListing(listing, tool.Value.isTar, MaxZipEntries, MaxZipUncompressedBytes, out _))
        {
            return false;
        }

        Directory.CreateDirectory(destinationDirectory);

        var psi = new ProcessStartInfo
        {
            FileName = tool.Value.exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = false,
            RedirectStandardError = false
        };

        if (tool.Value.isTar)
        {
            psi.ArgumentList.Add("-xf");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add("-C");
            psi.ArgumentList.Add(destinationDirectory);
        }
        else
        {
            psi.ArgumentList.Add("x");
            psi.ArgumentList.Add(archivePath);
            psi.ArgumentList.Add($"-o{destinationDirectory}");
            psi.ArgumentList.Add("-y");
        }

        using Process? proc = Process.Start(psi);
        if (proc is null)
        {
            return false;
        }

        try
        {
            await proc.WaitForExitAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
                // Best-effort child cleanup on cancellation.
            }

            throw;
        }

        if (proc.ExitCode != 0)
        {
            return false;
        }

        // Post-extraction verification: reject any reparse points, excess files, or size-bomb output.
        if (!ValidateExtractedDirectorySafe(destinationDirectory, MaxZipEntries, MaxZipUncompressedBytes))
        {
            TryDeleteDirectory(destinationDirectory);
            return false;
        }

        return true;
    }

    private static (string ExePath, bool IsTar)? FindSevenZipOrTarTool()
    {
        string[] fixed7z =
        [
            @"C:\Program Files\7-Zip\7z.exe",
            @"C:\Program Files (x86)\7-Zip\7z.exe"
        ];
        foreach (string p in fixed7z)
        {
            if (File.Exists(p))
            {
                return (p, false);
            }
        }

        // Windows 11 23H2+ (build 22631) includes libarchive bsdtar supporting .7z
        if (OperatingSystem.IsWindows() && Environment.OSVersion.Version.Build >= 22631)
        {
            string sysDir = Environment.GetFolderPath(Environment.SpecialFolder.System);
            string tar = Path.Combine(sysDir, "tar.exe");
            if (File.Exists(tar))
            {
                return (tar, true);
            }
        }

        return null;
    }

    private static void SwapDirectoryAtomically(string sourceDir, string targetDir)
    {
        string backupOld = $"{targetDir}.old-{Guid.NewGuid():N}";
        bool movedOld = false;

        try
        {
            if (Directory.Exists(targetDir))
            {
                Directory.Move(targetDir, backupOld);
                movedOld = true;
            }

            Directory.Move(sourceDir, targetDir);
            movedOld = false;
            TryDeleteDirectory(backupOld);
        }
        catch
        {
            if (movedOld && Directory.Exists(backupOld) && !Directory.Exists(targetDir))
            {
                try
                {
                    Directory.Move(backupOld, targetDir);
                }
                catch
                {
                    // Best-effort rollback.
                }
            }
            throw;
        }
    }

    private static bool IsReparsePoint(string path)
    {
        try
        {
            return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
        }
        catch
        {
            // Treat unreadable entries as unsafe to traverse.
            return true;
        }
    }

    private static IEnumerable<string> EnumerateFilesBounded(string rootDir, int maxDepth)
    {
        if (IsReparsePoint(rootDir))
        {
            yield break;
        }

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
                if (IsReparsePoint(file))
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
                // Skip unreadable folders cleanly.
            }

            foreach (string sub in subDirs)
            {
                if (IsReparsePoint(sub))
                {
                    continue;
                }

                stack.Push((sub, depth + 1));
            }
        }
    }

    private static void ResetDirectory(string path)
    {
        TryDeleteDirectory(path);
        Directory.CreateDirectory(path);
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

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch
        {
            // Ignore cleanup failure.
        }
    }
}
