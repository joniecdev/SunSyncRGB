using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Text;
using SunSyncRGB.Shared.OpenRgb;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class OpenRgbClientTests
{
    private sealed record ReceivedPacket(uint DeviceId, uint PacketId, byte[] Payload);

    [Fact]
    public void ParseControllerCountResponse_ParsesValidHeaderAndUint32Payload()
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, 2u);
        var packet = OpenRgbClient.BuildPacket(
            deviceId: 0,
            packetId: OpenRgbClient.PacketIdRequestControllerCount,
            payload: payload);

        Assert.Equal(20, packet.Length);
        Assert.Equal(2u, OpenRgbClient.ParseControllerCountResponse(packet));
    }

    [Fact]
    public void ParseControllerCountResponse_RejectsInvalidMagicPacketIdOrTruncatedBuffers()
    {
        // Truncated header (< 16 bytes)
        Assert.Throws<InvalidDataException>(() => OpenRgbClient.ParseControllerCountResponse(new byte[12]));

        // Wrong magic bytes
        var badMagic = OpenRgbClient.BuildPacket(0, OpenRgbClient.PacketIdRequestControllerCount, new byte[4]);
        badMagic[0] = (byte)'X';
        Assert.Throws<InvalidDataException>(() => OpenRgbClient.ParseControllerCountResponse(badMagic));

        // Wrong packet id (e.g. protocol version response 40 instead of 0)
        var wrongPacketId = OpenRgbClient.BuildPacket(0, OpenRgbClient.PacketIdRequestProtocolVersion, new byte[4]);
        Assert.Throws<InvalidDataException>(() => OpenRgbClient.ParseControllerCountResponse(wrongPacketId));

        // Payload size < 4 declared in header
        var shortPayload = OpenRgbClient.BuildPacket(0, OpenRgbClient.PacketIdRequestControllerCount, new byte[2]);
        Assert.Throws<InvalidDataException>(() => OpenRgbClient.ParseControllerCountResponse(shortPayload));

        // Header declares 4 bytes, but buffer truncated at 18 bytes
        var validPacket = OpenRgbClient.BuildPacket(0, OpenRgbClient.PacketIdRequestControllerCount, new byte[4]);
        Assert.Throws<InvalidDataException>(() => OpenRgbClient.ParseControllerCountResponse(validPacket.AsSpan(0, 18)));
    }

    [Fact]
    public async Task LoadProfileAsync_SendsExactProtocolHandshakeAndLoadProfilePackets_WhenControllerWaitDisabled()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var receivedPackets = new List<ReceivedPacket>();

        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();

            // 1. Read REQUEST_PROTOCOL_VERSION (40)
            var pkt1 = await ReadPacketAsync(stream);
            Assert.NotNull(pkt1);
            receivedPackets.Add(pkt1!);

            await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestProtocolVersion, 4u);

            // 2. Read SET_CLIENT_NAME (50)
            var pkt2 = await ReadPacketAsync(stream);
            Assert.NotNull(pkt2);
            receivedPackets.Add(pkt2!);

            // 3. Read PROFILEMANAGER_LOAD_PROFILE (152)
            var pkt3 = await ReadPacketAsync(stream);
            Assert.NotNull(pkt3);
            receivedPackets.Add(pkt3!);
        });

        var client = new OpenRgbClient(TimeSpan.FromSeconds(3));
        var result = await client.LoadProfileAsync("127.0.0.1", port, "SunSyncRGB", "Abyss_dark");
        await serverTask;

        Assert.Equal(4u, result.ServerProtocolVersion);
        Assert.Null(result.ControllerCount);
        Assert.False(result.ControllerWaitTimedOut);
        Assert.Equal(3, receivedPackets.Count);

        Assert.Equal(0u, receivedPackets[0].DeviceId);
        Assert.Equal(40u, receivedPackets[0].PacketId);
        Assert.Equal(4u, BinaryPrimitives.ReadUInt32LittleEndian(receivedPackets[0].Payload));

        Assert.Equal(0u, receivedPackets[1].DeviceId);
        Assert.Equal(50u, receivedPackets[1].PacketId);
        Assert.Equal("SunSyncRGB\0", Encoding.UTF8.GetString(receivedPackets[1].Payload));

        Assert.Equal(0u, receivedPackets[2].DeviceId);
        Assert.Equal(152u, receivedPackets[2].PacketId);
        Assert.Equal("Abyss_dark\0", Encoding.UTF8.GetString(receivedPackets[2].Payload));
    }

    [Fact]
    public async Task LoadProfileAsync_PollsControllerCountUntilExpectedReached_BeforeSendingLoadProfile()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var receivedPacketIds = new List<uint>();
        var simulatedCounts = new Queue<uint>([0u, 1u, 2u]);

        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();

            // 1. Protocol version
            var versionReq = await ReadPacketAsync(stream);
            Assert.NotNull(versionReq);
            receivedPacketIds.Add(versionReq!.PacketId);
            await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestProtocolVersion, 4u);

            // 2. Client name
            var nameReq = await ReadPacketAsync(stream);
            Assert.NotNull(nameReq);
            receivedPacketIds.Add(nameReq!.PacketId);

            // 3. Three controller-count polls (0 -> 1 -> 2), with an unsolicited notification (100) before the 2nd reply
            for (var i = 0; i < 3; i++)
            {
                var countReq = await ReadPacketAsync(stream);
                Assert.NotNull(countReq);
                Assert.Equal(OpenRgbClient.PacketIdRequestControllerCount, countReq!.PacketId);
                Assert.Empty(countReq.Payload);
                receivedPacketIds.Add(countReq.PacketId);

                if (i == 1)
                {
                    // Unsolicited NET_PACKET_ID_DEVICE_LIST_UPDATED (100) with empty payload
                    var unsolicited = OpenRgbClient.BuildPacket(0, 100u, ReadOnlySpan<byte>.Empty);
                    await stream.WriteAsync(unsolicited);
                }

                await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestControllerCount, simulatedCounts.Dequeue());
            }

            // 4. Finally LOAD_PROFILE (152) arrives only after count reached 2
            var loadReq = await ReadPacketAsync(stream);
            Assert.NotNull(loadReq);
            receivedPacketIds.Add(loadReq!.PacketId);
            Assert.Equal("OFF\0", Encoding.UTF8.GetString(loadReq.Payload));
        });

        var client = new OpenRgbClient(TimeSpan.FromSeconds(3));
        var waitOptions = new ControllerWaitOptions(
            ExpectedControllerCount: 2,
            Timeout: TimeSpan.FromSeconds(2),
            PollInterval: TimeSpan.FromMilliseconds(25));

        var result = await client.LoadProfileAsync("127.0.0.1", port, "SunSyncRGB", "OFF", waitOptions);
        await serverTask;

        Assert.False(result.ControllerWaitTimedOut);
        Assert.Equal(2u, result.ControllerCount);
        Assert.Equal(2, result.ExpectedControllerCount);
        Assert.Equal(3, result.ControllerCountQueries);
        Assert.Equal([40u, 50u, 0u, 0u, 0u, 152u], receivedPacketIds);
    }

    [Fact]
    public async Task LoadProfileAsync_FallsBackToLoadingProfile_WhenControllerWaitTimesOut()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        string? loadedProfileOnServer = null;
        var countPollsSeen = 0;

        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();

            _ = await ReadPacketAsync(stream);
            await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestProtocolVersion, 4u);

            _ = await ReadPacketAsync(stream); // SET_CLIENT_NAME

            while (true)
            {
                var pkt = await ReadPacketAsync(stream);
                Assert.NotNull(pkt);

                if (pkt!.PacketId == OpenRgbClient.PacketIdRequestControllerCount)
                {
                    countPollsSeen++;
                    // Keep reporting only 1 controller (< expected 2)
                    await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestControllerCount, 1u);
                }
                else if (pkt.PacketId == OpenRgbClient.PacketIdProfileManagerLoadProfile)
                {
                    loadedProfileOnServer = Encoding.UTF8.GetString(pkt.Payload);
                    break;
                }
            }
        });

        var client = new OpenRgbClient(TimeSpan.FromSeconds(3));
        var waitOptions = new ControllerWaitOptions(
            ExpectedControllerCount: 2,
            Timeout: TimeSpan.FromMilliseconds(90),
            PollInterval: TimeSpan.FromMilliseconds(30));

        var result = await client.LoadProfileAsync("127.0.0.1", port, "SunSyncRGB", "Abyss_dark", waitOptions);
        await serverTask;

        Assert.True(result.ControllerWaitTimedOut);
        Assert.Equal(1u, result.ControllerCount);
        Assert.True(countPollsSeen >= 2);
        Assert.Equal("Abyss_dark\0", loadedProfileOnServer);
    }

    [Fact]
    public async Task LoadProfileAsync_ThrowsWhenServerProtocolVersionBelow2()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var serverTask = Task.Run(async () =>
        {
            using var socket = await listener.AcceptTcpClientAsync();
            var stream = socket.GetStream();
            _ = await ReadPacketAsync(stream);

            await WriteUInt32PacketAsync(stream, OpenRgbClient.PacketIdRequestProtocolVersion, 1u);
        });

        var client = new OpenRgbClient(TimeSpan.FromSeconds(3));
        await Assert.ThrowsAsync<InvalidOperationException>(() =>
            client.LoadProfileAsync("127.0.0.1", port, "SunSyncRGB", "Abyss_dark"));

        await serverTask;
    }

    private static async Task WriteUInt32PacketAsync(NetworkStream stream, uint packetId, uint value)
    {
        var payload = new byte[4];
        BinaryPrimitives.WriteUInt32LittleEndian(payload, value);
        var packet = OpenRgbClient.BuildPacket(0, packetId, payload);
        await stream.WriteAsync(packet);
        await stream.FlushAsync();
    }

    private static async Task<ReceivedPacket?> ReadPacketAsync(NetworkStream stream)
    {
        var header = new byte[16];
        var readTotal = 0;
        while (readTotal < 16)
        {
            var r = await stream.ReadAsync(header.AsMemory(readTotal, 16 - readTotal));
            if (r == 0)
            {
                return null;
            }
            readTotal += r;
        }

        Assert.Equal("ORGB", Encoding.ASCII.GetString(header, 0, 4));
        var devId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(4, 4));
        var pktId = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(8, 4));
        var size = BinaryPrimitives.ReadUInt32LittleEndian(header.AsSpan(12, 4));

        var payload = new byte[size];
        var payloadRead = 0;
        while (payloadRead < (int)size)
        {
            var r = await stream.ReadAsync(payload.AsMemory(payloadRead, (int)size - payloadRead));
            if (r == 0)
            {
                throw new EndOfStreamException();
            }
            payloadRead += r;
        }

        return new ReceivedPacket(devId, pktId, payload);
    }
}
