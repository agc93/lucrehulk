using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

// Enforcement, reconnect, pending ends and resume. Shares the fixture in ModeSupervisorTests.cs.
public sealed partial class ModeSupervisorTests
{
    private const string HomeComponent = "com.ss.squarehome2/com.ss.squarehome2.MainActivity";
    private const string Wakeup = "shell input keyevent KEYCODE_WAKEUP";
    private const string Sleep = "shell input keyevent KEYCODE_SLEEP";
    private const string AddReverse = "reverse-add tcp:8888 tcp:8888";
    private const string Launch = $"shell am start -n {AppComponent}";
    private static readonly TimeSpan Interval = TimeSpan.FromSeconds(10);

    private int Count(string serial, string fragment) =>
        _server.Calls(serial).Count(c => c.Contains(fragment, StringComparison.Ordinal));

    // Lets work started by a timer or an event run; used only before asserting that something did NOT happen.
    private static Task SettleAsync() => Task.Delay(50, TestContext.Current.CancellationToken);

    private async Task DisconnectAsync(string serial)
    {
        _fake.SetConnection(serial, DeviceConnection.Offline); // the fake drops the device's reverse/forward rules
        _tracker.Set(serial, DeviceConnection.Offline);
        await _tracker.RaiseAsync(serial, DeviceEventKind.Disconnected);
    }

    private async Task ReconnectAsync(string serial)
    {
        _fake.SetConnection(serial, DeviceConnection.Online);
        _tracker.Set(serial, DeviceConnection.Online);
        await _tracker.RaiseAsync(serial, DeviceEventKind.Connected);
    }

