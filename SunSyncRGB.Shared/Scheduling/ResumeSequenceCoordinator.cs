namespace SunSyncRGB.Shared.Scheduling;

/// <summary>
/// Coordinates the two-stage profile reapplication sequence after system wake from sleep/hibernate:
/// 1) initial load after <c>ResumeReapplyDelaySeconds</c> (default 3 s),
/// 2) one additional control reload 10 seconds later to catch slower USB/I2C RGB controllers.
/// Coalesces overlapping Win32 resume broadcasts (<c>PBT_APMRESUMEAUTOMATIC</c> + <c>PBT_APMRESUMESUSPEND</c>)
/// and deduplicates fallback clock-jump detection when Win32 already handled the same wake cycle.
/// </summary>
public sealed class ResumeSequenceCoordinator : IDisposable
{
    public static readonly TimeSpan DefaultFollowUpDelay = TimeSpan.FromSeconds(10);

    private readonly TimeSpan _followUpDelay;
    private readonly Func<DateTime> _utcNow;
    private readonly Func<TimeSpan, CancellationToken, Task> _delayAsync;
    private readonly object _sync = new();

    private CancellationTokenSource? _sequenceCts;
    private Task _activeTask = Task.CompletedTask;
    private DateTime _lastResumeUtc = DateTime.MinValue;
    private bool _sequenceActive;
    private bool _disposed;

    public ResumeSequenceCoordinator(
        TimeSpan? followUpDelay = null,
        Func<DateTime>? utcNow = null,
        Func<TimeSpan, CancellationToken, Task>? delayAsync = null)
    {
        _followUpDelay = followUpDelay ?? DefaultFollowUpDelay;
        _utcNow = utcNow ?? (() => DateTime.UtcNow);
        _delayAsync = delayAsync ?? Task.Delay;
    }

    public Task ActiveTask
    {
        get
        {
            lock (_sync)
            {
                return _activeTask;
            }
        }
    }

    public void NotifySuspend()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            CancelCurrentUnderLock();
        }
    }

    /// <summary>
    /// Starts the two-stage resume sequence if one is not already active.
    /// Returns true if a new sequence was started, or false if coalesced into an already running wake sequence.
    /// </summary>
    public bool TriggerResume(
        string detectionSource,
        Func<CancellationToken, Task<TimeSpan>> getInitialDelayAsync,
        Func<string, CancellationToken, Task> executeStageAsync,
        Action<string, TimeSpan, TimeSpan>? onSequenceScheduled = null,
        Action<Exception>? onError = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(detectionSource);
        ArgumentNullException.ThrowIfNull(getInitialDelayAsync);
        ArgumentNullException.ThrowIfNull(executeStageAsync);

        CancellationToken sequenceToken;
        CancellationTokenSource ownedCts;

        lock (_sync)
        {
            if (_disposed)
            {
                return false;
            }

            _lastResumeUtc = _utcNow();

            if (_sequenceActive)
            {
                // Keep the already ticking initial 3s countdown so a secondary PBT_APMRESUMESUSPEND event
                // does not delay turning off/dimming lights after an unattended wake.
                return false;
            }

            CancelCurrentUnderLock();
            ownedCts = new CancellationTokenSource();
            _sequenceCts = ownedCts;
            _sequenceActive = true;
            sequenceToken = ownedCts.Token;

            _activeTask = Task.Run(
                () => RunTwoStageSequenceAsync(
                    ownedCts,
                    detectionSource,
                    getInitialDelayAsync,
                    executeStageAsync,
                    onSequenceScheduled,
                    onError,
                    sequenceToken),
                CancellationToken.None);
        }

        return true;
    }

    /// <summary>
    /// Triggers the fallback clock-jump resume sequence only if Win32 power notifications have not already
    /// recorded a wake event since <paramref name="previousTickUtc"/>.
    /// </summary>
    public bool TriggerClockJumpIfUnhandled(
        DateTime previousTickUtc,
        string detectionSource,
        Func<CancellationToken, Task<TimeSpan>> getInitialDelayAsync,
        Func<string, CancellationToken, Task> executeStageAsync,
        Action<string, TimeSpan, TimeSpan>? onSequenceScheduled = null,
        Action<Exception>? onError = null)
    {
        lock (_sync)
        {
            if (_disposed || _sequenceActive || _lastResumeUtc > previousTickUtc)
            {
                return false;
            }
        }

        return TriggerResume(
            detectionSource,
            getInitialDelayAsync,
            executeStageAsync,
            onSequenceScheduled,
            onError);
    }

    private async Task RunTwoStageSequenceAsync(
        CancellationTokenSource ownedCts,
        string detectionSource,
        Func<CancellationToken, Task<TimeSpan>> getInitialDelayAsync,
        Func<string, CancellationToken, Task> executeStageAsync,
        Action<string, TimeSpan, TimeSpan>? onSequenceScheduled,
        Action<Exception>? onError,
        CancellationToken sequenceToken)
    {
        try
        {
            var initialDelay = await getInitialDelayAsync(sequenceToken).ConfigureAwait(false);
            if (initialDelay < TimeSpan.Zero)
            {
                initialDelay = TimeSpan.Zero;
            }

            onSequenceScheduled?.Invoke(detectionSource, initialDelay, _followUpDelay);

            if (initialDelay > TimeSpan.Zero)
            {
                await _delayAsync(initialDelay, sequenceToken).ConfigureAwait(false);
            }

            // Stage 1: Primary reapply after ResumeReapplyDelaySeconds (default 3s)
            await executeStageAsync("Resume from sleep", sequenceToken).ConfigureAwait(false);

            // Stage 2: Follow-up control reload after an additional +10s for slower USB/I2C controllers
            if (_followUpDelay > TimeSpan.Zero)
            {
                await _delayAsync(_followUpDelay, sequenceToken).ConfigureAwait(false);
                var followUpSeconds = Math.Max(1, (int)Math.Round(_followUpDelay.TotalSeconds));
                await executeStageAsync($"Resume follow-up (+{followUpSeconds}s)", sequenceToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            // Suspended again or service shutting down.
        }
        catch (Exception ex)
        {
            onError?.Invoke(ex);
        }
        finally
        {
            lock (_sync)
            {
                if (ReferenceEquals(_sequenceCts, ownedCts))
                {
                    _sequenceActive = false;
                    _sequenceCts.Dispose();
                    _sequenceCts = null;
                }
            }
        }
    }

    private void CancelCurrentUnderLock()
    {
        _sequenceActive = false;
        if (_sequenceCts is not null)
        {
            try
            {
                _sequenceCts.Cancel();
                _sequenceCts.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _sequenceCts = null;
        }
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
            CancelCurrentUnderLock();
        }
    }
}
