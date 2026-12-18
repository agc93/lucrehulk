using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Cli.Tests;

public class CommandTests
{
    private static Task<RunResult> Run(FakeClient c, params string[] args) => Cli.RunAsync(c, args);

    [Fact]
    public async Task Devices_lists_a_table()
    {
        var c = new FakeClient { Devices = [new DeviceInfo("tv", "SER1", DeviceConnection.Online, "movie")] };
        var r = await Run(c, "devices");
        Assert.Equal(0, r.Exit);
        Assert.Equal(["devices"], c.Calls);
        Assert.Contains("tv", r.Out);
        Assert.Contains("SER1", r.Out);
        Assert.Contains("Online", r.Out);
        Assert.Contains("movie", r.Out);
    }

    [Fact]
    public async Task Status_shows_modes_with_lease_and_device_state()
    {
        var c = new FakeClient
        {
            Status = new StatusResponse(
                [new DeviceInfo("tv", "SER1", DeviceConnection.Online, "movie")],
                [new ModeStatus("movie", true, new DateTimeOffset(2030, 1, 2, 3, 4, 5, TimeSpan.Zero),
                    new Dictionary<string, DeviceModeStatus> { ["tv"] = new("tv", DeviceConnection.Online, false, "boom [x]") })])
        };
        var r = await Run(c, "status");
        Assert.Equal(0, r.Exit);
        Assert.Equal(["status"], c.Calls);
        Assert.Contains("active until 2030-", r.Out);
        Assert.Contains("boom [x]", r.Out);
        Assert.Contains("no", r.Out);
    }

    [Theory]
    [InlineData("wake", "wake", null)]
    [InlineData("sleep", "sleep", null)]
    public async Task Wake_and_sleep_send_the_action(string cmd, string action, string? key)
    {
        var c = new FakeClient();
        var r = await Run(c, cmd, "tv");
        Assert.Equal(0, r.Exit);
        Assert.Equal(["action tv"], c.Calls);
        Assert.Equal(new AdHocActionRequest(action, key, null, false), c.Requests[0]);
        Assert.Contains("tv", r.Out);
    }

    [Fact]
    public async Task Force_is_passed_on_every_ad_hoc_command()
    {
        foreach (var args in new[] { new[] { "wake", "tv" }, ["sleep", "tv"], ["key", "tv", "K"], ["launch", "tv"] })
        {
            var c = new FakeClient();
            var r = await Run(c, [.. args, "--force"]);
            Assert.Equal(0, r.Exit);
            Assert.True(c.Requests[0].Force, args[0]);
        }
    }

    [Fact]
    public async Task Key_sends_the_key_code()
    {
        var c = new FakeClient();
        var r = await Run(c, "key", "tv", "KEYCODE_HOME");
        Assert.Equal(0, r.Exit);
        Assert.Equal(new AdHocActionRequest("key", "KEYCODE_HOME", null, false), c.Requests[0]);
    }

    [Fact]
    public async Task Launch_sends_all_options_splitting_extras_on_the_first_equals()
    {
        var c = new FakeClient();
        var r = await Run(c, "launch", "tv", "--component", "a/.B", "--action", "android.A", "--data", "http://x?a=b",
            "--extra", "k=v=w", "--extra", "e=", "--force-stop");
        Assert.Equal(0, r.Exit);
        var req = c.Requests[0];
        Assert.Equal("launch", req.Action);
        Assert.False(req.Force);
        Assert.Equal("a/.B", req.Launch!.Component);
        Assert.Equal("android.A", req.Launch.Action);
        Assert.Equal("http://x?a=b", req.Launch.Data);
        Assert.True(req.Launch.ForceStop);
        Assert.Equal(new Dictionary<string, string> { ["k"] = "v=w", ["e"] = "" }, req.Launch.Extras);
    }

    [Fact]
    public async Task Launch_without_options_has_no_extras()
    {
        var c = new FakeClient();
        await Run(c, "launch", "tv");
        Assert.Null(c.Requests[0].Launch!.Extras);
    }

    [Theory]
    [InlineData("nokey")]
    [InlineData("=v")]
    public async Task Malformed_extra_is_a_usage_error(string extra)
    {
        var c = new FakeClient();
        var r = await Run(c, "launch", "tv", "--extra", extra);
        Assert.Equal(1, r.Exit);
        Assert.Empty(c.Calls);
        Assert.Contains("--extra", r.Err);
    }

