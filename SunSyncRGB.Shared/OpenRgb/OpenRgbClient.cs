using System.Buffers.Binary;
using System.Diagnostics;
using System.Net.Sockets;
using System.Text;

namespace SunSyncRGB.Shared.OpenRgb;

/// <summary>
/// Controls the "wait until OpenRGB has detected all controllers" phase that runs before LOAD_PROFILE.
/// </summary>
/// <param name="ExpectedControllerCount">Required controller count; values &lt;= 0 disable the query entirely.</param>
/// <param name="Timeout">Maximum total wait; when exceeded the profile is loaded anyway (fallback).</param>
/// <param name="PollInterval">Delay between consecutive REQUEST_CONTROLLER_COUNT queries.</param>
public sealed record ControllerWaitOptions(int ExpectedControllerCount, TimeSpan Timeout, TimeSpan PollInterval)
{
    public static readonly TimeSpan DefaultPollInterval = TimeSpan.FromSeconds(1.5);

    public static ControllerWaitOptions Disabled { get; } = new(0, TimeSpan.Zero, DefaultPollInterval);

    public bool IsEnabled => ExpectedControllerCount > 0;
}

/// <summary>
/// Outcome of a successful LOAD_PROFILE exchange.
/// </summary>
/// <param name="ServerProtocolVersion">Protocol version negotiated with the OpenRGB SDK server.</param>
/// <param name="ControllerCount">Last controller count reported by OpenRGB (null when the query was disabled).</param>
/// <param name="ExpectedControllerCount">Expected controller count used for the wait (0 = disabled).</param>
/// <param name="ControllerWaitTimedOut">True when fewer controllers than expected were reported at the deadline.</param>
/// <param name="ControllerCountQueries">Number of REQUEST_CONTROLLER_COUNT round-trips performed.</param>
/// <param name="ControllerWaitElapsed">Time spent waiting for controllers.</param>
public sealed record OpenRgbLoadResult(
    uint ServerProtocolVersion,
    uint? ControllerCount,
    int ExpectedControllerCount,
    bool ControllerWaitTimedOut,
    int ControllerCountQueries,
    TimeSpan ControllerWaitElapsed);

public readonly record struct OpenRgbPacketHeader(uint DeviceId, uint PacketId, uint PayloadSize);

public interface IOpenRgbClient
{
    Task<OpenRgbLoadResult> LoadProfileAsync(
        string host,
        int port,
        string clientName,
        string profileName,
        ControllerWaitOptions? controllerWait = null,
        CancellationToken cancellationToken = default);
}

/// <summary>
/// Minimal on-demand binary TCP client for the OpenRGB SDK protocol.
/// Connects, negotiates protocol version (v4, requiring server &gt;= v2), sets client name, optionally waits until
/// OpenRGB reports the expected number of controllers (REQUEST_CONTROLLER_COUNT), sends LOAD_PROFILE, and closes.
/// </summary>
public sealed class OpenRgbClient : IOpenRgbClient
{
    public const int HeaderSize = 16;
    public const uint ClientProtocolVersion = 4;
    public const uint MinimumServerProtocolVersion = 2;

    public const uint PacketIdRequestControllerCount = 0;
    public const uint PacketIdRequestProtocolVersion = 40;
    public const uint PacketIdSetClientName = 50;
    public const uint PacketIdProfileManagerLoadProfile = 152;

    private const uint MaxInboundPayloadSize = 1_048_576; // 1 MB defensive cap
    private const int MaxSkippedUnsolicitedPackets = 16;
    private static readonly byte[] MagicBytes = "ORGB"u8.ToArray();

    private readonly TimeSpan _operationTimeout;

    public OpenRgbClient(TimeSpan? operationTimeout = null)
    {
        _operationTimeout = operationTimeout ?? TimeSpan.FromSeconds(4);
    }

