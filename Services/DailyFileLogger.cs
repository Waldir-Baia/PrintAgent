using System.Collections.Concurrent;
using Microsoft.Extensions.Logging;

namespace PrintAgent.Services;

public sealed class DailyFileLoggerProvider : ILoggerProvider
{
    private readonly string _logFolder;
    private readonly LogLevel _minLevel;
    private readonly ConcurrentDictionary<string, DailyFileLogger> _loggers = new();
    private readonly object _syncLock = new();

    public DailyFileLoggerProvider(string logFolder, LogLevel minLevel)
    {
        _logFolder = logFolder;
        _minLevel = minLevel;
        Directory.CreateDirectory(_logFolder);
    }

    public ILogger CreateLogger(string categoryName)
    {
        return _loggers.GetOrAdd(categoryName, category => new DailyFileLogger(category, this));
    }

    public void Dispose()
    {
        _loggers.Clear();
    }

    internal bool IsEnabled(LogLevel logLevel)
    {
        return logLevel >= _minLevel;
    }

    internal void WriteLog(string category, LogLevel level, string message, Exception? exception)
    {
        var now = DateTimeOffset.Now;
        var fileName = $"print-agent-{now:yyyy-MM-dd}.log";
        var filePath = Path.Combine(_logFolder, fileName);
        var line = $"{now:yyyy-MM-dd HH:mm:ss.fff zzz} [{level}] ({category}) {message}";

        if (exception is not null)
        {
            line = $"{line} | {exception.GetType().Name}: {exception.Message}";
        }

        lock (_syncLock)
        {
            File.AppendAllText(filePath, line + Environment.NewLine);
        }
    }
}

internal sealed class DailyFileLogger : ILogger
{
    private readonly string _category;
    private readonly DailyFileLoggerProvider _provider;

    public DailyFileLogger(string category, DailyFileLoggerProvider provider)
    {
        _category = category;
        _provider = provider;
    }

    public IDisposable BeginScope<TState>(TState state) where TState : notnull
    {
        return NullScope.Instance;
    }

    public bool IsEnabled(LogLevel logLevel)
    {
        return _provider.IsEnabled(logLevel);
    }

    public void Log<TState>(
        LogLevel logLevel,
        EventId eventId,
        TState state,
        Exception? exception,
        Func<TState, Exception?, string> formatter)
    {
        if (!IsEnabled(logLevel))
        {
            return;
        }

        var message = formatter(state, exception);
        _provider.WriteLog(_category, logLevel, message, exception);
    }

    private sealed class NullScope : IDisposable
    {
        public static readonly NullScope Instance = new();
        public void Dispose() { }
    }
}
