using System.Text;
using System.Text.Json;
using SunSyncRGB.Shared.Configuration;

namespace SunSyncRGB.Shared.Ipc;

/// <summary>
/// Processes '\n'-delimited JSON <see cref="IpcRequest"/> frames from a bidirectional IPC stream while enforcing
/// <see cref="IpcLimits.MaxRequestLineBytes"/> (4 KB) before any JSON deserialization and disconnecting idle or
/// oversized peers.
/// </summary>
public static class IpcCommandStreamProcessor
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static async Task ProcessClientStreamAsync(
        Stream stream,
        Func<IpcRequest, CancellationToken, Task<IpcResponse>> requestHandler,
        int maxRequestBytes = IpcLimits.MaxRequestLineBytes,
        TimeSpan? idleTimeout = null,
        Action<string>? onOversizedLine = null,
        Action<Exception>? onUnhandledHandlerError = null,
        CancellationToken stoppingToken = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(requestHandler);

        var effectiveIdleTimeout = idleTimeout ?? IpcLimits.CommandClientIdleTimeout;
        var reader = new BoundedLineReader(stream, maxRequestBytes);
        await using var writer = new StreamWriter(stream, Utf8NoBom, bufferSize: 4096, leaveOpen: true)
        {
            AutoFlush = true,
            NewLine = "\n"
        };

        while (!stoppingToken.IsCancellationRequested)
        {
            BoundedLineResult lineResult;
            using (var idleCts = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken))
            {
                idleCts.CancelAfter(effectiveIdleTimeout);
                try
                {
                    lineResult = await reader.ReadLineAsync(idleCts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!stoppingToken.IsCancellationRequested)
                {
                    // Client stayed idle longer than CommandClientIdleTimeout; close connection to free pipe instance.
                    break;
                }
            }

            if (lineResult.Status == BoundedLineStatus.EndOfStream)
            {
                break;
            }

            if (lineResult.Status == BoundedLineStatus.TooLong)
            {
                onOversizedLine?.Invoke(
                    $"Rejected IPC request exceeding hard limit of {maxRequestBytes} bytes; disconnecting client.");

                try
                {
                    var tooLongResponse = new IpcResponse(
                        false,
                        $"IPC request exceeds maximum allowed size of {maxRequestBytes} bytes.",
                        null);
                    var errorJson = JsonSerializer.Serialize(tooLongResponse, AppJson.LineContext.IpcResponse);
                    await writer.WriteLineAsync(errorJson.AsMemory(), stoppingToken).ConfigureAwait(false);
                }
                catch
                {
                    // Best-effort rejection notice before closing the stream.
                }

                break;
            }

            var line = lineResult.Line;
            if (string.IsNullOrWhiteSpace(line))
            {
                continue;
            }

            IpcResponse response;
            try
            {
                var request = JsonSerializer.Deserialize(line, AppJson.LineContext.IpcRequest);
                if (request is null)
                {
                    response = new IpcResponse(false, "Invalid empty IPC request.", null);
                }
                else
                {
                    response = await requestHandler(request, stoppingToken).ConfigureAwait(false);
                }
            }
            catch (JsonException jsonEx)
            {
                response = new IpcResponse(false, $"Malformed IPC request JSON: {jsonEx.Message}", null);
            }
            catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                onUnhandledHandlerError?.Invoke(ex);
                response = new IpcResponse(false, "Internal IPC command processing error.", null);
            }

            var responseJson = JsonSerializer.Serialize(response, AppJson.LineContext.IpcResponse);
            await writer.WriteLineAsync(responseJson.AsMemory(), stoppingToken).ConfigureAwait(false);
        }
    }
}
