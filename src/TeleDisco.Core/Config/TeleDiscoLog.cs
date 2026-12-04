namespace TeleDisco.Core.Config;

public enum TeleDiscoLogLevel
{
    Debug,
    Info,
    Warning,
    Error
}

public sealed record TeleDiscoLogEntry(
    DateTime TimestampUtc,
    TeleDiscoLogLevel Level,
    string Source,
    string Message);

public interface ITeleDiscoLogger
{
    event Action<TeleDiscoLogEntry>? EntryLogged;
    IReadOnlyList<TeleDiscoLogEntry> GetRecentEntries();
    void Log(TeleDiscoLogLevel level, string source, string message);
    void Info(string source, string message) => Log(TeleDiscoLogLevel.Info, source, message);
    void Warn(string source, string message) => Log(TeleDiscoLogLevel.Warning, source, message);
    void Error(string source, string message, Exception? ex = null)
    {
        var full = ex is null ? message : $"{message} | {LogSanitizer.SanitizeException(ex)}";
        Log(TeleDiscoLogLevel.Error, source, full);
    }
}

public sealed class FileTeleDiscoLogger : ITeleDiscoLogger
{
    private readonly string? _logsDir;
    private readonly int _maxMemoryEntries;
    private readonly Queue<TeleDiscoLogEntry> _recent = new();
    private readonly object _sync = new();

    public event Action<TeleDiscoLogEntry>? EntryLogged;

    public FileTeleDiscoLogger(string? logsDir = null, int maxMemoryEntries = 500)
    {
        _logsDir = logsDir;
        _maxMemoryEntries = Math.Max(50, maxMemoryEntries);

        if (!string.IsNullOrWhiteSpace(_logsDir))
        {
            Directory.CreateDirectory(_logsDir);
        }
    }

    public IReadOnlyList<TeleDiscoLogEntry> GetRecentEntries()
    {
        lock (_sync)
        {
            return _recent.ToArray();
        }
    }

    public void Log(TeleDiscoLogLevel level, string source, string message)
    {
        var sanitized = LogSanitizer.Sanitize(message);
        var entry = new TeleDiscoLogEntry(DateTime.UtcNow, level, source, sanitized);

        lock (_sync)
        {
            _recent.Enqueue(entry);
            while (_recent.Count > _maxMemoryEntries)
            {
                _recent.Dequeue();
            }

            if (!string.IsNullOrWhiteSpace(_logsDir))
            {
                try
                {
                    var fileName = $"teledisco-{entry.TimestampUtc:yyyy-MM-dd}.log";
                    var line = $"[{entry.TimestampUtc:yyyy-MM-dd HH:mm:ss.fff}Z] [{entry.Level}] [{entry.Source}] {entry.Message}{Environment.NewLine}";
                    File.AppendAllText(Path.Combine(_logsDir, fileName), line);
                }
                catch
                {
                    // Nunca interromper operação por falha de disco em log
                }
            }
        }

        try
        {
            EntryLogged?.Invoke(entry);
        }
        catch
        {
            // Ignora erro de listener da UI
        }
    }
}
