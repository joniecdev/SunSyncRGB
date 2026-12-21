using System.Globalization;
using Microsoft.Extensions.Logging;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.OpenRgb;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Scheduling;
using SunSyncRGB.Shared.State;

namespace SunSyncRGB.Service;

/// <summary>
/// Central thread-safe coordinator managing configuration, persistent state, profile scanning,
/// schedule evaluation, OpenRGB SDK retries (fast 1-2 s startup window + backoff), controller-count waiting,
/// two-stage sleep/resume reapplication (initial + 10 s follow-up), and Tray event notifications.
/// </summary>
public sealed class AmbientCoordinator : IDisposable
{
    private readonly string _dataDirectory;
    private readonly string _configPath;
    private readonly string _statePath;
    private readonly IOpenRgbClient _openRgbClient;
    private readonly ILogger<AmbientCoordinator> _logger;
    private readonly ResumeSequenceCoordinator _resumeCoordinator;

    private readonly SemaphoreSlim _stateLock = new(1, 1);
    private readonly object _timerSignalLock = new();

    private AppConfig _config = new();
    private AppState _state = new();
    private ProfileCatalog _catalog = ProfileCatalog.Empty;

    private string? _activeTargetProfile;
    private string? _activeTierText;
    private string? _lastLoadedProfile;
    private bool _openRgbConnected;

    private DateTime _fastRetryUntilUtc;
    private long _applyGeneration;
    private bool _jobInFlight;
    private string? _inFlightProfile;
    private CancellationTokenSource? _retryCts;
    private CancellationTokenSource? _intervalWakeCts;
    private readonly CancellationTokenSource _disposeCts = new();

    private Func<StatusDto, CancellationToken, Task>? _statusBroadcaster;
    private StatusDto? _lastBroadcastStatus;
    private bool _disposed;

    public AmbientCoordinator(
        string dataDirectory,
        IOpenRgbClient openRgbClient,
        ILogger<AmbientCoordinator> logger)
    {
        _dataDirectory = dataDirectory;
        _configPath = AmbientPaths.GetConfigPath(dataDirectory);
        _statePath = AmbientPaths.GetStatePath(dataDirectory);
        _openRgbClient = openRgbClient;
        _logger = logger;
        _resumeCoordinator = new ResumeSequenceCoordinator();
    }

    public string DataDirectory => _dataDirectory;
    public string ConfigPath => _configPath;

    public void AttachBroadcaster(Func<StatusDto, CancellationToken, Task> statusBroadcaster)
    {
        _statusBroadcaster = statusBroadcaster;
    }

    public async Task<AppConfig> InitializeAsync(CancellationToken cancellationToken)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        OpenRgbApplyJob? startupJob;
        StatusDto initialStatus;
        AppConfig currentConfig;

        try
        {
            _fastRetryUntilUtc = DateTime.UtcNow + OpenRgbRetryPolicy.FastRetryWindow;
            Directory.CreateDirectory(_dataDirectory);

            try
            {
                _config = AppConfig.LoadOrCreateDefault(_configPath, msg => _logger.LogInformation("{Message}", msg));
            }
            catch (Exception ex)
            {
                _logger.LogError(ex, "Failed to parse '{ConfigPath}' at startup; using default in-memory configuration.", _configPath);
                _config = new AppConfig();
            }

            _state = AtomicStateStore.LoadOrDefault(_statePath, msg => _logger.LogWarning("{Message}", msg));
            _catalog = ScanProfilesWithWarning(_config.OpenRgb.ProfilesDirectory);

            startupJob = EvaluateUnderLock(forceLoad: true, triggerSource: "Startup");
            initialStatus = BuildStatusDtoUnderLock();
            _lastBroadcastStatus = initialStatus;
            currentConfig = _config;
        }
        finally
        {
            _stateLock.Release();
        }

        if (startupJob is not null)
        {
            await ExecuteApplyJobAsync(startupJob, waitFirstAttemptTimeout: TimeSpan.FromSeconds(2), cancellationToken).ConfigureAwait(false);
        }

