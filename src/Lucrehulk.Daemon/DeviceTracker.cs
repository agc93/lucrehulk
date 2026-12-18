using System.Threading.Channels;
using Lucrehulk.Adb;
using Lucrehulk.Core.Adb;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Polly;
using Polly.Retry;

namespace Lucrehulk.Daemon;

public enum DeviceEventKind { Connected, Disconnected }

public sealed record DeviceEvent(string Serial, DeviceEventKind Kind);

/// <summary>
/// Follows the adb device list and reports facts: <see cref="DeviceEventKind.Connected"/> whenever a device is
/// (again) Online and its port rules must be (re)applied, and <see cref="DeviceEventKind.Disconnected"/> once a
/// device has stayed non-Online for the debounce period. Events are delivered sequentially, in order.
/// </summary>
public sealed class DeviceTracker : BackgroundService, IDeviceTracker
{
    private static readonly TimeSpan DefaultDebounce = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan BaseBackoff = TimeSpan.FromSeconds(1);

    private sealed class DeviceState
    {
        public DeviceConnection Connection;
        public bool LastKnownOnline;
        public DateTimeOffset? OfflineSince;
        public bool NeedsConnectedEvent = true;
        public bool ConnectedPublished;
        public bool Present = true;
        public CancellationTokenSource? Debounce;
    }

    private readonly IAdbServer _server;
    private readonly AdbServerConnector _connector;
    private readonly TimeProvider _time;
    private readonly TimeSpan _debounce;
    private readonly ILogger<DeviceTracker>? _logger;
    private readonly object _gate = new();
    private readonly Dictionary<string, DeviceState> _devices = [];
    private readonly Channel<DeviceEvent> _events = Channel.CreateUnbounded<DeviceEvent>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly TaskCompletionSource _initialSnapshot = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private CancellationToken _stopping;

    public DeviceTracker(IAdbServer server, AdbServerConnector connector, TimeProvider time,
        TimeSpan? offlineDebounce = null, ILogger<DeviceTracker>? logger = null)
    {
        _server = server;
        _connector = connector;
        _time = time;
        _debounce = offlineDebounce ?? DefaultDebounce;
        _logger = logger;
    }

    public event Func<DeviceEvent, Task>? Changed;

    public DeviceConnection GetConnection(string serial)
    {
        lock (_gate)
            return _devices.TryGetValue(serial, out var s) ? s.Connection : DeviceConnection.Offline;
    }

    public IReadOnlyDictionary<string, DeviceConnection> Snapshot()
    {
        lock (_gate) return _devices.ToDictionary(kv => kv.Key, kv => kv.Value.Connection);
    }

