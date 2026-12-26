namespace Cadence.Services.Interfaces;

public enum LogLevel
{
    Info,
    Warn,
    Error
}

public sealed record LogEntry(
    DateTimeOffset Timestamp,
    LogLevel Level,
    string Category,
    string Message)
{
    public string FormattedLine =>
        $"{Timestamp:yyyy-MM-dd HH:mm:ss.fff} [{Level.ToString().ToUpperInvariant()}] [{Category}] {Message}";
}

public interface IAppLogger
{
    string LogDirectory { get; }
    string CurrentLogFilePath { get; }

    event EventHandler<LogEntry>? EntryLogged;

    IReadOnlyList<LogEntry> GetRecentEntries();
    void Log(LogLevel level, string category, string message);
}

public static class AppLoggerExtensions
{
    public static void Info(this IAppLogger logger, string category, string message) =>
        logger.Log(LogLevel.Info, category, message);

    public static void Warn(this IAppLogger logger, string category, string message) =>
        logger.Log(LogLevel.Warn, category, message);

    public static void Error(this IAppLogger logger, string category, string message, Exception? ex = null)
    {
        string fullMessage = ex is null
            ? message
            : $"{message} | {ex.GetType().Name}: {ex.Message}";
        logger.Log(LogLevel.Error, category, fullMessage);
    }
}