    [Fact]
    public async Task Recheck_calls_recheck()
    {
        var c = new FakeClient();
        var r = await Run(c, "recheck", "tv");
        Assert.Equal(0, r.Exit);
        Assert.Equal(["recheck tv"], c.Calls);
    }

    [Fact]
    public async Task Mode_start_with_lease_sends_it_verbatim()
    {
        var c = new FakeClient();
        var r = await Run(c, "mode", "start", "movie", "--lease", "30s");
        Assert.Equal(0, r.Exit);
        Assert.Equal(["start movie"], c.Calls);
        Assert.Equal("30s", c.StartRequests[0].Lease);
    }

    [Fact]
    public async Task Mode_start_infinite_sends_infinite()
    {
        var c = new FakeClient();
        var r = await Run(c, "mode", "start", "movie", "--infinite");
        Assert.Equal(0, r.Exit);
        Assert.Equal("infinite", c.StartRequests[0].Lease);
    }

    [Theory]
    [InlineData("")]
    [InlineData("--infinite --lease 5m")]
    public async Task Mode_start_needs_exactly_one_of_lease_or_infinite(string extra)
    {
        var c = new FakeClient();
        var r = await Run(c, ["mode", "start", "movie", .. extra.Split(' ', StringSplitOptions.RemoveEmptyEntries)]);
        Assert.Equal(1, r.Exit);
        Assert.Empty(c.Calls);
        Assert.Contains("--lease", r.Err);
        Assert.Contains("--infinite", r.Err);
        Assert.DoesNotContain("   at ", r.Err);
    }

    [Fact]
    public async Task Mode_stop_and_action_call_the_client()
    {
        var c = new FakeClient();
        Assert.Equal(0, (await Run(c, "mode", "stop", "movie")).Exit);
        Assert.Equal(0, (await Run(c, "mode", "action", "movie", "dim")).Exit);
        Assert.Equal(["stop movie", "modeaction movie dim"], c.Calls);
    }

    [Theory]
    [InlineData(ErrorCodes.DeviceInMode, 3)]
    [InlineData(ErrorCodes.ModeConflict, 3)]
    [InlineData(ErrorCodes.ModeNotActive, 3)]
    [InlineData(ErrorCodes.UnknownDevice, 4)]
    [InlineData(ErrorCodes.UnknownMode, 4)]
    [InlineData(ErrorCodes.UnknownAction, 4)]
    [InlineData(ErrorCodes.DeviceUnavailable, 1)]
    [InlineData(ErrorCodes.DeviceError, 1)]
    [InlineData(ErrorCodes.BadRequest, 1)]
    [InlineData(ErrorCodes.Internal, 1)]
    [InlineData(ErrorCodes.NotFound, 1)]
    public async Task Api_error_codes_map_to_exit_codes_with_the_daemon_message(string code, int exit)
    {
        var c = new FakeClient { Fail = () => new LucrehulkApiException(code, "daemon says no") };
        var r = await Run(c, "wake", "tv");
        Assert.Equal(exit, r.Exit);
        Assert.Contains("daemon says no", r.Err);
        Assert.Single(r.Err.TrimEnd().Split((char)10));
        Assert.Empty(r.Out);
    }

    [Fact]
    public async Task Device_in_mode_mentions_force()
    {
        var c = new FakeClient { Fail = () => new LucrehulkApiException(ErrorCodes.DeviceInMode, "Device 'tv' belongs to mode 'm'.") };
        var r = await Run(c, "wake", "tv");
        Assert.Equal(3, r.Exit);
        Assert.Contains("--force", r.Err);
    }

    [Fact]
    public async Task Daemon_unavailable_gives_exit_2_with_a_hint()
    {
        var c = new FakeClient { Fail = () => new DaemonConnectException("nope") };
        var r = await Run(c, "devices");
        Assert.Equal(2, r.Exit);
        Assert.Contains("not running", r.Err);
        Assert.Contains("systemctl --user start lucrehulkd", r.Err);
    }

    [Fact]
    public async Task Unexpected_exceptions_are_exit_1_without_a_stack_trace()
    {
        var c = new FakeClient { Fail = () => new InvalidOperationException("kaboom") };
        var r = await Run(c, "devices");
        Assert.Equal(1, r.Exit);
        Assert.Contains("kaboom", r.Err);
        Assert.DoesNotContain("   at ", r.Err);
    }

