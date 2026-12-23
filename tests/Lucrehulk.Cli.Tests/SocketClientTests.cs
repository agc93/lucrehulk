using System.Net.Sockets;
using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Cli.Tests;

public class SocketClientTests
{
    private static StubServer.Reply Json(int status, string body) => new(status, body);

    [Theory]
    [InlineData(409, ErrorCodes.DeviceInMode)]
    [InlineData(409, ErrorCodes.ModeConflict)]
    [InlineData(409, ErrorCodes.ModeNotActive)]
    [InlineData(404, ErrorCodes.UnknownDevice)]
    [InlineData(404, ErrorCodes.UnknownMode)]
    [InlineData(404, ErrorCodes.UnknownAction)]
    [InlineData(503, ErrorCodes.DeviceUnavailable)]
    [InlineData(502, ErrorCodes.DeviceError)]
    [InlineData(400, ErrorCodes.BadRequest)]
    [InlineData(500, ErrorCodes.Internal)]
    public async Task Error_bodies_map_to_api_exceptions(int status, string code)
    {
        using var server = new StubServer((_, _, _) => Json(status, $$"""{"code":"{{code}}","message":"msg for {{code}}"}"""));
        using var client = new SocketLucrehulkClient(server.Path);
        var e = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            client.RunActionAsync("tv", new AdHocActionRequest("wake", null, null, false), TestContext.Current.CancellationToken));
        Assert.Equal(code, e.Code);
        Assert.Equal($"msg for {code}", e.Message);
    }

    [Theory]
    [InlineData(409, "", ErrorCodes.Internal)]
    [InlineData(404, "", ErrorCodes.NotFound)]
    [InlineData(400, "<html>no</html>", ErrorCodes.BadRequest)]
    [InlineData(413, "not json", ErrorCodes.BadRequest)]
    [InlineData(502, "{\"unrelated\":1}", ErrorCodes.Internal)]
    [InlineData(500, "[1,2", ErrorCodes.Internal)]
    public async Task Empty_or_non_json_error_bodies_fall_back_to_a_status_code(int status, string body, string expected)
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(status, body, "text/html"));
        using var client = new SocketLucrehulkClient(server.Path);
        var e = await Assert.ThrowsAsync<LucrehulkApiException>(() => client.StopModeAsync("m", TestContext.Current.CancellationToken));
        Assert.Equal(expected, e.Code);
        Assert.Contains(status.ToString(), e.Message);
    }

    [Fact]
    public async Task Success_bodies_ignore_unknown_members()
    {
        using var server = new StubServer((_, _, _) => Json(200,
            """[{"name":"tv","serial":"S","connection":"online","mode":null,"futureThing":{"a":1}}]"""));
        using var client = new SocketLucrehulkClient(server.Path);
        var devices = await client.GetDevicesAsync(TestContext.Current.CancellationToken);
        Assert.Equal([new DeviceInfo("tv", "S", Lucrehulk.Core.Adb.DeviceConnection.Online, null)], devices);
    }

    [Fact]
    public async Task Requests_use_the_expected_routes_and_bodies()
    {
        using var server = new StubServer((_, p, _) => p.EndsWith("/start")
            ? Json(200, """{"mode":"m","active":true,"leaseExpiresAt":null,"devices":{}}""")
            : new StubServer.Reply(204));
        using var client = new SocketLucrehulkClient(server.Path);
        await client.RecheckAsync("tv 1", TestContext.Current.CancellationToken);
        await client.RunModeActionAsync("m", "go", TestContext.Current.CancellationToken);
        var status = await client.StartModeAsync("m", new StartModeRequest("infinite"), TestContext.Current.CancellationToken);
        await client.RunActionAsync("tv", new AdHocActionRequest("key", "K", null, true), TestContext.Current.CancellationToken);
        Assert.True(status.Active);
        Assert.Equal("POST /v1/devices/tv%201/recheck ", server.Requests[0]);
        Assert.Equal("POST /v1/modes/m/actions/go ", server.Requests[1]);
        Assert.Equal("""POST /v1/modes/m/start {"lease":"infinite"}""", server.Requests[2]);
        Assert.StartsWith("POST /v1/devices/tv/actions ", server.Requests[3]);
        Assert.Contains("\"action\":\"key\"", server.Requests[3]);
        Assert.Contains("\"force\":true", server.Requests[3]);
    }

    [Fact]
    public async Task Every_request_asks_to_close_its_connection_and_gets_one_of_its_own()
    {
        // A kept-alive connection would let a resend skip the connect step that refuses to resend a command.
        using var server = new StubServer((_, p, _) => p switch
        {
            _ when p.EndsWith("/start") => Json(200, """{"mode":"m","active":true,"leaseExpiresAt":null,"devices":{}}"""),
            "/v1/devices" => Json(200, "[]"),
            "/v1/status" => Json(200, """{"devices":[],"modes":[]}"""),
            _ => new StubServer.Reply(204),
        });
        using var client = new SocketLucrehulkClient(server.Path);
        var ct = TestContext.Current.CancellationToken;

        await client.GetDevicesAsync(ct);
        await client.GetStatusAsync(ct);
        await client.RunActionAsync("tv", new AdHocActionRequest("wake", null, null, false), ct);
        await client.StartModeAsync("m", new StartModeRequest("infinite"), ct);
        await client.StopModeAsync("m", ct);
        await client.RunModeActionAsync("m", "go", ct);
        await client.RecheckAsync("tv", ct);

        Assert.Equal(7, server.Heads.Count);
        Assert.All(server.Heads, h => Assert.Contains("\r\nConnection: close\r\n", h, StringComparison.OrdinalIgnoreCase));
        Assert.Equal(7, server.Connections);
    }

    [Fact]
    public async Task A_command_after_an_earlier_request_is_still_sent_once_when_its_connection_drops()
    {
        // The server keeps the first connection open: were it reused, HttpClient would resend the command on a new one
        // as if that were its first connection.
        using var server = new StubServer((_, p, _) => p == "/v1/devices" ? Json(200, "[]") : new StubServer.Reply(200, Drop: true));
        using var client = new SocketLucrehulkClient(server.Path);
        var ct = TestContext.Current.CancellationToken;

        await client.GetDevicesAsync(ct);
        var e = await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.RunModeActionAsync("m", "a", ct));

        Assert.IsNotType<DaemonConnectException>(e);
        Assert.Equal(["GET /v1/devices ", "POST /v1/modes/m/actions/a "], server.Requests);
    }

    [Fact]
    public async Task A_missing_socket_is_daemon_unavailable()
    {
        using var client = new SocketLucrehulkClient(StubServer.TempPath());
        var e = await Assert.ThrowsAsync<DaemonConnectException>(() => client.GetStatusAsync(TestContext.Current.CancellationToken));
        Assert.Contains("daemon", e.Message);
    }

    [Fact]
    public async Task A_refused_connection_is_daemon_unavailable()
    {
        var path = StubServer.TempPath();
        using (var s = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified))
        {
            s.Bind(new UnixDomainSocketEndPoint(path)); // bound but never listening: the file exists, connect is refused
        }
        using var client = new SocketLucrehulkClient(path);
        await Assert.ThrowsAsync<DaemonConnectException>(() => client.GetDevicesAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task A_slow_daemon_times_out_as_unavailable()
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(200, "[]", Delay: TimeSpan.FromSeconds(5)));
        using var client = new SocketLucrehulkClient(server.Path, requestTimeout: TimeSpan.FromMilliseconds(300));
        var e = await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.GetDevicesAsync(TestContext.Current.CancellationToken));
        Assert.IsNotType<DaemonConnectException>(e);
    }

    [Theory]
    [InlineData("recheck")]
    [InlineData("mode action")]
    [InlineData("mode stop")]
    [InlineData("wake")]
    public async Task A_request_whose_connection_drops_after_sending_is_sent_once_and_not_a_connect_failure(string call)
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(200, Drop: true));
        using var client = new SocketLucrehulkClient(server.Path);
        var ct = TestContext.Current.CancellationToken;
        var e = await Assert.ThrowsAsync<DaemonUnavailableException>(() => call switch
        {
            "recheck" => client.RecheckAsync("tv", ct),
            "mode action" => client.RunModeActionAsync("m", "a", ct),
            "mode stop" => client.StopModeAsync("m", ct),
            _ => client.RunActionAsync("tv", new AdHocActionRequest("wake", null, null, false), ct),
        });
        Assert.IsNotType<DaemonConnectException>(e);
        Assert.Contains("may or may not have run", e.Message);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData("devices")]
    [InlineData("status")]
    public async Task A_read_whose_daemon_vanishes_after_receiving_it_is_not_a_connect_failure(string call)
    {
        // The daemon reads the request, stops listening and drops the connection: HttpClient's own retry of the GET
        // then fails to connect. A request did reach the daemon, so this is not "nothing was sent".
        StubServer? server = null;
        server = new StubServer((_, _, _) =>
        {
            server!.Dispose();
            return new StubServer.Reply(200, Drop: true);
        });
        using var client = new SocketLucrehulkClient(server.Path);
        var ct = TestContext.Current.CancellationToken;
        var e = await Assert.ThrowsAsync<DaemonUnavailableException>(() =>
            call == "devices" ? client.GetDevicesAsync(ct) : client.GetStatusAsync(ct));
        Assert.IsNotType<DaemonConnectException>(e);
        Assert.Contains("may or may not have run", e.Message);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task A_read_whose_connection_drops_once_is_resent_and_answered()
    {
        var calls = 0;
        using var server = new StubServer((_, _, _) => Interlocked.Increment(ref calls) == 1
            ? new StubServer.Reply(200, Drop: true)
            : Json(200, """[{"name":"tv","serial":"S","connection":"online","mode":null}]"""));
        using var client = new SocketLucrehulkClient(server.Path);
        var devices = await client.GetDevicesAsync(TestContext.Current.CancellationToken);
        Assert.Single(devices);
        Assert.Equal(2, server.Requests.Count);
    }

    [Fact]
    public async Task Cancellation_is_honoured()
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(200, "[]", Delay: TimeSpan.FromSeconds(10)));
        using var client = new SocketLucrehulkClient(server.Path);
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        var sw = System.Diagnostics.Stopwatch.StartNew();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.GetDevicesAsync(cts.Token));
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5));
    }
}
