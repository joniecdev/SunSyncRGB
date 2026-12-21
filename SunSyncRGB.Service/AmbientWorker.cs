using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using SunSyncRGB.Service.Ipc;
using SunSyncRGB.Service.Power;
using SunSyncRGB.Service.Watching;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Profiles;

namespace SunSyncRGB.Service;

public sealed class AmbientWorker : BackgroundService
{
    private static readonly TimeSpan WatcherDebounceDelay = TimeSpan.FromMilliseconds(500);
    private static readonly TimeSpan ClockJumpTolerance = TimeSpan.FromSeconds(30);

    private readonly AmbientCoordinator _coordinator;
    private readonly NamedPipeIpcServer _ipcServer;
    private readonly ILogger<AmbientWorker> _logger;

    private readonly object _profilesWatcherLock = new();
    private DebouncedDirectoryWatcher? _configWatcher;
    private DebouncedDirectoryWatcher? _profilesWatcher;
    private PowerResumeMonitor? _powerMonitor;

    public AmbientWorker(
        AmbientCoordinator coordinator,
        NamedPipeIpcServer ipcServer,
        ILogger<AmbientWorker> logger)
    {
        _coordinator = coordinator;
        _ipcServer = ipcServer;
        _logger = logger;
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _logger.LogInformation("SunSyncRGBService starting (DataDirectory='{DataDir}').", _coordinator.DataDirectory);

        _coordinator.AttachBroadcaster(_ipcServer.BroadcastStatusAsync);
        var initialConfig = await _coordinator.InitializeAsync(stoppingToken).ConfigureAwait(false);

        // Start Named Pipe IPC server & event broadcaster
        var ipcTask = _ipcServer.RunAsync(stoppingToken);

        // Register native Win32 Session-0 power suspend/resume callback
        _powerMonitor = new PowerResumeMonitor(
            source => _coordinator.TriggerResumeFromSleep(source),
            _logger,
            onSuspend: () => _coordinator.NotifySystemSuspend());
        _powerMonitor.Start();

        // Watch config.json with 500 ms debounce
        _configWatcher = new DebouncedDirectoryWatcher(
            _coordinator.DataDirectory,
            "*.*",
            fileName => string.Equals(fileName, AmbientPaths.ConfigFileName, StringComparison.OrdinalIgnoreCase),
            WatcherDebounceDelay,
            async ct =>
            {
                var (reloaded, profilesDir) = await _coordinator.ReloadConfigAsync(ct).ConfigureAwait(false);
                if (reloaded)
                {
                    EnsureProfilesWatcher(profilesDir);
                }
            },
            _logger);
        _configWatcher.TryStart();

        // Watch OpenRGB profiles directory with 500 ms debounce
        EnsureProfilesWatcher(initialConfig.OpenRgb.ProfilesDirectory);

        try
        {
            await RunSchedulerLoopAsync(stoppingToken).ConfigureAwait(false);
        }
        finally
        {
            _powerMonitor.Dispose();
            _configWatcher.Dispose();
            DisposeProfilesWatcher();

            try
            {
                await ipcTask.ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Expected during service shutdown.
            }

            _logger.LogInformation("SunSyncRGBService stopped.");
        }
    }

    private async Task RunSchedulerLoopAsync(CancellationToken stoppingToken)
    {
        var lastTickUtc = DateTime.UtcNow;

        while (!stoppingToken.IsCancellationRequested)
        {
            var interval = await _coordinator.GetCurrentCheckIntervalAsync(stoppingToken).ConfigureAwait(false);
            await _coordinator.WaitNextTickAsync(interval, stoppingToken).ConfigureAwait(false);

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            var previousTickUtc = lastTickUtc;
            var nowUtc = DateTime.UtcNow;
            var elapsed = nowUtc - previousTickUtc;
            lastTickUtc = nowUtc;

            // Ensure profiles watcher is attached if ProfilesDirectory was created after boot
            var profilesDir = await _coordinator.GetProfilesDirectoryAsync(stoppingToken).ConfigureAwait(false);
            EnsureProfilesWatcher(profilesDir, rescanIfNewlyActivated: true);

            // Fallback clock-jump sleep/resume detector: DateTime.UtcNow - previousTickUtc > CheckInterval + 30s
            // (skipped automatically if Win32 PowerResumeMonitor already caught this wake cycle).
            if (elapsed > interval + ClockJumpTolerance &&
                _coordinator.TriggerClockJumpResumeIfUnhandled(
                    previousTickUtc,
                    $"ClockJump ({elapsed.TotalSeconds:F0}s > {(interval + ClockJumpTolerance).TotalSeconds:F0}s)"))
            {
                continue;
            }

            await _coordinator.OnTimerTickAsync(stoppingToken).ConfigureAwait(false);
        }
    }

    private void EnsureProfilesWatcher(string profilesDirectory, bool rescanIfNewlyActivated = false)
    {
        var newlyStarted = false;

        lock (_profilesWatcherLock)
        {
            if (_profilesWatcher is not null &&
                !string.Equals(_profilesWatcher.DirectoryPath, profilesDirectory, StringComparison.OrdinalIgnoreCase))
            {
                _profilesWatcher.Dispose();
                _profilesWatcher = null;
            }

            if (_profilesWatcher is null)
            {
                _profilesWatcher = new DebouncedDirectoryWatcher(
                    profilesDirectory,
                    "*.*",
                    ProfileScanner.IsSupportedProfileFile,
                    WatcherDebounceDelay,
                    ct => _coordinator.ReloadProfilesDirectoryAsync(ct),
                    _logger);
            }

            if (!_profilesWatcher.IsActive)
            {
                newlyStarted = _profilesWatcher.TryStart();
            }
        }

        if (newlyStarted && rescanIfNewlyActivated)
        {
            _ = _coordinator.ReloadProfilesDirectoryAsync(CancellationToken.None);
        }
    }

    private void DisposeProfilesWatcher()
    {
        lock (_profilesWatcherLock)
        {
            _profilesWatcher?.Dispose();
            _profilesWatcher = null;
        }
    }
}
