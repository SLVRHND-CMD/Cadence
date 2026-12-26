using System.IO;
using Cadence.Services.Interfaces;

namespace Cadence.Services;

public sealed class NullAppLogger : IAppLogger
{
    public static NullAppLogger Instance { get; } = new();

    private NullAppLogger()
    {
    }

    public string LogDirectory => string.Empty;
    public string CurrentLogFilePath => string.Empty;

    public event EventHandler<LogEntry>? EntryLogged
    {
        add { }
        remove { }
    }

    public IReadOnlyList<LogEntry> GetRecentEntries() => [];

    public void Log(LogLevel level, string category, string message)
    {
    }
}

public sealed class AppLogger : IAppLogger
{
    private const string FilePrefix = "cadence-";
    private const string LegacyFilePrefix = "consolemode-";
    private const string FileExtension = ".log";

    private readonly object _sync = new();
    private readonly int _retentionDays;
    private readonly int _maxRecentEntries;
    private readonly Queue<LogEntry> _recentEntries = new();
    private DateOnly _lastCleanupDate;

    public AppLogger()
        : this(Path.Combine(
            Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
            "ConsoleModePro",
            "logs"))
    {
    }

    public AppLogger(string logDirectory, int retentionDays = 7, int maxRecentEntries = 200)
    {
        LogDirectory = logDirectory;
        _retentionDays = Math.Max(1, retentionDays);
        _maxRecentEntries = Math.Max(10, maxRecentEntries);

        DateOnly today = DateOnly.FromDateTime(DateTime.Now);
        _lastCleanupDate = today;
        CleanupOldLogs(today);
    }

    public string LogDirectory { get; }

    public string CurrentLogFilePath => GetLogFilePath(DateOnly.FromDateTime(DateTime.Now));

    public event EventHandler<LogEntry>? EntryLogged;

    public IReadOnlyList<LogEntry> GetRecentEntries()
    {
        lock (_sync)
        {
            return _recentEntries.ToArray();
        }
    }

    public void Log(LogLevel level, string category, string message)
    {
        DateTimeOffset now = DateTimeOffset.Now;
        var entry = new LogEntry(now, level, category, message);

        lock (_sync)
        {
            _recentEntries.Enqueue(entry);
            while (_recentEntries.Count > _maxRecentEntries)
            {
                _recentEntries.Dequeue();
            }

            DateOnly today = DateOnly.FromDateTime(now.LocalDateTime);
            if (today != _lastCleanupDate)
            {
                _lastCleanupDate = today;
                CleanupOldLogs(today);
            }

            try
            {
                Directory.CreateDirectory(LogDirectory);
                string filePath = GetLogFilePath(today);
                File.AppendAllText(filePath, entry.FormattedLine + Environment.NewLine);
            }
            catch
            {
                // Never crash the application due to log file I/O errors.
            }
        }

        EntryLogged?.Invoke(this, entry);
    }

    private string GetLogFilePath(DateOnly date) =>
        Path.Combine(LogDirectory, $"{FilePrefix}{date:yyyy-MM-dd}{FileExtension}");

    private void CleanupOldLogs(DateOnly today)
    {
        try
        {
            if (!Directory.Exists(LogDirectory))
            {
                return;
            }

            DateOnly cutoffDate = today.AddDays(-_retentionDays);
            foreach (string prefix in (string[])[FilePrefix, LegacyFilePrefix])
            {
                foreach (string filePath in Directory.EnumerateFiles(LogDirectory, $"{prefix}*{FileExtension}"))
                {
                    string fileName = Path.GetFileNameWithoutExtension(filePath);
                    if (!fileName.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    string datePart = fileName[prefix.Length..];
                    if (DateOnly.TryParseExact(datePart, "yyyy-MM-dd", out DateOnly fileDate) &&
                        fileDate < cutoffDate)
                    {
                        File.Delete(filePath);
                    }
                }
            }
        }
        catch
        {
            // Ignore cleanup failures.
        }
    }
}
