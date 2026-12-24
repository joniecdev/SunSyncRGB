using System.Collections.Concurrent;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using System.Text.Json;
using Microsoft.Extensions.Logging;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;

namespace SunSyncRGB.Service.Ipc;

public sealed class NamedPipeIpcServer : IDisposable
{
    private const int MaxUnexpectedSubscriberInboundBytes = 64;
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly Func<IpcRequest, CancellationToken, Task<IpcResponse>> _requestHandler;
    private readonly Func<StatusDto> _currentStatusSnapshot;
    private readonly ILogger<NamedPipeIpcServer> _logger;
    private readonly ConcurrentDictionary<Guid, EventSubscriber> _subscribers = new();

    public NamedPipeIpcServer(
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> requestHandler,
        Func<StatusDto> currentStatusSnapshot,
        ILogger<NamedPipeIpcServer> logger)
    {
        _requestHandler = requestHandler;
        _currentStatusSnapshot = currentStatusSnapshot;
        _logger = logger;
    }

    public Task RunAsync(CancellationToken stoppingToken)
    {
        var pipeSecurity = CreatePipeSecurity();
        var commandLoop = RunCommandPipeLoopAsync(pipeSecurity, stoppingToken);
        var eventsLoop = RunEventsPipeLoopAsync(pipeSecurity, stoppingToken);
        return Task.WhenAll(commandLoop, eventsLoop);
    }

