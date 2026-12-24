using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Text.Json;
using SunSyncRGB.Shared;
using SunSyncRGB.Shared.Configuration;
using SunSyncRGB.Shared.Ipc;
using SunSyncRGB.Shared.OpenRgb;
using SunSyncRGB.Shared.Profiles;
using SunSyncRGB.Shared.Scheduling;
using SunSyncRGB.Shared.Security;
using SunSyncRGB.Shared.State;
using SunSyncRGB.Shared.UI;
using Xunit;

namespace SunSyncRGB.Tests;

public sealed class HardeningAndWakeTests
{
    private static ProfileCatalog CreateWhitelistCatalog() =>
        ProfileScanner.ScanFilePaths([
            "OFF.orp",
            "Abyss_light.orp",
            "Abyss_mid.orp",
            "Abyss_dark.orp",
            "Cinema_dark.orp",
            "Partial_light.orp"
        ]);

    [Fact]
    public async Task BoundedLineReader_AcceptsLineAt4096Bytes_AndRejects4097BytesWithoutUnboundedAllocation()
    {
        var exact4096 = new string('A', IpcLimits.MaxRequestLineBytes);
        var tooLong4097 = new string('B', IpcLimits.MaxRequestLineBytes + 1);

        var okPayload = Encoding.UTF8.GetBytes(exact4096 + "\n");
        using (var okStream = new MemoryStream(okPayload))
        {
            var okReader = new BoundedLineReader(okStream, IpcLimits.MaxRequestLineBytes);
            var okResult = await okReader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.Line, okResult.Status);
            Assert.Equal(exact4096, okResult.Line);

            var eofResult = await okReader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.EndOfStream, eofResult.Status);
        }

        var oversizedPayload = Encoding.UTF8.GetBytes(tooLong4097 + "\n");
        using (var badStream = new MemoryStream(oversizedPayload))
        {
            var badReader = new BoundedLineReader(badStream, IpcLimits.MaxRequestLineBytes);
            var badResult = await badReader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.TooLong, badResult.Status);
            Assert.Null(badResult.Line);
        }

        // Unterminated 256 KB flood without '\n': reader stops immediately once > 4096 bytes are buffered.
        var floodBytes = new byte[256 * 1024];
        Array.Fill(floodBytes, (byte)'X');
        using (var floodStream = new MemoryStream(floodBytes))
        {
            var floodReader = new BoundedLineReader(floodStream, IpcLimits.MaxRequestLineBytes);
            var floodResult = await floodReader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.TooLong, floodResult.Status);
            Assert.True(floodStream.Position <= IpcLimits.MaxRequestLineBytes + 1);
        }
    }

    [Fact]
    public async Task IpcCommandStreamProcessor_Enforces4KbLimitBeforeJsonDeserialization_AndDisconnectsOversizedPeer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;

        var handlerCalls = 0;
        string? loggedOversizedWarning = null;

        var serverTask = Task.Run(async () =>
        {
            using var serverSocket = await listener.AcceptTcpClientAsync();
            await using var serverStream = serverSocket.GetStream();

            await IpcCommandStreamProcessor.ProcessClientStreamAsync(
                serverStream,
                (req, _) =>
                {
                    Interlocked.Increment(ref handlerCalls);
                    return Task.FromResult(new IpcResponse(true, null, null));
                },
                maxRequestBytes: IpcLimits.MaxRequestLineBytes,
                idleTimeout: TimeSpan.FromSeconds(5),
                onOversizedLine: warning => loggedOversizedWarning = warning);
        });

        using (var client = new TcpClient())
        {
            await client.ConnectAsync(IPAddress.Loopback, port);
            var stream = client.GetStream();
            var reader = new BoundedLineReader(stream, IpcLimits.MaxResponseLineBytes);
            await using var writer = new StreamWriter(stream, new UTF8Encoding(false), leaveOpen: true)
            {
                AutoFlush = true,
                NewLine = "\n"
            };

            // 1. Valid request succeeds
            var validJson = JsonSerializer.Serialize(new IpcRequest(IpcCommandType.GetStatus), AppJson.LineContext.IpcRequest);
            await writer.WriteLineAsync(validJson);
            var firstReply = await reader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.Line, firstReply.Status);
            var parsedFirst = JsonSerializer.Deserialize(firstReply.Line!, AppJson.LineContext.IpcResponse);
            Assert.NotNull(parsedFirst);
            Assert.True(parsedFirst!.Ok);

            // 2. Oversized (> 4096 B) request is rejected before JSON deserialization and disconnects client
            var hugeValue = new string('Z', 5000);
            var oversizedLine = $"{{\"Command\":\"SetManualProfile\",\"Value\":\"{hugeValue}\"}}";
            Assert.True(Encoding.UTF8.GetByteCount(oversizedLine) > IpcLimits.MaxRequestLineBytes);
            await writer.WriteLineAsync(oversizedLine);

            var secondReply = await reader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.Line, secondReply.Status);
            var parsedSecond = JsonSerializer.Deserialize(secondReply.Line!, AppJson.LineContext.IpcResponse);
            Assert.NotNull(parsedSecond);
            Assert.False(parsedSecond!.Ok);
            Assert.Contains("4096", parsedSecond.Error);

            var afterClose = await reader.ReadLineAsync();
            Assert.Equal(BoundedLineStatus.EndOfStream, afterClose.Status);
        }

        await serverTask;
        Assert.Equal(1, handlerCalls);
        Assert.NotNull(loggedOversizedWarning);
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData(".")]
    [InlineData("..")]
    [InlineData("../OFF")]
    [InlineData(@"..\OFF")]
    [InlineData("sub/OFF")]
    [InlineData(@"sub\OFF")]
    [InlineData(@"C:\Program Files\OpenRGB\OFF")]
    [InlineData("OFF:stream")]
    [InlineData("OFF*")]
    [InlineData("OFF?")]
    [InlineData("\"OFF\"")]
    [InlineData("<OFF>")]
    [InlineData("OFF|pipe")]
    [InlineData(" OFF")]
    [InlineData("OFF ")]
    [InlineData("OFF.")]
    [InlineData("OFF\0evil")]
    [InlineData("OFF\nevil")]
    [InlineData("NonExistentProfile")]
    [InlineData("OFF.orp")]
    public void SetManualProfile_And_SetAutoTheme_RejectNonWhitelistedAndPathInjectionNames(string maliciousOrUnknown)
    {
        var catalog = CreateWhitelistCatalog();
        var now = new DateTimeOffset(2026, 12, 21, 21, 0, 0, TimeSpan.FromHours(1));

        var state = new AppState
        {
            Mode = OperatingMode.Auto,
            AutoTheme = "Abyss",
            ManualProfile = null
        };

        var manualRes = AmbientScheduleEngine.ApplySetManualProfile(state, catalog, maliciousOrUnknown, now);
        Assert.False(manualRes.Accepted);
        Assert.False(manualRes.StateMutated);
        Assert.Equal(OperatingMode.Auto, state.Mode);
        Assert.Null(state.ManualProfile);

        var themeRes = AmbientScheduleEngine.ApplySetAutoTheme(state, catalog, maliciousOrUnknown);
        Assert.False(themeRes.Accepted);
        Assert.False(themeRes.StateMutated);
        Assert.Equal("Abyss", state.AutoTheme);
    }

    [Fact]
    public void SetManualProfile_And_SetAutoTheme_RejectOverlongNames_AndIncompleteThemes()
    {
        var catalog = CreateWhitelistCatalog();
        var now = new DateTimeOffset(2026, 12, 21, 21, 0, 0, TimeSpan.FromHours(1));
        var state = new AppState { Mode = OperatingMode.Auto, AutoTheme = "Abyss" };

        var overlong = new string('a', ProfileNameValidator.MaxProfileNameLength + 1);
        Assert.False(ProfileNameValidator.IsSafeProfileName(overlong));
        Assert.False(AmbientScheduleEngine.ApplySetManualProfile(state, catalog, overlong, now).Accepted);

        // "Partial" only has Partial_light.orp -> not a complete 3-tier auto theme
        Assert.False(AmbientScheduleEngine.ApplySetAutoTheme(state, catalog, "Partial").Accepted);

        // "Abyss" is a theme stem, not a standalone profile file -> rejected as manual profile
        Assert.False(AmbientScheduleEngine.ApplySetManualProfile(state, catalog, "Abyss", now).Accepted);

        // Valid case-insensitive lookup resolves strictly to the scanned whitelist string instance
        var validManual = AmbientScheduleEngine.ApplySetManualProfile(state, catalog, "cinema_dark", now);
        Assert.True(validManual.Accepted);
        Assert.Equal("Cinema_dark", state.ManualProfile);
    }

    [Fact]
    public void PathGuards_ValidatesExactConfigFile_AndLocalProfilesDirectory()
    {
        var root = Path.Combine(Path.GetTempPath(), $"openrgb_guard_{Guid.NewGuid():N}");
        var trustedDataDir = Path.Combine(root, "ProgramData", "SunSyncRGB");
        var otherDir = Path.Combine(root, "Other");
        var profilesDir = Path.Combine(root, "Profiles");

        Directory.CreateDirectory(trustedDataDir);
        Directory.CreateDirectory(otherDir);
        Directory.CreateDirectory(profilesDir);

        try
        {
            var realConfig = Path.Combine(trustedDataDir, AmbientPaths.ConfigFileName);
            var otherConfig = Path.Combine(otherDir, AmbientPaths.ConfigFileName);
            var stateFile = Path.Combine(trustedDataDir, AmbientPaths.StateFileName);

            // Missing config.json -> rejected
            Assert.False(PathGuards.TryValidateConfigFile(realConfig, trustedDataDir, out _));

            File.WriteAllText(realConfig, "{}");
            File.WriteAllText(otherConfig, "{}");
            File.WriteAllText(stateFile, "{}");

            // Exact config.json inside trustedDataDir -> accepted
            Assert.True(PathGuards.TryValidateConfigFile(realConfig, trustedDataDir, out var verifiedConfig));
            Assert.Equal(Path.GetFullPath(realConfig), verifiedConfig);

            // Different filename inside trustedDataDir (state.json) -> rejected
            Assert.False(PathGuards.TryValidateConfigFile(stateFile, trustedDataDir, out _));

            // config.json outside trustedDataDir (or via .. traversal) -> rejected
            Assert.False(PathGuards.TryValidateConfigFile(otherConfig, trustedDataDir, out _));
            var traversal = Path.Combine(trustedDataDir, "..", "..", "Other", "config.json");
            Assert.False(PathGuards.TryValidateConfigFile(traversal, trustedDataDir, out _));

            // UNC paths -> always rejected
            Assert.False(PathGuards.TryValidateConfigFile(@"\\10.0.0.1\share\config.json", trustedDataDir, out _));
            Assert.False(PathGuards.TryValidateLocalDirectory(@"\\10.0.0.1\share\profiles", out _));
            Assert.False(PathGuards.IsLocalAbsolutePath(@"\\?\C:\profiles"));
            Assert.False(PathGuards.IsLocalAbsolutePath(@"C:\profiles:ads"));

            // Directory validation: existing dir accepted, file or missing dir rejected
            Assert.True(PathGuards.TryValidateLocalDirectory(profilesDir, out var verifiedDir));
            Assert.Equal(Path.GetFullPath(profilesDir), verifiedDir);
            Assert.False(PathGuards.TryValidateLocalDirectory(realConfig, out _));
            Assert.False(PathGuards.TryValidateLocalDirectory(Path.Combine(root, "DoesNotExist"), out _));
        }
        finally
        {
            Directory.Delete(root, recursive: true);
        }
    }

    [Fact]
    public void OpenRgbRetryPolicy_UsesFast1500MsRetriesInFirstMinute_ThenSlowBackoff()
    {
        var bootUtc = new DateTime(2026, 12, 21, 3, 0, 0, DateTimeKind.Utc);
        var fastEndUtc = bootUtc + OpenRgbRetryPolicy.FastRetryWindow;

        // Within first 60s -> always 1.5s fast retry
        Assert.Equal(TimeSpan.FromSeconds(1.5), OpenRgbRetryPolicy.GetNextDelay(bootUtc.AddSeconds(0), fastEndUtc, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.5), OpenRgbRetryPolicy.GetNextDelay(bootUtc.AddSeconds(30), fastEndUtc, 0));
        Assert.Equal(TimeSpan.FromSeconds(1.5), OpenRgbRetryPolicy.GetNextDelay(bootUtc.AddSeconds(59.9), fastEndUtc, 0));

        // After 60s -> gentle backoff 2s, 5s, 15s, 30s, then null
        var afterFast = bootUtc.AddSeconds(61);
        Assert.Equal(TimeSpan.FromSeconds(2), OpenRgbRetryPolicy.GetNextDelay(afterFast, fastEndUtc, 0));
        Assert.Equal(TimeSpan.FromSeconds(5), OpenRgbRetryPolicy.GetNextDelay(afterFast, fastEndUtc, 1));
        Assert.Equal(TimeSpan.FromSeconds(15), OpenRgbRetryPolicy.GetNextDelay(afterFast, fastEndUtc, 2));
        Assert.Equal(TimeSpan.FromSeconds(30), OpenRgbRetryPolicy.GetNextDelay(afterFast, fastEndUtc, 3));
        Assert.Null(OpenRgbRetryPolicy.GetNextDelay(afterFast, fastEndUtc, 4));
    }

    [Fact]
    public async Task ResumeSequenceCoordinator_ExecutesInitialDelayAndPlus10sFollowUp_AndDeduplicatesClockJump()
    {
        var fakeNow = new DateTime(2026, 12, 21, 3, 15, 0, DateTimeKind.Utc);
        var recordedDelays = new List<TimeSpan>();
        var executedStages = new List<string>();

        using var coordinator = new ResumeSequenceCoordinator(
            followUpDelay: TimeSpan.FromSeconds(10),
            utcNow: () => fakeNow,
            delayAsync: (delay, _) =>
            {
                lock (recordedDelays)
                {
                    recordedDelays.Add(delay);
                }
                return Task.CompletedTask;
            });

        var previousTickBeforeSleep = fakeNow.AddHours(-6);

        var started = coordinator.TriggerResume(
            "PBT_APMRESUMEAUTOMATIC",
            _ => Task.FromResult(TimeSpan.FromSeconds(3)),
            (stage, _) =>
            {
                lock (executedStages)
                {
                    executedStages.Add(stage);
                }
                return Task.CompletedTask;
            });

        Assert.True(started);
        await coordinator.ActiveTask;

        Assert.Equal([TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(10)], recordedDelays);
        Assert.Equal(["Resume from sleep", "Resume follow-up (+10s)"], executedStages);

        // Subsequent ClockJump covering the same sleep interval sees _lastResumeUtc > previousTickBeforeSleep -> skipped
        var clockJumpTriggered = coordinator.TriggerClockJumpIfUnhandled(
            previousTickBeforeSleep,
            "ClockJump",
            _ => Task.FromResult(TimeSpan.FromSeconds(3)),
            (_, _) => Task.CompletedTask);

        Assert.False(clockJumpTriggered);
    }

    [Fact]
    public void TrayIconRasterizer_RendersDistinctPremultipliedBgraIconsForAllStatesAndTaskbarThemes()
    {
        var allStates = Enum.GetValues<TrayVisualState>();

        foreach (var lightTaskbar in new[] { false, true })
        {
            var rendered = new Dictionary<TrayVisualState, byte[]>();

            foreach (var state in allStates)
            {
                var bgra = TrayIconRasterizer.RenderPremultipliedBgra(state, size: 24, lightTaskbar: lightTaskbar);
                Assert.Equal(24 * 24 * 4, bgra.Length);

                var nonTransparentPixels = 0;
                for (var i = 0; i < bgra.Length; i += 4)
                {
                    var b = bgra[i + 0];
                    var g = bgra[i + 1];
                    var r = bgra[i + 2];
                    var a = bgra[i + 3];

                    // Strict Win32 premultiplied alpha invariant: B, G, R <= A
                    Assert.True(b <= a && g <= a && r <= a);
                    if (a > 0)
                    {
                        nonTransparentPixels++;
                    }
                }

                Assert.True(nonTransparentPixels > 20, $"Icon for state {state} should contain visible pixels.");
                rendered[state] = bgra;
            }

            // Every state must produce a visually distinct bitmap (no identical pairs)
            for (var i = 0; i < allStates.Length; i++)
            {
                for (var j = i + 1; j < allStates.Length; j++)
                {
                    Assert.False(
                        rendered[allStates[i]].AsSpan().SequenceEqual(rendered[allStates[j]]),
                        $"States {allStates[i]} and {allStates[j]} produced identical icon pixels.");
                }
            }
        }

        // Dark vs light taskbar must adapt colors for the same state
        var darkAutoLight = TrayIconRasterizer.RenderPremultipliedBgra(TrayVisualState.AutoLight, 24, lightTaskbar: false);
        var lightAutoLight = TrayIconRasterizer.RenderPremultipliedBgra(TrayVisualState.AutoLight, 24, lightTaskbar: true);
        Assert.False(darkAutoLight.AsSpan().SequenceEqual(lightAutoLight));
    }
}

