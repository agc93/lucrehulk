using Lucrehulk.Core.Adb;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

// Enforcement: the single check-and-apply path (RecheckAsync), the per-mode interval timer, and device events.
public sealed partial class ModeSupervisor
{
    /// <summary>
    /// Checks the device's <c>keep</c> states now and re-applies any that are missing: for each state in list order,
    /// check, and if it does not hold, apply and check again; the device's sequence stops at the first state that does
    /// not verify, recorded as its <c>LastError</c>. Does nothing, and sends no command, unless the serial belongs to
    /// an active mode (not released, not ending) and is Online. Runs in the device's <see cref="DeviceQueue"/> lane.
    /// </summary>
    /// <remarks>
    /// The interval timer and <c>Connected</c> events call this; so can any other hint source. Concurrent calls for
    /// one serial coalesce: at most one run in progress and one pending, and every call completes when a run that
    /// started after the call has finished. <paramref name="ct"/> only stops the caller waiting; the run itself is
    /// bounded by the supervisor's lifetime.
    /// </remarks>
    public Task RecheckAsync(string serial, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(serial);
        return _rechecks.RunAsync(serial).WaitAsync(ct);
    }

    private async Task RecheckCoreAsync(string serial)
    {
        ModeRuntime? m;
        DeviceRuntime? d;
        lock (_sync)
        {
            if (_disposed || !TryGetLiveMemberLocked(serial, out m, out d)) return;
            if (ExpireIfPastLocked(m)) return; // the lease passed while the machine slept: end the mode instead
        }
        await ApplyToDeviceAsync(m, d, _shutdown.Token).ConfigureAwait(false);
    }

    // Caller holds _sync. The timer starts on activation (start or resume) and stops when the mode ends. A renewal
    // keeps it: the interval comes from configuration, so it cannot have changed.
    private EnforcementTimer CreateEnforcer(ModeRuntime m) =>
        new(_time, m.CheckInterval, () => TickAsync(m), ex =>
        {
            if (!_shutdown.IsCancellationRequested)
                _logger?.LogError(ex, "mode {Mode}: enforcement check failed", m.Name);
        });

    // Caller holds _sync.
    private static void ReplaceEnforcer(ModeRuntime m, EnforcementTimer? enforcer)
    {
        var old = m.Enforcer;
        m.Enforcer = enforcer;
        if (!ReferenceEquals(old, enforcer)) old?.Dispose();
    }

    private async Task TickAsync(ModeRuntime m)
    {
        List<string> serials;
        lock (_sync)
        {
            if (_disposed || !m.Active || m.Ending) return;
            if (ExpireIfPastLocked(m)) return; // the lease passed while the machine slept: end the mode instead
            serials = [.. m.Devices.Select(d => d.Serial)
                .Where(s => _tracker.GetConnection(s) == DeviceConnection.Online)];
        }
        // RecheckAsync records each device's outcome; only shutdown makes it throw.
        await Task.WhenAll(serials.Select(s => RecheckAsync(s, _shutdown.Token))).ConfigureAwait(false);
    }

    /// <summary>
    /// Device events from the tracker. <c>Disconnected</c> only marks the device unsatisfied (the mode and its lease
    /// carry on). <c>Connected</c> (the device is back, and its port rules are gone) settles any end actions owed to
    /// it, then re-checks it; that work runs in the background so one slow device never holds up the tracker's
    /// events for the others.
    /// </summary>
    private Task OnDeviceEventAsync(DeviceEvent e)
    {
        switch (e.Kind)
        {
            case DeviceEventKind.Disconnected:
                lock (_sync)
                {
                    if (TryGetLiveMemberLocked(e.Serial, out _, out var d)) d.Satisfied = false;
                }
                break;
            case DeviceEventKind.Connected:
                _ = OnConnectedAsync(e.Serial);
                break;
        }
        return Task.CompletedTask;
    }

    private async Task OnConnectedAsync(string serial)
    {
        try
        {
            await RunPendingEndsAsync(serial, _shutdown.Token).ConfigureAwait(false);
            await RecheckAsync(serial, _shutdown.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "handling the return of device {Serial} failed", serial);
        }
    }
}
