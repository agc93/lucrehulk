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
public sealed partial class ModeSupervisor : IDisposable
{
    private readonly IAdbServer _server;
    private readonly IDeviceTracker _tracker;
    private readonly DeviceOps _ops;
    private readonly DeviceQueue _queue;
    private readonly ModePersistence _persistence;
    private readonly TimeProvider _time;
    private readonly ILogger<ModeSupervisor>? _logger;
    private readonly object _sync = new();
    private readonly Dictionary<string, ModeRuntime> _modes = new(StringComparer.Ordinal);
    private readonly CancellationTokenSource _shutdown = new();
    private bool _disposed;

    // Guarded by _sync. Generations are never reused, so a timer from an abandoned arm can never match a later one.
    private long _generations;

    public ModeSupervisor(LucrehulkOptions options, IAdbServer server, IDeviceTracker tracker, DeviceOps ops,
        DeviceQueue queue, StateStore store, PersistedState state, TimeProvider time,
        ILogger<ModeSupervisor>? logger = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        _server = server;
        _tracker = tracker;
        _ops = ops;
        _queue = queue;
        _persistence = new ModePersistence(state, store);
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
                var startedAt = _time.GetUtcNow();
                try
                {
                    _persistence.Upsert(new ActiveMode(m.Name, lease, startedAt));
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
            _persistence.Remove(m.Name);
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
}
