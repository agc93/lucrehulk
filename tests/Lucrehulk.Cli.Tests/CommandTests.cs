using System.Reflection;
using Lucrehulk.Cli.Commands;
using Lucrehulk.Core;
using Lucrehulk.Core.Actions;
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
        foreach (var args in new[] { new[] { "wake", "tv" }, ["sleep", "tv"], ["home", "tv"], ["close", "tv"], ["key", "tv", "K"], ["launch", "tv"] })
        {
            var c = new FakeClient();
            var r = await Run(c, [.. args, "--force"]);
            Assert.Equal(0, r.Exit);
            Assert.True(c.Requests[0].Force, args[0]);
        }
    }

    [Fact]
    public async Task Home_sends_the_action()
    {
        var c = new FakeClient();
        var r = await Run(c, "home", "tv");
        Assert.Equal(0, r.Exit);
        Assert.Equal(new AdHocActionRequest("home", null, null, false), c.Requests[0]);
        Assert.Equal("Took tv to the home screen." + Environment.NewLine, r.Out);
    }

    [Fact]
    public async Task Close_without_a_package_sends_none()
    {
        var c = new FakeClient();
        var r = await Run(c, "close", "tv");
        Assert.Equal(0, r.Exit);
        Assert.Equal(new AdHocActionRequest("close", null, null, false, null, false), c.Requests[0]);
        Assert.Equal("Closed the foreground app on tv." + Environment.NewLine, r.Out);
    }

    [Fact]
    public async Task Close_sends_the_package_now_and_force()
    {
        var c = new FakeClient();
        var r = await Run(c, "close", "tv", "com.simhub.client", "--now", "--force");
        Assert.Equal(0, r.Exit);
        Assert.Equal(new AdHocActionRequest("close", null, null, true, "com.simhub.client", true), c.Requests[0]);
        Assert.Equal("Closed com.simhub.client on tv." + Environment.NewLine, r.Out);
    }

    // Null constructor arguments are fine: only the protected WaitsForDaemon property is read, nothing is run.
    private static bool WaitsForDaemon(Type command) =>
        (bool)command.GetProperty("WaitsForDaemon", BindingFlags.Instance | BindingFlags.NonPublic)!
            .GetValue(Activator.CreateInstance(command, null, null, null, null))!;

    [Theory]
    [InlineData(typeof(DevicesCommand), false)]
    [InlineData(typeof(StatusCommand), false)]
    [InlineData(typeof(WakeCommand), false)]
    [InlineData(typeof(SleepCommand), false)]
    [InlineData(typeof(HomeCommand), false)]
    [InlineData(typeof(CloseCommand), false)]
    [InlineData(typeof(KeyCommand), false)]
    [InlineData(typeof(LaunchCommand), false)]
    [InlineData(typeof(RecheckCommand), true)]
    [InlineData(typeof(ModeStartCommand), true)]
    [InlineData(typeof(ModeStopCommand), true)]
    [InlineData(typeof(ModeActionCommand), true)]
    public void Only_the_commands_that_need_the_daemon_wait_for_it(Type command, bool waits) =>
        Assert.Equal(waits, WaitsForDaemon(command));

    [Theory]
    [MemberData(nameof(CatalogueNames))]
    public async Task Every_catalogued_action_has_a_cli_verb_of_the_same_name(string name)
    {
        var r = await Run(new FakeClient(), name, "--help");
        Assert.Equal(0, r.Exit);
        Assert.Contains($"lucrehulk {name}", r.Out);
        // The help text comes from the catalogue (the help writer drops the final period and wraps long lines).
        Assert.Contains(Flat(ActionCatalog.TryGet(name)!.Description.TrimEnd('.')), Flat(r.Out));
    }

    private static string Flat(string text) => string.Join(' ', text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));

    public static TheoryData<string> CatalogueNames => [.. ActionCatalog.Names];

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
        // The socket client is created lazily, so the unset runtime dir surfaces as a command failure. A command that
        // needs the daemon: an ad-hoc one would run locally, against the real config and adb server.
        var old = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "");
            var r = await Cli.RunAsync((ILucrehulkClient)null!, "recheck", "tv");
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
        var r = await Run(c, "recheck", "tv", "--wait", "5s");
        Assert.Equal(0, r.Exit);
        Assert.Equal(4, c.Calls.Count);
    }

    [Fact]
    public async Task Wait_gives_up_after_the_duration_with_exit_2()
    {
        var c = new FakeClient { Fail = () => new DaemonConnectException("x") };
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Run(c, "mode", "stop", "m", "--wait", "500ms");
        Assert.Equal(2, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(400), TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task Without_wait_unavailable_is_not_retried()
    {
        var c = new FakeClient { Fail = () => new DaemonConnectException("x") };
        await Run(c, "recheck", "tv");
        Assert.Single(c.Calls);
    }

    [Theory]
    [InlineData("devices")]
    [InlineData("status")]
    [InlineData("wake tv")]
    [InlineData("sleep tv")]
    [InlineData("key tv K")]
    [InlineData("launch tv --component a/.B")]
    public async Task Wait_on_an_ad_hoc_command_does_not_wait_for_the_daemon(string command)
    {
        // These run locally without a daemon (the routing client does that), so --wait is not a wait for its socket.
        var c = new FakeClient { Fail = () => new DaemonConnectException("x") };
        var r = await Run(c, [.. command.Split(' '), "--wait", "5s"]);
        Assert.Equal(2, r.Exit);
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
            server = new StubServer((_, _, _) => new StubServer.Reply(204), path);
        }, TestContext.Current.CancellationToken);
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var r = await Cli.RunAsync(client, "recheck", "tv", "--wait", "10s");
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
        var r = await Cli.RunAsync(client, "recheck", "tv", "--wait", "5s");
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
        var r = await Cli.RunAsync(client, "recheck", "tv", "--wait", "700ms");
        Assert.Equal(2, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(600), TimeSpan.FromSeconds(5));
        Assert.Contains("not running", r.Err);
    }

    private static Task<RunResult> RunLocally(bool configDefined, FakeClient c, params string[] args) =>
        Cli.RunAsync(ctx =>
        {
            c.OnCall = () => { ctx.RanWithoutDaemon = true; ctx.ConfigDefined = configDefined; };
            return c;
        }, args);

    [Fact]
    public async Task A_local_run_with_config_notes_it_on_stderr_only()
    {
        var c = new FakeClient();
        var r = await RunLocally(true, c, "wake", "tv");
        Assert.Equal(0, r.Exit);
        Assert.Equal("lucrehulk: daemon not running; ran 'wake tv' directly" + Environment.NewLine, r.Err);
        Assert.DoesNotContain("lucrehulk:", r.Out);
    }

    [Fact]
    public async Task A_local_devices_run_names_just_the_command()
    {
        var r = await RunLocally(true, new FakeClient(), "devices");
        Assert.Contains("ran 'devices' directly", r.Err);
    }

    [Fact]
    public async Task Quiet_hides_the_note()
    {
        var r = await RunLocally(true, new FakeClient(), "wake", "tv", "--quiet");
        Assert.Equal(0, r.Exit);
        Assert.Empty(r.Err);
    }

    [Fact]
    public async Task No_note_without_a_config()
    {
        var r = await RunLocally(false, new FakeClient(), "wake", "tv");
        Assert.Equal(0, r.Exit);
        Assert.Empty(r.Err);
    }

    [Fact]
    public async Task No_note_when_the_run_was_not_local()
    {
        var r = await Run(new FakeClient(), "wake", "tv");
        Assert.Empty(r.Err);
    }

    [Fact]
    public async Task No_note_after_a_failed_run_and_quiet_never_hides_the_error()
    {
        var c = new FakeClient { Fail = () => new LucrehulkApiException(ErrorCodes.UnknownDevice, "No such device 'tv'.") };
        var r = await RunLocally(true, c, "wake", "tv", "--quiet");
        Assert.Equal(4, r.Exit);
        Assert.Contains("No such device 'tv'.", r.Err);
        Assert.DoesNotContain("directly", r.Err);
        var r2 = await RunLocally(true, c, "wake", "tv");
        Assert.DoesNotContain("directly", r2.Err);
    }

    [Fact]
    public async Task A_config_error_is_exit_1_with_its_text()
    {
        var c = new FakeClient { Fail = () => new Lucrehulk.Core.Config.ConfigException("bad config at line 3") };
        var r = await Run(c, "devices", "--quiet");
        Assert.Equal(1, r.Exit);
        Assert.Contains("bad config at line 3", r.Err);
    }

    [Fact]
    public void Progress_writes_a_starred_line_to_stderr_unless_quiet()
    {
        var err = new StringWriter();
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), err));
        ctx.Progress("adb server started");
        Assert.Equal("* adb server started" + Environment.NewLine, err.ToString());
        ctx.Quiet = true;
        ctx.Progress("hidden");
        Assert.DoesNotContain("hidden", err.ToString());
    }

    [Fact]
    public void Progress_never_throws()
    {
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), new ThrowingWriter()));
        ctx.Progress("x");
    }

    [Fact]
    public void Note_writes_its_line_to_stderr_unless_quiet()
    {
        var err = new StringWriter();
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), err));
        ctx.Note("lucrehulk: something");
        Assert.Equal("lucrehulk: something" + Environment.NewLine, err.ToString());
        ctx.Quiet = true;
        ctx.Note("hidden");
        Assert.DoesNotContain("hidden", err.ToString());
    }

    [Fact]
    public void Note_never_throws()
    {
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), new ThrowingWriter()));
        ctx.Note("x");
    }

    [Fact]
    public void Warn_writes_a_warning_line_to_stderr_even_when_quiet()
    {
        var err = new StringWriter();
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), err));
        ctx.Warn("first");
        ctx.Quiet = true;
        ctx.Warn("second");
        Assert.Equal("warning: first" + Environment.NewLine + "warning: second" + Environment.NewLine, err.ToString());
    }

    [Fact]
    public void Warn_never_throws()
    {
        var ctx = new RunContext(new CliOutput(Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), new ThrowingWriter()));
        ctx.Warn("x");
    }

    [Fact]
    public async Task A_broken_stderr_does_not_fail_a_local_run_that_notes_it()
    {
        var console = Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings
        {
            Out = new Spectre.Console.AnsiConsoleOutput(new StringWriter()),
        });
        var output = new CliOutput(console, new ThrowingWriter());
        var ctx = new RunContext(output);
        var c = new FakeClient { OnCall = () => { ctx.RanWithoutDaemon = true; ctx.ConfigDefined = true; } };
        var exit = await CliApp.RunAsync(["wake", "tv"], output, c, ctx, TestContext.Current.CancellationToken);
        Assert.Equal(0, exit);
        Assert.Equal(["action tv"], c.Calls);
    }

    private sealed class ThrowingWriter : TextWriter
    {
        public override System.Text.Encoding Encoding => System.Text.Encoding.UTF8;
        public override void Write(char value) => throw new IOException("broken pipe");
        public override void Write(string? value) => throw new IOException("broken pipe");
        public override void WriteLine(string? value) => throw new IOException("broken pipe");
    }
}

