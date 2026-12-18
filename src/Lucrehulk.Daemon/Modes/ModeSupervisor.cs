using System.Diagnostics.CodeAnalysis;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Core.States;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

/// <summary>
/// Owns which devices belong to which active mode: starts modes (applying their <c>keep</c> states), keeps those states
/// enforced while active (interval checks and device returns), ends them
/// (end actions, then setting reverts), and holds their leases.
/// </summary>
/// <remarks>
/// Locking. Two levels, always taken in this order:
/// <list type="number">
/// <item>A per-mode async lock (<see cref="SemaphoreSlim"/>) held for a whole start, stop or release of that
/// mode, including its device I/O, so a mode's own operations never interleave (a stop never runs while that mode's
/// start is still applying). Different modes proceed concurrently: their device sets are disjoint by ownership and
/// device I/O is serialised per serial by <see cref="DeviceQueue"/>.</item>
/// <item>A short synchronous lock over all in-memory bookkeeping and <see cref="PersistedState"/> (mutation and
/// <see cref="StateStore.Save"/>), never held across an await. The ownership check and claim of a start happen
/// atomically under it, so two modes can never both claim one device. Setting states record their originals
/// through it too.</item>
/// </list>
/// Ending. A stop marks the mode <c>Ending</c> under the bookkeeping lock before it queues any end step. Work for the
/// mode that does not take the mode lock (named actions, re-checks from the interval timer or device events) either
/// is queued under that lock while the mode is not ending, and so runs before the end steps in each device's FIFO lane,
/// or checks again once in the lane and does nothing. Nothing of a mode therefore reaches a device after its end
/// actions have started.
/// <para>
/// Cancellation. The caller's token covers waiting for the mode lock. Once a start or stop has committed its
/// bookkeeping it runs to completion (bounded by the supervisor's lifetime), so a dropped client never leaves a mode
/// half-started or half-ended. Each step of device work in a lane is also bounded by the step timeout: a device command
/// that never returns is abandoned and recorded as the device's error, so a stop or expiry always completes.
/// </para>
/// <para>
/// Files: leases in <c>ModeSupervisor.Leases.cs</c>; enforcement, <see cref="RecheckAsync"/> and device events in
/// <c>ModeSupervisor.Enforcement.cs</c>; end actions owed to returning devices in <c>ModeSupervisor.PendingEnds.cs</c>;
/// startup in <c>ModeSupervisor.Resume.cs</c>.
/// </para>
/// </remarks>
public sealed partial class ModeSupervisor : IDisposable
{
    private readonly IAdbServer _server;
    private readonly IDeviceTracker _tracker;
    private readonly DeviceOps _ops;
    private readonly DeviceQueue _queue;
    private readonly ModePersistence _persistence;
    private readonly PendingEndTracker _pendingEnds;
    private readonly RecheckCoalescer _rechecks;
    private readonly TimeProvider _time;
    private readonly TimeSpan _stepTimeout;
    private readonly ILogger<ModeSupervisor>? _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, ModeRuntime> _modes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;
    private bool _subscribed; // guarded by _sync
    private readonly Func<DeviceEvent, Task> _onDeviceEvent;

    // Guarded by _sync. Generations are never reused, so a timer from an abandoned arm can never match a later one.
    private long _generations;

    /// <param name="stepTimeout">The longest one step of a mode's device work may run in a device's lane (applying
    /// the keep states, ending, settling owed end actions, a named action) before it is abandoned and recorded as timed
    /// out; measured on <paramref name="time"/>. Default <see cref="DefaultStepTimeout"/>.</param>
    public ModeSupervisor(LucrehulkOptions options, IAdbServer server, IDeviceTracker tracker, DeviceOps ops,
        DeviceQueue queue, StateStore store, PersistedState state, TimeProvider time,
        ILogger<ModeSupervisor>? logger = null, TimeSpan? stepTimeout = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (stepTimeout is { } st) ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(st, TimeSpan.Zero, nameof(stepTimeout));
        _stepTimeout = stepTimeout ?? DefaultStepTimeout;
        _server = server;
        _tracker = tracker;
        _ops = ops;
        _queue = queue;
        _persistence = new ModePersistence(state, store);
        _pendingEnds = new PendingEndTracker(_persistence);
        _rechecks = new RecheckCoalescer(RecheckCoreAsync);
        _time = time;
        _logger = logger;
        _onDeviceEvent = OnDeviceEventAsync;

        var globalInterval = DurationParser.Parse(options.Daemon.CheckInterval);

        var saved = new LockedSavedSettings(_sync, new PersistedSavedSettings(state, () => store.Save(state)));
        foreach (var (name, mode) in options.Modes)
        {
            var configured = mode.Devices
                .Select(d => (d, options.Devices.TryGetValue(d, out var dev)
                    ? dev.Serial
                    : throw new InvalidOperationException($"Mode '{name}' names unknown device '{d}'.")))
                .ToList();
            var states = mode.Keep.Select(e => StateFactory.Create(name, e, ops, saved)).ToList();
            var interval = mode.CheckInterval is { } own ? DurationParser.Parse(own) : globalInterval;
            var runtime = new ModeRuntime(name, mode, states, configured, interval);
            runtime.Devices = Fresh(runtime);
            _modes[name] = runtime;
        }
    }

