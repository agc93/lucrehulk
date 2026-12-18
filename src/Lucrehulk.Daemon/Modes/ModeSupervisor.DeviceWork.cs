using Lucrehulk.Core.Adb;
using Lucrehulk.Core.States;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

// The work a mode does on one device, always inside that device's DeviceQueue lane: applying keep states, ending.
public sealed partial class ModeSupervisor
{
    /// <summary>Default for the <c>stepTimeout</c> constructor argument.</summary>
    public static readonly TimeSpan DefaultStepTimeout = TimeSpan.FromSeconds(60);

    /// <summary>
    /// Runs one step of lane work with a deadline of the step timeout on <see cref="_time"/>, linked to
    /// <paramref name="ct"/> (the supervisor's lifetime). A device command that never returns would otherwise hold the
    /// device's lane for good, and with it every later check, stop or expiry of the mode. Past the deadline the step is
    /// abandoned and a <see cref="TimeoutException"/> ("timed out after 60s") is thrown for the caller to record;
    /// cancellation of <paramref name="ct"/> (shutdown) still surfaces as cancellation.
    /// </summary>
    private async Task<T> RunStepAsync<T>(Func<CancellationToken, Task<T>> step, CancellationToken ct)
    {
        using var deadline = new CancellationTokenSource(_stepTimeout, _time);
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, deadline.Token);
        try
        {
            // WaitAsync: the lane is freed at the deadline even if the step ignores its token.
            return await step(linked.Token).WaitAsync(linked.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            throw new TimeoutException($"timed out after {_stepTimeout.TotalSeconds:0.###}s");
        }
    }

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
                return skipped ? Task.FromResult<string?>(null) : RunStepAsync(s => ApplyStatesAsync(m, d.Serial, s), t);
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

        string? previous;
        lock (_sync)
        {
            previous = d.LastError;
            d.Satisfied = error is null;
            d.LastError = error;
        }
        // A lasting failure (a locked device, an app that will not start) recurs at every check: warn when it first
        // appears or changes, and only at Debug while it repeats; say once when the device is back to satisfied.
        if (error is not null && error != previous)
            _logger?.LogWarning("mode {Mode}: device {Device} ({Serial}) not satisfied: {Error}", m.Name, d.Name, d.Serial, error);
        else if (error is not null)
            _logger?.LogDebug("mode {Mode}: device {Device} ({Serial}) still not satisfied: {Error}", m.Name, d.Name, d.Serial, error);
        else if (previous is not null)
            _logger?.LogInformation("mode {Mode}: device {Device} ({Serial}) is satisfied again", m.Name, d.Name, d.Serial);
    }

    /// <summary>How long a launched app may take to come to the front before a foreground state counts as failed.</summary>
    internal static readonly TimeSpan ForegroundSettleTime = TimeSpan.FromSeconds(3);

    /// <summary>How often the focus is read back while waiting for a launched app.</summary>
    internal static readonly TimeSpan ForegroundPollInterval = TimeSpan.FromMilliseconds(250);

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
                if (!await ReadBackAsync(state, device, ct).ConfigureAwait(false))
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

    // Checks a just-applied state. An app's focus changes asynchronously after `am start` (a cold start takes from
    // hundreds of milliseconds to seconds), so a checkable foreground state is polled for up to ForegroundSettleTime;
    // every other state is read back once.
    private async Task<bool> ReadBackAsync(IState state, IAdbDevice device, CancellationToken ct)
    {
        if (await state.CheckAsync(device, ct).ConfigureAwait(false)) return true;
        if (state is not ForegroundState { IsCheckable: true }) return false;
        var deadline = _time.GetUtcNow() + ForegroundSettleTime;
        while (_time.GetUtcNow() < deadline)
        {
            await Task.Delay(ForegroundPollInterval, _time, ct).ConfigureAwait(false);
            if (await state.CheckAsync(device, ct).ConfigureAwait(false)) return true;
        }
        return false;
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
            errors = await _queue.RunAsync(d.Serial, t => RunStepAsync(s => EndStepsAsync(m, d.Serial, s), t), ct)
                .ConfigureAwait(false);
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
