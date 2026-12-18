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
/// Owns which devices belong to which active mode: starts modes (applying their <c>keep</c> states), ends them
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
/// Cancellation. The caller's token covers waiting for the mode lock. Once a start or stop has committed its
/// bookkeeping it runs to completion (bounded only by the supervisor's lifetime), so a dropped client never leaves
/// a mode half-started or half-ended.
/// </remarks>
public sealed class ModeSupervisor : IDisposable
{
    private sealed class DeviceRuntime(string name, string serial)
    {
        public string Name { get; } = name;
        public string Serial { get; } = serial;
        public bool Satisfied;
        public string? LastError;
    }

    private sealed class ModeRuntime(string name, ModeOptions options, IReadOnlyList<IState> states,
        IReadOnlyList<(string Name, string Serial)> configured)
    {
        public string Name { get; } = name;
        public ModeOptions Options { get; } = options;
        public IReadOnlyList<IState> States { get; } = states;
        public IReadOnlyList<(string Name, string Serial)> Configured { get; } = configured;
        public SemaphoreSlim Lock { get; } = new(1, 1);

        // Guarded by the supervisor's _sync.
        public bool Active;
        public Lease? Lease;
        public DateTimeOffset StartedAt;
        public long Generation;
        public ITimer? Timer;
        public List<DeviceRuntime> Devices = [];
        public List<string> Released = [];
    }

    private readonly IAdbServer _server;
    private readonly IDeviceTracker _tracker;
    private readonly DeviceOps _ops;
    private readonly DeviceQueue _queue;
    private readonly StateStore _store;
    private readonly PersistedState _state;
    private readonly TimeProvider _time;
    private readonly ILogger<ModeSupervisor>? _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, ModeRuntime> _modes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    // Guarded by _sync. Generations are never reused, so a timer from an abandoned arm can never match a later one.
    private long _generations;

    /// <summary>The longest a lease timer is armed for; well under the ~49.7-day limit of system timers.</summary>
    private static readonly TimeSpan MaxArm = TimeSpan.FromDays(30);

    public ModeSupervisor(LucrehulkOptions options, IAdbServer server, IDeviceTracker tracker, DeviceOps ops,
        DeviceQueue queue, StateStore store, PersistedState state, TimeProvider time,
        ILogger<ModeSupervisor>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _server = server;
        _tracker = tracker;
        _ops = ops;
        _queue = queue;
        _store = store;
        _state = state;
        _time = time;
        _logger = logger;

        var saved = new LockedSavedSettings(_sync, new PersistedSavedSettings(state, () => store.Save(state)));
        foreach (var (name, mode) in options.Modes)
        {
            var configured = mode.Devices
                .Select(d => (d, options.Devices.TryGetValue(d, out var dev)
                    ? dev.Serial
                    : throw new InvalidOperationException($"Mode '{name}' names unknown device '{d}'.")))
                .ToList();
            var states = mode.Keep.Select(e => StateFactory.Create(name, e, ops, saved)).ToList();
            var runtime = new ModeRuntime(name, mode, states, configured);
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
                        Persist(new ActiveMode(m.Name, lease, m.StartedAt, ReleasedOrNull(m)));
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
                var startedAt = _time.GetUtcNow();
                try
                {
                    Persist(new ActiveMode(m.Name, lease, startedAt));
                }
                catch
                {
                    timer?.Dispose();
                    throw;
                }
                m.Active = true;
                m.Lease = lease;
                m.StartedAt = startedAt;
                m.Generation = generation;
                m.Devices = Fresh(m);
                m.Released = [];
                ReplaceTimer(m, timer);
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

    public async Task RunNamedActionAsync(string mode, string action, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(action);
        var m = Find(mode);
        if (!m.Options.Actions.TryGetValue(action, out var entry))
            throw new UnknownActionException(mode, action);

        List<DeviceRuntime> devices;
        lock (_sync)
        {
            if (!m.Active)
                throw new InvalidOperationException($"Mode '{mode}' is not active; start it before running '{action}'.");
            devices = [.. m.Devices];
        }

        // Named actions do not take the mode lock: they change no mode state and must not wait behind a slow start.
        // Device order is still kept by the per-serial queue.
        var runs = devices
            .Where(d => _tracker.GetConnection(d.Serial) == DeviceConnection.Online)
            .Select(d => _queue.RunAsync(d.Serial, async t =>
            {
                await ModeActions.RunAsync(_ops, _server.GetDevice(d.Serial), entry, t).ConfigureAwait(false);
                return true;
            }, ct));
        await Task.WhenAll(runs).ConfigureAwait(false);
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
                Persist(new ActiveMode(m.Name, m.Lease!, m.StartedAt, [.. m.Released, serial]));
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
            }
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
            devices = [.. m.Devices];
        }

        await Task.WhenAll(devices.Select(d => EndDeviceAsync(m, d, _shutdown.Token))).ConfigureAwait(false);

        lock (_sync)
        {
            m.Active = false;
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
            _state.ActiveModes.RemoveAll(a => a.Mode == m.Name);
            _store.Save(_state);
        }
        _logger?.LogInformation("mode {Mode} ended", m.Name);
    }