        await MaybeBroadcastIfChangedAsync(cancellationToken).ConfigureAwait(false);
        return currentConfig;
    }

    public async Task<TimeSpan> GetCurrentCheckIntervalAsync(CancellationToken cancellationToken)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return TimeSpan.FromSeconds(Math.Max(1, _config.Schedule.CheckIntervalSeconds));
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task WaitNextTickAsync(TimeSpan interval, CancellationToken stoppingToken)
    {
        CancellationTokenSource linked;
        lock (_timerSignalLock)
        {
            _intervalWakeCts?.Dispose();
            _intervalWakeCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken);
            linked = _intervalWakeCts;
        }

        try
        {
            await Task.Delay(interval, linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
        {
            // Woken early due to config hot-reload changing CheckIntervalSeconds.
        }
    }

    public async Task OnTimerTickAsync(CancellationToken cancellationToken)
    {
        OpenRgbApplyJob? job;
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            TimeZoneInfo.ClearCachedData();
            job = EvaluateUnderLock(forceLoad: false, triggerSource: null);
        }
        finally
        {
            _stateLock.Release();
        }

        if (job is not null)
        {
            await ExecuteApplyJobAsync(job, waitFirstAttemptTimeout: null, cancellationToken).ConfigureAwait(false);
        }

        await MaybeBroadcastIfChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    public async Task<(bool Reloaded, string ProfilesDirectory)> ReloadConfigAsync(CancellationToken cancellationToken)
    {
        AppConfig? loadedConfig = null;
        Exception? lastError = null;

        // Retry briefly in case the user's editor is mid-save.
        for (var attempt = 0; attempt < 4; attempt++)
        {
            if (attempt > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(100), cancellationToken).ConfigureAwait(false);
            }

            try
            {
                loadedConfig = AppConfig.LoadFromFile(_configPath);
                lastError = null;
                break;
            }
            catch (Exception ex)
            {
                lastError = ex;
            }
        }

        if (loadedConfig is null)
        {
            _logger.LogError(
                lastError,
                "Rejected invalid configuration reload from '{ConfigPath}'; preserving previous valid configuration in memory.",
                _configPath);

            var existingDir = await GetProfilesDirectoryAsync(cancellationToken).ConfigureAwait(false);
            return (false, existingDir);
        }

        OpenRgbApplyJob? job;
        string newProfilesDir;

        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var intervalChanged = _config.Schedule.CheckIntervalSeconds != loadedConfig.Schedule.CheckIntervalSeconds;
            _config = loadedConfig;
            newProfilesDir = _config.OpenRgb.ProfilesDirectory;
            _catalog = ScanProfilesWithWarning(newProfilesDir);

            _logger.LogInformation(
                "Reloaded configuration from '{ConfigPath}' (lat={Lat}, lon={Lon}, profiles='{ProfilesDir}', expectedControllers={ExpectedControllers}).",
                _configPath,
                _config.Location.Latitude,
                _config.Location.Longitude,
                newProfilesDir,
                _config.OpenRgb.ExpectedControllerCount);

            job = EvaluateUnderLock(forceLoad: true, triggerSource: "Config reload");

            if (intervalChanged)
            {
                PulseTimerWake();
            }
        }
        finally
        {
            _stateLock.Release();
        }

        if (job is not null)
        {
            await ExecuteApplyJobAsync(job, waitFirstAttemptTimeout: null, cancellationToken).ConfigureAwait(false);
        }

        await MaybeBroadcastIfChangedAsync(cancellationToken).ConfigureAwait(false);
        return (true, newProfilesDir);
    }

    public async Task ReloadProfilesDirectoryAsync(CancellationToken cancellationToken)
    {
        OpenRgbApplyJob? job;

        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            _catalog = ScanProfilesWithWarning(_config.OpenRgb.ProfilesDirectory);
            _logger.LogInformation(
                "Rescanned OpenRGB profiles directory: {ProfileCount} profile(s), {ThemeCount} complete auto theme(s).",
                _catalog.AllProfiles.Count,
                _catalog.AutoThemeNames.Count);

            job = EvaluateUnderLock(forceLoad: false, triggerSource: "Profiles rescan");
        }
        finally
        {
            _stateLock.Release();
        }

        if (job is not null)
        {
            await ExecuteApplyJobAsync(job, waitFirstAttemptTimeout: null, cancellationToken).ConfigureAwait(false);
        }

        await MaybeBroadcastIfChangedAsync(cancellationToken).ConfigureAwait(false);
    }

    public void NotifySystemSuspend()
    {
        if (_disposed)
        {
            return;
        }

        _resumeCoordinator.NotifySuspend();
    }

    public void TriggerResumeFromSleep(string detectionSource)
    {
        if (_disposed)
        {
            return;
        }

        _ = _resumeCoordinator.TriggerResume(
            detectionSource,
            GetResumeReapplyDelayAsync,
            ExecuteResumeStageAsync,
            OnResumeSequenceScheduled,
            ex => _logger.LogError(ex, "Error while reapplying profile after resume from sleep."));
    }

    public bool TriggerClockJumpResumeIfUnhandled(DateTime previousTickUtc, string detectionSource)
    {
        if (_disposed)
        {
            return false;
        }

        return _resumeCoordinator.TriggerClockJumpIfUnhandled(
            previousTickUtc,
            detectionSource,
            GetResumeReapplyDelayAsync,
            ExecuteResumeStageAsync,
            OnResumeSequenceScheduled,
            ex => _logger.LogError(ex, "Error while reapplying profile after clock-jump resume detection."));
    }

    private async Task<TimeSpan> GetResumeReapplyDelayAsync(CancellationToken cancellationToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, _disposeCts.Token);
        await _stateLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            return TimeSpan.FromSeconds(Math.Max(0, _config.OpenRgb.ResumeReapplyDelaySeconds));
        }
        finally
        {
            _stateLock.Release();
        }
    }

    private void OnResumeSequenceScheduled(string detectionSource, TimeSpan initialDelay, TimeSpan followUpDelay)
    {
        _logger.LogInformation(
            "System resume detected via {Source}; reapplying active OpenRGB profile in {DelaySeconds}s followed by a +{FollowUpSeconds}s verification reload.",
            detectionSource,
            (int)Math.Round(initialDelay.TotalSeconds),
            (int)Math.Round(followUpDelay.TotalSeconds));
    }

    private async Task ExecuteResumeStageAsync(string stageTriggerSource, CancellationToken sequenceToken)
    {
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(sequenceToken, _disposeCts.Token);
        OpenRgbApplyJob? job;

        await _stateLock.WaitAsync(linked.Token).ConfigureAwait(false);
        try
        {
            TimeZoneInfo.ClearCachedData();
            job = EvaluateUnderLock(forceLoad: true, triggerSource: stageTriggerSource);
        }
        finally
        {
            _stateLock.Release();
        }

        if (job is not null)
        {
            var applyTask = RunLoadWithBackoffAsync(job);
            await applyTask.WaitAsync(linked.Token).ConfigureAwait(false);
        }

        await MaybeBroadcastIfChangedAsync(_disposeCts.Token).ConfigureAwait(false);
    }

    public StatusDto GetSnapshot()
    {
        _stateLock.Wait();
        try
        {
            return BuildStatusDtoUnderLock();
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<string> GetProfilesDirectoryAsync(CancellationToken cancellationToken)
    {
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return _config.OpenRgb.ProfilesDirectory;
        }
        finally
        {
            _stateLock.Release();
        }
    }

    public async Task<IpcResponse> HandleIpcRequestAsync(IpcRequest request, CancellationToken cancellationToken)
    {
        ArgumentNullException.ThrowIfNull(request);

        if (request.Command == IpcCommandType.GetStatus)
        {
            await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                return new IpcResponse(true, null, BuildStatusDtoUnderLock());
            }
            finally
            {
                _stateLock.Release();
            }
        }

        OpenRgbApplyJob? applyJob = null;
        StatusDto statusAfterMutation;

        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var now = DateTimeOffset.Now;
            CommandMutationResult mutation = request.Command switch
            {
                IpcCommandType.SetAutoMode =>
                    AmbientScheduleEngine.ApplySetAutoMode(_state),

                IpcCommandType.SetManualProfile =>
                    AmbientScheduleEngine.ApplySetManualProfile(_state, _catalog, request.Value, now),

                IpcCommandType.SetAutoTheme =>
                    AmbientScheduleEngine.ApplySetAutoTheme(_state, _catalog, request.Value),

                IpcCommandType.SetOverrideToNight =>
                    request.Enabled.HasValue
                        ? AmbientScheduleEngine.ApplySetOverrideToNight(_state, request.Enabled.Value, now)
                        : new CommandMutationResult(false, "Missing 'Enabled' boolean value.", false, false),

                IpcCommandType.SetAutoRevert =>
                    request.Enabled.HasValue
                        ? AmbientScheduleEngine.ApplySetAutoRevert(_state, request.Enabled.Value, now)
                        : new CommandMutationResult(false, "Missing 'Enabled' boolean value.", false, false),

                _ => new CommandMutationResult(false, $"Unsupported IPC command '{request.Command}'.", false, false)
            };

            if (!mutation.Accepted)
            {
                _logger.LogWarning(
                    "Rejected IPC command {Command}: {Error}",
                    request.Command,
                    mutation.Error ?? "Validation failed.");
                return new IpcResponse(false, mutation.Error, BuildStatusDtoUnderLock());
            }

            if (mutation.StateMutated)
            {
                SaveStateSafelyUnderLock();
            }

            if (mutation.RequiresProfileReapply)
            {
                applyJob = EvaluateUnderLock(forceLoad: true, triggerSource: "IPC");
            }
            else
            {
                _logger.LogInformation(
                    "IPC command {Command} updated state (Mode={Mode}, AutoTheme={AutoTheme}, AutoRevert={AutoRevert}).",
                    request.Command,
                    _state.Mode,
                    _state.AutoTheme ?? "(none)",
                    _state.AutoRevertAtMorning);
            }

            statusAfterMutation = BuildStatusDtoUnderLock();
        }
        finally
        {
            _stateLock.Release();
        }

        if (applyJob is not null)
        {
            await ExecuteApplyJobAsync(
                applyJob,
                waitFirstAttemptTimeout: TimeSpan.FromMilliseconds(350),
                cancellationToken).ConfigureAwait(false);

            await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                statusAfterMutation = BuildStatusDtoUnderLock();
            }
            finally
            {
                _stateLock.Release();
            }
        }

        await MaybeBroadcastIfChangedAsync(cancellationToken).ConfigureAwait(false);
        return new IpcResponse(true, null, statusAfterMutation);
    }

    private OpenRgbApplyJob? EvaluateUnderLock(bool forceLoad, string? triggerSource)
    {
        var now = DateTimeOffset.Now;
        var tz = TimeZoneInfo.Local;

        var eval = AmbientScheduleEngine.Evaluate(now, _config, _state, _catalog, tz, triggerSource);

        foreach (var warning in eval.Warnings)
        {
            _logger.LogWarning("{Warning}", warning);
        }

        if (eval.StateMutated)
        {
            SaveStateSafelyUnderLock();
        }

        _activeTargetProfile = eval.TargetProfile;
        _activeTierText = eval.ActiveTier?.ToTierKey();

        if (eval.TargetProfile is null)
        {
            CancelPendingRetryUnderLock();
            return null;
        }

        // Do not let a routine timer tick interrupt an already running controller-wait or startup fast-retry loop
        // that is already applying the exact same target profile.
        if (!forceLoad &&
            _jobInFlight &&
            string.Equals(eval.TargetProfile, _inFlightProfile, StringComparison.Ordinal))
        {
            return null;
        }

        var profileChanged = !string.Equals(eval.TargetProfile, _lastLoadedProfile, StringComparison.Ordinal);
        var shouldLoad = forceLoad || !_openRgbConnected || profileChanged;

        if (!shouldLoad)
        {
            return null;
        }

        CancelPendingRetryUnderLock();
        var generation = ++_applyGeneration;
        _jobInFlight = true;
        _inFlightProfile = eval.TargetProfile;
        _retryCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);

        var controllerWait = _config.OpenRgb.ExpectedControllerCount > 0
            ? new ControllerWaitOptions(
                _config.OpenRgb.ExpectedControllerCount,
                TimeSpan.FromSeconds(Math.Max(0, _config.OpenRgb.ControllerWaitTimeoutSeconds)),
                ControllerWaitOptions.DefaultPollInterval)
            : ControllerWaitOptions.Disabled;

        return new OpenRgbApplyJob(
            Generation: generation,
            Host: _config.OpenRgb.Host,
            Port: _config.OpenRgb.Port,
            ClientName: _config.OpenRgb.ClientName,
            ProfileName: eval.TargetProfile,
            Reason: eval.Reason,
            ControllerWait: controllerWait,
            FastRetryUntilUtc: _fastRetryUntilUtc,
            RetryToken: _retryCts.Token);
    }

    private async Task ExecuteApplyJobAsync(
        OpenRgbApplyJob job,
        TimeSpan? waitFirstAttemptTimeout,
        CancellationToken callerToken)
    {
        var attemptTask = RunLoadWithBackoffAsync(job);

        if (waitFirstAttemptTimeout.HasValue)
        {
            try
            {
                await attemptTask.WaitAsync(waitFirstAttemptTimeout.Value, callerToken).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
                // Continue retrying / waiting for controllers asynchronously in the background without stalling caller.
            }
        }
    }

    private async Task RunLoadWithBackoffAsync(OpenRgbApplyJob job)
    {
        var slowFailures = 0;
        var totalFailures = 0;

        try
        {
            while (!job.RetryToken.IsCancellationRequested)
            {
                try
                {
                    var result = await _openRgbClient.LoadProfileAsync(
                        job.Host,
                        job.Port,
                        job.ClientName,
                        job.ProfileName,
                        job.ControllerWait,
                        job.RetryToken).ConfigureAwait(false);

                    var appliedCurrent = false;
                    await _stateLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (job.Generation == _applyGeneration)
                        {
                            _lastLoadedProfile = job.ProfileName;
                            _openRgbConnected = true;
                            _jobInFlight = false;
                            _inFlightProfile = null;
                            appliedCurrent = true;
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }

                    if (appliedCurrent)
                    {
                        if (result.ControllerWaitTimedOut)
                        {
                            _logger.LogWarning(
                                "OpenRGB reported only {ActualControllers}/{ExpectedControllers} controller(s) after {ElapsedSeconds:F1}s timeout; loaded profile as fallback: {Reason}",
                                result.ControllerCount ?? 0,
                                result.ExpectedControllerCount,
                                result.ControllerWaitElapsed.TotalSeconds,
                                job.Reason);
                        }
                        else if (result.ControllerCount.HasValue)
                        {
                            _logger.LogInformation(
                                "Loaded OpenRGB profile ({ControllerCount}/{ExpectedControllers} controller(s) ready): {Reason}",
                                result.ControllerCount.Value,
                                result.ExpectedControllerCount,
                                job.Reason);
                        }
                        else
                        {
                            _logger.LogInformation("Loaded OpenRGB profile: {Reason}", job.Reason);
                        }

                        await MaybeBroadcastIfChangedAsync(_disposeCts.Token).ConfigureAwait(false);
                    }

                    return;
                }
                catch (OperationCanceledException) when (job.RetryToken.IsCancellationRequested)
                {
                    return;
                }
                catch (Exception ex)
                {
                    totalFailures++;
                    var stillCurrent = false;
                    await _stateLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (job.Generation == _applyGeneration)
                        {
                            _openRgbConnected = false;
                            stillCurrent = true;
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }

                    if (!stillCurrent)
                    {
                        return;
                    }

                    var nowUtc = DateTime.UtcNow;
                    var inFastWindow = OpenRgbRetryPolicy.IsInFastWindow(nowUtc, job.FastRetryUntilUtc);
                    var nextDelay = OpenRgbRetryPolicy.GetNextDelay(nowUtc, job.FastRetryUntilUtc, slowFailures);

                    if (!inFastWindow)
                    {
                        slowFailures++;
                    }

                    if (nextDelay is null)
                    {
                        _logger.LogWarning(
                            "OpenRGB SDK unreachable at {Host}:{Port} after {FailureCount} attempt(s) for '{Profile}' ({Error}); will retry on next schedule check.",
                            job.Host,
                            job.Port,
                            totalFailures,
                            job.ProfileName,
                            ex.Message);

                        await MaybeBroadcastIfChangedAsync(_disposeCts.Token).ConfigureAwait(false);
                        return;
                    }

                    if (inFastWindow)
                    {
                        _logger.LogWarning(
                            "OpenRGB SDK not ready yet at {Host}:{Port} while applying '{Profile}' ({Error}). Fast startup retry #{Attempt} in {DelaySeconds:F1}s...",
                            job.Host,
                            job.Port,
                            job.ProfileName,
                            ex.Message,
                            totalFailures,
                            nextDelay.Value.TotalSeconds);
                    }
                    else
                    {
                        _logger.LogWarning(
                            "OpenRGB SDK unreachable at {Host}:{Port} while applying '{Profile}' ({Error}). Backoff retry {Attempt}/{MaxRetries} in {DelaySeconds}s...",
                            job.Host,
                            job.Port,
                            job.ProfileName,
                            ex.Message,
                            slowFailures,
                            OpenRgbRetryPolicy.SlowBackoffDelays.Count,
                            (int)nextDelay.Value.TotalSeconds);
                    }

                    await MaybeBroadcastIfChangedAsync(_disposeCts.Token).ConfigureAwait(false);

                    try
                    {
                        await Task.Delay(nextDelay.Value, job.RetryToken).ConfigureAwait(false);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }
            }
        }
        finally
        {
            if (!_disposed && !_disposeCts.IsCancellationRequested)
            {
                try
                {
                    await _stateLock.WaitAsync(_disposeCts.Token).ConfigureAwait(false);
                    try
                    {
                        if (job.Generation == _applyGeneration)
                        {
                            _jobInFlight = false;
                            _inFlightProfile = null;
                        }
                    }
                    finally
                    {
                        _stateLock.Release();
                    }
                }
                catch
                {
                    // Shutting down.
                }
            }
        }
    }

    private async Task MaybeBroadcastIfChangedAsync(CancellationToken cancellationToken)
    {
        var broadcaster = _statusBroadcaster;
        if (broadcaster is null)
        {
            return;
        }

        StatusDto? toBroadcast = null;
        await _stateLock.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            var current = BuildStatusDtoUnderLock();
            if (!StatusEquals(_lastBroadcastStatus, current))
            {
                _lastBroadcastStatus = current;
                toBroadcast = current;
            }
        }
        finally
        {
            _stateLock.Release();
        }

        if (toBroadcast is not null)
        {
            await broadcaster(toBroadcast, cancellationToken).ConfigureAwait(false);
        }
    }

    private StatusDto BuildStatusDtoUnderLock()
    {
        var resetTimeText = _config.Schedule.MorningResetTime.ToString("HH:mm", CultureInfo.InvariantCulture);

        return new StatusDto(
            Mode: _state.Mode,
            ActiveProfile: _activeTargetProfile,
            ActiveTier: _state.Mode == OperatingMode.Auto ? _activeTierText : null,
            AutoTheme: _state.AutoTheme,
            ManualProfile: _state.ManualProfile,
            OverrideToNight: _state.OverrideToNight,
            AutoRevertAtMorning: _state.AutoRevertAtMorning,
            AvailableAutoThemes: _catalog.AutoThemeNames.ToArray(),
            AvailableAllProfiles: _catalog.AllProfiles.ToArray(),
            MorningResetTime: resetTimeText,
            OpenRgbConnected: _openRgbConnected,
            ConfigPath: _configPath,
            ProfilesDirectory: _config.OpenRgb.ProfilesDirectory);
    }

    private static bool StatusEquals(StatusDto? a, StatusDto? b)
    {
        if (ReferenceEquals(a, b))
        {
            return true;
        }

        if (a is null || b is null)
        {
            return false;
        }

        return a.Mode == b.Mode &&
               string.Equals(a.ActiveProfile, b.ActiveProfile, StringComparison.Ordinal) &&
               string.Equals(a.ActiveTier, b.ActiveTier, StringComparison.Ordinal) &&
               string.Equals(a.AutoTheme, b.AutoTheme, StringComparison.Ordinal) &&
               string.Equals(a.ManualProfile, b.ManualProfile, StringComparison.Ordinal) &&
               a.OverrideToNight == b.OverrideToNight &&
               a.AutoRevertAtMorning == b.AutoRevertAtMorning &&
               string.Equals(a.MorningResetTime, b.MorningResetTime, StringComparison.Ordinal) &&
               a.OpenRgbConnected == b.OpenRgbConnected &&
               string.Equals(a.ConfigPath, b.ConfigPath, StringComparison.Ordinal) &&
               string.Equals(a.ProfilesDirectory, b.ProfilesDirectory, StringComparison.Ordinal) &&
               a.AvailableAutoThemes.SequenceEqual(b.AvailableAutoThemes, StringComparer.Ordinal) &&
               a.AvailableAllProfiles.SequenceEqual(b.AvailableAllProfiles, StringComparer.Ordinal);
    }

    private ProfileCatalog ScanProfilesWithWarning(string profilesDir)
    {
        if (!Directory.Exists(profilesDir))
        {
            _logger.LogWarning("OpenRGB profiles directory '{ProfilesDir}' does not exist yet.", profilesDir);
            return ProfileCatalog.Empty;
        }

        return ProfileScanner.ScanDirectory(profilesDir);
    }

    private void SaveStateSafelyUnderLock()
    {
        try
        {
            AtomicStateStore.SaveAtomically(_statePath, _state);
        }
        catch (Exception ex)
        {
            _logger.LogError(ex, "Failed to persist state file '{StatePath}'.", _statePath);
        }
    }

    private void CancelPendingRetryUnderLock()
    {
        _jobInFlight = false;
        _inFlightProfile = null;

        try
        {
            _retryCts?.Cancel();
            _retryCts?.Dispose();
        }
        catch
        {
            // Ignore.
        }
        _retryCts = null;
    }

    private void PulseTimerWake()
    {
        lock (_timerSignalLock)
        {
            try
            {
                _intervalWakeCts?.Cancel();
            }
            catch
            {
                // Ignore.
            }
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _disposeCts.Cancel();
        _resumeCoordinator.Dispose();

        lock (_timerSignalLock)
        {
            _intervalWakeCts?.Cancel();
            _intervalWakeCts?.Dispose();
            _intervalWakeCts = null;
        }

        CancelPendingRetryUnderLock();
        _disposeCts.Dispose();
        _stateLock.Dispose();
    }

    private sealed record OpenRgbApplyJob(
        long Generation,
        string Host,
        int Port,
        string ClientName,
        string ProfileName,
        string Reason,
        ControllerWaitOptions ControllerWait,
        DateTime FastRetryUntilUtc,
        CancellationToken RetryToken);
}
