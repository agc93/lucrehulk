using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Modes;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

// End actions owed to a device that was away when its mode ended (on_return_after_end = "run_end_actions").
public sealed partial class ModeSupervisor
{
    /// <summary>
    /// Settles the device's <see cref="PendingEnd"/> records now that it is back. Within the mode's return window the
    /// mode's end actions (only those, in order) run on it and the record is removed; past the window, for a mode no
    /// longer configured, or when the device now belongs to a live mode (whose states take precedence), the record is
    /// removed without running anything. Errors are recorded on the mode's device status and logged, never thrown; if
    /// the step passes the step timeout, the records not yet settled stay for the device's next return.
    /// Runs in the device's lane, and looks the records up again there, so two returns never run them twice.
    /// </summary>
    private async Task RunPendingEndsAsync(string serial, CancellationToken ct)
    {
        lock (_sync)
        {
            if (!_pendingEnds.Any(serial)) return;
        }
        try
        {
            await _queue.RunAsync(serial, t => RunStepAsync(s => SettlePendingEndsAsync(serial, s), t), ct)
                .ConfigureAwait(false);
        }
        catch (TimeoutException ex)
        {
            // Records not yet settled stay for the device's next return (within the window).
            _logger?.LogWarning("device {Serial} returned: running the end actions owed to it {Reason}; they are kept for "
                + "its next return", serial, ex.Message);
        }
    }

    private async Task<bool> SettlePendingEndsAsync(string serial, CancellationToken ct)
    {
        List<(PendingEnd End, ModeRuntime Mode)> due;
        lock (_sync)
        {
            // Gone again before its turn in the lane: keep the records for the next return.
            if (_tracker.GetConnection(serial) != DeviceConnection.Online) return false;
            var now = _time.GetUtcNow();
            var owned = TryGetLiveMemberLocked(serial, out var owner, out _);
            var dropped = _pendingEnds.RemoveWhere(e => e.Serial == serial
                && (owned || !_modes.TryGetValue(e.Mode, out var em) || !PendingEndTracker.IsDue(e, em.ReturnWindow, now)));
            foreach (var e in dropped)
            {
                if (owned)
                    _logger?.LogInformation("device {Serial} returned to active mode {Owner}; end actions owed by mode {Mode} are dropped",
                        serial, owner!.Name, e.Mode);
                else
                    _logger?.LogInformation("device {Serial} returned after the return window of mode {Mode}; its end actions are dropped",
                        serial, e.Mode);
            }
            if (dropped.Count > 0) TrySaveLocked();
            due = [.. _pendingEnds.For(serial).Select(e => (e, _modes[e.Mode]))];
        }

        foreach (var (end, m) in due)
        {
            _logger?.LogInformation("device {Serial} returned: running the end actions of mode {Mode}", serial, m.Name);
            string? error;
            try
            {
                var errors = await EndActionsAsync(m, serial, ct).ConfigureAwait(false);
                error = errors.Count == 0 ? null : string.Join("; ", errors);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex)
            {
                error = $"end failed: {ex.Message}";
            }

            if (error is not null)
                _logger?.LogWarning("mode {Mode}: end actions on returned device {Serial}: {Error}", m.Name, serial, error);
            lock (_sync)
            {
                if (!m.Active && m.Devices.Find(d => d.Serial == serial) is { } d) d.LastError = error;
                try
                {
                    _pendingEnds.Remove(end);
                }
                catch (Exception ex)
                {
                    _logger?.LogError(ex, "mode {Mode}: removing the pending end of {Serial} failed", m.Name, serial);
                }
            }
        }
        return true;
    }
}
