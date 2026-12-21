using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Modes;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

// Resuming the persisted state at daemon start.
public sealed partial class ModeSupervisor
{
    private bool _resumed; // guarded by _sync

    /// <summary>
    /// Subscribes to the tracker's device events and resumes the persisted state. Call it exactly once at daemon
    /// startup, after constructing the supervisor and before serving requests; a second call throws.
    /// </summary>
    /// <remarks>
    /// Ordering. Call it only once the device tracker has delivered its first device list (or a bounded wait for it
    /// has passed). Resume acts on the devices that are Online at that moment: before the first list every device
    /// reads as Offline, so an expired lease would end without running its end actions on devices that are in fact
    /// attached, and resumed modes would not be re-checked until each device's next event or interval check.
    /// <para>
    /// A <see cref="Dispose"/> racing resume leaves every persisted mode in place, so the next start resumes it.
    /// </para>
    /// <list type="bullet">
    /// <item>A persisted mode no longer in configuration is dropped with a warning.</item>
    /// <item>A finite lease that expired while the daemon was down ends through the normal stop path (end actions on
    /// Online devices; pending ends for the others if the mode opted in).</item>
    /// <item>Otherwise the mode is active again with its lease (re-armed with the usual cap), its released serials
    /// stay released, its enforcement timer starts, and each Online device is re-checked straight away.</item>
    /// <item>Pending ends for modes no longer configured, or past their window, are dropped; devices already back are
    /// settled now, as their <c>Connected</c> event may have come before the subscription.</item>
    /// </list>
    /// One mode failing to resume is logged and dropped from the persisted state; the others carry on.
    /// </remarks>
    public async Task ResumeAsync(CancellationToken ct)
    {
        List<ActiveMode> entries;
        lock (_sync)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            if (_resumed) throw new InvalidOperationException("The mode supervisor has already resumed.");
            _resumed = true;
            _tracker.Changed += _onDeviceEvent;
            _subscribed = true;

            var state = _persistence.State;
            var changed = false;
            foreach (var gone in state.ActiveModes.Where(a => !_modes.ContainsKey(a.Mode)).ToList())
            {
                _logger?.LogWarning("Persisted active mode '{Mode}' is no longer configured; dropping it.", gone.Mode);
                state.ActiveModes.Remove(gone);
                changed = true;
            }
            var now = _time.GetUtcNow();
            foreach (var e in _pendingEnds.RemoveWhere(e => !_modes.ContainsKey(e.Mode)))
            {
                _logger?.LogWarning("Pending end of mode '{Mode}' for {Serial} is dropped: the mode is no longer configured.",
                    e.Mode, e.Serial);
                changed = true;
            }
            changed |= _pendingEnds.RemoveWhere(e => !PendingEndTracker.IsDue(e, _modes[e.Mode].ReturnWindow, now)).Count > 0;
            if (changed) TrySaveLocked();
            entries = [.. state.ActiveModes];
        }

        await Task.WhenAll(entries.Select(e => ResumeModeAsync(e, ct))).ConfigureAwait(false);

        List<string> returned;
        lock (_sync)
            returned = [.. _persistence.State.PendingEnds.Select(e => e.Serial).Distinct()
                .Where(s => _tracker.GetConnection(s) == DeviceConnection.Online)];
        await Task.WhenAll(returned.Select(OnConnectedAsync)).ConfigureAwait(false);
    }

    private async Task ResumeModeAsync(ActiveMode entry, CancellationToken ct)
    {
        var m = _modes[entry.Mode];
        List<string> serials;
        try
        {
            await m.Lock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                bool expired;
                lock (_sync)
                {
                    ObjectDisposedException.ThrowIf(_disposed, this);
                    if (m.Active) return; // started since construction; that start replaced this entry

                    var released = (entry.ReleasedSerials ?? [])
                        .Where(s => m.Configured.Any(c => c.Serial == s)).Distinct().ToList();
                    var devices = Fresh(m).Where(d => !released.Contains(d.Serial)).ToList();
                    foreach (var d in devices)
                        if (TryGetOwnerLocked(d.Serial, out var owner))
                            throw new ModeConflictException(m.Name, owner);

                    // As for a start: timers are created before anything is committed.
                    expired = entry.Lease.IsExpired(_time);
                    var generation = ++_generations;
                    ITimer? timer = null;
                    EnforcementTimer? enforcer = null;
                    if (!expired)
                    {
                        timer = CreateLeaseTimer(m, entry.Lease, generation);
                        try
                        {
                            enforcer = CreateEnforcer(m);
                        }
                        catch
                        {
                            timer?.Dispose();
                            throw;
                        }
                    }
                    m.Active = true;
                    // An expired mode is ending from the moment it is active again: a recheck (from a device event)
                    // arriving before the stop path takes over must not apply its keep states.
                    m.Ending = expired;
                    m.Lease = entry.Lease;
                    m.StartedAt = entry.StartedAt;
                    m.Generation = generation;
                    m.Devices = devices;
                    m.Released = released;
                    ReplaceTimer(m, timer);
                    ReplaceEnforcer(m, enforcer);
                    serials = [.. devices.Select(d => d.Serial)];
                }

                if (expired)
                {
                    _logger?.LogInformation("mode {Mode}: lease expired while the daemon was down; ending it", m.Name);
                    await StopLockedAsync(m, expectedGeneration: null).ConfigureAwait(false);
                    return;
                }
            }
            finally
            {
                m.Lock.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || _shutdown.IsCancellationRequested)
        {
            throw;
        }
        catch (ObjectDisposedException) when (_disposed)
        {
            // The daemon is stopping. The entry stays persisted, so the next start resumes the mode: shutdown must
            // never erase a mode (an infinite lease in particular) that the user did not stop.
            return;
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "Persisted mode '{Mode}' could not be resumed; dropping it.", entry.Mode);
            lock (_sync)
            {
                if (!m.Active && _persistence.State.ActiveModes.RemoveAll(a => a.Mode == entry.Mode) > 0)
                    TrySaveLocked();
            }
            return;
        }

        _logger?.LogInformation("mode {Mode} resumed (lease {Lease})", m.Name,
            entry.Lease.ExpiresAt?.ToString("O") ?? "infinite");
        try
        {
            await Task.WhenAll(serials
                .Where(s => _tracker.GetConnection(s) == DeviceConnection.Online)
                .Select(s => RecheckAsync(s, _shutdown.Token))).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
    }
}