    /// <summary>
    /// Applies the mode's <c>keep</c> states, in list order, to one device through its queue lane, and records the
    /// outcome on <paramref name="d"/>. A device that is not Online is left untouched and unsatisfied. Works for a
    /// single device (e.g. on reconnect); the caller holds the mode lock.
    /// </summary>
    private async Task ApplyToDeviceAsync(ModeRuntime m, DeviceRuntime d, CancellationToken ct)
    {
        if (_tracker.GetConnection(d.Serial) != DeviceConnection.Online)
        {
            Record(d, satisfied: false, error: null);
            return;
        }

        string? error;
        try
        {
            error = await _queue.RunAsync(d.Serial, t => ApplyStatesAsync(m, d.Serial, t), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            error = $"apply failed: {ex.Message}";
        }

        if (error is not null)
            _logger?.LogWarning("mode {Mode}: device {Device} ({Serial}) not satisfied: {Error}", m.Name, d.Name, d.Serial, error);
        Record(d, satisfied: error is null, error);
    }

    // Runs inside the device's queue lane. Stops at the first state that fails: later states may depend on it.
    private async Task<string?> ApplyStatesAsync(ModeRuntime m, string serial, CancellationToken ct)
    {
        var device = _server.GetDevice(serial);
        foreach (var state in m.States)
        {
            try
            {
                if (await state.CheckAsync(device, ct).ConfigureAwait(false)) continue;
                await state.ApplyAsync(device, ct).ConfigureAwait(false);
                if (!await state.CheckAsync(device, ct).ConfigureAwait(false))
                    return $"state '{state.Kind}' did not hold after apply";
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                return $"state '{state.Kind}' failed: {ex.Message}";
            }
        }
        return null;
    }

    // End actions in order, then reverts in keep order. A failing step is recorded and the rest still run.
    private async Task EndDeviceAsync(ModeRuntime m, DeviceRuntime d, CancellationToken ct)
    {
        if (_tracker.GetConnection(d.Serial) != DeviceConnection.Online)
        {
            Record(d, satisfied: false, error: null);
            return;
        }

        List<string> errors;
        try
        {
            errors = await _queue.RunAsync(d.Serial, t => EndStepsAsync(m, d.Serial, t), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            errors = [$"end failed: {ex.Message}"];
        }

        var error = errors.Count == 0 ? null : string.Join("; ", errors);
        if (error is not null)
            _logger?.LogWarning("mode {Mode}: ending device {Device} ({Serial}): {Error}", m.Name, d.Name, d.Serial, error);
        Record(d, satisfied: false, error);
    }

    private async Task<List<string>> EndStepsAsync(ModeRuntime m, string serial, CancellationToken ct)
    {
        var errors = new List<string>();
        var device = _server.GetDevice(serial);
        foreach (var action in m.Options.End)
        {
            try
            {
                await ModeActions.RunAsync(_ops, device, action, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"end action '{ModeActions.Describe(action)}' failed: {ex.Message}");
            }
        }

        foreach (var state in m.States)
        {
            try
            {
                await state.RevertAsync(device, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                errors.Add($"revert of state '{state.Kind}' failed: {ex.Message}");
            }
        }
        return errors;
    }

    private void Record(DeviceRuntime d, bool satisfied, string? error)
    {
        lock (_sync)
        {
            d.Satisfied = satisfied;
            d.LastError = error;
        }
    }

    /// <summary>
    /// Creates (but does not install) the timer for a finite lease, or returns null for an infinite one. A timer's due
    /// time is limited (about 49.7 days on <see cref="TimeProvider.System"/>), so it is armed for at most
    /// <see cref="MaxArm"/>. When it fires before the lease has passed it re-arms for the remainder (see
    /// <see cref="ExpireAsync"/>). Caller holds _sync.
    /// </summary>
    private ITimer? CreateLeaseTimer(ModeRuntime m, Lease lease, long generation)
    {
        if (lease.ExpiresAt is not { } expiresAt) return null;
        var due = expiresAt - _time.GetUtcNow();
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > MaxArm) due = MaxArm;
        return _time.CreateTimer(OnLeaseTimer, (m, generation), due, Timeout.InfiniteTimeSpan);
    }

    // Caller holds _sync. Installs the new timer first, then disposes the old one.
    private static void ReplaceTimer(ModeRuntime m, ITimer? timer)
    {
        var old = m.Timer;
        m.Timer = timer;
        if (!ReferenceEquals(old, timer)) old?.Dispose();
    }

    // ExpireAsync catches and logs everything, so the task is safe to drop.
    private void OnLeaseTimer(object? state)
    {
        var (m, generation) = ((ModeRuntime, long))state!;
        _ = ExpireAsync(m, generation);
    }

    private async Task ExpireAsync(ModeRuntime m, long generation)
    {
        try
        {
            await m.Lock.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    // A renewal, restart or stop since this timer was armed: not ours to act on.
                    if (!m.Active || m.Generation != generation || m.Lease?.ExpiresAt is not { } expiresAt) return;
                    if (_time.GetUtcNow() < expiresAt)
                    {
                        // Armed for less than the whole lease (MaxArm): wait for the remainder, same generation.
                        ReplaceTimer(m, CreateLeaseTimer(m, m.Lease, generation));
                        return;
                    }
                }
                _logger?.LogInformation("mode {Mode}: lease expired", m.Name);
                await StopLockedAsync(m, generation).ConfigureAwait(false);
            }
            finally
            {
                m.Lock.Release();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "mode {Mode}: ending on lease expiry failed", m.Name);
        }
    }

