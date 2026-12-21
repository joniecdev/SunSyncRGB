using Microsoft.Extensions.Logging;

namespace SunSyncRGB.Service.Watching;

public sealed class DebouncedDirectoryWatcher : IDisposable
{
    private readonly string _directoryPath;
    private readonly string _filter;
    private readonly Func<string?, bool> _filePredicate;
    private readonly TimeSpan _debounceDelay;
    private readonly Func<CancellationToken, Task> _onTriggeredAsync;
    private readonly ILogger _logger;

    private readonly object _sync = new();
    private FileSystemWatcher? _watcher;
    private CancellationTokenSource? _debounceCts;
    private readonly CancellationTokenSource _shutdownCts = new();
    private bool _disposed;

    public DebouncedDirectoryWatcher(
        string directoryPath,
        string filter,
        Func<string?, bool> filePredicate,
        TimeSpan debounceDelay,
        Func<CancellationToken, Task> onTriggeredAsync,
        ILogger logger)
    {
        _directoryPath = directoryPath;
        _filter = filter;
        _filePredicate = filePredicate;
        _debounceDelay = debounceDelay;
        _onTriggeredAsync = onTriggeredAsync;
        _logger = logger;
    }

    public string DirectoryPath => _directoryPath;

    public bool IsActive
    {
        get
        {
            lock (_sync)
            {
                return _watcher is { EnableRaisingEvents: true };
            }
        }
    }

    public bool TryStart()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            if (_watcher is { EnableRaisingEvents: true })
            {
                return true;
            }

            if (string.IsNullOrWhiteSpace(_directoryPath) || !Directory.Exists(_directoryPath))
            {
                return false;
            }

            try
            {
                _watcher?.Dispose();
                var fsw = new FileSystemWatcher(_directoryPath, _filter)
                {
                    IncludeSubdirectories = false,
                    NotifyFilter = NotifyFilters.FileName |
                                   NotifyFilters.LastWrite |
                                   NotifyFilters.Size |
                                   NotifyFilters.CreationTime
                };

                fsw.Changed += OnFileEvent;
                fsw.Created += OnFileEvent;
                fsw.Deleted += OnFileEvent;
                fsw.Renamed += OnRenamedEvent;
                fsw.Error += OnWatcherError;
                fsw.EnableRaisingEvents = true;

                _watcher = fsw;
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Could not start FileSystemWatcher on '{Directory}'.", _directoryPath);
                return false;
            }
        }
    }

    private void OnFileEvent(object sender, FileSystemEventArgs e)
    {
        if (_filePredicate(e.Name))
        {
            ScheduleDebouncedCallback();
        }
    }

    private void OnRenamedEvent(object sender, RenamedEventArgs e)
    {
        if (_filePredicate(e.Name) || _filePredicate(e.OldName))
        {
            ScheduleDebouncedCallback();
        }
    }

    private void OnWatcherError(object sender, ErrorEventArgs e)
    {
        _logger.LogWarning(e.GetException(), "FileSystemWatcher error on '{Directory}'; resetting watcher.", _directoryPath);

        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            try
            {
                _watcher?.Dispose();
            }
            catch
            {
                // Ignore disposal failure.
            }

            _watcher = null;
        }

        _ = TryStart();
        ScheduleDebouncedCallback();
    }

    private void ScheduleDebouncedCallback()
    {
        CancellationToken token;
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = CancellationTokenSource.CreateLinkedTokenSource(_shutdownCts.Token);
            token = _debounceCts.Token;
        }

        _ = Task.Run(async () =>
        {
            try
            {
                await Task.Delay(_debounceDelay, token).ConfigureAwait(false);
                await _onTriggeredAsync(_shutdownCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Superseded by a newer filesystem event or shutdown.
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Error handling debounced file change in '{Directory}'.", _directoryPath);
            }
        }, CancellationToken.None);
    }

    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            _shutdownCts.Cancel();

            _debounceCts?.Cancel();
            _debounceCts?.Dispose();
            _debounceCts = null;

            _watcher?.Dispose();
            _watcher = null;
            _shutdownCts.Dispose();
        }
    }
}
