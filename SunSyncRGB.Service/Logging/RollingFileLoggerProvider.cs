using System.Globalization;
using System.Text;
using Microsoft.Extensions.Logging;

namespace SunSyncRGB.Service.Logging;

public sealed class RollingFileLoggerProvider : ILoggerProvider
{
    private const long MaxLogFileBytes = 2 * 1024 * 1024; // ~2 MB
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string _logFilePath;
    private readonly string _archiveFilePath;
    private readonly object _writeLock = new();
    private bool _disposed;

    public RollingFileLoggerProvider(string logFilePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(logFilePath);
        _logFilePath = logFilePath;
        _archiveFilePath = logFilePath + ".1";

        try
        {
            var dir = Path.GetDirectoryName(_logFilePath);
            if (!string.IsNullOrEmpty(dir))
            {
                Directory.CreateDirectory(dir);
            }
        }
        catch
        {
            // Directory creation is best-effort; writes will retry lazily.
        }
    }

    public ILogger CreateLogger(string categoryName) => new RollingFileLogger(this, categoryName);

    internal void WriteEntry(LogLevel logLevel, string categoryName, string message, Exception? exception)
    {
        if (_disposed || logLevel == LogLevel.None)
        {
            return;
        }

        var timestamp = DateTimeOffset.Now.ToString("yyyy-MM-dd HH:mm:ss.fff zzz", CultureInfo.InvariantCulture);
        var levelTag = logLevel switch
        {
            LogLevel.Trace => "TRC",
            LogLevel.Debug => "DBG",
            LogLevel.Information => "INF",
            LogLevel.Warning => "WRN",
            LogLevel.Error => "ERR",
            LogLevel.Critical => "CRT",
            _ => "INF"
        };

        var shortCategory = ShortenCategory(categoryName);
        var sb = new StringBuilder(256);
        sb.Append(timestamp)
          .Append(" [")
          .Append(levelTag)
          .Append("] ")
          .Append(shortCategory)
          .Append(": ")
          .AppendLine(message);

        if (exception is not null)
        {
            sb.AppendLine(exception.ToString());
        }

        var formatted = sb.ToString();

        lock (_writeLock)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                var dir = Path.GetDirectoryName(_logFilePath);
                if (!string.IsNullOrEmpty(dir))
                {
                    if (!Directory.Exists(dir))
                    {
                        Directory.CreateDirectory(dir);
                    }

                    if ((File.GetAttributes(dir) & FileAttributes.ReparsePoint) != 0)
                    {
                        return;
                    }
                }

                if (IsReparsePoint(_logFilePath) || IsReparsePoint(_archiveFilePath))
                {
                    return;
                }

                RotateIfNeeded();

                using var fs = new FileStream(_logFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
                var bytes = Utf8NoBom.GetBytes(formatted);
                fs.Write(bytes, 0, bytes.Length);
            }
            catch
            {
                // Logging must never crash the Windows Service.
            }
        }
    }

    private static bool IsReparsePoint(string path)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        return (File.GetAttributes(path) & FileAttributes.ReparsePoint) != 0;
    }

    private void RotateIfNeeded()
    {
        var info = new FileInfo(_logFilePath);
        if (!info.Exists || info.Length < MaxLogFileBytes)
        {
            return;
        }

        File.Move(_logFilePath, _archiveFilePath, overwrite: true);
    }

    private static string ShortenCategory(string category)
    {
        var lastDot = category.LastIndexOf('.');
        return lastDot >= 0 && lastDot < category.Length - 1
            ? category[(lastDot + 1)..]
            : category;
    }

    public void Dispose()
    {
        lock (_writeLock)
        {
            _disposed = true;
        }
    }

    private sealed class RollingFileLogger : ILogger
    {
        private readonly RollingFileLoggerProvider _provider;
        private readonly string _category;

        public RollingFileLogger(RollingFileLoggerProvider provider, string category)
        {
            _provider = provider;
            _category = category;
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Information;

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
            _provider.WriteEntry(logLevel, _category, message, exception);
        }
    }
}
