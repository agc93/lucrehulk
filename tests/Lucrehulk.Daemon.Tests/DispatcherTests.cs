using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;

namespace Lucrehulk.Daemon.Tests;

public sealed class DispatcherTests : IDisposable
{
    private readonly TestStack _s = new();

    public void Dispose() => _s.Dispose();

    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private static AdHocActionRequest Req(string action, string? key = null, LaunchRequest? launch = null, bool force = false,
        string? package = null, bool now = false) =>
        new(action, key, launch, force, package, now);

    private static async Task<LucrehulkApiException> CodeOf(Task t) => await Assert.ThrowsAsync<LucrehulkApiException>(() => t);

    [Fact]
    public async Task AStateFileThatCannotBeSavedIsNotReportedAsAnAdbFailure()
    {
        Directory.CreateDirectory(Path.Combine(_s.StateDir, "state.json")); // makes every save fail, even for root

        // Not translated into an API error: it surfaces as an unexpected failure (a logged 500), never as
        // "the adb server cannot be reached".
        await Assert.ThrowsAsync<StateStoreException>(
            () => _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded));
    }

    // ---- ad-hoc actions

    [Fact]
    public async Task WakeRunsOnTheDevice()
    {
        await _s.Dispatcher.RunActionAsync("dash", Req("wake"), Bounded);

        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
    }

    [Theory]
    [InlineData("sleep", null, "KEYCODE_SLEEP")]
    [InlineData("key", "KEYCODE_HOME", "KEYCODE_HOME")]
    [InlineData("WAKE", null, "KEYCODE_WAKEUP")]
    public async Task OtherActionsRun(string action, string? key, string expected)
    {
        await _s.Dispatcher.RunActionAsync("dash", Req(action, key), Bounded);

        Assert.Equal(1, TestStack.Count(_s.Dash, expected));
    }

    [Fact]
    public async Task LaunchRuns()
    {
        var launch = new LaunchRequest("com.example.app/.Main", null, null, null, false);

        await _s.Dispatcher.RunActionAsync("dash", Req("launch", launch: launch), Bounded);

        Assert.Equal(1, TestStack.Count(_s.Dash, "am start -n com.example.app/.Main"));
    }

    [Fact]
    public async Task ActionOnADeviceOwnedByAnActiveModeIsRefused()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        var before = _s.Dash.ShellCalls.Count;

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("sleep"), Bounded));

        Assert.Equal("device_in_mode", ex.Code);
        Assert.Contains("dash", ex.Message);
        Assert.Equal(before, _s.Dash.ShellCalls.Count);
        Assert.True(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
    }

    [Fact]
    public async Task ForceReleasesTheDeviceFromItsModeThenRunsTheAction()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        await _s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), Bounded);

        Assert.False(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_SLEEP"));
    }

    [Fact]
    public async Task UnknownDeviceNameIsRejected()
    {
        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("nope", Req("wake"), Bounded));

        Assert.Equal("unknown_device", ex.Code);
    }

    [Fact]
    public async Task AnActionAddressedByAConfiguredSerialRuns()
    {
        await _s.Dispatcher.RunActionAsync(TestStack.DashSerial, Req("wake"), Bounded);

        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
        Assert.Empty(_s.Phone.ShellCalls);
    }

    [Fact]
    public async Task AnUnconfiguredSerialIsAnUnknownDevice()
    {
        _s.Fake.AddDevice("LOOSE1");
        _s.Tracker.Set("LOOSE1", DeviceConnection.Online);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("LOOSE1", Req("wake"), Bounded));

        Assert.Equal("unknown_device", ex.Code);
        Assert.Equal("Unknown device 'LOOSE1'.", ex.Message);
    }

    [Fact]
    public async Task AnActionBySerialOnADeviceOwnedByAnActiveModeIsRefused()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        var before = _s.Dash.ShellCalls.Count;

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync(TestStack.DashSerial, Req("sleep"), Bounded));

        Assert.Equal("device_in_mode", ex.Code);
        Assert.Contains("'dash'", ex.Message);
        Assert.Equal(before, _s.Dash.ShellCalls.Count);
        Assert.True(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
    }

    [Fact]
    public async Task ForceBySerialReleasesTheDeviceFromItsModeThenRunsTheAction()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        await _s.Dispatcher.RunActionAsync(TestStack.DashSerial, Req("sleep", force: true), Bounded);

        Assert.False(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_SLEEP"));
    }

    [Fact]
    public async Task ADeviceAddressedBySerialThatIsNotOnlineIsUnavailable()
    {
        _s.Tracker.Set(TestStack.DashSerial, DeviceConnection.Offline);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync(TestStack.DashSerial, Req("wake"), Bounded));

        Assert.Equal("device_unavailable", ex.Code);
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Theory]
    [InlineData(DeviceConnection.Offline)]
    [InlineData(DeviceConnection.Unauthorized)]
    public async Task DeviceThatIsNotOnlineIsUnavailableAndNothingIsSent(DeviceConnection connection)
    {
        _s.Tracker.Set(TestStack.DashSerial, connection);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("wake"), Bounded));

        Assert.Equal("device_unavailable", ex.Code);
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Fact]
    public async Task UnavailableDeviceIsNotReleasedByForce()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Tracker.Set(TestStack.DashSerial, DeviceConnection.Offline);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), Bounded));

        Assert.Equal("device_unavailable", ex.Code);
        Assert.True(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
    }

    [Theory]
    [InlineData("reboot", null)]
    [InlineData("", null)]
    [InlineData("key", null)]
    [InlineData("key", "KEYCODE_HOME; rm -rf /")]
    [InlineData("key", "-x")]
    [InlineData("launch", null)]
    public async Task BadActionsAreBadRequestsAndNothingIsSent(string action, string? key)
    {
        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req(action, key), Bounded));

        Assert.Equal("bad_request", ex.Code);
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData("a;id")]
    [InlineData("")]
    [InlineData("nodot")]
    public async Task ACloseOfAHostilePackageIsABadRequestAndNothingIsSent(string package)
    {
        foreach (var now in new[] { false, true })
        {
            var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("close", package: package, now: now), Bounded));

            Assert.Equal("bad_request", ex.Code);
        }
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Theory]
    [InlineData("com.android.systemui")]
    [InlineData("android")]
    public async Task ACloseOfANeverClosedPackageIsABadRequestSayingWhyAndNothingIsSent(string package)
    {
        _s.Dash.StartProcess(package);
        foreach (var now in new[] { false, true })
        {
            var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("close", package: package, now: now), Bounded));

            Assert.Equal("bad_request", ex.Code);
            Assert.Equal($"{package} is part of the system and is never closed", ex.Message);
        }
        Assert.Empty(_s.Dash.ShellCalls);
        Assert.Contains(package, _s.Dash.RunningPackages);
    }

    [Fact]
    public async Task ACloseWithNowForceStopsWithoutHomeOrKill()
    {
        _s.Dash.StartProcess("com.example.app");

        await _s.Dispatcher.RunActionAsync("dash", Req("close", package: "com.example.app", now: true), Bounded);

        Assert.Contains("com.example.app", _s.Dash.ForceStopped);
        Assert.Equal(0, TestStack.Count(_s.Dash, "KEYCODE_HOME"));
        Assert.Equal(0, TestStack.Count(_s.Dash, "am kill"));
    }

    [Fact]
    public async Task HomeOnAnOfflineDeviceIsUnavailableAndNothingIsSent()
    {
        _s.Tracker.Set(TestStack.DashSerial, DeviceConnection.Offline);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("home"), Bounded));

        Assert.Equal("device_unavailable", ex.Code);
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Fact]
    public async Task NullRequestIsABadRequest()
    {
        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", null!, Bounded));

        Assert.Equal("bad_request", ex.Code);
    }

    [Fact]
    public async Task InvalidLaunchValuesAreBadRequestsAndForceDoesNotReleaseFirst()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        var launch = new LaunchRequest("bad component!", null, null, null, false);

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("launch", launch: launch, force: true), Bounded));

        Assert.Equal("bad_request", ex.Code);
        Assert.True(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
    }

    [Fact]
    public async Task DeviceOperationFailureIsADeviceError()
    {
        _s.Dash.OnShell(a => a.Contains("KEYCODE_SLEEP"), new ShellResult(1, "", "boom"));

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("sleep"), Bounded));

        Assert.Equal("device_error", ex.Code);
        Assert.Contains("KEYCODE_SLEEP", ex.Message);
    }

    // ---- transport failures of the real client

    private static Exception Failure(string kind) => kind switch
    {
        "socket" => new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused),
        "io" => new IOException("Unable to read data from the transport connection: Connection reset by peer."),
        "eof" => new EndOfStreamException("adb server closed the connection mid-reply"),
        "unavailable" => new AdbDeviceUnavailableException("device 'DASH1' not found"),
        "adb" => new AdbException("unexpected reply from adb server: WHAT"),
        "timeout" => new TimeoutException("adb shell command did not finish within 120s"),
        "request-timeout" => new TaskCanceledException("The operation was canceled."),
        "device" => new DeviceOperationException("input keyevent KEYCODE_WAKEUP failed (exit 1): boom"),
        _ => new NotSupportedException("/secret/path unexpected"),
    };

    private Dispatcher DispatcherOver(Func<string, Exception?> failure) => DispatcherWithLifetime(failure, CancellationToken.None);

    private Dispatcher DispatcherWithLifetime(Func<string, Exception?> failure, CancellationToken lifetime) =>
        new(_s.Options, _s.Supervisor, _s.Tracker, new ThrowingAdbServer(_s.Fake, failure), new DeviceOps(), _s.Queue,
            _s.Time, lifetime);

    [Theory]
    [InlineData("socket", "device_unavailable")]
    [InlineData("io", "device_unavailable")]
    [InlineData("eof", "device_unavailable")]
    [InlineData("unavailable", "device_unavailable")]
    [InlineData("adb", "device_error")]
    [InlineData("timeout", "device_error")]
    [InlineData("request-timeout", "device_error")]
    [InlineData("device", "device_error")]
    public async Task TransportFailuresOfAnAdHocActionAreMapped(string kind, string code)
    {
        var expected = Failure(kind);
        var d = DispatcherOver(_ => expected);

        var ex = await CodeOf(d.RunActionAsync("dash", Req("wake"), Bounded));

        Assert.Equal(code, ex.Code);
        if (kind != "request-timeout") Assert.Contains(expected.Message, ex.Message);
    }

    [Fact]
    public async Task AnUnexpectedFailureIsNotMapped()
    {
        var d = DispatcherOver(_ => Failure("other"));

        await Assert.ThrowsAsync<NotSupportedException>(() => d.RunActionAsync("dash", Req("wake"), Bounded));
    }

    [Fact]
    public async Task ACancellationWhileTheDaemonStopsIsDaemonUnavailable()
    {
        using var lifetime = new CancellationTokenSource();
        await lifetime.CancelAsync();
        var d = DispatcherWithLifetime(_ => new OperationCanceledException(lifetime.Token), lifetime.Token);

        var ex = await CodeOf(d.RunActionAsync("dash", Req("wake"), Bounded));

        Assert.Equal("daemon_unavailable", ex.Code);
    }

    [Theory]
    [InlineData("unavailable", "socket", "device_unavailable")]
    [InlineData("unavailable", "eof", "device_unavailable")]
    [InlineData("unavailable", "device", "device_error")]
    [InlineData("timeout", "adb", "device_error")]
    [InlineData("device", "device", "device_error")]
    public async Task NamedActionFailuresOnSeveralDevicesMapByTheirKinds(string dash, string phone, string code)
    {
        _s.Options.Modes["other"].Actions["home"] = new Lucrehulk.Core.Config.ActionEntry { Key = "KEYCODE_HOME" };
        var failing = false;
        var server = new ThrowingAdbServer(_s.Fake, serial => !Volatile.Read(ref failing) ? null
            : Failure(serial == TestStack.DashSerial ? dash : phone));
        var queue = new DeviceQueue();
        using var sup = new Lucrehulk.Daemon.Modes.ModeSupervisor(_s.Options, server, _s.Tracker, new DeviceOps(), queue,
            _s.Store, new PersistedState(), _s.Time);
        var d = new Dispatcher(_s.Options, sup, _s.Tracker, server, new DeviceOps(), queue, _s.Time);
        await d.StartModeAsync("other", new StartModeRequest("infinite"), Bounded);
        Volatile.Write(ref failing, true);

        var ex = await CodeOf(d.RunModeActionAsync("other", "home", Bounded));

        Assert.Equal(code, ex.Code);
    }

    [Fact]
    public async Task NamedActionWithAnUnexpectedFailureAmongOthersIsNotMapped()
    {
        _s.Options.Modes["other"].Actions["home"] = new Lucrehulk.Core.Config.ActionEntry { Key = "KEYCODE_HOME" };
        var failing = false;
        var server = new ThrowingAdbServer(_s.Fake, serial => !Volatile.Read(ref failing) ? null
            : Failure(serial == TestStack.DashSerial ? "other" : "device"));
        var queue = new DeviceQueue();
        using var sup = new Lucrehulk.Daemon.Modes.ModeSupervisor(_s.Options, server, _s.Tracker, new DeviceOps(), queue,
            _s.Store, new PersistedState(), _s.Time);
        var d = new Dispatcher(_s.Options, sup, _s.Tracker, server, new DeviceOps(), queue, _s.Time);
        await d.StartModeAsync("other", new StartModeRequest("infinite"), Bounded);
        Volatile.Write(ref failing, true);

        await Assert.ThrowsAsync<AggregateException>(() => d.RunModeActionAsync("other", "home", Bounded));
    }

    [Fact]
    public async Task AdHocActionsGoThroughTheDeviceQueueLane()
    {
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, Bounded);

        var action = _s.Dispatcher.RunActionAsync("dash", Req("wake"), Bounded);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(action.IsCompleted);
        Assert.Empty(_s.Dash.ShellCalls);

        release.SetResult();
        await blocker;
        await action;
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
    }

    [Fact]
    public async Task AnAdHocActionQueuedBeforeAModeStartIsRefusedOnceTheModeOwnsTheDevice()
    {
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, Bounded);

        // Free when checked, so it is queued; the mode claims the device while it waits in the lane.
        var action = _s.Dispatcher.RunActionAsync("dash", Req("sleep"), Bounded);
        var start = _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        var ct = Bounded;
        while (!_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _)) await Task.Delay(1, ct); // the start has claimed it
        Assert.False(action.IsCompleted);
        release.SetResult();
        await blocker;

        var ex = await CodeOf(action);
        await start;
        Assert.Equal("device_in_mode", ex.Code);
        Assert.Equal(0, TestStack.Count(_s.Dash, "KEYCODE_SLEEP"));
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP")); // the mode's own state was applied
    }

    [Fact]
    public async Task CancellationWhileQueuedSendsNothing()
    {
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, Bounded);
        using var cts = new CancellationTokenSource();

        var action = _s.Dispatcher.RunActionAsync("dash", Req("wake"), cts.Token);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => action);

        release.SetResult();
        await blocker;
        Assert.Empty(_s.Dash.ShellCalls);
    }

    // ---- modes

    [Theory]
    [InlineData("0s")]
    [InlineData("-5s")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData(null)]
    [InlineData("10")]
    [InlineData("9999999999999999999999h")]
    [InlineData("367d")]
    public async Task BadLeasesAreBadRequests(string? lease)
    {
        var ex = await CodeOf(_s.Dispatcher.StartModeAsync("dash", new StartModeRequest(lease!), Bounded));

        Assert.Equal("bad_request", ex.Code);
        Assert.False(_s.Supervisor.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task LeaseOverTheCapIsABadRequest()
    {
        var ex = await CodeOf(_s.Dispatcher.StartModeAsync("dash", new StartModeRequest("8785h"), Bounded)); // 366 days + 1h

        Assert.Equal("bad_request", ex.Code);
    }

    [Fact]
    public async Task LeaseAtTheCapIsAccepted()
    {
        var status = await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("8784h"), Bounded);

        Assert.Equal(_s.Time.GetUtcNow() + TimeSpan.FromDays(366), status.LeaseExpiresAt);
    }

    [Fact]
    public async Task InfiniteLeaseNeverExpires()
    {
        var status = await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        Assert.True(status.Active);
        Assert.Null(status.LeaseExpiresAt);
    }

    [Fact]
    public async Task DurationLeaseExpiresAfterTheDuration()
    {
        var status = await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("30s"), Bounded);

        Assert.Equal(_s.Time.GetUtcNow() + TimeSpan.FromSeconds(30), status.LeaseExpiresAt);
    }

    [Fact]
    public async Task StartingAnUnknownModeIsRejected()
    {
        var ex = await CodeOf(_s.Dispatcher.StartModeAsync("nope", new StartModeRequest("30s"), Bounded));

        Assert.Equal("unknown_mode", ex.Code);
    }

    [Fact]
    public async Task ConflictingModeStartIsAModeConflict()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        var ex = await CodeOf(_s.Dispatcher.StartModeAsync("other", new StartModeRequest("infinite"), Bounded));

        Assert.Equal("mode_conflict", ex.Code);
    }

    [Fact]
    public async Task StopEndsTheModeAndUnknownModeIsRejected()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        await _s.Dispatcher.StopModeAsync("dash", Bounded);

        Assert.False(_s.Supervisor.GetStatus("dash")!.Active);
        var ex = await CodeOf(_s.Dispatcher.StopModeAsync("nope", Bounded));
        Assert.Equal("unknown_mode", ex.Code);
    }

    [Fact]
    public async Task NamedActionRunsOnTheModesDevices()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        await _s.Dispatcher.RunModeActionAsync("dash", "next", Bounded);

        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_DPAD_RIGHT"));
    }

    [Fact]
    public async Task NamedActionErrors()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

        Assert.Equal("unknown_action", (await CodeOf(_s.Dispatcher.RunModeActionAsync("dash", "nope", Bounded))).Code);
        Assert.Equal("unknown_mode", (await CodeOf(_s.Dispatcher.RunModeActionAsync("nope", "next", Bounded))).Code);
        await _s.Dispatcher.StopModeAsync("dash", Bounded);
        Assert.Equal("mode_not_active", (await CodeOf(_s.Dispatcher.RunModeActionAsync("dash", "next", Bounded))).Code);
    }

    // ---- failures, races and disconnects

    [Fact]
    public async Task NamedActionWithAFailingDeviceIsADeviceError()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Dash.OnShell(a => a.Contains("KEYCODE_DPAD_RIGHT"), new ShellResult(1, "", "boom"));

        var ex = await CodeOf(_s.Dispatcher.RunModeActionAsync("dash", "next", Bounded));

        Assert.Equal("device_error", ex.Code);
    }

    private static async Task AssertCleanOutcome(Task t)
    {
        try
        {
            await t;
        }
        catch (LucrehulkApiException ex)
        {
            Assert.Contains(ex.Code, new[] { "device_in_mode", "unknown_device", "mode_conflict", "mode_not_active", "device_unavailable" });
        }
    }

    [Fact]
    public async Task ConcurrentForcedActionsNeverFailUnexpectedly()
    {
        for (var i = 0; i < 5; i++)
        {
            await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

            var a = Task.Run(() => _s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), Bounded), TestContext.Current.CancellationToken);
            var b = Task.Run(() => _s.Dispatcher.RunActionAsync("dash", Req("wake", force: true), Bounded), TestContext.Current.CancellationToken);
            await AssertCleanOutcome(a);
            await AssertCleanOutcome(b);

            Assert.False(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _));
        }
    }

    [Fact]
    public async Task ForceRacingStopNeverFailsUnexpectedly()
    {
        for (var i = 0; i < 5; i++)
        {
            await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);

            var force = Task.Run(() => _s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), Bounded), TestContext.Current.CancellationToken);
            var stop = Task.Run(() => _s.Dispatcher.StopModeAsync("dash", Bounded), TestContext.Current.CancellationToken);
            await AssertCleanOutcome(force);
            await AssertCleanOutcome(stop);

            Assert.False(_s.Supervisor.GetStatus("dash")!.Active);
        }
    }

    [Fact]
    public async Task ConcurrentStartsOfTheSameModeBothSucceed()
    {
        var a = Task.Run(() => _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("30s"), Bounded), TestContext.Current.CancellationToken);
        var b = Task.Run(() => _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("60s"), Bounded), TestContext.Current.CancellationToken);

        await Task.WhenAll(a, b);

        Assert.True(_s.Supervisor.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task RecheckOfADeviceThatFailsIsNotAnInternalError()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Dash.Wakefulness = FakeWakefulness.Dozing;
        _s.Dash.OnShell(a => a.Contains("KEYCODE_WAKEUP"), new ShellResult(1, "", "boom"));

        await AssertCleanOutcome(_s.Dispatcher.RecheckAsync("dash", Bounded)); // the supervisor records the failure
        Assert.False(_s.Supervisor.GetStatus("dash")!.Devices["dash"].Satisfied);
    }

    [Fact]
    public async Task ClientDisconnectDoesNotCancelAStartInProgress()
    {
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, Bounded);
        using var client = new CancellationTokenSource();

        var start = _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), client.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);

        release.SetResult();
        await blocker;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!(_s.Supervisor.GetStatus("dash") is { Active: true } st && st.Devices["dash"].Satisfied))
        {
            Assert.True(DateTime.UtcNow < deadline, "the start never completed");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.Equal(FakeWakefulness.Awake, _s.Dash.Wakefulness);
        Assert.Single(_s.Store.Load().ActiveModes, m => m.Mode == "dash");
    }

    [Fact]
    public async Task ClientDisconnectDoesNotCancelAForcedAction()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, Bounded);
        using var client = new CancellationTokenSource();

        var action = _s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), client.Token);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        await client.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => action);

        release.SetResult();
        await blocker;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (TestStack.Count(_s.Dash, "KEYCODE_SLEEP") == 0)
        {
            Assert.True(DateTime.UtcNow < deadline, "the forced action never ran");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
    }

    [Fact]
    public async Task FailedForcedActionLeavesTheDeviceReleased()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Dash.OnShell(a => a.Contains("KEYCODE_SLEEP"), new ShellResult(1, "", "boom"));

        var ex = await CodeOf(_s.Dispatcher.RunActionAsync("dash", Req("sleep", force: true), Bounded));

        Assert.Equal("device_error", ex.Code);
        Assert.False(_s.Supervisor.TryGetOwner(TestStack.DashSerial, out _)); // documented: the release is not rolled back
    }

    // ---- recheck

    [Fact]
    public async Task RecheckOnAnUnknownDeviceIsRejected()
    {
        var ex = await CodeOf(_s.Dispatcher.RecheckAsync("nope", Bounded));

        Assert.Equal("unknown_device", ex.Code);
    }

    [Fact]
    public async Task RecheckOnADeviceInAnActiveModeChecksAndAppliesOnce()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
        _s.Dash.Wakefulness = FakeWakefulness.Dozing; // drift

        await _s.Dispatcher.RecheckAsync("dash", Bounded);

        Assert.Equal(2, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
        Assert.Equal(FakeWakefulness.Awake, _s.Dash.Wakefulness);
    }

    [Fact]
    public async Task RecheckAcceptsAConfiguredSerial()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Dash.Wakefulness = FakeWakefulness.Dozing; // drift

        await _s.Dispatcher.RecheckAsync(TestStack.DashSerial, Bounded);

        Assert.Equal(2, TestStack.Count(_s.Dash, "KEYCODE_WAKEUP"));
    }

    [Fact]
    public async Task RecheckOnADeviceOutsideAnyModeDoesNothing()
    {
        await _s.Dispatcher.RecheckAsync("dash", Bounded);

        Assert.Empty(_s.Dash.ShellCalls);
    }

    // ---- listing

    [Fact]
    public async Task DevicesAndStatusReportOwnershipAndConnection()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), Bounded);
        _s.Tracker.Set(TestStack.PhoneSerial, DeviceConnection.Unauthorized);

        var devices = await _s.Dispatcher.GetDevicesAsync(Bounded);

        Assert.Equal(
        [
            new DeviceInfo("dash", TestStack.DashSerial, DeviceConnection.Online, "dash"),
            new DeviceInfo("phone", TestStack.PhoneSerial, DeviceConnection.Unauthorized, null),
        ], devices);
        var status = await _s.Dispatcher.GetStatusAsync(Bounded);
        Assert.Equal(devices, status.Devices);
        Assert.Equal(["dash", "other"], status.Modes.Select(m => m.Mode).Order());
        Assert.True(status.Modes.Single(m => m.Mode == "dash").Active);
    }
}
