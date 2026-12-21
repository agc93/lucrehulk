using Lucrehulk.Daemon.Modes;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon;

internal sealed record DaemonStartupOptions(TimeSpan InitialDeviceListTimeout);

/// <summary>
/// Opens the API to requests once persisted modes have been resumed. Until then requests wait (bounded by their own
/// cancellation), so nothing can act on a device before its mode is back in force.
/// </summary>
internal sealed class DaemonReadiness
{
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);

    public Task Ready => _ready.Task;

    public void Open() => _ready.TrySetResult();

    /// <summary>The daemon is stopping, or failed to start: waiting requests are answered with an error.</summary>
    public void Abandon() => _ready.TrySetCanceled();
}

/// <summary>
/// The hosted service that resumes persisted modes, started after the <see cref="DeviceTracker"/>. It waits (bounded)
/// for the tracker's first device list, so resume sees which devices are attached; see
/// <see cref="ModeSupervisor.ResumeAsync"/>. On stop it disposes the supervisor: lease and check timers stop and
/// in-flight device work is cancelled, but active modes are not ended, so the next start resumes them.
/// </summary>
internal sealed class DaemonStartup(DeviceTracker tracker, ModeSupervisor supervisor, DaemonReadiness readiness,
    DaemonStartupOptions options, ILogger<DaemonStartup> logger) : IHostedService
{
    /// <remarks>
    /// A stop requested meanwhile ends this early without an exception: the Generic Host would log a cancelled start as
    /// a failure, with a stack trace. The API then stays closed, and <see cref="DaemonHost"/> reports the cancellation.
    /// </remarks>
    public async Task StartAsync(CancellationToken ct)
    {
        var timeout = options.InitialDeviceListTimeout;
        try
        {
            if (!await tracker.WaitForInitialSnapshotAsync(timeout, ct).ConfigureAwait(false))
            {
                logger.LogWarning("No device list from the adb server within {Timeout}s (is the adb server running?); "
                    + "resuming modes with every device offline. Their states are applied when the devices are seen; a "
                    + "lease that expired while the daemon was down ends without end actions on devices not seen yet "
                    + "(unless the mode runs them on return).", timeout.TotalSeconds);
            }
            await supervisor.ResumeAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            logger.LogInformation("lucrehulkd is stopping before it finished starting");
            return;
        }
        readiness.Open();
        logger.LogInformation("lucrehulkd is ready");
    }

    public Task StopAsync(CancellationToken ct)
    {
        readiness.Abandon();
        supervisor.Dispose();
        return Task.CompletedTask;
    }
}