    // Caller holds _sync. Writes the mode's entry and saves; a failed save restores the entry and propagates before
    // the caller changes any in-memory state.
    private void Persist(ActiveMode entry)
    {
        var i = _state.ActiveModes.FindIndex(a => a.Mode == entry.Mode);
        var previous = i >= 0 ? _state.ActiveModes[i] : null;
        if (i >= 0) _state.ActiveModes[i] = entry;
        else _state.ActiveModes.Add(entry);
        try
        {
            _store.Save(_state);
        }
        catch
        {
            if (previous is not null) _state.ActiveModes[i] = previous;
            else _state.ActiveModes.Remove(entry);
            throw;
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

    // Caller holds _sync.
    private ModeStatus Status(ModeRuntime m) =>
        new(m.Name, m.Active, m.Active ? m.Lease?.ExpiresAt : null,
            m.Devices.ToDictionary(d => d.Name, d =>
            {
                var connection = _tracker.GetConnection(d.Serial);
                return new DeviceModeStatus(d.Name, connection,
                    m.Active && d.Satisfied && connection == DeviceConnection.Online, d.LastError);
            }));

    private static IReadOnlyList<string>? ReleasedOrNull(ModeRuntime m) => m.Released.Count == 0 ? null : [.. m.Released];

    private static List<DeviceRuntime> Fresh(ModeRuntime m) => [.. m.Configured.Select(c => new DeviceRuntime(c.Name, c.Serial))];

    /// <summary>Serialises setting-state bookkeeping with the supervisor's other <see cref="PersistedState"/> use.</summary>
    private sealed class LockedSavedSettings(object gate, ISavedSettings inner) : ISavedSettings
    {
        public string? Get(string mode, string serial, string key)
        {
            lock (gate) return inner.Get(mode, serial, key);
        }

        public bool SaveIfAbsent(string mode, string serial, string key, string? value)
        {
            lock (gate) return inner.SaveIfAbsent(mode, serial, key, value);
        }

        public void Remove(string mode, string serial, string key)
        {
            lock (gate) inner.Remove(mode, serial, key);
        }
    }
}
