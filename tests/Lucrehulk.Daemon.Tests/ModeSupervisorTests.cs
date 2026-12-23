using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

public sealed partial class ModeSupervisorTests : IDisposable
{
    private const string DashSerial = "DASH1";
    private const string PhoneSerial = "PHONE1";
    private const string SideSerial = "SIDE1";
    private const string AppComponent = "com.example.app/.Main";

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lucrehulk-ms-" + Guid.NewGuid().ToString("N"));
    private readonly FakeAdbServer _fake = new();
    private readonly RecordingServer _server;
    private readonly FakeTracker _tracker = new();
    private readonly FakeTimeProvider _time = new();
    private readonly LimitedTimeProvider _clock;
    private readonly LucrehulkOptions _options = Options();
    private readonly FakeDevice _dash;
    private readonly FakeDevice _phone;
    private readonly FakeDevice _side;
    private readonly ListLogger _log = new();
    private StateStore _store = null!;
    private PersistedState _state = null!;
    private DeviceQueue _queue = null!;
    private ModeSupervisor? _supervisor;

    public ModeSupervisorTests()
    {
        _server = new RecordingServer(_fake);
        _clock = new LimitedTimeProvider(_time);
        _dash = AddDevice(DashSerial);
        _phone = AddDevice(PhoneSerial);
        _side = AddDevice(SideSerial);
    }