public class LazyClientTests
{
    [Fact]
    public async Task The_factory_is_not_called_until_first_use_and_every_method_forwards()
    {
        var calls = 0;
        var fake = new FakeClient();
        var lazy = new LazyClient(() => { calls++; return fake; });
        Assert.Equal(0, calls);
        var ct = TestContext.Current.CancellationToken;
        await lazy.GetDevicesAsync(ct);
        await lazy.RunActionAsync("tv", new AdHocActionRequest("wake", null, null, false), ct);
        await lazy.StartModeAsync("movie", new StartModeRequest("infinite"), ct);
        await lazy.StopModeAsync("movie", ct);
        await lazy.RunModeActionAsync("movie", "dim", ct);
        await lazy.GetStatusAsync(ct);
        await lazy.RecheckAsync("tv", ct);
        Assert.Equal(1, calls);
        Assert.Equal(["devices", "action tv", "start movie", "stop movie", "modeaction movie dim", "status", "recheck tv"], fake.Calls);
    }

    [Fact]
    public async Task A_throwing_factory_is_a_faulted_task_not_a_synchronous_throw()
    {
        var lazy = new LazyClient(() => throw new XdgRuntimeDirUnsetException());
        var task = lazy.GetStatusAsync(TestContext.Current.CancellationToken);
        await Assert.ThrowsAsync<XdgRuntimeDirUnsetException>(() => task);
    }