    public async Task<OpenRgbLoadResult> LoadProfileAsync(
        string host,
        int port,
        string clientName,
        string profileName,
        ControllerWaitOptions? controllerWait = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(host);
        ArgumentException.ThrowIfNullOrWhiteSpace(clientName);
        ArgumentException.ThrowIfNullOrWhiteSpace(profileName);

        if (port is < 1 or > 65535)
        {
            throw new ArgumentOutOfRangeException(nameof(port), port, "Port must be between 1 and 65535.");
        }

        var wait = controllerWait ?? ControllerWaitOptions.Disabled;

        // The per-phase I/O deadline is re-armed (CancelAfter) before each network phase, so a long controller wait
        // does not count against the timeout of the individual round-trips.
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeoutCts.CancelAfter(_operationTimeout);
        var token = timeoutCts.Token;

        using var tcpClient = new TcpClient { NoDelay = true };
        await tcpClient.ConnectAsync(host, port, token).ConfigureAwait(false);

        var stream = tcpClient.GetStream();

        // 1. NET_PACKET_ID_REQUEST_PROTOCOL_VERSION (pkt_id = 40, pkt_size = 4, payload = uint32(4))
        var versionPayload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(versionPayload, ClientProtocolVersion);
        await SendPacketAsync(stream, deviceId: 0, PacketIdRequestProtocolVersion, versionPayload, token).ConfigureAwait(false);

        var versionResponse = await ReadResponsePayloadAsync(stream, PacketIdRequestProtocolVersion, minimumPayloadSize: 4, token).ConfigureAwait(false);
        var serverVersion = BinaryPrimitives.ReadUInt32LittleEndian(versionResponse.AsSpan(0, 4));
        if (serverVersion < MinimumServerProtocolVersion)
        {
            throw new InvalidOperationException(
                $"OpenRGB server reported protocol version {serverVersion}, but >= {MinimumServerProtocolVersion} is required for ProfileManager.");
        }

        // 2. NET_PACKET_ID_SET_CLIENT_NAME (pkt_id = 50, payload = UTF-8 ClientName + 0x00)
        var clientNamePayload = EncodeNullTerminatedUtf8(clientName);
        await SendPacketAsync(stream, deviceId: 0, PacketIdSetClientName, clientNamePayload, token).ConfigureAwait(false);

        // 3. NET_PACKET_ID_REQUEST_CONTROLLER_COUNT (pkt_id = 0) until the expected number of controllers is present.
        uint? controllerCount = null;
        var timedOut = false;
        var queries = 0;
        var waitStopwatch = Stopwatch.StartNew();

        if (wait.IsEnabled)
        {
            while (true)
            {
                timeoutCts.CancelAfter(_operationTimeout);
                controllerCount = await RequestControllerCountAsync(stream, token).ConfigureAwait(false);
                queries++;

                if (controllerCount.Value >= (uint)wait.ExpectedControllerCount)
                {
                    break;
                }

                var remaining = wait.Timeout - waitStopwatch.Elapsed;
                if (remaining <= TimeSpan.Zero)
                {
                    timedOut = true;
                    break;
                }

                var pollInterval = wait.PollInterval > TimeSpan.Zero ? wait.PollInterval : ControllerWaitOptions.DefaultPollInterval;
                var delay = remaining < pollInterval ? remaining : pollInterval;

                // Keep the I/O deadline from firing during the deliberate pause.
                timeoutCts.CancelAfter(delay + _operationTimeout);
                await Task.Delay(delay, token).ConfigureAwait(false);
            }
        }

        waitStopwatch.Stop();

        // 4. NET_PACKET_ID_PROFILEMANAGER_LOAD_PROFILE (pkt_id = 152, dev_id = 0, payload = UTF-8 profileName + 0x00)
        timeoutCts.CancelAfter(_operationTimeout);
        var profilePayload = EncodeNullTerminatedUtf8(profileName);
        await SendPacketAsync(stream, deviceId: 0, PacketIdProfileManagerLoadProfile, profilePayload, token).ConfigureAwait(false);

        await stream.FlushAsync(token).ConfigureAwait(false);

        // Graceful half-close so OpenRGB server's recv loop drains all packets before seeing FIN (avoids TCP RST).
        try
        {
            tcpClient.Client.Shutdown(SocketShutdown.Send);
            using var drainCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            drainCts.CancelAfter(TimeSpan.FromMilliseconds(50));
            var drainBuf = new byte[64];
            _ = await stream.ReadAsync(drainBuf, drainCts.Token).ConfigureAwait(false);
        }
        catch
        {
            // Expected timeout or EOF after FIN.
        }

        return new OpenRgbLoadResult(
            ServerProtocolVersion: serverVersion,
            ControllerCount: controllerCount,
            ExpectedControllerCount: wait.IsEnabled ? wait.ExpectedControllerCount : 0,
            ControllerWaitTimedOut: timedOut,
            ControllerCountQueries: queries,
            ControllerWaitElapsed: wait.IsEnabled ? waitStopwatch.Elapsed : TimeSpan.Zero);
    }