    public async Task BroadcastStatusAsync(StatusDto status, CancellationToken cancellationToken = default)
    {
        if (_subscribers.IsEmpty)
        {
            return;
        }

        var jsonLine = JsonSerializer.Serialize(status, AppJson.LineContext.StatusDto);
        var tasks = new List<Task>(_subscribers.Count);

        foreach (var (id, subscriber) in _subscribers)
        {
            tasks.Add(SendToSubscriberAsync(id, subscriber, jsonLine, cancellationToken));
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private async Task SendToSubscriberAsync(
        Guid id,
        EventSubscriber subscriber,
        string jsonLine,
        CancellationToken cancellationToken)
    {
        var ok = await subscriber.TryWriteLineAsync(jsonLine, cancellationToken).ConfigureAwait(false);
        if (!ok && _subscribers.TryRemove(id, out var removed))
        {
            removed.Dispose();
        }
    }

    private async Task RunCommandPipeLoopAsync(PipeSecurity pipeSecurity, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    AmbientPaths.CommandPipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: IpcLimits.MaxRequestLineBytes,
                    outBufferSize: 16384,
                    pipeSecurity);

                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);

                var connectedPipe = pipe;
                pipe = null; // Ownership transferred to client task
                _ = HandleCommandClientAsync(connectedPipe, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _logger.LogError(ex, "Error in command Named Pipe accept loop.");
                await SafeDelayAsync(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleCommandClientAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        await using (pipe.ConfigureAwait(false))
        {
            try
            {
                await IpcCommandStreamProcessor.ProcessClientStreamAsync(
                    pipe,
                    _requestHandler,
                    maxRequestBytes: IpcLimits.MaxRequestLineBytes,
                    idleTimeout: IpcLimits.CommandClientIdleTimeout,
                    onOversizedLine: warning => _logger.LogWarning("{Warning}", warning),
                    onUnhandledHandlerError: ex => _logger.LogError(ex, "Unhandled error processing IPC command."),
                    stoppingToken: stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                // Shutting down.
            }
            catch (IOException)
            {
                // Client disconnected abruptly.
            }
            catch (Exception ex)
            {
                _logger.LogDebug(ex, "Command pipe client handler terminated with exception.");
            }
        }
    }

    private async Task RunEventsPipeLoopAsync(PipeSecurity pipeSecurity, CancellationToken stoppingToken)
    {
        while (!stoppingToken.IsCancellationRequested)
        {
            NamedPipeServerStream? pipe = null;
            try
            {
                pipe = NamedPipeServerStreamAcl.Create(
                    AmbientPaths.EventsPipeName,
                    PipeDirection.InOut,
                    NamedPipeServerStream.MaxAllowedServerInstances,
                    PipeTransmissionMode.Byte,
                    PipeOptions.Asynchronous,
                    inBufferSize: 256,
                    outBufferSize: 16384,
                    pipeSecurity);

                await pipe.WaitForConnectionAsync(stoppingToken).ConfigureAwait(false);

                var connectedPipe = pipe;
                pipe = null; // Ownership transferred to subscriber handler
                _ = HandleEventSubscriberAsync(connectedPipe, stoppingToken);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                pipe?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                pipe?.Dispose();
                _logger.LogError(ex, "Error in events Named Pipe accept loop.");
                await SafeDelayAsync(TimeSpan.FromSeconds(1), stoppingToken).ConfigureAwait(false);
            }
        }
    }

    private async Task HandleEventSubscriberAsync(NamedPipeServerStream pipe, CancellationToken stoppingToken)
    {
        var id = Guid.NewGuid();
        var subscriber = new EventSubscriber(pipe);
        _subscribers[id] = subscriber;

        try
        {
            // Push immediate snapshot upon subscription so Tray updates right away.
            var initialJson = JsonSerializer.Serialize(_currentStatusSnapshot(), AppJson.LineContext.StatusDto);
            var sent = await subscriber.TryWriteLineAsync(initialJson, stoppingToken).ConfigureAwait(false);
            if (!sent)
            {
                return;
            }

            // Monitor client disconnection (ReadAsync completes with 0 bytes as soon as client closes handle).
            // Subscribers are read-only consumers; disconnect if a peer attempts to flood unexpected bytes.
            var buffer = new byte[64];
            var totalUnexpectedBytes = 0;
            while (pipe.IsConnected && !stoppingToken.IsCancellationRequested)
            {
                var read = await pipe.ReadAsync(buffer, stoppingToken).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                totalUnexpectedBytes += read;
                if (totalUnexpectedBytes > MaxUnexpectedSubscriberInboundBytes)
                {
                    _logger.LogWarning("Disconnecting events pipe subscriber due to unexpected inbound data.");
                    break;
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Shutting down.
        }
        catch (IOException)
        {
            // Client disconnected.
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Events pipe subscriber ended.");
        }
        finally
        {
            if (_subscribers.TryRemove(id, out var removed))
            {
                removed.Dispose();
            }
            else
            {
                subscriber.Dispose();
            }
        }
    }

    public static PipeSecurity CreatePipeSecurity()
    {
        var security = new PipeSecurity();

        // 1. Grant FullControl to the actual running service identity (e.g. NT SERVICE\SunSyncRGBService)
        // so creating subsequent server instances works under least-privilege virtual accounts without LocalSystem.
        using (var currentIdentity = WindowsIdentity.GetCurrent())
        {
            if (currentIdentity.User is { } currentUserSid)
            {
                security.AddAccessRule(new PipeAccessRule(
                    currentUserSid,
                    PipeAccessRights.FullControl,
                    AccessControlType.Allow));
            }
        }

        // 2. Grant FullControl to local Administrators.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        // 3. Grant ReadWrite solely to locally logged-on interactive desktop users (Tray clients).
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.InteractiveSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        // 4. Explicitly block any remote access over SMB / network logon.
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        return security;
    }

    private static async Task SafeDelayAsync(TimeSpan delay, CancellationToken token)
    {
        try
        {
            await Task.Delay(delay, token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            // Ignored.
        }
    }

    public void Dispose()
    {
        foreach (var (_, subscriber) in _subscribers)
        {
            subscriber.Dispose();
        }
        _subscribers.Clear();
    }

    private sealed class EventSubscriber : IDisposable
    {
        private readonly NamedPipeServerStream _pipe;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private bool _disposed;

        public EventSubscriber(NamedPipeServerStream pipe)
        {
            _pipe = pipe;
        }

        public async Task<bool> TryWriteLineAsync(string jsonLine, CancellationToken cancellationToken)
        {
            if (_disposed || !_pipe.IsConnected)
            {
                return false;
            }

            using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeoutCts.CancelAfter(TimeSpan.FromSeconds(2));

            var lockTaken = false;
            try
            {
                await _writeLock.WaitAsync(timeoutCts.Token).ConfigureAwait(false);
                lockTaken = true;

                if (_disposed || !_pipe.IsConnected)
                {
                    return false;
                }

                var payload = Utf8NoBom.GetBytes(jsonLine + "\n");
                await _pipe.WriteAsync(payload, timeoutCts.Token).ConfigureAwait(false);
                await _pipe.FlushAsync(timeoutCts.Token).ConfigureAwait(false);
                return true;
            }
            catch
            {
                return false;
            }
            finally
            {
                if (lockTaken)
                {
                    try
                    {
                        _writeLock.Release();
                    }
                    catch (ObjectDisposedException)
                    {
                        // Disposed concurrently.
                    }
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
            try
            {
                _pipe.Dispose();
            }
            catch
            {
                // Ignore.
            }

            _writeLock.Dispose();
        }
    }
}