    public async Task<ModeStatus> StartAsync(string mode, Lease lease, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(lease);
        var m = Find(mode);
        await m.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            List<DeviceRuntime> devices;
            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed, this);
                if (m.Active)
                {
                    // Renewal: last caller wins; nothing is applied again. The new timer is created before anything
                    // is committed, and the old one is disposed only once the new lease is in place.
                    var renewal = ++_generations;
                    var renewalTimer = CreateLeaseTimer(m, lease, renewal);
                    try
                    {
                        _persistence.Upsert(new ActiveMode(m.Name, lease, m.StartedAt, ReleasedOrNull(m)));
                    }
                    catch
                    {
                        renewalTimer?.Dispose();
                        throw;
                    }
                    m.Lease = lease;
                    m.Generation = renewal;
                    ReplaceTimer(m, renewalTimer);
                    return Status(m);
                }

                foreach (var (_, serial) in m.Configured)
                    if (TryGetOwnerLocked(serial, out var owner) && owner != m.Name)
                        throw new ModeConflictException(m.Name, owner);

                var generation = ++_generations;
                var timer = CreateLeaseTimer(m, lease, generation); // a failure here leaves nothing changed
                EnforcementTimer? enforcer = null;
                List<PendingEnd> cleared = [];
                var startedAt = _time.GetUtcNow();
                try
                {
                    enforcer = CreateEnforcer(m);
                    // Starting the mode again supersedes end actions still owed to its devices from an earlier end.
                    cleared = _pendingEnds.RemoveFor(m.Name, m.Configured.Select(c => c.Serial));
                    _persistence.Upsert(new ActiveMode(m.Name, lease, startedAt)); // saves the cleared records too
                }
                catch
                {
                    _pendingEnds.Restore(cleared);
                    timer?.Dispose();
                    enforcer?.Dispose();
                    throw;
                }
                m.Active = true;
                m.Ending = false;
                m.Lease = lease;
                m.StartedAt = startedAt;
                m.Generation = generation;
                m.Devices = Fresh(m);
                m.Released = [];
                ReplaceTimer(m, timer);
                ReplaceEnforcer(m, enforcer);
                devices = [.. m.Devices];
            }

            _logger?.LogInformation("mode {Mode} started (lease {Lease})", m.Name,
                lease.ExpiresAt?.ToString("O") ?? "infinite");
            await Task.WhenAll(devices.Select(d => ApplyToDeviceAsync(m, d, _shutdown.Token))).ConfigureAwait(false);
            lock (_sync) return Status(m);
        }
        finally
        {
            m.Lock.Release();
        }
    }

    public async Task StopAsync(string mode, CancellationToken ct)
    {
        var m = Find(mode);
        await m.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await StopLockedAsync(m, expectedGeneration: null).ConfigureAwait(false);
        }
        finally
        {
            m.Lock.Release();
        }
    }

    /// <summary>Runs the mode's named action on each of its devices that is Online, in each device's lane.</summary>
    /// <exception cref="ModeNotActiveException">The mode is not active, is ending, or its lease has passed.</exception>
    /// <exception cref="AdbDeviceUnavailableException">None of the mode's devices is Online, so nothing was sent.</exception>
    public async Task RunNamedActionAsync(string mode, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        var m = Find(mode);
        if (!m.Options.Actions.TryGetValue(action, out var entry))
            throw new UnknownActionException(mode, action);

        // Named actions do not take the mode lock: they change no mode state and must not wait behind a slow start.
        // They are queued under _sync instead. A stop sets Ending under _sync before it queues its end actions, so an
        // action queued here runs before those end actions in every device's lane, and one arriving later is refused.
        // Queueing only enqueues: the work yields before touching the device, so no device I/O runs under _sync.
        List<Task<bool>> runs;
        lock (_sync)
        {
            if (!m.Active || m.Ending || ExpireIfPastLocked(m))
                throw new ModeNotActiveException(mode, action);
            var online = m.Devices.Where(d => _tracker.GetConnection(d.Serial) == DeviceConnection.Online).ToList();
            // Sending nothing at all is a failure, not a success: the caller would believe the action ran.
            if (online.Count == 0)
                throw new AdbDeviceUnavailableException(
                    $"No device of mode '{mode}' is online; action '{action}' was not run.");
            runs = [.. online
                .Select(d => _queue.RunAsync(d.Serial, t => RunStepAsync(async s =>
                {
                    await Task.Yield();
                    await ModeActions.RunAsync(_ops, _server.GetDevice(d.Serial), entry, s).ConfigureAwait(false);
                    return true;
                }, t), ct))];
        }

        var all = Task.WhenAll(runs);
        try
        {
            await all.ConfigureAwait(false);
        }
        catch when (all.Exception is { InnerExceptions.Count: > 1 } failures)
        {
            // More than one device failed: report every failure, not only the first.
            throw new AggregateException($"Named action '{action}' of mode '{mode}' failed on {failures.InnerExceptions.Count} devices.",
                failures.InnerExceptions);
        }
    }

    public async Task ReleaseDeviceAsync(string mode, string serial, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(serial);
        var m = Find(mode);
        await m.Lock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            lock (_sync)
            {
                if (!m.Active) return;
                var device = m.Devices.Find(d => d.Serial == serial);
                if (device is null) return;
                _persistence.Upsert(new ActiveMode(m.Name, m.Lease!, m.StartedAt, [.. m.Released, serial]));
                m.Devices.Remove(device);
                m.Released.Add(serial);
            }
            _logger?.LogInformation("device {Serial} released from mode {Mode}", serial, m.Name);
        }
        finally
        {
            m.Lock.Release();
        }
    }

    public bool TryGetOwner(string serial, [MaybeNullWhen(false)] out string mode)
    {
        lock (_sync) return TryGetOwnerLocked(serial, out mode);
    }

    public ModeStatus? GetStatus(string mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        lock (_sync) return _modes.TryGetValue(mode, out var m) ? Status(m) : null;
    }

    public IReadOnlyList<ModeStatus> GetAll()
    {
        lock (_sync) return [.. _modes.Values.Select(Status)];
    }

    /// <summary>Cancels lease timers and any in-flight device work. Persisted state is left as is.</summary>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var m in _modes.Values)
            {
                m.Timer?.Dispose();
                m.Timer = null;
                ReplaceEnforcer(m, null);
            }
            if (_subscribed) _tracker.Changed -= _onDeviceEvent;
            _subscribed = false;
        }
        _shutdown.Cancel();
    }

    private ModeRuntime Find(string mode)
    {
        ArgumentNullException.ThrowIfNull(mode);
        return _modes.TryGetValue(mode, out var m) ? m : throw new UnknownModeException(mode);
    }

    // Caller holds m.Lock. expectedGeneration is set by lease expiry, so a renewed or restarted mode is left alone.
    private async Task StopLockedAsync(ModeRuntime m, long? expectedGeneration)
    {
        List<DeviceRuntime> devices;
        lock (_sync)
        {
            if (!m.Active || (expectedGeneration is { } g && g != m.Generation)) return;
            ObjectDisposedException.ThrowIf(_disposed, this);
            // From here nothing new is queued for the mode, and no further enforcement tick starts.
            m.Ending = true;
            ReplaceEnforcer(m, null);
            devices = [.. m.Devices];
        }

        var endedAt = _time.GetUtcNow();
        await Task.WhenAll(devices.Select(d => EndDeviceAsync(m, d, endedAt, _shutdown.Token))).ConfigureAwait(false);

        lock (_sync)
        {
            m.Active = false;
            m.Ending = false;
            m.Lease = null;
            m.Generation = ++_generations;
            ReplaceTimer(m, null);
            var ended = m.Devices;
            m.Devices = Fresh(m);
            foreach (var d in m.Devices)
                d.LastError = ended.Find(e => e.Name == d.Name)?.LastError;
            m.Released = [];
            // The end has happened on the devices, so memory stays inactive even if saving fails (the exception
            // still reaches the caller); the next successful save writes the corrected list.
            _persistence.Remove(m.Name);
        }
        _logger?.LogInformation("mode {Mode} ended", m.Name);
    }

    // Caller holds _sync. For housekeeping saves whose failure must not stop the caller.
    private void TrySaveLocked()
    {
        try
        {
            _persistence.Save();
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "saving the daemon state failed");
        }
    }

    // Caller holds _sync.
    private bool TryGetOwnerLocked(string serial, [MaybeNullWhen(false)] out string mode)
    {
        foreach (var m in _modes.Values)
        {
            if (m.Active && m.Devices.Exists(d => d.Serial == serial))
            {
                mode = m.Name;
                return true;
            }
        }
        mode = null;
        return false;
    }

    // Caller holds _sync. The active, not ending mode that has this serial as a member, if any.
    private bool TryGetLiveMemberLocked(string serial, [NotNullWhen(true)] out ModeRuntime? mode,
        [NotNullWhen(true)] out DeviceRuntime? device)
    {
        foreach (var m in _modes.Values)
        {
            if (!m.Active || m.Ending) continue;
            device = m.Devices.Find(d => d.Serial == serial);
            if (device is null) continue;
            mode = m;
            return true;
        }
        mode = null;
        device = null;
        return false;
    }

    // Caller holds _sync. A mode whose lease has passed by the wall clock is not live, even before its expiry has run.
    private bool IsLiveMemberLocked(ModeRuntime m, DeviceRuntime d) =>
        m.Active && !m.Ending && m.Devices.Contains(d) && !(m.Lease?.IsExpired(_time) ?? false);

    // Caller holds _sync.
    private ModeStatus Status(ModeRuntime m) =>
        new(m.Name, m.Active, m.Active ? m.Lease?.ExpiresAt : null,
            m.Devices.ToDictionary(d => d.Name, d =>
            {
                var connection = _tracker.GetConnection(d.Serial);
                return new DeviceModeStatus(d.Name, connection,
                    m.Active && d.Satisfied && connection == DeviceConnection.Online, d.LastError);
            }));
}