    /// <summary>
    /// Waits until the first device list from the adb server has been applied, so <see cref="GetConnection"/> reflects
    /// the devices actually attached. An empty list from the server counts; the empty list assumed while the server is
    /// unreachable does not. Returns true once that has happened (at once if it already has), or false when
    /// <paramref name="timeout"/> passes first on the tracker's <see cref="TimeProvider"/>.
    /// </summary>
    /// <exception cref="OperationCanceledException"><paramref name="ct"/> was cancelled.</exception>
    public async Task<bool> WaitForInitialSnapshotAsync(TimeSpan timeout, CancellationToken ct)
    {
        try
        {
            await _initialSnapshot.Task.WaitAsync(timeout, _time, ct).ConfigureAwait(false);
            return true;
        }
        catch (TimeoutException)
        {
            return false;
        }
    }

    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        _stopping = stoppingToken;
        var dispatcher = DispatchAsync(stoppingToken);
        try
        {
            await TrackAsync(stoppingToken);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _events.Writer.TryComplete();
            await dispatcher;
        }
    }

    private async Task TrackAsync(CancellationToken ct)
    {
        var pipeline = new ResiliencePipelineBuilder { TimeProvider = _time }
            .AddRetry(new RetryStrategyOptions
            {
                // A timeout-style OCE is a failure to retry; only cancellation of the pipeline itself (shutdown) is not.
                ShouldHandle = args => ValueTask.FromResult(
                    args.Outcome.Exception is { } e
                    && !(e is OperationCanceledException && args.Context.CancellationToken.IsCancellationRequested)),
                MaxRetryAttempts = int.MaxValue,
                Delay = BaseBackoff,
                MaxDelay = TimeSpan.FromSeconds(30),
                BackoffType = DelayBackoffType.Exponential,
                UseJitter = true,
                OnRetry = args =>
                {
                    _logger?.LogWarning("adb device tracking interrupted, retrying in {Delay}: {Reason}",
                        args.RetryDelay, args.Outcome.Exception?.Message);
                    return default;
                },
            })
            .Build();

        while (!ct.IsCancellationRequested)
        {
            await pipeline.ExecuteAsync(async t => await ConnectAndConsumeAsync(t), ct);
            // The stream delivered data and then ended (server restart/drop): retry soon, backoff restarts.
            await Task.Delay(BaseBackoff, _time, ct);
        }
    }

    private async Task ConnectAndConsumeAsync(CancellationToken ct)
    {
        if (!await _connector.TryEnsureReachableAsync(ct))
        {
            ApplyList([], force: false);
            // The reason (for example why adb.start_command failed) ends up in the retry warning.
            throw new InvalidOperationException(_connector.LastFailure is { } why
                ? $"adb server is not reachable: {why}"
                : "adb server is not reachable");
        }
        if (_connector.LastWarning is { } warning)
            _logger?.LogWarning("adb server reachable, but: {Warning}", warning);

        var received = false;
        try
        {
            await foreach (var list in _server.TrackDevicesAsync(ct))
            {
                // The first list after (re)subscribing re-announces every Online device: rules died with the server.
                ApplyList(list, force: !received);
                received = true;
                _initialSnapshot.TrySetResult();
            }
        }
        finally
        {
            if (!ct.IsCancellationRequested) ApplyList([], force: false);
        }

        if (!received) throw new InvalidOperationException("adb track stream ended without data");
    }

    private void ApplyList(IReadOnlyList<DeviceSnapshot> list, bool force)
    {
        lock (_gate)
        {
            var seen = new HashSet<string>();
            foreach (var snap in list)
            {
                seen.Add(snap.Serial);
                if (!_devices.TryGetValue(snap.Serial, out var state))
                    _devices[snap.Serial] = state = new DeviceState();
                state.Present = true;
                Update(snap.Serial, state, snap.Connection, force);
            }

            foreach (var (serial, state) in _devices.ToArray())
            {
                if (seen.Contains(serial)) continue;
                state.Present = false;
                Update(serial, state, DeviceConnection.Offline, force: false);
                if (!state.ConnectedPublished) Remove(serial, state);
            }
        }
    }

    // Caller holds _gate.
    private void Update(string serial, DeviceState state, DeviceConnection connection, bool force)
    {
        state.Connection = connection;
        if (connection == DeviceConnection.Online)
        {
            state.LastKnownOnline = true;
            state.OfflineSince = null;
            CancelDebounce(state);
            if (state.NeedsConnectedEvent || force)
            {
                state.NeedsConnectedEvent = false;
                state.ConnectedPublished = true;
                _events.Writer.TryWrite(new DeviceEvent(serial, DeviceEventKind.Connected));
            }
            return;
        }

        state.NeedsConnectedEvent = true;
        if (state.LastKnownOnline)
        {
            state.LastKnownOnline = false;
            state.OfflineSince = _time.GetUtcNow();
        }
        if (state.ConnectedPublished && state.Debounce is null) StartDebounce(serial, state);
    }

    // Caller holds _gate.
    private void StartDebounce(string serial, DeviceState state)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(_stopping);
        state.Debounce = cts;
        var delay = Task.Delay(_debounce, _time, cts.Token); // armed synchronously, before the state is visible
        _ = Task.Run(async () =>
        {
            try
            {
                await delay;
            }
            catch (OperationCanceledException)
            {
                return;
            }

            lock (_gate)
            {
                if (!ReferenceEquals(state.Debounce, cts) || state.Connection == DeviceConnection.Online) return;
                state.Debounce = null;
                cts.Dispose();
                if (state.ConnectedPublished)
                {
                    state.ConnectedPublished = false;
                    _events.Writer.TryWrite(new DeviceEvent(serial, DeviceEventKind.Disconnected));
                }
                if (!state.Present) Remove(serial, state);
            }
        }, CancellationToken.None);
    }

    // Caller holds _gate.
    private static void CancelDebounce(DeviceState state)
    {
        var cts = state.Debounce;
        if (cts is null) return;
        state.Debounce = null;
        cts.Cancel();
        cts.Dispose();
    }

    // Caller holds _gate.
    private void Remove(string serial, DeviceState state)
    {
        CancelDebounce(state);
        _devices.Remove(serial);
    }

    private async Task DispatchAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var e in _events.Reader.ReadAllAsync(ct))
            {
                var handlers = Changed;
                if (handlers is null) continue;
                foreach (var handler in handlers.GetInvocationList().Cast<Func<DeviceEvent, Task>>())
                {
                    try
                    {
                        await handler(e);
                    }
                    catch (Exception ex)
                    {
                        _logger?.LogError(ex, "device event handler failed for {Serial} {Kind}", e.Serial, e.Kind);
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }
}
