using System.Threading.Channels;
using Lucrehulk.Adb;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Daemon;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

public sealed class DeviceTrackerTests : IAsyncDisposable
{
    private static readonly TimeSpan Debounce = TimeSpan.FromSeconds(3);

    private readonly FakeAdbServer _server = new();
    private readonly FakeTimeProvider _time = new();
    private readonly Channel<DeviceEvent> _events = Channel.CreateUnbounded<DeviceEvent>();
    private DeviceTracker? _tracker;

    private sealed class NoRunner : IProcessRunner
    {
        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct) => Task.FromResult(0);
    }

    private async Task<DeviceTracker> StartAsync(TimeSpan? debounce = null)
    {
        var connector = new AdbServerConnector(_server, new AdbOptions(), new NoRunner(), _time);
        _tracker = new DeviceTracker(_server, connector, _time, debounce ?? Debounce);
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
        Assert.False(_events.Reader.TryRead(out _));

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
        await StartAsync(TimeSpan.FromHours(1));
        await NextAsync();
        await NextAsync();

        _server.Reachable = false;
        _server.RestartServer();
        _time.Advance(TimeSpan.FromSeconds(5));
        Assert.False(_events.Reader.TryRead(out _)); // still down: nothing re-emitted

        _server.Reachable = true;
        await AdvanceUntilAsync(() => _events.Reader.Count >= 2);

        var serials = new[] { await NextAsync(), await NextAsync() };
        Assert.All(serials, e => Assert.Equal(DeviceEventKind.Connected, e.Kind));
        Assert.Equal(["A", "B"], serials.Select(e => e.Serial).Order());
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
