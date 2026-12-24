using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;

namespace SunSyncRGB.Tray.Ipc;

public sealed class NamedPipeIpcClient
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public async Task<StatusDto?> TryGetStatusAsync(TimeSpan timeout, CancellationToken cancellationToken = default)
    {
        var response = await TrySendCommandAsync(
            new IpcRequest(IpcCommandType.GetStatus),
            timeout,
            cancellationToken).ConfigureAwait(false);

        return response is { Ok: true, Status: not null } ? response.Status : null;
    }

    public async Task<IpcResponse?> TrySendCommandAsync(
        IpcRequest request,
        TimeSpan timeout,
        CancellationToken cancellationToken = default)
    {
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(timeout);
        var token = timeoutCts.Token;

        try
        {
            var requestJson = JsonSerializer.Serialize(request, AppJson.LineContext.IpcRequest);
            if (Utf8NoBom.GetByteCount(requestJson) > IpcLimits.MaxRequestLineBytes)
            {
                return null;
            }

            await using var pipe = new NamedPipeClientStream(
                ".",
                AmbientPaths.CommandPipeName,
                PipeDirection.InOut,
                PipeOptions.Asynchronous);

            var connectTimeoutMs = Math.Max(50, (int)Math.Min(timeout.TotalMilliseconds * 0.6, 1000));
            await pipe.ConnectAsync(connectTimeoutMs, token).ConfigureAwait(false);

            await using var writer = new StreamWriter(pipe, Utf8NoBom, bufferSize: 2048, leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };
            var reader = new BoundedLineReader(pipe, IpcLimits.MaxResponseLineBytes);

            await writer.WriteLineAsync(requestJson.AsMemory(), token).ConfigureAwait(false);

            var lineResult = await reader.ReadLineAsync(token).ConfigureAwait(false);
            if (lineResult.Status != BoundedLineStatus.Line || string.IsNullOrWhiteSpace(lineResult.Line))
            {
                return null;
            }

            return JsonSerializer.Deserialize(lineResult.Line, AppJson.LineContext.IpcResponse);
        }
        catch
        {
            return null;
        }
    }

    public async Task RunEventsListenerLoopAsync(
        Action<StatusDto?> onStatusReceived,
        CancellationToken stoppingToken)
    {
        var consecutiveFailures = 0;

        while (!stoppingToken.IsCancellationRequested)
        {
            var receivedAnyFrame = false;

            try
            {
                await using var pipe = new NamedPipeClientStream(
                    ".",
                    AmbientPaths.EventsPipeName,
                    PipeDirection.InOut,
                    PipeOptions.Asynchronous);

                await pipe.ConnectAsync(1500, stoppingToken).ConfigureAwait(false);
                consecutiveFailures = 0;

                var reader = new BoundedLineReader(pipe, IpcLimits.MaxResponseLineBytes);

                while (pipe.IsConnected && !stoppingToken.IsCancellationRequested)
                {
                    var lineResult = await reader.ReadLineAsync(stoppingToken).ConfigureAwait(false);
                    if (lineResult.Status != BoundedLineStatus.Line)
                    {
                        break;
                    }

                    if (string.IsNullOrWhiteSpace(lineResult.Line))
                    {
                        continue;
                    }

                    var status = JsonSerializer.Deserialize(lineResult.Line, AppJson.LineContext.StatusDto);
                    if (status is not null)
                    {
                        receivedAnyFrame = true;
                        onStatusReceived(status);
                    }
                }
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                break;
            }
            catch
            {
                // Service stopped, restarting, or pipe unavailable.
            }

            if (stoppingToken.IsCancellationRequested)
            {
                break;
            }

            if (receivedAnyFrame || consecutiveFailures == 0)
            {
                onStatusReceived(null);
            }

            consecutiveFailures++;
            var backoffSeconds = Math.Min(3, consecutiveFailures);

            try
            {
                await Task.Delay(TimeSpan.FromSeconds(backoffSeconds), stoppingToken).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }
}
