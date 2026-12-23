using System.Threading.Channels;
using Lucrehulk.Adb;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Daemon;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

public sealed class DeviceTrackerTests : IAsyncDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);

    private readonly FakeAdbServer _server = new();
    private readonly FakeTimeProvider _time = new();
    private readonly Channel<DeviceEvent> _events = Channel.CreateUnbounded<DeviceEvent>();
    private DeviceTracker? _tracker;

    private sealed class SpyServer(FakeAdbServer inner, FakeTimeProvider time) : IAdbServer
    {
        private int _probes, _subscriptions;
        public int ThrowTimeoutsRemaining;
        public List<DateTimeOffset> ProbeTimes { get; } = [];
        public int Probes => Volatile.Read(ref _probes);
        public int Subscriptions => Volatile.Read(ref _subscriptions);

        public Task<bool> IsReachableAsync(CancellationToken ct)
        {
            lock (ProbeTimes) ProbeTimes.Add(time.GetUtcNow());
            Interlocked.Increment(ref _probes);
            return inner.IsReachableAsync(ct);
        }

        public Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct) => inner.ListDevicesAsync(ct);

        public IAdbDevice GetDevice(string serial) => inner.GetDevice(serial);

        public IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct)
        {
            Interlocked.Increment(ref _subscriptions);
            if (Interlocked.Decrement(ref ThrowTimeoutsRemaining) >= 0)
                throw new TaskCanceledException("simulated adb timeout");
            return inner.TrackDevicesAsync(ct);
        }
    }

    private sealed class NoRunner : IProcessRunner
    {
        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct) => Task.FromResult(0);
    }

    private SpyServer? _spy;

    private async Task<DeviceTracker> StartAsync(TimeSpan? debounce = null, bool spy = false)
    {
        IAdbServer server = _server;
        if (spy) server = _spy = new SpyServer(_server, _time) { ThrowTimeoutsRemaining = 0 };
        var connector = new AdbServerConnector(server, new AdbOptions(), new NoRunner(), _time);
        _tracker = new DeviceTracker(server, connector, _time, debounce ?? Debounce);
        _tracker.Changed += e => { _events.Writer.TryWrite(e); return Task.CompletedTask; };
        await _tracker.StartAsync(CancellationToken.None);
        return _tracker;
    }

    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private async Task<DeviceEvent> NextAsync() => await _events.Reader.ReadAsync(Bounded);

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var ct = Bounded;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(1, ct);
        }
    }

    private async Task AdvanceUntilAsync(Func<bool> condition)
    {
        for (var i = 0; i < 120 && !condition(); i++)
        {
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(2);
        }
        Assert.True(condition());
    }

    public async ValueTask DisposeAsync()
    {
        if (_tracker is not null) await _tracker.StopAsync(CancellationToken.None);
        _tracker?.Dispose();
    }

    [Fact]
    public async Task Emits_Connected_for_a_device_that_comes_online()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync();

        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
        Assert.Equal(DeviceConnection.Online, tracker.GetConnection("S1"));
    }

    [Fact]
    public async Task Emits_Connected_when_a_device_appears_later()
    {
        await StartAsync();
        _server.AddDevice("S1");
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
    }

    [Fact]
    public async Task Disconnected_is_reported_only_after_the_debounce()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync();
        await NextAsync();

        _server.SetConnection("S1", DeviceConnection.Offline);
        await WaitForAsync(() => tracker.GetConnection("S1") == DeviceConnection.Offline);
        _time.Advance(TimeSpan.FromSeconds(2));
        await Task.Delay(50, TestContext.Current.CancellationToken); // let a (wrongly) early timer reach the channel
        Assert.False(_events.Reader.TryRead(out _));
        _server.AddDevice("MARK");
        Assert.Equal(new DeviceEvent("MARK", DeviceEventKind.Connected), await NextAsync());

        _time.Advance(TimeSpan.FromSeconds(1.5));
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Disconnected), await NextAsync());
    }

    [Fact]
    public async Task Blip_shorter_than_debounce_emits_no_Disconnected_but_a_fresh_Connected()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync();
        await NextAsync();

        _server.SetConnection("S1", DeviceConnection.Offline);
        await WaitForAsync(() => tracker.GetConnection("S1") == DeviceConnection.Offline);
        _time.Advance(TimeSpan.FromSeconds(1));
        _server.SetConnection("S1", DeviceConnection.Online);

        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());

        // The cancelled debounce must never fire: the next event is the marker device, not a Disconnected.
        _time.Advance(TimeSpan.FromSeconds(10));
        _server.AddDevice("MARK");
        Assert.Equal(new DeviceEvent("MARK", DeviceEventKind.Connected), await NextAsync());
    }

    [Fact]
    public async Task Device_returning_after_debounce_gets_Disconnected_then_Connected()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync();
        await NextAsync();

        _server.SetConnection("S1", DeviceConnection.Offline);
        await WaitForAsync(() => tracker.GetConnection("S1") == DeviceConnection.Offline);
        _time.Advance(Debounce);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Disconnected), await NextAsync());

        _server.SetConnection("S1", DeviceConnection.Online);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
    }

    [Theory]
    [InlineData(DeviceConnection.Unauthorized)]
    [InlineData(DeviceConnection.Offline)]
    public async Task Non_online_devices_never_produce_Connected_or_Disconnected(DeviceConnection state)
    {
        _server.AddDevice("BAD", state);
        var tracker = await StartAsync();
        await WaitForAsync(() => tracker.Snapshot().ContainsKey("BAD"));

        _time.Advance(TimeSpan.FromSeconds(30));
        _server.AddDevice("MARK");
        Assert.Equal(new DeviceEvent("MARK", DeviceEventKind.Connected), await NextAsync());
        Assert.Equal(state, tracker.GetConnection("BAD"));
    }

    [Fact]
    public async Task Unauthorized_device_that_becomes_online_is_Connected()
    {
        _server.AddDevice("S1", DeviceConnection.Unauthorized);
        await StartAsync();
        _server.SetConnection("S1", DeviceConnection.Online);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
    }

    [Fact]
    public async Task Unknown_serials_are_tracked_and_snapshot_is_a_copy()
    {
        _server.AddDevice("who-knows");
        var tracker = await StartAsync();
        await NextAsync();

        var snapshot = tracker.Snapshot();
        Assert.Equal(DeviceConnection.Online, snapshot["who-knows"]);
        Assert.Equal(DeviceConnection.Offline, tracker.GetConnection("never-seen"));

        _server.SetConnection("who-knows", DeviceConnection.Unauthorized);
        await WaitForAsync(() => tracker.GetConnection("who-knows") == DeviceConnection.Unauthorized);
        Assert.Equal(DeviceConnection.Online, snapshot["who-knows"]);
    }

    [Fact]
    public async Task Server_restart_resubscribes_with_backoff_and_reconnects_every_online_device()
    {
        _server.AddDevice("A");
        _server.AddDevice("B");
        _server.AddDevice("U", DeviceConnection.Unauthorized);
        await StartAsync(TimeSpan.FromHours(1), spy: true);
        await NextAsync();
        await NextAsync();
        var subscriptionsBefore = _spy!.Subscriptions;

        _server.Reachable = false;
        _server.RestartServer();
        var probesBefore = _spy.Probes;
        for (var i = 0; i < 100 && _spy.Probes == probesBefore; i++) // tracker noticed the drop and is probing
        {
            _time.Advance(TimeSpan.FromMilliseconds(100));
            await Task.Delay(2, TestContext.Current.CancellationToken);
        }
        Assert.True(_spy.Probes > probesBefore);

        for (var i = 0; i < 40; i++) { _time.Advance(TimeSpan.FromMilliseconds(100)); await Task.Delay(1, TestContext.Current.CancellationToken); }
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(_events.Reader.TryRead(out _)); // still down: nothing re-emitted
        Assert.Equal(subscriptionsBefore, _spy.Subscriptions); // never resubscribed while unreachable

        _server.Reachable = true;
        await AdvanceUntilAsync(() => _events.Reader.Count >= 2);

        var serials = new[] { await NextAsync(), await NextAsync() };
        Assert.All(serials, e => Assert.Equal(DeviceEventKind.Connected, e.Kind));
        Assert.Equal(["A", "B"], serials.Select(e => e.Serial).Order());
        Assert.True(_spy.Subscriptions > subscriptionsBefore);
    }

    [Fact]
    public async Task Reconnect_attempts_back_off_against_fake_time_while_server_is_down()
    {
        _server.Reachable = false;
        await StartAsync(spy: true);
        await WaitForAsync(() => _spy!.Probes >= 1);
        Assert.Equal(1, _spy!.Probes); // no time has passed: exactly the first attempt

        var start = _time.GetUtcNow();
        for (var i = 0; i < 600; i++) { _time.Advance(TimeSpan.FromMilliseconds(100)); await Task.Delay(1, TestContext.Current.CancellationToken); }
        await Task.Delay(50, TestContext.Current.CancellationToken);

        DateTimeOffset[] times;
        lock (_spy.ProbeTimes) times = [.. _spy.ProbeTimes];
        var inFirstHalf = times.Count(t => t - start < TimeSpan.FromSeconds(30));
        var inSecondHalf = times.Count(t => t - start >= TimeSpan.FromSeconds(30));
        Assert.InRange(times.Length, 3, 15); // zero/fixed-1s backoff would be hundreds/60
        Assert.True(inSecondHalf < inFirstHalf, $"gaps should grow: {inFirstHalf} then {inSecondHalf}");
    }

    [Fact]
    public async Task Timeout_style_cancellation_from_the_server_is_retried_not_fatal()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync(spy: true);
        await tracker.StopAsync(CancellationToken.None);
        tracker.Dispose();
        _spy!.ThrowTimeoutsRemaining = 2;

        var connector = new AdbServerConnector(_spy, new AdbOptions(), new NoRunner(), _time);
        _tracker = new DeviceTracker(_spy, connector, _time, Debounce);
        _tracker.Changed += e => { _events.Writer.TryWrite(e); return Task.CompletedTask; };
        await _tracker.StartAsync(CancellationToken.None);

        await AdvanceUntilAsync(() => _events.Reader.Count >= 1);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
        Assert.Null(_tracker.ExecuteTask!.Exception);
        Assert.False(_tracker.ExecuteTask.IsCompleted);
    }

    // ---- Initial snapshot ---------------------------------------------------------------------------------------

    [Fact]
    public async Task Initial_snapshot_wait_completes_once_the_first_list_is_applied()
    {
        _server.AddDevice("S1");
        var tracker = await StartAsync();

        Assert.True(await tracker.WaitForInitialSnapshotAsync(TimeSpan.FromSeconds(10), Bounded));
        Assert.Equal(DeviceConnection.Online, tracker.GetConnection("S1"));
        // Already delivered: later waits return straight away, even with no time left.
        Assert.True(await tracker.WaitForInitialSnapshotAsync(TimeSpan.Zero, Bounded));
    }

    [Fact]
    public async Task Initial_snapshot_wait_counts_an_empty_device_list()
    {
        var tracker = await StartAsync();

        Assert.True(await tracker.WaitForInitialSnapshotAsync(TimeSpan.FromSeconds(10), Bounded));
    }

    [Fact]
    public async Task Initial_snapshot_wait_times_out_on_the_time_provider_while_the_server_is_down_then_recovers()
    {
        _server.AddDevice("S1");
        _server.Reachable = false;
        var tracker = await StartAsync();

        var wait = tracker.WaitForInitialSnapshotAsync(TimeSpan.FromSeconds(10), Bounded);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        Assert.False(wait.IsCompleted); // no fake time has passed
        _time.Advance(TimeSpan.FromSeconds(10));
        Assert.False(await wait.WaitAsync(Bounded)); // the unreachable path's empty list is not a snapshot

        _server.Reachable = true;
        var later = tracker.WaitForInitialSnapshotAsync(TimeSpan.FromMinutes(10), Bounded);
        await AdvanceUntilAsync(() => later.IsCompleted);
        Assert.True(await later);
        Assert.Equal(DeviceConnection.Online, tracker.GetConnection("S1"));
    }

    [Fact]
    public async Task Initial_snapshot_wait_honours_cancellation()
    {
        _server.Reachable = false;
        var tracker = await StartAsync();
        using var cts = new CancellationTokenSource();

        var wait = tracker.WaitForInitialSnapshotAsync(TimeSpan.FromSeconds(10), cts.Token);
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    // ---- start_command failures in the log ----------------------------------------------------------------------

    private sealed class ScriptedRunner(Func<int> exit) : IProcessRunner
    {
        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct) => Task.FromResult(exit());
    }

    private sealed class ListLogger : ILogger<DeviceTracker>
    {
        private readonly List<(LogLevel Level, string Message)> _entries = [];

        public IReadOnlyList<(LogLevel Level, string Message)> Entries
        {
            get { lock (_entries) return [.. _entries]; }
        }

        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => true;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            lock (_entries) _entries.Add((logLevel, formatter(state, exception)));
        }
    }

    private async Task<ListLogger> StartWithCommandAsync(string[] command, Func<int> exit)
    {
        var log = new ListLogger();
        var connector = new AdbServerConnector(_server, new AdbOptions { StartCommand = command }, new ScriptedRunner(exit), _time);
        _tracker = new DeviceTracker(_server, connector, _time, Debounce, log);
        _tracker.Changed += e => { _events.Writer.TryWrite(e); return Task.CompletedTask; };
        await _tracker.StartAsync(CancellationToken.None);
        return log;
    }

    private static bool Warned(ListLogger log, string fragment) =>
        log.Entries.Any(e => e.Level == LogLevel.Warning && e.Message.Contains(fragment, StringComparison.Ordinal));

    [Theory]
    [InlineData(new[] { "adb", "kill-server" }, 0, "kill-server")]
    [InlineData(new[] { "adb", "start-server" }, 1, "start_command failed (exit code 1)")]
    [InlineData(new[] { "no-such-adb", "start-server" }, ProcessRunner.StartFailed, "could not be started")]
    public async Task Start_command_failures_are_logged_with_their_reason(string[] command, int exit, string reason)
    {
        _server.Reachable = false;
        var log = await StartWithCommandAsync(command, () => exit);

        await AdvanceUntilAsync(() => Warned(log, reason));
        Assert.True(Warned(log, "adb server is not reachable"));
    }

    [Fact]
    public async Task A_start_command_that_never_exits_is_reported_and_tracking_proceeds_once_the_server_answers()
    {
        _server.AddDevice("S1");
        _server.Reachable = false;
        var log = await StartWithCommandAsync(["adb", "nodaemon", "server"], () => ProcessRunner.StillRunning);

        await AdvanceUntilAsync(() => Warned(log, "did not exit within 30s"));
        Assert.True(Warned(log, "in the background"));

        _server.Reachable = true;
        await AdvanceUntilAsync(() => _events.Reader.Count >= 1);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
    }

    [Fact]
    public async Task A_start_command_still_running_when_the_server_comes_up_is_still_reported()
    {
        _server.AddDevice("S1");
        _server.Reachable = false;
        var log = await StartWithCommandAsync(["adb", "nodaemon", "server"], () =>
        {
            _server.Reachable = true; // the foreground server is up, but the command never exits
            return ProcessRunner.StillRunning;
        });

        await AdvanceUntilAsync(() => _events.Reader.Count >= 1);
        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
        Assert.True(Warned(log, "did not exit within 30s"));
    }

    [Fact]
    public async Task Throwing_handler_does_not_kill_the_tracker()
    {
        _server.AddDevice("S1");
        var connector = new AdbServerConnector(_server, new AdbOptions(), new NoRunner(), _time);
        _tracker = new DeviceTracker(_server, connector, _time, Debounce);
        _tracker.Changed += _ => throw new InvalidOperationException("bad handler");
        _tracker.Changed += e => { _events.Writer.TryWrite(e); return Task.CompletedTask; };
        await _tracker.StartAsync(CancellationToken.None);

        Assert.Equal(new DeviceEvent("S1", DeviceEventKind.Connected), await NextAsync());
        _server.AddDevice("S2");
        Assert.Equal(new DeviceEvent("S2", DeviceEventKind.Connected), await NextAsync());
    }
}