    [Fact]
    public void Dispose_disposes_a_created_inner_client_only()
    {
        var disposed = 0;
        var untouched = new LazyClient(() => new DisposableClient(() => disposed++));
        untouched.Dispose();
        Assert.Equal(0, disposed);
    }

    [Fact]
    public async Task Dispose_disposes_the_inner_client_once_created()
    {
        var disposed = 0;
        var lazy = new LazyClient(() => new DisposableClient(() => disposed++));
        await lazy.GetStatusAsync(TestContext.Current.CancellationToken);
        lazy.Dispose();
        Assert.Equal(1, disposed);
    }

    private sealed class DisposableClient(Action onDispose) : ILucrehulkClient, IDisposable
    {
        private readonly FakeClient _fake = new();
        public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => _fake.GetDevicesAsync(ct);
        public Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct) => _fake.RunActionAsync(device, request, ct);
        public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) => _fake.StartModeAsync(mode, request, ct);
        public Task StopModeAsync(string mode, CancellationToken ct) => _fake.StopModeAsync(mode, ct);
        public Task RunModeActionAsync(string mode, string action, CancellationToken ct) => _fake.RunModeActionAsync(mode, action, ct);
        public Task<StatusResponse> GetStatusAsync(CancellationToken ct) => _fake.GetStatusAsync(ct);
        public Task RecheckAsync(string device, CancellationToken ct) => _fake.RecheckAsync(device, ct);
        public void Dispose() => onDispose();
    }
}
