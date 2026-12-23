using System.Text;
using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class AdbServerClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static string Fixture(string name) => FakeDevice.Fixture(name);

    [Fact]
    public async Task IsReachable_ReadsVersion()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host:version", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY00040029");
        });
        Assert.True(await new AdbServerClient(stub.Options).IsReachableAsync(Ct));
        Assert.Equal(["host:version"], stub.Requests);
    }

    [Fact]
    public async Task ListDevices_SendsDevicesL_AndParsesEveryState()
    {
        const string payload = "S1 device product:a model:A device:a transport_id:1\nS2 offline\nS3 unauthorized\n";
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host:devices-l", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY" + payload.Length.ToString("x4") + payload);
        });
        var list = await new AdbServerClient(stub.Options).ListDevicesAsync(Ct);
        Assert.Equal(["host:devices-l"], stub.Requests);
        Assert.Equal(
            [new DeviceSnapshot("S1", DeviceConnection.Online), new DeviceSnapshot("S2", DeviceConnection.Offline),
                new DeviceSnapshot("S3", DeviceConnection.Unauthorized)], list);
    }

    [Fact]
    public async Task ListDevices_EmptyPayload_IsEmptyList()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY0000");
        });
        Assert.Empty(await new AdbServerClient(stub.Options).ListDevicesAsync(Ct));
    }

    [Fact]
    public async Task ListDevices_NothingListening_ThrowsLikeTheOtherCalls()
    {
        int port;
        await using (var stub = new StubAdbServer(_ => Task.CompletedTask)) port = stub.Port;
        var client = new AdbServerClient(new() { Host = "127.0.0.1", Port = port });
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(() => client.ListDevicesAsync(Ct));
        await Assert.ThrowsAsync<System.Net.Sockets.SocketException>(
            () => client.GetDevice("S1").ListReversesAsync(Ct));
    }

    [Fact]
    public async Task ListDevices_Fail_ThrowsAdbException()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("FAIL0004nope");
        });
        await Assert.ThrowsAsync<AdbException>(() => new AdbServerClient(stub.Options).ListDevicesAsync(Ct));
    }

    [Fact]
    public async Task ListDevices_Cancelled_Throws()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.HoldAsync(); // never answers
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AdbServerClient(stub.Options).ListDevicesAsync(cts.Token));
    }

    [Fact]
    public async Task IsReachable_SplitReply_IsReassembled()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            foreach (var part in new[] { "OK", "AY00", "04", "0029" })
            {
                await c.WriteAsync(part);
                await Task.Delay(30);
            }
        });
        Assert.True(await new AdbServerClient(stub.Options).IsReachableAsync(Ct));
    }

    [Fact]
    public async Task IsReachable_NothingListening_IsFalse()
    {
        int port;
        await using (var stub = new StubAdbServer(_ => Task.CompletedTask)) port = stub.Port;
        var client = new AdbServerClient(new() { Host = "127.0.0.1", Port = port });
        Assert.False(await client.IsReachableAsync(Ct));
    }

    [Fact]
    public async Task IsReachable_ServerClosesWithoutReply_IsFalse()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            c.Close();
        });
        Assert.False(await new AdbServerClient(stub.Options).IsReachableAsync(Ct));
    }

    [Fact]
    public async Task IsReachable_Cancelled_Throws()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.HoldAsync();
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(100));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(
            () => new AdbServerClient(stub.Options).IsReachableAsync(cts.Token));
    }

    [Fact]
    public async Task Reverse_Add_SendsTransportThenForward_AndAcceptsPortEcho()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host:transport:S1", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY");
            Assert.Equal("reverse:forward:tcp:8888;tcp:7777", await c.ReadRequestAsync());
            await c.WriteAsync("OKAYOKAY00058888");
        });
        await new AdbServerClient(stub.Options).GetDevice("S1").AddReverseAsync(new("tcp:8888", "tcp:7777"), Ct);
    }

    [Fact]
    public async Task Reverse_Add_Rebind_IsSilent()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAYOKAY");
            c.Close();
        });
        await new AdbServerClient(stub.Options).GetDevice("S1").AddReverseAsync(new("tcp:8888", "tcp:8888"), Ct);
    }

    [Fact]
    public async Task Reverse_Add_FailReply_ThrowsAdbExceptionWithMessage()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("FAIL001dcannot rebind existing socket");
        });
        var ex = await Assert.ThrowsAsync<AdbException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").AddReverseAsync(new("tcp:8888", "tcp:8888"), Ct));
        Assert.Equal("cannot rebind existing socket", ex.Message);
    }

    [Theory]
    [InlineData("device 'S1' not found")]
    [InlineData("device offline")]
    [InlineData("device unauthorized.")]
    [InlineData("no devices/emulators found")]
    public async Task Transport_DeviceFail_ThrowsDeviceUnavailable(string message)
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync(message);
        });
        var dev = new AdbServerClient(stub.Options).GetDevice("S1");
        var ex = await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() => dev.ListReversesAsync(Ct));
        Assert.IsAssignableFrom<InvalidOperationException>(ex);
        Assert.Contains(message, ex.Message);
    }

    [Fact]
    public async Task Forward_EmptyFail_OnHostSerial_IsDeviceUnavailable()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("FAIL0000");
        });
        await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").AddForwardAsync(new("tcp:9999", "tcp:9999"), Ct));
    }

    [Fact]
    public async Task ListReverses_ParsesFixture_TolerantOfTrailingBlankLine()
    {
        var payload = Fixture("adb-reverse-list.rule");
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            Assert.Equal("reverse:list-forward", await c.ReadRequestAsync());
            await c.OkayWithPayloadAsync(payload);
        });
        var rules = await new AdbServerClient(stub.Options).GetDevice("S1").ListReversesAsync(Ct);
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], rules);
    }

    [Fact]
    public async Task ListReverses_DirectionIsDeviceThenHost()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.OkayWithPayloadAsync("UsbFfs tcp:1111 tcp:2222\n");
        });
        var rules = await new AdbServerClient(stub.Options).GetDevice("S1").ListReversesAsync(Ct);
        Assert.Equal([new PortRule("tcp:1111", "tcp:2222")], rules);
    }

    [Fact]
    public async Task ListReverses_ProtocolEmptyAndFixtureEmpty_AreEmpty()
    {
        foreach (var payload in new[] { "", Fixture("adb-reverse-list.empty") })
        {
            await using var stub = new StubAdbServer(async c =>
            {
                await c.ReadRequestAsync();
                await c.WriteAsync("OKAY");
                await c.ReadRequestAsync();
                await c.WriteAsync("OKAY" + payload.Length.ToString("x4") + payload);
            });
            Assert.Empty(await new AdbServerClient(stub.Options).GetDevice("S1").ListReversesAsync(Ct));
        }
    }

    /// <summary>Answers the get-state probe with "device", then the list-forward request with <paramref name="payload"/>.</summary>
    private static Func<StubConnection, Task> OnlineThenForwardList(string serial, string payload) => async c =>
    {
        var request = await c.ReadRequestAsync();
        if (request == $"host-serial:{serial}:get-state")
            await c.OkayWithPayloadAsync("device");
        else
        {
            Assert.Equal("host:list-forward", request);
            await c.OkayWithPayloadAsync(payload);
        }
    };

    [Fact]
    public async Task ListForwards_FiltersBySerial_AndParsesFixture()
    {
        var payload = Fixture("adb-forward-list.rule") + "OTHER tcp:1 tcp:2\n";
        await using var stub = new StubAdbServer(OnlineThenForwardList("ZY22KR4SMG", payload));
        var rules = await new AdbServerClient(stub.Options).GetDevice("ZY22KR4SMG").ListForwardsAsync(Ct);
        Assert.Equal([new PortRule("tcp:9999", "tcp:9999")], rules);
        Assert.Equal(["host-serial:ZY22KR4SMG:get-state", "host:list-forward"], stub.Requests);
    }

    [Fact]
    public async Task ListForwards_DirectionIsHostThenDevice()
    {
        await using var stub = new StubAdbServer(OnlineThenForwardList("S1", "S1 tcp:1111 tcp:2222\n"));
        var rules = await new AdbServerClient(stub.Options).GetDevice("S1").ListForwardsAsync(Ct);
        Assert.Equal([new PortRule("tcp:2222", "tcp:1111")], rules);
    }

    [Fact]
    public async Task ListForwards_Empty()
    {
        await using var stub = new StubAdbServer(OnlineThenForwardList("S1", Fixture("adb-forward-list.empty")));
        Assert.Empty(await new AdbServerClient(stub.Options).GetDevice("S1").ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task ListForwards_UnknownSerial_GetStateFail_ThrowsUnavailable()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync("device 'S1' not found");
        });
        await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ListForwardsAsync(Ct));
        Assert.Equal(["host-serial:S1:get-state"], stub.Requests);
    }

    [Theory]
    [InlineData("offline")]
    [InlineData("unauthorized")]
    public async Task ListForwards_NotOnlineState_ThrowsUnavailable(string state)
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.OkayWithPayloadAsync(state);
        });
        await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task RemoveReverse_ListenerNotFound_IsSilentSuccess()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.FailAsync("listener 'tcp:8888' not found");
        });
        await ((AdbDevice)new AdbServerClient(stub.Options).GetDevice("S1")).RemoveReverseAsync(new("tcp:8888", "tcp:8888"), Ct);
    }

    [Fact]
    public async Task RemoveForward_ListenerNotFound_IsSilentSuccess()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync("listener 'tcp:9999' not found");
        });
        await ((AdbDevice)new AdbServerClient(stub.Options).GetDevice("S1")).RemoveForwardAsync(new("tcp:9999", "tcp:9999"), Ct);
    }

    [Fact]
    public async Task RemoveReverse_TransportDeviceNotFound_StillThrowsUnavailable()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync("device 'S1' not found");
        });
        await Assert.ThrowsAsync<AdbDeviceUnavailableException>(async () =>
            await ((AdbDevice)new AdbServerClient(stub.Options).GetDevice("S1")).RemoveReverseAsync(new("tcp:1", "tcp:1"), Ct));
    }

    [Fact]
    public async Task OtherServiceFail_NotMentioningDevice_IsAdbException()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync("listener 'tcp:1' not found");
        });
        var ex = await Assert.ThrowsAsync<AdbException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").AddForwardAsync(new("tcp:1", "tcp:1"), Ct));
        Assert.IsNotType<AdbDeviceUnavailableException>(ex);
    }

    [Fact]
    public async Task Forward_Add_UsesHostSerialService()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host-serial:S1:forward:tcp:1111;tcp:2222", await c.ReadRequestAsync());
            await c.WriteAsync("OKAYOKAY");
        });
        await new AdbServerClient(stub.Options).GetDevice("S1").AddForwardAsync(new("tcp:2222", "tcp:1111"), Ct);
    }

    [Fact]
    public async Task Remove_UsesKillforwardServices()
    {
        var requests = new List<string>();
        await using var stub = new StubAdbServer(async c =>
        {
            var r = await c.ReadRequestAsync();
            if (r!.StartsWith("host:transport")) { await c.WriteAsync("OKAY"); await c.ReadRequestAsync(); await c.WriteAsync("OKAYOKAY"); }
            else await c.WriteAsync("OKAYOKAY");
        });
        var dev = (AdbDevice)new AdbServerClient(stub.Options).GetDevice("S1");
        await dev.RemoveReverseAsync(new("tcp:8888", "tcp:9"), Ct);
        await dev.RemoveForwardAsync(new("tcp:8", "tcp:9999"), Ct);
        Assert.Contains("reverse:killforward:tcp:8888", stub.Requests);
        Assert.Contains("host-serial:S1:killforward:tcp:9999", stub.Requests);
    }

    [Fact]
    public async Task Shell_DecodesStdoutStderrAndExit_AcrossSplitPackets()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host:transport:S1", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY");
            Assert.Equal("shell,v2,raw:'echo' 'a b' 'it'\\''s'", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY");
            var packets = new[]
            {
                StubConnection.ShellPacket(1, "hel"),
                StubConnection.ShellPacket(2, "oops"),
                StubConnection.ShellPacket(1, "lo\n"),
                StubConnection.ShellPacket(3, [3]),
            }.SelectMany(p => p).ToArray();
            for (var i = 0; i < packets.Length; i += 3)
            {
                await c.WriteAsync(packets[i..Math.Min(i + 3, packets.Length)]);
                await Task.Delay(1);
            }
            c.Close();
        });
        var r = await new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["echo", "a b", "it's"], Ct);
        Assert.Equal(new ShellResult(3, "hello\n", "oops"), r);
    }

    [Fact]
    public async Task Shell_ZeroExit_AndMultibyteTextSplitAcrossPackets()
    {
        var bytes = Encoding.UTF8.GetBytes("é");
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.WriteAsync(StubConnection.ShellPacket(1, [bytes[0]]));
            await c.WriteAsync(StubConnection.ShellPacket(1, [bytes[1]]));
            await c.WriteAsync(StubConnection.ShellPacket(3, [0]));
            c.Close();
        });
        var r = await new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["x"], Ct);
        Assert.Equal(new ShellResult(0, "é", ""), r);
    }

    [Fact]
    public async Task Shell_NeverFinishing_TimesOutAtTheOverallDeadline()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.WriteAsync(StubConnection.ShellPacket(1, "still running"));
            await c.HoldAsync(); // never sends the exit packet
        });
        var client = new AdbServerClient(stub.Options, shellTimeout: TimeSpan.FromMilliseconds(300));
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => client.GetDevice("S1").ShellAsync(["x"], Ct));

        Assert.Contains("did not finish", ex.Message);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(10), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task Shell_CallerCancellation_StaysACancellation()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.HoldAsync();
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["x"], cts.Token));
    }

    [Fact]
    public async Task Shell_StreamEndsWithoutExitPacket_Throws()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.WriteAsync(StubConnection.ShellPacket(1, "partial"));
            c.Close();
        });
        await Assert.ThrowsAsync<AdbException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["x"], Ct));
    }

    [Fact]
    public async Task Shell_DeviceNotFound_ThrowsUnavailable()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.FailAsync("device 'S1' not found");
        });
        await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["x"], Ct));
    }

    [Fact]
    public async Task Shell_Cancelled_Throws()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await c.HoldAsync();
        });
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(150));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new AdbServerClient(stub.Options).GetDevice("S1").ShellAsync(["sleep", "99"], cts.Token));
    }

    [Fact]
    public async Task Track_YieldsFullListEachChange_ParsesStates_AndEndsWhenServerCloses()
    {
        var one = Fixture("adb-devices-l.one-device");
        await using var stub = new StubAdbServer(async c =>
        {
            Assert.Equal("host:track-devices-l", await c.ReadRequestAsync());
            await c.WriteAsync("OKAY");
            await Frame(c, one);
            await Frame(c, one.Replace("device usb", "offline usb"));
            await Frame(c, "");
            await Frame(c, "S2\tunauthorized transport_id:3\nS3\tweird\n");
            c.Close();
        });
        var lists = new List<IReadOnlyList<DeviceSnapshot>>();
        await foreach (var l in new AdbServerClient(stub.Options).TrackDevicesAsync(Ct)) lists.Add(l);

        Assert.Equal(4, lists.Count);
        Assert.Equal([new DeviceSnapshot("ZY22KR4SMG", DeviceConnection.Online)], lists[0]);
        Assert.Equal([new DeviceSnapshot("ZY22KR4SMG", DeviceConnection.Offline)], lists[1]);
        Assert.Empty(lists[2]);
        Assert.Equal(
            [new DeviceSnapshot("S2", DeviceConnection.Unauthorized), new DeviceSnapshot("S3", DeviceConnection.Offline)],
            lists[3]);
    }

    [Fact]
    public async Task Track_SplitFrame_IsReassembled()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            var payload = "S1\tdevice usb:1\n";
            var frame = payload.Length.ToString("x4") + payload;
            for (var i = 0; i < frame.Length; i += 5)
            {
                await c.WriteAsync(frame[i..Math.Min(i + 5, frame.Length)]);
                await Task.Delay(10);
            }
            c.Close();
        });
        var lists = new List<IReadOnlyList<DeviceSnapshot>>();
        await foreach (var l in new AdbServerClient(stub.Options).TrackDevicesAsync(Ct)) lists.Add(l);
        Assert.Equal([[new DeviceSnapshot("S1", DeviceConnection.Online)]], lists);
    }

    [Fact]
    public async Task Track_CancellationEndsPromptly()
    {
        await using var stub = new StubAdbServer(async c =>
        {
            await c.ReadRequestAsync();
            await c.WriteAsync("OKAY");
            await Frame(c, "S1\tdevice\n");
            await c.HoldAsync();
        });
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        await using var e = new AdbServerClient(stub.Options).TrackDevicesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());
        var next = e.MoveNextAsync().AsTask();
        await Task.Delay(50, Ct);
        cts.Cancel();
        var done = await Task.WhenAny(next, Task.Delay(TimeSpan.FromSeconds(5), Ct));
        Assert.Same(next, done);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => next);
    }

    [Fact]
    public async Task Track_ServerUnreachable_EndsWithoutThrowing()
    {
        int port;
        await using (var stub = new StubAdbServer(_ => Task.CompletedTask)) port = stub.Port;
        var lists = new List<IReadOnlyList<DeviceSnapshot>>();
        await foreach (var l in new AdbServerClient(new() { Host = "127.0.0.1", Port = port }).TrackDevicesAsync(Ct))
            lists.Add(l);
        Assert.Empty(lists);
    }

    private static Task Frame(StubConnection c, string payload) =>
        c.WriteAsync(Encoding.UTF8.GetByteCount(payload).ToString("x4") + payload);
}
