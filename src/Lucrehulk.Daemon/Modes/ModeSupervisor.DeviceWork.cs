using Lucrehulk.Core.Adb;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

// The work a mode does on one device, always inside that device's DeviceQueue lane: applying keep states, ending.
public sealed partial class ModeSupervisor
{
    /// <summary>
    /// Applies the mode's <c>keep</c> states, in list order, to one device through its queue lane, and records the
    /// outcome on <paramref name="d"/>. A device that is not Online is left untouched and unsatisfied. Once in the lane
    /// it checks again that the device is still a member of the live mode (not ending, not released) and still Online,
    /// so an apply queued behind a stop's end actions does nothing. Used by start and by <see cref="RecheckAsync"/>.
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
            var skipped = false;
            error = await _queue.RunAsync(d.Serial, t =>
            {
                lock (_sync)
                    skipped = !IsLiveMemberLocked(m, d) || _tracker.GetConnection(d.Serial) != DeviceConnection.Online;
                return skipped ? Task.FromResult<string?>(null) : ApplyStatesAsync(m, d.Serial, t);
            }, ct).ConfigureAwait(false);
            if (skipped)
            {
                lock (_sync) d.Satisfied = false;
                return;
            }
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

    // End actions in order, then reverts in keep order. A failing step is recorded and the rest still run. A device
    // that is away is left alone; if the mode opted in, its end actions are owed to it on return (a PendingEnd).
    private async Task EndDeviceAsync(ModeRuntime m, DeviceRuntime d, DateTimeOffset endedAt, CancellationToken ct)
    {
        if (_tracker.GetConnection(d.Serial) != DeviceConnection.Online)
        {
            string? pendingError = null;
            if (m.RunsEndActionsOnReturn)
            {
                try
                {
                    lock (_sync) _pendingEnds.Record(m.Name, d.Serial, endedAt);
                }
                catch (Exception ex)
                {
                    pendingError = $"pending end not recorded: {ex.Message}";
                    _logger?.LogError(ex, "mode {Mode}: recording the pending end for {Serial} failed", m.Name, d.Serial);
                }
            }
            Record(d, satisfied: false, error: pendingError);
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
        var errors = await EndActionsAsync(m, serial, ct).ConfigureAwait(false);
        var device = _server.GetDevice(serial);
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

    // The mode's end actions, in order; a failing one is recorded and the rest still run.
    private async Task<List<string>> EndActionsAsync(ModeRuntime m, string serial, CancellationToken ct)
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
}