    [Fact]
    public async Task Unset_runtime_dir_with_the_real_client_is_exit_2()
    {
        // The socket client is created lazily, so the unset runtime dir surfaces as a command failure.
        var old = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "");
            var r = await Cli.RunAsync(null!, "devices");
            Assert.Equal(2, r.Exit);
            Assert.Contains("XDG_RUNTIME_DIR", r.Err);
        }
        finally { Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", old); }
    }

    [Fact]
    public async Task Unknown_command_and_bad_wait_are_usage_errors()
    {
        var c = new FakeClient();
        Assert.Equal(1, (await Run(c, "frobnicate")).Exit);
        var r = await Run(c, "devices", "--wait", "soon");
        Assert.Equal(1, r.Exit);
        Assert.Contains("--wait", r.Err);
        Assert.Empty(c.Calls);
    }

    [Fact]
    public async Task Wait_retries_a_failing_client_until_it_succeeds()
    {
        var failures = 3;
        var c = new FakeClient { Fail = () => failures-- > 0 ? new DaemonConnectException("x") : null };
        var r = await Run(c, "devices", "--wait", "5s");
        Assert.Equal(0, r.Exit);
        Assert.Equal(4, c.Calls.Count);
    }

    [Fact]
    public async Task Wait_gives_up_after_the_duration_with_exit_2()
    {
        var c = new FakeClient { Fail = () => new DaemonConnectException("x") };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Run(c, "devices", "--wait", "500ms");
        Assert.Equal(2, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Without_wait_unavailable_is_not_retried()
    {
        var c = new FakeClient { Fail = () => new DaemonConnectException("x") };
        await Run(c, "devices");
        Assert.Single(c.Calls);
    }

    [Fact]
    public async Task Wait_waits_for_a_real_socket_that_appears_later()
    {
        var path = StubServer.TempPath();
        using var client = new SocketLucrehulkClient(path);
        StubServer? server = null;
        var starter = Task.Run(async () =>
        {
            await Task.Delay(600, TestContext.Current.CancellationToken);
            server = new StubServer((_, _, _) => new StubServer.Reply(200, "[]"), path);
        }, TestContext.Current.CancellationToken);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Cli.RunAsync(client, "devices", "--wait", "10s");
        await starter;
        server!.Dispose();
        Assert.Equal(0, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(8));
    }

    [Fact]
    public async Task Wait_does_not_resend_a_request_when_the_connection_is_dropped_after_sending()
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(200, Drop: true));
        using var client = new SocketLucrehulkClient(server.Path);
        var r = await Cli.RunAsync(client, "key", "tv", "K", "--wait", "5s");
        Assert.Equal(2, r.Exit);
        Assert.Single(server.Requests);
        Assert.Contains("may or may not have run", r.Err);
        Assert.DoesNotContain("not running", r.Err);
    }

    [Fact]
    public async Task Wait_does_not_resend_a_request_the_daemon_never_answers()
    {
        using var server = new StubServer((_, _, _) => new StubServer.Reply(200, "{}", Delay: TimeSpan.FromSeconds(10)));
        using var client = new SocketLucrehulkClient(server.Path, requestTimeout: TimeSpan.FromMilliseconds(300));
        var r = await Cli.RunAsync(client, "mode", "action", "m", "a", "--wait", "5s");
        Assert.Equal(2, r.Exit);
        Assert.Single(server.Requests);
        Assert.Contains("may or may not have run", r.Err);
        Assert.DoesNotContain("not running", r.Err);
    }

    [Fact]
    public async Task Wait_retries_a_refused_connection_until_it_elapses()
    {
        var path = StubServer.TempPath();
        using (var s = new System.Net.Sockets.Socket(System.Net.Sockets.AddressFamily.Unix,
                   System.Net.Sockets.SocketType.Stream, System.Net.Sockets.ProtocolType.Unspecified))
        {
            s.Bind(new System.Net.Sockets.UnixDomainSocketEndPoint(path));
        }
        using var client = new SocketLucrehulkClient(path);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Cli.RunAsync(client, "devices", "--wait", "700ms");
        Assert.Equal(2, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(5));
        Assert.Contains("not running", r.Err);
    }
}