    // Holds the first call on the serial containing the fragment until Release is completed.
    private (TaskCompletionSource Entered, TaskCompletionSource Release) HoldFirst(string serial, string fragment)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        _server.Gate = (s, call) =>
        {
            if (s != serial || !call.Contains(fragment, StringComparison.Ordinal) || Interlocked.Exchange(ref armed, 0) == 0)
                return Task.CompletedTask;
            entered.TrySetResult();
            return release.Task;
        };
        return (entered, release);
    }

    private void Seed(Action<PersistedState> configure)
    {
        var state = new PersistedState();
        configure(state);
        new StateStore(_dir).Save(state);
    }

    private void OptIn(string mode, string window = "30m")
    {
        _options.Modes[mode].OnReturnAfterEnd = "run_end_actions";
        _options.Modes[mode].ReturnWindow = window;
    }

    // ---- RecheckAsync -------------------------------------------------------------------------------------------

    [Fact]
    public async Task RecheckRunsImmediatelyWithoutWaitingForTheInterval()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _dash.FocusedComponent = HomeComponent; // the app was closed

        await sup.RecheckAsync(DashSerial, Bounded);

        Assert.Equal(AppComponent, _dash.FocusedComponent);
        Assert.Equal(2, Count(DashSerial, Launch));
        Assert.True(sup.GetStatus("dash")!.Devices["dash"].Satisfied);
    }

    [Fact]
    public async Task RecheckRecordsTheFirstStateThatFailsAndClearsItOnSuccess()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _dash.Wakefulness = FakeWakefulness.Dozing;
        _dash.FocusedComponent = HomeComponent;
        _dash.OnShell(a => a.Contains("KEYCODE_WAKEUP"), new ShellResult(0, "", "")); // wake has no effect
        _server.Clear();

        await sup.RecheckAsync(DashSerial, Bounded);

        var d = sup.GetStatus("dash")!.Devices["dash"];
        Assert.False(d.Satisfied);
        Assert.Contains("awake", d.LastError);
        Assert.Equal([Wakeup], Mutations(DashSerial)); // the sequence stops at the first failing state
    }

    [Fact]
    public async Task ConcurrentRechecksCoalesceToAtMostTwoRuns()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _server.Clear();
        var (entered, release) = HoldFirst(DashSerial, "dumpsys power");

        var calls = Enumerable.Range(0, 10).Select(_ => sup.RecheckAsync(DashSerial, Bounded)).ToList();
        await entered.Task.WaitAsync(Bounded);
        release.SetResult();
        await Task.WhenAll(calls);

        // One run was in progress and every later call joined the single pending run.
        Assert.Equal(2, Count(DashSerial, "dumpsys power"));
    }

    [Fact]
    public async Task RecheckForAnUnknownSerialOrOneInNoModeSendsNothing()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        _server.Clear();

        await sup.RecheckAsync(DashSerial, Bounded);
        await sup.RecheckAsync("UNKNOWN1", Bounded);

        Assert.Empty(_server.Calls(DashSerial));
        Assert.Empty(_server.Calls("UNKNOWN1"));
        Assert.Empty(_server.Calls(PhoneSerial));
    }

    // ---- Enforcement timer --------------------------------------------------------------------------------------

    [Fact]
    public async Task EnforcementReappliesMissingStatesAfterEachInterval()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        Assert.Equal(1, Count(DashSerial, Launch));

        _dash.FocusedComponent = HomeComponent; // the app was closed
        _time.Advance(Interval - TimeSpan.FromSeconds(1));
        await SettleAsync();
        Assert.Equal(1, Count(DashSerial, Launch));
        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => _dash.FocusedComponent == AppComponent);
        Assert.Equal(2, Count(DashSerial, Launch));

        // The next interval finds the reverse rule gone and adds it again.
        await WaitForAsync(() => sup.GetStatus("dash")!.Devices["dash"].Satisfied);
        await _dash.RemoveReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Bounded);
        await SettleAsync(); // the previous tick has finished and re-armed
        _time.Advance(Interval);
        await WaitForAsync(() => _dash.Reverses.Count == 1);
        Assert.Equal(2, Count(DashSerial, AddReverse));
        Assert.Equal(2, Count(DashSerial, Launch));
    }

    [Fact]
    public async Task PerModeIntervalBeatsTheGlobalOne()
    {
        _options.Modes["dash"].CheckInterval = "5s";
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        _dash.FocusedComponent = HomeComponent;
        _phone.Wakefulness = FakeWakefulness.Dozing;

        _time.Advance(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => _dash.FocusedComponent == AppComponent);
        await SettleAsync();
        Assert.Equal(FakeWakefulness.Dozing, _phone.Wakefulness); // the global 10s has not passed yet

        _time.Advance(TimeSpan.FromSeconds(5));
        await WaitForAsync(() => _phone.Wakefulness == FakeWakefulness.Awake);
    }

    [Fact]
    public async Task InactiveModesDoNoChecksWhenTimePasses()
    {
        var sup = Supervisor();
        for (var i = 0; i < 6; i++) _time.Advance(Interval);
        await SettleAsync();
        Assert.Empty(_server.Calls(DashSerial));
        Assert.Empty(_server.Calls(PhoneSerial));
        Assert.Empty(_server.Calls(SideSerial));

        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        await sup.StopAsync("dash", Bounded);
        _server.Clear();
        for (var i = 0; i < 6; i++)
        {
            _time.Advance(Interval);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await SettleAsync();
        Assert.Empty(_server.Calls(DashSerial));
    }

    [Fact]
    public async Task AnEnforcementTickNeverOverlapsItself()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _server.Clear();
        var (entered, release) = HoldFirst(DashSerial, "dumpsys power");

        _time.Advance(Interval);
        await entered.Task.WaitAsync(Bounded);
        _time.Advance(Interval); // the first tick is still running: no second tick may start
        await Task.Delay(5, TestContext.Current.CancellationToken);
        _time.Advance(Interval);
        await SettleAsync();
        release.SetResult();
        await WaitForAsync(() => Count(DashSerial, "dumpsys window") == 1);
        await SettleAsync();
        Assert.Equal(1, Count(DashSerial, "dumpsys power"));

        // Ticks carry on once the slow one has finished.
        _time.Advance(Interval);
        await WaitForAsync(() => Count(DashSerial, "dumpsys power") == 2);
    }

    [Fact]
    public async Task OfflineAndUnauthorizedDevicesReceiveNoCommandsAndShowInStatus()
    {
        _tracker.Set(DashSerial, DeviceConnection.Offline);
        _tracker.Set(SideSerial, DeviceConnection.Unauthorized);
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);

        var status = await sup.StartAsync("pair", Lease.Infinite, Bounded);
        for (var i = 0; i < 3; i++)
        {
            _time.Advance(Interval);
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        await sup.RecheckAsync(DashSerial, Bounded);
        await sup.RecheckAsync(SideSerial, Bounded);
        await SettleAsync();

        Assert.Equal(new("dash", DeviceConnection.Offline, false, null), status.Devices["dash"]);
        Assert.Equal(new("side", DeviceConnection.Unauthorized, false, null), status.Devices["side"]);
        Assert.Equal(status.Devices["side"], sup.GetStatus("pair")!.Devices["side"]);
        Assert.Empty(_server.Calls(DashSerial));
        Assert.Empty(_server.Calls(SideSerial));
    }

    [Fact]
    public async Task ReleasedDevicesAreNotEnforced()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        await sup.ReleaseDeviceAsync("pair", DashSerial, Bounded);
        _server.Clear();
        _dash.FocusedComponent = HomeComponent;
        _side.FocusedComponent = HomeComponent;

        _time.Advance(Interval);
        await WaitForAsync(() => _side.FocusedComponent == AppComponent);
        await sup.RecheckAsync(DashSerial, Bounded);
        await SettleAsync();

        Assert.Empty(_server.Calls(DashSerial));
        Assert.Equal(HomeComponent, _dash.FocusedComponent);
        Assert.True(sup.GetStatus("pair")!.Active);
    }

    // ---- Reconnect ----------------------------------------------------------------------------------------------

    [Fact]
    public async Task ReconnectReappliesStatesInOrderAndReadsThemBack()
    {
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        Assert.Single(_dash.Reverses);

        await DisconnectAsync(DashSerial);

        Assert.Empty(_dash.Reverses);
        var status = sup.GetStatus("dash")!;
        Assert.True(status.Active);
        Assert.Equal(new("dash", DeviceConnection.Offline, false, null), status.Devices["dash"]);
        Assert.True(sup.TryGetOwner(DashSerial, out _));

        // The device rebooted while away.
        _dash.Wakefulness = FakeWakefulness.Dozing;
        _dash.FocusedComponent = HomeComponent;
        _server.Clear();
        await ReconnectAsync(DashSerial);

        await WaitForAsync(() => sup.GetStatus("dash")!.Devices["dash"].Satisfied);
        Assert.Equal([Wakeup, AddReverse, Launch], Mutations(DashSerial));
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], _dash.Reverses);
        Assert.Equal(AppComponent, _dash.FocusedComponent);
        // Each change is read back before the next state.
        var calls = _server.Calls(DashSerial).ToList();
        Assert.Contains("dumpsys power", calls[calls.IndexOf(Wakeup) + 1]);
        Assert.Equal("reverse-list", calls[calls.IndexOf(AddReverse) + 1]);
        Assert.Contains("dumpsys window", calls[calls.IndexOf(Launch) + 1]);
    }

    [Fact]
    public async Task ConnectedForASerialInNoModeOrUnknownDoesNothing()
    {
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        _server.Clear();

        await _tracker.RaiseAsync(DashSerial, DeviceEventKind.Connected);
        await _tracker.RaiseAsync("UNKNOWN1", DeviceEventKind.Connected);
        await SettleAsync();

        Assert.Empty(_server.Calls(DashSerial));
        Assert.Empty(_server.Calls("UNKNOWN1"));
        Assert.Empty(_server.Calls(PhoneSerial));
    }

    // ---- Pending ends -------------------------------------------------------------------------------------------

    [Fact]
    public async Task ByDefaultAnEndWhileAwayRecordsNothing()
    {
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        await DisconnectAsync(SideSerial);

        await sup.StopAsync("settings", Bounded);

        Assert.Empty(_state.PendingEnds);
        Assert.Empty(_store.Load().PendingEnds);
        _server.Clear();
        await ReconnectAsync(SideSerial);
        await SettleAsync();
        Assert.Empty(Mutations(SideSerial));
    }

    [Fact]
    public async Task OptedInEndActionsRunWhenTheDeviceReturnsWithinTheWindow()
    {
        OptIn("settings");
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        await DisconnectAsync(SideSerial);
        var endedAt = _time.GetUtcNow();

        await sup.StopAsync("settings", Bounded);

        Assert.Equal([new PendingEnd("settings", SideSerial, endedAt)], _store.Load().PendingEnds);
        _time.Advance(TimeSpan.FromMinutes(30)); // the last moment of the window
        _server.Clear();
        await ReconnectAsync(SideSerial);

        await WaitForAsync(() => _store.Load().PendingEnds.Count == 0);
        // Only the end actions, in order: no setting reverts and no keep states.
        Assert.Equal([Sleep, "shell input keyevent KEYCODE_HOME"], Mutations(SideSerial));
        Assert.False(sup.GetStatus("settings")!.Active);
    }

    [Fact]
    public async Task OptedInEndActionsAreDiscardedAfterTheWindow()
    {
        OptIn("settings");
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        await DisconnectAsync(SideSerial);
        await sup.StopAsync("settings", Bounded);
        Assert.Single(_store.Load().PendingEnds);

        _time.Advance(TimeSpan.FromMinutes(30) + TimeSpan.FromSeconds(1));
        _server.Clear();
        await ReconnectAsync(SideSerial);

        await WaitForAsync(() => _store.Load().PendingEnds.Count == 0);
        await SettleAsync();
        Assert.Empty(Mutations(SideSerial));
    }

    [Fact]
    public async Task EndActionFailuresOnReturnAreRecordedNotThrown()
    {
        OptIn("settings");
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        await DisconnectAsync(SideSerial);
        await sup.StopAsync("settings", Bounded);
        _side.OnShell(a => a.Contains("KEYCODE_SLEEP"), new ShellResult(1, "", "boom"));
        _server.Clear();

        await ReconnectAsync(SideSerial);

        await WaitForAsync(() => _store.Load().PendingEnds.Count == 0);
        Assert.Equal([Sleep, "shell input keyevent KEYCODE_HOME"], Mutations(SideSerial));
        Assert.Contains("sleep", sup.GetStatus("settings")!.Devices["side"].LastError);
    }

    [Fact]
    public async Task StartingTheModeAgainClearsItsPendingEnds()
    {
        OptIn("settings");
        var sup = Supervisor();
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        await DisconnectAsync(SideSerial);
        await sup.StopAsync("settings", Bounded);
        Assert.Single(_store.Load().PendingEnds);

        await sup.StartAsync("settings", Lease.Infinite, Bounded);

        Assert.Empty(_store.Load().PendingEnds);
        Assert.Empty(_state.PendingEnds);
        _server.Clear();
        await ReconnectAsync(SideSerial);
        await WaitForAsync(() => sup.GetStatus("settings")!.Devices["side"].Satisfied);
        Assert.DoesNotContain(Sleep, Mutations(SideSerial));
    }

    [Fact]
    public async Task PendingEndsForAModeNoLongerConfiguredAreDroppedAtResume()
    {
        OptIn("settings");
        _tracker.Set(SideSerial, DeviceConnection.Offline);
        var now = _time.GetUtcNow();
        Seed(s => s.PendingEnds.AddRange(
            [new PendingEnd("gone", DashSerial, now), new PendingEnd("settings", SideSerial, now)]));
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        Assert.Equal([new PendingEnd("settings", SideSerial, now)], _store.Load().PendingEnds);
        await _tracker.RaiseAsync(DashSerial, DeviceEventKind.Connected);
        await SettleAsync();
        Assert.Empty(_server.Calls(DashSerial));
    }

    [Fact]
    public async Task AnUnvalidatedHugeReturnWindowNeitherCrashesResumeNorDropsTheRecord()
    {
        OptIn("settings", "100000000h"); // EndedAt + window is past DateTimeOffset.MaxValue
        _tracker.Set(SideSerial, DeviceConnection.Offline);
        var now = _time.GetUtcNow();
        Seed(s => s.PendingEnds.Add(new PendingEnd("settings", SideSerial, now)));
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        Assert.Single(_store.Load().PendingEnds);
        await ReconnectAsync(SideSerial);
        await WaitForAsync(() => _store.Load().PendingEnds.Count == 0);
        Assert.Equal([Sleep, "shell input keyevent KEYCODE_HOME"], Mutations(SideSerial));
    }

    // ---- Resume -------------------------------------------------------------------------------------------------

    [Fact]
    public async Task ResumeKeepsAnInfiniteLeaseActiveAndEnforcesIt()
    {
        var startedAt = _time.GetUtcNow() - TimeSpan.FromDays(2);
        Seed(s => s.ActiveModes.Add(new ActiveMode("dash", Lease.Infinite, startedAt)));
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        var status = sup.GetStatus("dash")!;
        Assert.True(status.Active);
        Assert.Null(status.LeaseExpiresAt);
        Assert.True(status.Devices["dash"].Satisfied); // re-checked straight away
        Assert.Equal([Wakeup, AddReverse, Launch], Mutations(DashSerial));
        Assert.True(sup.TryGetOwner(DashSerial, out var owner));
        Assert.Equal("dash", owner);
        Assert.Equal(new ActiveMode("dash", Lease.Infinite, startedAt), Assert.Single(_store.Load().ActiveModes));
        Assert.Equal(1, _tracker.HandlerCount);

        _dash.FocusedComponent = HomeComponent;
        _time.Advance(Interval);
        await WaitForAsync(() => _dash.FocusedComponent == AppComponent);

        _time.Advance(TimeSpan.FromDays(400));
        await SettleAsync();
        Assert.True(sup.GetStatus("dash")!.Active);
        Assert.DoesNotContain(Sleep, Mutations(DashSerial));
    }

    [Fact]
    public async Task ResumeEndsAnExpiredFiniteLeaseThroughTheStopPath()
    {
        OptIn("settings");
        _tracker.Set(SideSerial, DeviceConnection.Offline);
        var now = _time.GetUtcNow();
        Seed(s =>
        {
            s.ActiveModes.Add(new ActiveMode("dash", new Lease(now - TimeSpan.FromMinutes(1)), now - TimeSpan.FromHours(1)));
            s.ActiveModes.Add(new ActiveMode("settings", new Lease(now - TimeSpan.FromSeconds(1)), now - TimeSpan.FromHours(1)));
        });
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        Assert.False(sup.GetStatus("dash")!.Active);
        Assert.False(sup.GetStatus("settings")!.Active);
        Assert.Equal([Sleep], Mutations(DashSerial)); // end actions only; the keep states are not applied first
        Assert.Empty(_server.Calls(SideSerial));
        var persisted = _store.Load();
        Assert.Empty(persisted.ActiveModes);
        Assert.Equal([new PendingEnd("settings", SideSerial, now)], persisted.PendingEnds);
    }

    [Fact]
    public async Task ARecheckRacingTheResumeOfAnExpiredLeaseAppliesNoKeepStates()
    {
        var now = _time.GetUtcNow();
        Seed(s => s.ActiveModes.Add(new ActiveMode("dash", new Lease(now - TimeSpan.FromMinutes(1)), now - TimeSpan.FromHours(1))));
        _dash.Wakefulness = FakeWakefulness.Awake;
        var sup = Supervisor();
        // A Connected event's recheck lands between resume marking the mode active and the stop path starting.
        _log.OnLog = message =>
        {
            if (!message.Contains("lease expired while the daemon was down", StringComparison.Ordinal)) return;
            _log.OnLog = null;
            Assert.True(sup.RecheckAsync(DashSerial, Bounded).Wait(TimeSpan.FromSeconds(10)));
        };

        await sup.ResumeAsync(Bounded);

        Assert.Equal([Sleep], Mutations(DashSerial));
        Assert.False(sup.GetStatus("dash")!.Active);
    }

    [Theory]
    [InlineData(5)]
    [InlineData(60 * 24 * 60)] // 60 days: beyond the timer arm cap
    public async Task ResumeReArmsAnUnexpiredLeaseThatThenExpiresOnTime(int minutes)
    {
        var lease = new Lease(_time.GetUtcNow() + TimeSpan.FromMinutes(minutes));
        Seed(s => s.ActiveModes.Add(new ActiveMode("dash", lease, _time.GetUtcNow() - TimeSpan.FromMinutes(1))));
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        Assert.True(sup.GetStatus("dash")!.Active);
        Assert.Equal(lease.ExpiresAt, sup.GetStatus("dash")!.LeaseExpiresAt);
        var chunk = TimeSpan.FromDays(7);
        while (lease.ExpiresAt!.Value - _time.GetUtcNow() > chunk)
        {
            _time.Advance(chunk);
            await Task.Delay(1, TestContext.Current.CancellationToken);
        }
        _time.Advance(lease.ExpiresAt.Value - _time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await SettleAsync();
        Assert.True(sup.GetStatus("dash")!.Active);
        Assert.Equal(0, SleepCount(DashSerial));

        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
        Assert.Equal(1, SleepCount(DashSerial));
        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task ResumeDropsAModeNoLongerConfiguredWithAWarning()
    {
        var now = _time.GetUtcNow();
        Seed(s =>
        {
            s.ActiveModes.Add(new ActiveMode("gone", Lease.Infinite, now));
            s.ActiveModes.Add(new ActiveMode("teleprompter", Lease.Infinite, now));
        });
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains("'gone'"));
        Assert.Equal(["teleprompter"], _store.Load().ActiveModes.Select(a => a.Mode));
        Assert.Null(sup.GetStatus("gone"));
        Assert.True(sup.GetStatus("teleprompter")!.Active);
    }

    [Fact]
    public async Task ResumeHonoursReleasedSerials()
    {
        var now = _time.GetUtcNow();
        Seed(s => s.ActiveModes.Add(new ActiveMode("pair", Lease.Infinite, now, [DashSerial])));
        var sup = Supervisor();

        await sup.ResumeAsync(Bounded);

        var status = sup.GetStatus("pair")!;
        Assert.True(status.Active);
        Assert.Equal(["side"], status.Devices.Keys);
        Assert.True(status.Devices["side"].Satisfied);
        Assert.False(sup.TryGetOwner(DashSerial, out _));
        Assert.Empty(_server.Calls(DashSerial));

        // The released device stays free, and a later release keeps the earlier one.
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        await sup.ReleaseDeviceAsync("pair", SideSerial, Bounded);
        Assert.Equal([DashSerial, SideSerial],
            _store.Load().ActiveModes.Single(a => a.Mode == "pair").ReleasedSerials!);
    }

    [Fact]
    public async Task OneModeFailingToResumeDoesNotBlockAnother()
    {
        var now = _time.GetUtcNow();
        Seed(s =>
        {
            s.ActiveModes.Add(new ActiveMode("dash", Lease.For(TimeSpan.FromMinutes(5), _time), now));
            s.ActiveModes.Add(new ActiveMode("teleprompter", Lease.Infinite, now));
        });
        var sup = Supervisor();
        _clock.FailNextTimer = true; // the first mode cannot arm its timers

        await sup.ResumeAsync(Bounded);

        Assert.False(sup.GetStatus("dash")!.Active);
        Assert.Contains(_log.Entries, e => e.Level == LogLevel.Error && e.Message.Contains("'dash'"));
        var teleprompter = sup.GetStatus("teleprompter")!;
        Assert.True(teleprompter.Active);
        Assert.True(teleprompter.Devices["phone"].Satisfied);
        Assert.Equal(["teleprompter"], _store.Load().ActiveModes.Select(a => a.Mode));
        _phone.Wakefulness = FakeWakefulness.Dozing;
        _time.Advance(Interval);
        await WaitForAsync(() => _phone.Wakefulness == FakeWakefulness.Awake);
    }

    [Fact]
    public async Task ShutdownRacingResumeNeverDropsAPersistedMode()
    {
        var startedAt = _time.GetUtcNow() - TimeSpan.FromDays(1);
        Seed(s => s.ActiveModes.Add(new ActiveMode("dash", Lease.Infinite, startedAt)));
        var hooked = new HookedTimeProvider(_clock);
        var sup = Supervisor(hooked);
        // The host stops between ResumeAsync's own checks and the resume of the mode (as if from another thread).
        hooked.BeforeNextGetUtcNow = sup.Dispose;

        await sup.ResumeAsync(Bounded);

        Assert.Equal(new ActiveMode("dash", Lease.Infinite, startedAt), Assert.Single(_store.Load().ActiveModes));
        Assert.DoesNotContain(_log.Entries, e => e.Level >= LogLevel.Warning);
        Assert.Empty(Mutations(DashSerial));
    }

    // ---- Foreground read-back -----------------------------------------------------------------------------------

    // Advances the fake clock in small steps until the task completes; returns how much fake time it took.
    private async Task<TimeSpan> DriveAsync(Task task, TimeSpan step)
    {
        var start = _time.GetUtcNow();
        var ct = Bounded;
        while (!task.IsCompleted)
        {
            await Task.Delay(2, ct);
            if (!task.IsCompleted) _time.Advance(step);
        }
        await task;
        return _time.GetUtcNow() - start;
    }

    [Fact]
    public async Task AnAppThatTakesAMomentToComeToTheFrontIsSatisfied()
    {
        _options.Modes["dash"].CheckInterval = "1h";
        _dash.FocusChangeDelayReads = 3; // the app is in front at the fourth focus read after am start
        var sup = Supervisor();

        var start = sup.StartAsync("dash", Lease.Infinite, Bounded);
        var took = await DriveAsync(start, TimeSpan.FromMilliseconds(50));

        var d = (await start).Devices["dash"];
        Assert.True(d.Satisfied);
        Assert.Null(d.LastError);
        Assert.Equal(1, Count(DashSerial, Launch));
        Assert.InRange(took, TimeSpan.FromMilliseconds(750), TimeSpan.FromSeconds(1));
    }

    [Fact]
    public async Task AnAppThatNeverComesToTheFrontFailsAfterThreeSeconds()
    {
        _options.Modes["dash"].CheckInterval = "1h";
        _dash.OnShell(a => a is ["am", "start", ..], new ShellResult(0, "Starting: Intent\n", "")); // focus never changes
        var sup = Supervisor();

        var start = sup.StartAsync("dash", Lease.Infinite, Bounded);
        var took = await DriveAsync(start, TimeSpan.FromMilliseconds(50));

        var d = (await start).Devices["dash"];
        Assert.False(d.Satisfied);
        Assert.Contains("state 'foreground' did not hold after apply", d.LastError);
        Assert.InRange(took, TimeSpan.FromSeconds(3), TimeSpan.FromSeconds(3.3));
        Assert.Equal(1, Count(DashSerial, Launch));
        Assert.Equal(1 + 1 + 1 + 12, Count(DashSerial, "dumpsys window")); // check, lock guard, read-back, 12 polls
    }

    [Fact]
    public async Task OtherStatesAreReadBackOnceWithoutWaiting()
    {
        _dash.OnShell(a => a.Contains("KEYCODE_WAKEUP"), new ShellResult(0, "", "")); // wake has no effect
        var sup = Supervisor();

        var status = await sup.StartAsync("dash", Lease.Infinite, Bounded); // no fake time passes

        Assert.Contains("state 'awake' did not hold after apply", status.Devices["dash"].LastError);
        Assert.Equal(2, Count(DashSerial, "dumpsys power"));
    }

    // ---- Locked devices and repeated failures --------------------------------------------------------------------

    private async Task TickAsync()
    {
        var before = Count(DashSerial, "dumpsys power");
        _time.Advance(Interval);
        await WaitForAsync(() => Count(DashSerial, "dumpsys power") > before);
        await SettleAsync(); // the tick finishes and re-arms
    }

    private int Logged(LogLevel level, string fragment) =>
        _log.Entries.Count(e => e.Level == level && e.Message.Contains(fragment, StringComparison.Ordinal));

    [Fact]
    public async Task ALockedDeviceIsNeitherRelaunchedNorForceStoppedAndIsReportedOnce()
    {
        _options.Modes["dash"].Keep[2].Launch!.ForceStop = true;
        _dash.FocusedComponent = "NotificationShade"; // PIN lock screen
        var sup = Supervisor();

        var status = await sup.StartAsync("dash", Lease.Infinite, Bounded);

        Assert.False(status.Devices["dash"].Satisfied);
        Assert.Contains("locked", status.Devices["dash"].LastError);
        for (var i = 0; i < 3; i++) await TickAsync();
        Assert.DoesNotContain(Mutations(DashSerial), c => c.StartsWith("shell am", StringComparison.Ordinal));
        Assert.Empty(_dash.ForceStopped);
        Assert.Contains("locked", sup.GetStatus("dash")!.Devices["dash"].LastError);
        Assert.Equal(1, Logged(LogLevel.Warning, "locked"));
        Assert.Equal(3, Logged(LogLevel.Debug, "locked"));

        // Unlocked, and the app comes to the front: the error clears and the recovery is logged once.
        _dash.FocusedComponent = AppComponent;
        await TickAsync();
        var d = sup.GetStatus("dash")!.Devices["dash"];
        Assert.True(d.Satisfied);
        Assert.Null(d.LastError);
        await TickAsync();
        Assert.Equal(1, Logged(LogLevel.Information, "satisfied again"));
        Assert.Equal(1, Logged(LogLevel.Warning, "locked"));
    }

    [Fact]
    public async Task AChangedFailureIsWarnedAgain()
    {
        _dash.FocusedComponent = "NotificationShade";
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _dash.OnShell(a => a.Contains("KEYCODE_WAKEUP"), new ShellResult(0, "", "")); // wake now has no effect
        _dash.Wakefulness = FakeWakefulness.Dozing;

        await TickAsync();

        Assert.Equal(1, Logged(LogLevel.Warning, "locked"));
        Assert.Equal(1, Logged(LogLevel.Warning, "state 'awake' did not hold"));
    }

    // ---- Hung device commands -----------------------------------------------------------------------------------

    private static readonly TimeSpan StepTimeout = TimeSpan.FromSeconds(60);

    // Holds the first shell call on the device matching the fragment until the call's token is cancelled.
    private static TaskCompletionSource Hang(FakeDevice device, string fragment)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        device.BeforeShell = async (argv, ct) =>
        {
            if (!string.Join(' ', argv).Contains(fragment, StringComparison.Ordinal) || Interlocked.Exchange(ref armed, 0) == 0)
                return;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        return entered;
    }

    [Fact]
    public async Task AHungEndActionTimesOutAndTheStopStillCompletes()
    {
        _options.Modes["pair"].End = [new ActionEntry { Action = "sleep" }];
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        var entered = Hang(_dash, "KEYCODE_SLEEP");

        var stop = sup.StopAsync("pair", Bounded);
        await entered.Task.WaitAsync(Bounded);
        await WaitForAsync(() => SleepCount(SideSerial) == 1); // the other device is not held up
        _time.Advance(StepTimeout - TimeSpan.FromSeconds(1));
        await SettleAsync();
        Assert.False(stop.IsCompleted);

        _time.Advance(TimeSpan.FromSeconds(1));
        await stop.WaitAsync(Bounded);

        var status = sup.GetStatus("pair")!;
        Assert.False(status.Active);
        Assert.Contains("timed out after 60s", status.Devices["dash"].LastError);
        Assert.Null(status.Devices["side"].LastError);
        Assert.Empty(_store.Load().ActiveModes);
        Assert.False(sup.TryGetOwner(DashSerial, out _));

        // The device's lane is free again: the mode can start and stop normally.
        _dash.BeforeShell = null;
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        await sup.StopAsync("pair", Bounded);
        Assert.Equal(2, SleepCount(DashSerial));
    }

    [Fact]
    public async Task AHungCheckTimesOutAndEnforcementCarriesOn()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        var entered = Hang(_dash, "dumpsys power");

        _time.Advance(Interval); // this tick's check of dash never returns
        await entered.Task.WaitAsync(Bounded);
        _time.Advance(StepTimeout);
        await WaitForAsync(() => sup.GetStatus("pair")!.Devices["dash"].LastError?.Contains("timed out") == true);
        Assert.False(sup.GetStatus("pair")!.Devices["dash"].Satisfied);

        // The tick finished, so the next one runs for both devices.
        await SettleAsync();
        _side.FocusedComponent = HomeComponent;
        _dash.FocusedComponent = HomeComponent;
        _time.Advance(Interval);
        await WaitForAsync(() => _side.FocusedComponent == AppComponent);
        await WaitForAsync(() => sup.GetStatus("pair")!.Devices["dash"].Satisfied);
        Assert.Null(sup.GetStatus("pair")!.Devices["dash"].LastError);
    }

    [Fact]
    public async Task AHungNamedActionTimesOutAsAFailure()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        var entered = Hang(_phone, "KEYCODE_DPAD_RIGHT");

        var action = sup.RunNamedActionAsync("teleprompter", "next", Bounded);
        await entered.Task.WaitAsync(Bounded);
        _time.Advance(StepTimeout);

        var ex = await Assert.ThrowsAsync<TimeoutException>(() => action.WaitAsync(Bounded));
        Assert.Contains("timed out after 60s", ex.Message);
        await sup.StopAsync("teleprompter", Bounded); // the lane is free
    }

    [Fact]
    public async Task ShutdownDuringAHungCommandIsACancellationNotATimeout()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        var entered = Hang(_dash, "dumpsys power");
        var recheck = sup.RecheckAsync(DashSerial, Bounded);
        await entered.Task.WaitAsync(Bounded);

        sup.Dispose();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => recheck);
        Assert.DoesNotContain(_log.Entries, e => e.Message.Contains("timed out"));
    }

    // ---- Wall-clock expiry (suspend) ----------------------------------------------------------------------------

    [Fact]
    public async Task ALeaseThatPassedDuringSuspendEndsAtTheNextTickWithoutApplyingKeepStates()
    {
        var clock = new SkewedTimeProvider(_time);
        var sup = Supervisor(clock);
        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(30), clock), Bounded);
        _time.Advance(TimeSpan.FromMinutes(10)); // ten minutes of the lease pass normally
        await SettleAsync();
        Assert.True(sup.GetStatus("dash")!.Active);

        // The PC suspends: the wall clock moves ten hours, the monotonic timers do not.
        clock.Skew = TimeSpan.FromHours(10);
        _dash.Wakefulness = FakeWakefulness.Dozing;
        _dash.FocusedComponent = HomeComponent;
        _server.Clear();
        _time.Advance(Interval); // the next enforcement tick

        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
        Assert.Equal([Sleep], Mutations(DashSerial)); // end actions only: nothing woken or launched
        Assert.Empty(_store.Load().ActiveModes);
        Assert.Contains(_log.Entries, e => e.Message.Contains("lease expired"));
    }

    [Fact]
    public async Task ALeaseThatPassedDuringSuspendEndsWhenTheDeviceReconnects()
    {
        _options.Modes["dash"].CheckInterval = "1h";
        var clock = new SkewedTimeProvider(_time);
        var sup = Supervisor(clock);
        await sup.ResumeAsync(Bounded);
        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(30), clock), Bounded);
        await DisconnectAsync(DashSerial);

        clock.Skew = TimeSpan.FromHours(10);
        _dash.Wakefulness = FakeWakefulness.Dozing;
        _dash.FocusedComponent = HomeComponent;
        _server.Clear();
        await ReconnectAsync(DashSerial); // USB re-enumerates after resume

        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
        Assert.Equal([Sleep], Mutations(DashSerial));
        Assert.Empty(_dash.Reverses);
        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task ARecheckOfAModeWhoseLeasePassedDuringSuspendEndsItOnce()
    {
        _options.Modes["dash"].CheckInterval = "1h";
        var clock = new SkewedTimeProvider(_time);
        var sup = Supervisor(clock);
        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(30), clock), Bounded);
        clock.Skew = TimeSpan.FromHours(10);
        _server.Clear();

        await Task.WhenAll(Enumerable.Range(0, 5).Select(_ => sup.RecheckAsync(DashSerial, Bounded)));

        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
        await SettleAsync();
        Assert.Equal([Sleep], Mutations(DashSerial));
    }

    // The wall clock (GetUtcNow) can be moved ahead of the inner fake clock without firing any timer, as across a
    // suspend: .NET timers run on the monotonic clock, which does not advance while the machine sleeps.
    private sealed class SkewedTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private long _skewTicks;

        public TimeSpan Skew
        {
            get => TimeSpan.FromTicks(Interlocked.Read(ref _skewTicks));
            set => Interlocked.Exchange(ref _skewTicks, value.Ticks);
        }

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow() + Skew;

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    // Runs a callback once, on the next GetUtcNow call, then behaves as the inner provider.
    private sealed class HookedTimeProvider(TimeProvider inner) : TimeProvider
    {
        public Action? BeforeNextGetUtcNow;

        public override DateTimeOffset GetUtcNow()
        {
            Interlocked.Exchange(ref BeforeNextGetUtcNow, null)?.Invoke();
            return inner.GetUtcNow();
        }

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period) =>
            inner.CreateTimer(callback, state, dueTime, period);
    }

    // ---- Named actions (fixes) ----------------------------------------------------------------------------------

    [Fact]
    public async Task NamedActionQueuedBeforeAStopCompletesBeforeTheEndActions()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _server.Clear();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = _queue.RunAsync(DashSerial, async _ => { await hold.Task; return 0; }, Bounded);

        var action = sup.RunNamedActionAsync("dash", "next", Bounded);
        var stop = sup.StopAsync("dash", Bounded);
        hold.SetResult();
        await blocker;
        await stop;
        await action;

        var mutations = Mutations(DashSerial);
        Assert.True(mutations.IndexOf("shell input keyevent KEYCODE_DPAD_RIGHT") < mutations.IndexOf(Sleep));
    }

    [Fact]
    public async Task NamedActionRacingAStopIsRejectedOnceTheEndHasBegun()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _server.Clear();
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var blocker = _queue.RunAsync(DashSerial, async _ => { await hold.Task; return 0; }, Bounded);

        var stop = sup.StopAsync("dash", Bounded); // queues its end actions behind the blocker
        var action = sup.RunNamedActionAsync("dash", "next", Bounded);
        hold.SetResult();
        await blocker;
        await stop;

        await Assert.ThrowsAsync<ModeNotActiveException>(() => action);
        Assert.DoesNotContain("shell input keyevent KEYCODE_DPAD_RIGHT", Mutations(DashSerial));
        Assert.Equal([Sleep], Mutations(DashSerial));
    }

    [Fact]
    public async Task NamedActionSurfacesEveryDeviceFailure()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        _dash.OnShell(a => a.Contains("KEYCODE_DPAD_RIGHT"), new ShellResult(1, "", "dash says no"));
        _side.OnShell(a => a.Contains("KEYCODE_DPAD_RIGHT"), new ShellResult(1, "", "side says no"));

        var ex = await Assert.ThrowsAsync<AggregateException>(() => sup.RunNamedActionAsync("pair", "next", Bounded));

        Assert.Equal(2, ex.InnerExceptions.Count);
        Assert.All(ex.InnerExceptions, e => Assert.IsType<DeviceOperationException>(e));
        Assert.Contains(ex.InnerExceptions, e => e.Message.Contains("dash says no"));
        Assert.Contains(ex.InnerExceptions, e => e.Message.Contains("side says no"));
    }

    [Fact]
    public async Task NamedActionWithOneFailingDeviceThrowsThatFailure()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        _dash.OnShell(a => a.Contains("KEYCODE_DPAD_RIGHT"), new ShellResult(1, "", "dash says no"));

        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => sup.RunNamedActionAsync("pair", "next", Bounded));

        Assert.Contains("dash says no", ex.Message);
        Assert.Contains("shell input keyevent KEYCODE_DPAD_RIGHT", Mutations(SideSerial));
    }
}