    public static byte[] BuildPacket(uint deviceId, uint packetId, ReadOnlySpan<byte> payload)
    {
        var buffer = new byte[HeaderSize + payload.Length];
        MagicBytes.CopyTo(buffer.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(4, 4), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(8, 4), packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(buffer.AsSpan(12, 4), (uint)payload.Length);
        payload.CopyTo(buffer.AsSpan(HeaderSize));
        return buffer;
    }

    public static byte[] EncodeNullTerminatedUtf8(string value)
    {
        var byteCount = Encoding.UTF8.GetByteCount(value);
        var buffer = new byte[byteCount + 1];
        Encoding.UTF8.GetBytes(value, buffer.AsSpan(0, byteCount));
        buffer[byteCount] = 0x00;
        return buffer;
    }

    /// <summary>
    /// Parses and validates a 16-byte OpenRGB packet header ("ORGB" magic, dev_id, pkt_id, pkt_size).
    /// </summary>
    public static OpenRgbPacketHeader ParseHeader(ReadOnlySpan<byte> header)
    {
        if (header.Length < HeaderSize)
        {
            throw new InvalidDataException($"OpenRGB packet header too short ({header.Length} bytes, expected {HeaderSize}).");
        }

        if (!header[..4].SequenceEqual(MagicBytes))
        {
            throw new InvalidDataException("Invalid OpenRGB packet header magic (expected 'ORGB').");
        }

        return new OpenRgbPacketHeader(
            DeviceId: BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(4, 4)),
            PacketId: BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(8, 4)),
            PayloadSize: BinaryPrimitives.ReadUInt32LittleEndian(header.Slice(12, 4)));
    }

    /// <summary>
    /// Parses a complete NET_PACKET_ID_REQUEST_CONTROLLER_COUNT response:
    /// 16-byte header (pkt_id = 0, pkt_size &gt;= 4) followed by a little-endian <c>uint32</c> controller count.
    /// </summary>
    public static uint ParseControllerCountResponse(ReadOnlySpan<byte> packet)
    {
        var header = ParseHeader(packet);

        if (header.PacketId != PacketIdRequestControllerCount)
        {
            throw new InvalidDataException(
                $"Unexpected OpenRGB packet id {header.PacketId} (expected {PacketIdRequestControllerCount} = REQUEST_CONTROLLER_COUNT).");
        }

        if (header.PayloadSize < 4)
        {
            throw new InvalidDataException(
                $"OpenRGB controller count response payload too short ({header.PayloadSize} bytes, expected 4).");
        }

        if ((ulong)packet.Length < HeaderSize + (ulong)header.PayloadSize)
        {
            throw new InvalidDataException(
                $"OpenRGB controller count response truncated ({packet.Length} bytes, header declares {HeaderSize + header.PayloadSize}).");
        }

        return BinaryPrimitives.ReadUInt32LittleEndian(packet.Slice(HeaderSize, 4));
    }

    private static async Task<uint> RequestControllerCountAsync(NetworkStream stream, CancellationToken cancellationToken)
    {
        await SendPacketAsync(stream, deviceId: 0, PacketIdRequestControllerCount, ReadOnlyMemory<byte>.Empty, cancellationToken).ConfigureAwait(false);
        var payload = await ReadResponsePayloadAsync(stream, PacketIdRequestControllerCount, minimumPayloadSize: 4, cancellationToken).ConfigureAwait(false);
        return BinaryPrimitives.ReadUInt32LittleEndian(payload.AsSpan(0, 4));
    }

    private static async Task SendPacketAsync(
        NetworkStream stream,
        uint deviceId,
        uint packetId,
        ReadOnlyMemory<byte> payload,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];
        MagicBytes.CopyTo(header.AsSpan(0, 4));
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(4, 4), deviceId);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(8, 4), packetId);
        BinaryPrimitives.WriteUInt32LittleEndian(header.AsSpan(12, 4), (uint)payload.Length);

        await stream.WriteAsync(header, cancellationToken).ConfigureAwait(false);
        if (!payload.IsEmpty)
        {
            await stream.WriteAsync(payload, cancellationToken).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Reads packets until one with <paramref name="expectedPacketId"/> arrives, skipping a bounded number of
    /// unsolicited notifications (e.g. DEVICE_LIST_UPDATED) in between.
    /// </summary>
    private static async Task<byte[]> ReadResponsePayloadAsync(
        NetworkStream stream,
        uint expectedPacketId,
        int minimumPayloadSize,
        CancellationToken cancellationToken)
    {
        var header = new byte[HeaderSize];

        for (var attempt = 0; attempt <= MaxSkippedUnsolicitedPackets; attempt++)
        {
            await ReadExactAsync(stream, header, cancellationToken).ConfigureAwait(false);
            var parsed = ParseHeader(header);

            if (parsed.PayloadSize > MaxInboundPayloadSize)
            {
                throw new InvalidDataException($"OpenRGB response payload too large ({parsed.PayloadSize} bytes).");
            }

            var payload = new byte[parsed.PayloadSize];
            if (parsed.PayloadSize > 0)
            {
                await ReadExactAsync(stream, payload, cancellationToken).ConfigureAwait(false);
            }

            if (parsed.PacketId != expectedPacketId)
            {
                continue;
            }

            if (payload.Length < minimumPayloadSize)
            {
                throw new InvalidDataException(
                    $"OpenRGB response for packet {expectedPacketId} too short ({payload.Length} bytes, expected {minimumPayloadSize}).");
            }

            return payload;
        }

        throw new InvalidDataException($"Did not receive response for packet id {expectedPacketId} from OpenRGB server.");
    }

    private static async Task ReadExactAsync(
        Stream stream,
        Memory<byte> destination,
        CancellationToken cancellationToken)
    {
        var totalRead = 0;
        while (totalRead < destination.Length)
        {
            var read = await stream.ReadAsync(destination[totalRead..], cancellationToken).ConfigureAwait(false);
            if (read == 0)
            {
                throw new EndOfStreamException("OpenRGB server closed the TCP connection unexpectedly.");
            }
            totalRead += read;
        }
    }
}