    public void Dispose()
    {
        _supervisor?.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    private FakeDevice AddDevice(string serial)
    {
        var d = _fake.AddDevice(serial);
        d.AddKnownComponent(AppComponent);
        d.Wakefulness = FakeWakefulness.Dozing;
        _tracker.Set(serial, DeviceConnection.Online);
        return d;
    }

    private static LucrehulkOptions Options() => new()
    {
        Devices =
        {
            ["dash"] = new DeviceOptions { Serial = DashSerial },
            ["phone"] = new DeviceOptions { Serial = PhoneSerial },
            ["side"] = new DeviceOptions { Serial = SideSerial },
        },
        Modes =
        {
            ["dash"] = new ModeOptions
            {
                Devices = ["dash"],
                Keep =
                [
                    new StateEntry { State = "awake" },
                    new StateEntry { State = "reverse", Ports = ["tcp:8888"] },
                    new StateEntry { State = "foreground", Launch = new LaunchOptions { Component = AppComponent } },
                ],
                End = [new ActionEntry { Action = "sleep" }],
                Actions = { ["next"] = new ActionEntry { Key = "KEYCODE_DPAD_RIGHT" } },
            },
            ["teleprompter"] = new ModeOptions
            {
                Devices = ["phone"],
                Keep = [new StateEntry { State = "awake" }],
                Actions = { ["next"] = new ActionEntry { Key = "KEYCODE_DPAD_RIGHT" } },
            },
            ["rival"] = new ModeOptions
            {
                Devices = ["side", "dash"],
                Keep = [new StateEntry { State = "awake" }],
            },
            ["pair"] = new ModeOptions
            {
                Devices = ["dash", "side"],
                Keep =
                [
                    new StateEntry { State = "awake" },
                    new StateEntry { State = "foreground", Launch = new LaunchOptions { Component = AppComponent } },
                    new StateEntry { State = "reverse", Ports = ["tcp:8888"] },
                ],
                Actions = { ["next"] = new ActionEntry { Key = "KEYCODE_DPAD_RIGHT" } },
            },
            ["settings"] = new ModeOptions
            {
                Devices = ["side"],
                Keep =
                [
                    new StateEntry { State = "setting", Namespace = "system", Key = "alpha", Value = "1" },
                    new StateEntry { State = "setting", Namespace = "system", Key = "beta", Value = "2" },
                ],
                End =
                [
                    new ActionEntry { Action = "sleep" },
                    new ActionEntry { Action = "key", Key = "KEYCODE_HOME" },
                ],
            },
        },
    };

    // Every supervisor sees the fake clock through LimitedTimeProvider, which enforces the real timer due-time limit.
    private ModeSupervisor Supervisor(TimeProvider? time = null)
    {
        _store = new StateStore(_dir);
        _state = _store.Load();
        _queue = new DeviceQueue();
        return _supervisor = new ModeSupervisor(_options, _server, _tracker, new DeviceOps(), _queue,
            _store, _state, time ?? _clock, _log);
    }

    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var ct = Bounded;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1, ct);
        }
    }

    // Commands that change a device, in the order they were sent (reads such as dumpsys and list are left out).
    private List<string> Mutations(string serial) =>
        [.. _server.Calls(serial).Where(c => c.StartsWith("reverse-add", StringComparison.Ordinal)
            || c.StartsWith("forward-add", StringComparison.Ordinal)
            || c.StartsWith("shell input", StringComparison.Ordinal)
            || c.StartsWith("shell am", StringComparison.Ordinal)
            || c.StartsWith("shell settings put", StringComparison.Ordinal)
            || c.StartsWith("shell settings delete", StringComparison.Ordinal))];

    [Fact]
    public async Task StartAppliesStatesInListOrderAndDeviceEndsSatisfied()
    {
        var sup = Supervisor();

        var status = await sup.StartAsync("dash", Lease.Infinite, Bounded);

        Assert.Equal(
            ["shell input keyevent KEYCODE_WAKEUP", "reverse-add tcp:8888 tcp:8888", $"shell am start -n {AppComponent}"],
            Mutations(DashSerial));
        Assert.True(status.Active);
        Assert.Null(status.LeaseExpiresAt);
        var device = Assert.Single(status.Devices);
        Assert.Equal("dash", device.Key);
        Assert.Equal(new("dash", DeviceConnection.Online, true, null), device.Value);
        var again = sup.GetStatus("dash")!;
        Assert.Equal(status with { Devices = again.Devices }, again);
        Assert.Equal(status.Devices, again.Devices);
    }

    [Fact]
    public async Task EachStateIsReadBackAfterApply()
    {
        var sup = Supervisor();
        // The wake key is accepted but has no effect, so the awake read-back fails.
        _dash.OnShell(a => a.Contains("KEYCODE_WAKEUP"), new ShellResult(0, "", ""));

        var status = await sup.StartAsync("dash", Lease.Infinite, Bounded);

        var d = status.Devices["dash"];
        Assert.False(d.Satisfied);
        Assert.Contains("awake", d.LastError);
        Assert.Equal(["shell input keyevent KEYCODE_WAKEUP"], Mutations(DashSerial)); // later states not attempted
    }

    [Fact]
    public async Task SecondStartRenewsLeaseAndAppliesNothingTwice()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(5), _time), Bounded);
        var before = _server.Calls(DashSerial).Count;

        var renewed = Lease.For(TimeSpan.FromMinutes(30), _time);
        var status = await sup.StartAsync("dash", renewed, Bounded);

        Assert.Equal(before, _server.Calls(DashSerial).Count);
        Assert.Equal(renewed.ExpiresAt, status.LeaseExpiresAt);
        Assert.Equal(renewed, Assert.Single(_store.Load().ActiveModes).Lease);

        // The renewed lease replaced the old timer: passing the first expiry does not end the mode.
        _time.Advance(TimeSpan.FromMinutes(6));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(sup.GetStatus("dash")!.Active);
        _time.Advance(TimeSpan.FromMinutes(25));
        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task RenewalWithAShorterLeaseWins()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);

        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(1), _time), Bounded);
        _time.Advance(TimeSpan.FromMinutes(1));

        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task LeaseExpiryEndsTheModeExactlyLikeStop()
    {
        _options.Modes["dash"].CheckInterval = "1h"; // keep enforcement reads out of the compared call sequences
        var stopped = Supervisor();
        await stopped.StartAsync("dash", Lease.Infinite, Bounded);
        var startCalls = _server.Calls(DashSerial).Count;
        await stopped.StopAsync("dash", Bounded);
        var stopSequence = _server.Calls(DashSerial).Skip(startCalls).ToList();
        stopped.Dispose();

        _server.Clear();
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.For(TimeSpan.FromMinutes(5), _time), Bounded);
        startCalls = _server.Calls(DashSerial).Count;

        _time.Advance(TimeSpan.FromMinutes(4));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(sup.GetStatus("dash")!.Active);
        _time.Advance(TimeSpan.FromMinutes(1));
        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);

        Assert.Equal(stopSequence, _server.Calls(DashSerial).Skip(startCalls).ToList());
        Assert.Contains("shell input keyevent KEYCODE_SLEEP", stopSequence);
        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task InfiniteLeaseNeverExpires()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);

        _time.Advance(TimeSpan.FromDays(3650));
        await Task.Delay(20, TestContext.Current.CancellationToken);

        Assert.True(sup.GetStatus("dash")!.Active);
        Assert.DoesNotContain("shell input keyevent KEYCODE_SLEEP", Mutations(DashSerial));
    }

    [Fact]
    public async Task StopOnInactiveModeIsANoOp()
    {
        var sup = Supervisor();

        await sup.StopAsync("dash", Bounded);

        Assert.Empty(_server.Calls(DashSerial));
        Assert.False(File.Exists(Path.Combine(_dir, "state.json")));
        Assert.False(sup.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task StopClosesTheAppThenSleepsWhenTheEndActionsSayClosePackageThenSleep()
    {
        _options.Modes["dash"].End =
        [
            new ActionEntry { Action = "close", Package = "com.example.app" },
            new ActionEntry { Action = "sleep" },
        ];
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        var started = Mutations(DashSerial).Count;

        await sup.StopAsync("dash", Bounded);

        var ended = Mutations(DashSerial).Skip(started).ToList();
        Assert.Equal(["shell input keyevent KEYCODE_HOME", "shell am kill com.example.app", "shell input keyevent KEYCODE_SLEEP"], ended);
        Assert.DoesNotContain("com.example.app", _dash.RunningPackages);
    }

    [Fact]
    public async Task StopForceStopsWithoutHomeWhenTheCloseEndActionSaysNow()
    {
        _options.Modes["dash"].End = [new ActionEntry { Action = "close", Package = "com.example.app", Now = true }];
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        var started = Mutations(DashSerial).Count;

        await sup.StopAsync("dash", Bounded);

        Assert.Equal(["shell am force-stop com.example.app"], Mutations(DashSerial).Skip(started).ToList());
        Assert.Contains("com.example.app", _dash.ForceStopped);
    }

    [Fact]
    public async Task StopRunsEndActionsAndMarksInactive()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);

        await sup.StopAsync("dash", Bounded);

        Assert.Equal("shell input keyevent KEYCODE_SLEEP", Mutations(DashSerial)[^1]);
        var status = sup.GetStatus("dash")!;
        Assert.False(status.Active);
        Assert.Null(status.LeaseExpiresAt);
        Assert.False(sup.TryGetOwner(DashSerial, out _));
    }

    [Fact]
    public async Task StopRunsEndActionsBeforeRevertsAndContinuesAfterFailures()
    {
        var sup = Supervisor();
        _side.SetSetting("system", "beta", "5");
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        Assert.True(sup.GetStatus("settings")!.Devices["side"].Satisfied);
        _server.Clear();
        // The first end action fails, and so does the first revert (alpha was unset, so revert deletes it).
        _side.OnShell(a => a.Contains("KEYCODE_SLEEP"), new ShellResult(1, "", "boom"));
        _side.OnShell(a => a is ["settings", "delete", "system", "alpha"], new ShellResult(1, "", "denied"));

        await sup.StopAsync("settings", Bounded);

        Assert.Equal(
        [
            "shell input keyevent KEYCODE_SLEEP",
            "shell input keyevent KEYCODE_HOME",
            "shell settings delete system alpha",
            "shell settings put system beta 5",
        ], Mutations(SideSerial));
        Assert.Equal("5", _side.GetSetting("system", "beta"));
        var status = sup.GetStatus("settings")!;
        Assert.False(status.Active);
        Assert.Contains("sleep", status.Devices["side"].LastError);
        Assert.Contains("setting", status.Devices["side"].LastError);
        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task StopToleratesAnUnrecognisedSavedRecord()
    {
        var sup = Supervisor();
        await sup.StartAsync("settings", Lease.Infinite, Bounded);
        // The record is corrupted out of band (the supervisor is idle, so no lock is needed here).
        var i = _state.SavedSettings.FindIndex(s => s.Key == "system/alpha");
        _state.SavedSettings[i] = _state.SavedSettings[i] with { Value = "garbage" };
        _server.Clear();

        await sup.StopAsync("settings", Bounded);

        // alpha is not reverted; beta (originally unset) still is.
        Assert.Equal("shell settings delete system beta", Mutations(SideSerial)[^1]);
        Assert.DoesNotContain(Mutations(SideSerial), m => m.Contains("alpha"));
        Assert.Null(_side.GetSetting("system", "beta"));
        var status = sup.GetStatus("settings")!;
        Assert.False(status.Active);
        Assert.Contains("setting", status.Devices["side"].LastError);
    }

    [Fact]
    public async Task NamedActionSendsTheConfiguredKey()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        _server.Clear();

        await sup.RunNamedActionAsync("teleprompter", "next", Bounded);

        Assert.Equal(["shell input keyevent KEYCODE_DPAD_RIGHT"], Mutations(PhoneSerial));
    }

    [Fact]
    public async Task NamedActionWithNoOnlineDeviceIsUnavailable()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);
        _tracker.Set(PhoneSerial, DeviceConnection.Offline);
        _server.Clear();

        var ex = await Assert.ThrowsAsync<AdbDeviceUnavailableException>(() => sup.RunNamedActionAsync("teleprompter", "next", Bounded));

        Assert.Contains("'teleprompter'", ex.Message);
        Assert.Empty(_server.Calls(PhoneSerial));
    }

    [Fact]
    public async Task NamedActionWithSomeDevicesOnlineRunsOnThose()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        _tracker.Set(DashSerial, DeviceConnection.Offline);
        _server.Clear();

        await sup.RunNamedActionAsync("pair", "next", Bounded);

        Assert.Empty(_server.Calls(DashSerial));
        Assert.Equal(["shell input keyevent KEYCODE_DPAD_RIGHT"], Mutations(SideSerial));
    }

    [Fact]
    public async Task UnknownNamedActionThrows()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);

        var ex = await Assert.ThrowsAsync<UnknownActionException>(() => sup.RunNamedActionAsync("teleprompter", "nope", Bounded));
        Assert.Contains("nope", ex.Message);
    }

    [Fact]
    public async Task NamedActionOnInactiveModeThrows()
    {
        var sup = Supervisor();

        await Assert.ThrowsAsync<ModeNotActiveException>(() => sup.RunNamedActionAsync("teleprompter", "next", Bounded));
        Assert.Empty(_server.Calls(PhoneSerial));
    }

    [Fact]
    public async Task StartingAModeOnAnOwnedDeviceThrowsAndChangesNothing()
    {
        var sup = Supervisor();
        await sup.StartAsync("dash", Lease.Infinite, Bounded);
        _server.Clear();

        var ex = await Assert.ThrowsAsync<ModeConflictException>(() => sup.StartAsync("rival", Lease.Infinite, Bounded));

        Assert.Equal("rival", ex.Mode);
        Assert.Equal("dash", ex.Owner);
        Assert.Contains("dash", ex.Message);
        Assert.Empty(_server.Calls(SideSerial));
        Assert.Empty(_server.Calls(DashSerial));
        Assert.False(sup.GetStatus("rival")!.Active);
        Assert.Equal(["dash"], _store.Load().ActiveModes.Select(m => m.Mode));
        Assert.True(sup.TryGetOwner(DashSerial, out var owner));
        Assert.Equal("dash", owner);
        Assert.False(sup.TryGetOwner(SideSerial, out _));
    }

    [Fact]
    public async Task ModeOnAnOfflineDeviceStartsActiveUnsatisfiedWithNoCommands()
    {
        _tracker.Set(DashSerial, DeviceConnection.Offline);
        var sup = Supervisor();

        var status = await sup.StartAsync("dash", Lease.Infinite, Bounded);

        Assert.True(status.Active);
        Assert.Equal(new("dash", DeviceConnection.Offline, false, null), status.Devices["dash"]);
        Assert.Empty(_server.Calls(DashSerial));
        Assert.True(sup.TryGetOwner(DashSerial, out _));
    }

    [Fact]
    public async Task UnknownModeThrows()
    {
        var sup = Supervisor();

        var ex = await Assert.ThrowsAsync<UnknownModeException>(() => sup.StartAsync("nope", Lease.Infinite, Bounded));
        Assert.Contains("nope", ex.Message);
        await Assert.ThrowsAsync<UnknownModeException>(() => sup.StopAsync("nope", Bounded));
        await Assert.ThrowsAsync<UnknownModeException>(() => sup.RunNamedActionAsync("nope", "next", Bounded));
        await Assert.ThrowsAsync<UnknownModeException>(() => sup.ReleaseDeviceAsync("nope", DashSerial, Bounded));
        Assert.Null(sup.GetStatus("nope"));
    }

    [Fact]
    public async Task StateIsPersistedOnStartAndStop()
    {
        var sup = Supervisor();
        var lease = Lease.For(TimeSpan.FromMinutes(5), _time);

        await sup.StartAsync("dash", lease, Bounded);

        var active = Assert.Single(_store.Load().ActiveModes);
        Assert.Equal("dash", active.Mode);
        Assert.Equal(lease, active.Lease);
        Assert.Equal(_time.GetUtcNow(), active.StartedAt);

        await sup.StopAsync("dash", Bounded);

        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task OneDeviceFailingAStateDoesNotStopTheOther()
    {
        var sup = Supervisor();
        _dash.OnShell(a => a is ["am", "start", ..], new ShellResult(1, "", "no"));

        var status = await sup.StartAsync("pair", Lease.Infinite, Bounded);

        Assert.False(status.Devices["dash"].Satisfied);
        Assert.Contains("foreground", status.Devices["dash"].LastError);
        Assert.Empty(_dash.Reverses); // the sequence stops at the first failed state
        Assert.True(status.Devices["side"].Satisfied);
        Assert.Null(status.Devices["side"].LastError);
        Assert.Single(_side.Reverses);
    }

    [Fact]
    public async Task ReleaseRemovesOnlyThatDevice()
    {
        var sup = Supervisor();
        await sup.StartAsync("pair", Lease.Infinite, Bounded);
        _server.Clear();

        await sup.ReleaseDeviceAsync("pair", DashSerial, Bounded);

        var status = sup.GetStatus("pair")!;
        Assert.True(status.Active);
        Assert.Equal(["side"], status.Devices.Keys);
        Assert.False(sup.TryGetOwner(DashSerial, out _));
        Assert.True(sup.TryGetOwner(SideSerial, out _));
        Assert.Empty(_server.Calls(DashSerial));
        Assert.Equal([DashSerial], Assert.Single(_store.Load().ActiveModes).ReleasedSerials!);

        // Another mode may now take the released device.
        await sup.StartAsync("dash", Lease.Infinite, Bounded);

        await sup.ReleaseDeviceAsync("pair", SideSerial, Bounded);
        status = sup.GetStatus("pair")!;
        Assert.True(status.Active);
        Assert.Empty(status.Devices);

        await sup.StopAsync("pair", Bounded);
        Assert.DoesNotContain("shell input keyevent KEYCODE_SLEEP", Mutations(DashSerial));
    }

    [Fact]
    public async Task GetAllListsEveryConfiguredMode()
    {
        var sup = Supervisor();
        await sup.StartAsync("teleprompter", Lease.Infinite, Bounded);

        var all = sup.GetAll();

        Assert.Equal(_options.Modes.Keys.Order(), all.Select(s => s.Mode).Order());
        Assert.True(all.Single(s => s.Mode == "teleprompter").Active);
        Assert.All(all.Where(s => s.Mode != "teleprompter"), s => Assert.False(s.Active));
        var inactive = sup.GetStatus("pair")!;
        Assert.Equal(["dash", "side"], inactive.Devices.Keys.Order());
        Assert.All(inactive.Devices.Values, d => Assert.False(d.Satisfied));
    }

    [Fact]
    public async Task ConcurrentStartAndStopDoNotCorruptState()
    {
        var sup = Supervisor();
        string[] modes = ["dash", "rival", "pair", "teleprompter", "settings"];
        var tasks = new List<Task>();
        for (var i = 0; i < 200; i++)
        {
            var mode = modes[i % modes.Length];
            var start = i % 3 != 2;
            tasks.Add(Task.Run(async () =>
            {
                try
                {
                    if (start) await sup.StartAsync(mode, Lease.Infinite, Bounded);
                    else await sup.StopAsync(mode, Bounded);
                }
                catch (ModeConflictException)
                {
                }
            }, TestContext.Current.CancellationToken));
        }
        await Task.WhenAll(tasks);

        var active = sup.GetAll().Where(s => s.Active).Select(s => s.Mode).Order().ToList();
        Assert.Equal(active, _store.Load().ActiveModes.Select(m => m.Mode).Order());
        Assert.Equal(active, _state.ActiveModes.Select(m => m.Mode).Order());
        // No device is owned by two active modes.
        var owners = sup.GetAll().Where(s => s.Active).SelectMany(s => s.Devices.Keys).ToList();
        Assert.Equal(owners.Count, owners.Distinct().Count());

        foreach (var m in modes) await sup.StopAsync(m, Bounded);
        Assert.Empty(_store.Load().ActiveModes);
        Assert.All(sup.GetAll(), s => Assert.False(s.Active));
    }

    private int SleepCount(string serial) =>
        Mutations(serial).Count(m => m == "shell input keyevent KEYCODE_SLEEP");

    [Theory]
    [InlineData(60)]
    [InlineData(1000)]
    public async Task LongLeaseStartsAppliesAndExpiresExactlyAtExpiry(int days)
    {
        var sup = Supervisor();
        var lease = Lease.For(TimeSpan.FromDays(days), _time);

        var status = await sup.StartAsync("dash", lease, Bounded);

        Assert.True(status.Active);
        Assert.True(status.Devices["dash"].Satisfied);
        Assert.Equal(lease.ExpiresAt, status.LeaseExpiresAt);

        // Advance in chunks across the arm cap; every fire before expiry re-arms instead of ending the mode.
        var chunk = TimeSpan.FromDays(7);
        while (lease.ExpiresAt!.Value - _time.GetUtcNow() > chunk)
        {
            _time.Advance(chunk);
            await Task.Delay(1, TestContext.Current.CancellationToken);
            Assert.True(sup.GetStatus("dash")!.Active);
        }
        _time.Advance(lease.ExpiresAt.Value - _time.GetUtcNow() - TimeSpan.FromSeconds(1));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.True(sup.GetStatus("dash")!.Active);
        Assert.Equal(0, SleepCount(DashSerial));
        Assert.True(_clock.TimersCreated >= 3); // lease + enforcement timers, and the capped lease timer re-armed

        _time.Advance(TimeSpan.FromSeconds(1));
        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);

        Assert.Equal(1, SleepCount(DashSerial));
        Assert.Empty(_store.Load().ActiveModes);
        _time.Advance(TimeSpan.FromDays(60));
        await Task.Delay(20, TestContext.Current.CancellationToken);
        Assert.Equal(1, SleepCount(DashSerial));
    }

    [Fact]
    public async Task LongLeaseStartsWithTheSystemTimeProvider()
    {
        var sup = Supervisor(TimeProvider.System);

        var status = await sup.StartAsync("dash", Lease.For(TimeSpan.FromDays(60), TimeProvider.System), Bounded);

        Assert.True(status.Active);
        Assert.True(status.Devices["dash"].Satisfied);
    }

    [Fact]
    public async Task FailedArmOnStartChangesNothing()
    {
        var sup = Supervisor();
        _clock.FailNextTimer = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sup.StartAsync("dash", Lease.For(TimeSpan.FromDays(60), _time), Bounded));

        Assert.False(sup.GetStatus("dash")!.Active);
        Assert.False(sup.TryGetOwner(DashSerial, out _));
        Assert.Empty(_server.Calls(DashSerial));
        Assert.Empty(_state.ActiveModes);
        Assert.Empty(_store.Load().ActiveModes);
    }

    [Fact]
    public async Task FailedArmOnRenewalKeepsTheOldLeaseAndTimer()
    {
        var sup = Supervisor();
        var original = Lease.For(TimeSpan.FromMinutes(5), _time);
        await sup.StartAsync("dash", original, Bounded);
        _clock.FailNextTimer = true;

        await Assert.ThrowsAsync<InvalidOperationException>(
            () => sup.StartAsync("dash", Lease.For(TimeSpan.FromDays(60), _time), Bounded));

        Assert.Equal(original.ExpiresAt, sup.GetStatus("dash")!.LeaseExpiresAt);
        Assert.Equal(original, Assert.Single(_state.ActiveModes).Lease);
        Assert.Equal(original, Assert.Single(_store.Load().ActiveModes).Lease);
        _time.Advance(TimeSpan.FromMinutes(5));
        await WaitForAsync(() => !sup.GetStatus("dash")!.Active);
        Assert.Equal(1, SleepCount(DashSerial));
    }

    /// <summary>
    /// Wraps the fake clock and enforces the real <see cref="TimeProvider.System"/> timer limit (a due time or period
    /// above 4294967294 ms throws), which <see cref="FakeTimeProvider"/> does not. Can also fail the next timer.
    /// </summary>
    private sealed class LimitedTimeProvider(FakeTimeProvider inner) : TimeProvider
    {
        private const long MaxMilliseconds = 4294967294;
        private int _created;

        public bool FailNextTimer { get; set; }

        public int TimersCreated => Volatile.Read(ref _created);

        public override DateTimeOffset GetUtcNow() => inner.GetUtcNow();

        public override long GetTimestamp() => inner.GetTimestamp();

        public override long TimestampFrequency => inner.TimestampFrequency;

        public override TimeZoneInfo LocalTimeZone => inner.LocalTimeZone;

        public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
        {
            Check(dueTime, nameof(dueTime));
            Check(period, nameof(period));
            if (FailNextTimer)
            {
                FailNextTimer = false;
                throw new InvalidOperationException("simulated timer creation failure");
            }
            Interlocked.Increment(ref _created);
            return inner.CreateTimer(callback, state, dueTime, period);
        }

        private static void Check(TimeSpan value, string name)
        {
            var ms = (long)value.TotalMilliseconds;
            if (ms < -1 || ms > MaxMilliseconds)
                throw new ArgumentOutOfRangeException(name, ms, $"{name} must be less than or equal to '{MaxMilliseconds}'.");
        }
    }

    private sealed class FakeTracker : IDeviceTracker
    {
        private readonly Dictionary<string, DeviceConnection> _connections = [];
        private readonly List<Func<DeviceEvent, Task>> _handlers = [];

        public event Func<DeviceEvent, Task>? Changed
        {
            add { lock (_handlers) _handlers.Add(value!); }
            remove { lock (_handlers) _handlers.Remove(value!); }
        }

        public int HandlerCount
        {
            get { lock (_handlers) return _handlers.Count; }
        }

        public void Set(string serial, DeviceConnection c)
        {
            lock (_connections) _connections[serial] = c;
        }

        public DeviceConnection GetConnection(string serial)
        {
            lock (_connections) return _connections.GetValueOrDefault(serial, DeviceConnection.Offline);
        }

        /// <summary>Delivers an event to every handler in turn, as <see cref="DeviceTracker"/> does.</summary>
        public async Task RaiseAsync(string serial, DeviceEventKind kind)
        {
            List<Func<DeviceEvent, Task>> handlers;
            lock (_handlers) handlers = [.. _handlers];
            foreach (var h in handlers) await h(new DeviceEvent(serial, kind));
        }
    }

    private sealed class ListLogger : ILogger<ModeSupervisor>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        /// <summary>Runs (on the logging thread) after each entry is recorded; lets a test act at a precise point.</summary>
        public Action<string>? OnLog { get; set; }

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception);
            lock (_entries) _entries.Add((logLevel, message));
            OnLog?.Invoke(message);
        }
    }

    /// <summary>Records every device call, including the rule calls the fake device does not log as shell calls.</summary>
    private sealed class RecordingServer(FakeAdbServer inner) : IAdbServer
    {
        private readonly List<(string Serial, string Call)> _calls = [];

        public IReadOnlyList<string> Calls(string serial)
        {
            lock (_calls) return [.. _calls.Where(c => c.Serial == serial).Select(c => c.Call)];
        }

        public void Clear()
        {
            lock (_calls) _calls.Clear();
        }

        /// <summary>Awaited before each call is passed on (after it is recorded); lets a test hold a call.</summary>
        public Func<string, string, Task>? Gate { get; set; }

        private Task Record(string serial, string call)
        {
            lock (_calls) _calls.Add((serial, call));
            return Gate?.Invoke(serial, call) ?? Task.CompletedTask;
        }

        public Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct) => inner.ListDevicesAsync(ct);

        public Task<bool> IsReachableAsync(CancellationToken ct) => inner.IsReachableAsync(ct);

        public IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct) =>
            inner.TrackDevicesAsync(ct);

        public IAdbDevice GetDevice(string serial) => new Device(this, inner.GetDevice(serial));

        private sealed class Device(RecordingServer owner, IAdbDevice d) : IAdbDevice
        {
            public string Serial => d.Serial;

            public async Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct)
            {
                await owner.Record(Serial, "shell " + string.Join(' ', argv));
                return await d.ShellAsync(argv, ct);
            }

            public async Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct)
            {
                await owner.Record(Serial, "reverse-list");
                return await d.ListReversesAsync(ct);
            }

            public async Task AddReverseAsync(PortRule rule, CancellationToken ct)
            {
                await owner.Record(Serial, $"reverse-add {rule.Device} {rule.Host}");
                await d.AddReverseAsync(rule, ct);
            }

            public async Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct)
            {
                await owner.Record(Serial, "forward-list");
                return await d.ListForwardsAsync(ct);
            }

            public async Task AddForwardAsync(PortRule rule, CancellationToken ct)
            {
                await owner.Record(Serial, $"forward-add {rule.Device} {rule.Host}");
                await d.AddForwardAsync(rule, ct);
            }
        }
    }
}
