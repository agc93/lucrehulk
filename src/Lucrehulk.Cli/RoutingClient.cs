using Lucrehulk.Cli.Local;
using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Cli;

/// <summary>
/// The client the CLI uses: the daemon first, and a <see cref="LocalLucrehulkClient"/> for <c>devices</c>, <c>status</c>
/// and the ad-hoc device commands only when nothing could have been sent to the daemon.
/// </summary>
/// <remarks>
/// <para>
/// A local run happens when connecting failed (<see cref="DaemonConnectException"/>) or the socket path cannot be
/// resolved (<see cref="XdgRuntimeDirUnsetException"/>). A daemon that accepted the connection and then failed or timed
/// out is an error, never a local run: the command may already have run, and the daemon may own the device.
/// </para>
/// <para>
/// An action the daemon answers with <see cref="ErrorCodes.UnknownDevice"/> runs locally only when the argument is a
/// device adb lists and the config does not name: the daemon knows nothing about it, so no mode can own it. A
/// configured name or serial the daemon does not know means the two read different configs; the daemon's error stands.
/// </para>
/// <para>
/// The local client is created on first use only, so a broken or missing config never matters while the daemon
/// answers. Modes and <c>recheck</c> always go to the daemon.
/// </para>
/// </remarks>
public sealed class RoutingClient(ILucrehulkClient daemon, Func<LocalLucrehulkClient> local, RunContext context) : ILucrehulkClient
{
    private readonly Lazy<LocalLucrehulkClient> _local = new(local);

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => DaemonFirst(c => c.GetDevicesAsync(ct));

    public Task<StatusResponse> GetStatusAsync(CancellationToken ct) => DaemonFirst(c => c.GetStatusAsync(ct));

    public async Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct)
    {
        try
        {
            await daemon.RunActionAsync(device, request, ct).ConfigureAwait(false);
        }
        catch (Exception e) when (NothingSent(e))
        {
            await _local.Value.RunActionAsync(device, request, ct).ConfigureAwait(false);
        }
        catch (LucrehulkApiException e) when (e.Code == ErrorCodes.UnknownDevice)
        {
            context.DaemonAnswered = true;
            if (await IsConfiguredAsync(device, ct).ConfigureAwait(false)) throw;
            await _local.Value.RunActionAsync(device, request, ct).ConfigureAwait(false);
        }
    }

    public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) =>
        daemon.StartModeAsync(mode, request, ct);

    public Task StopModeAsync(string mode, CancellationToken ct) => daemon.StopModeAsync(mode, ct);

    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) =>
        daemon.RunModeActionAsync(mode, action, ct);

    public Task RecheckAsync(string device, CancellationToken ct) => daemon.RecheckAsync(device, ct);

    /// <summary>Nothing reached a daemon: there is none to reach, so a local run cannot repeat or bypass one.</summary>
    private static bool NothingSent(Exception e) => e is DaemonConnectException or XdgRuntimeDirUnsetException;

    private async Task<T> DaemonFirst<T>(Func<ILucrehulkClient, Task<T>> call)
    {
        try
        {
            return await call(daemon).ConfigureAwait(false);
        }
        catch (Exception e) when (NothingSent(e))
        {
            return await call(_local.Value).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Whether the config names <paramref name="device"/> (by name or serial). A device that is neither configured nor
    /// listed by adb is <see cref="ErrorCodes.UnknownDevice"/> at once, or, with <c>--wait</c>, not configured: the local
    /// run then waits for adb to list it, as it does without a daemon.
    /// </summary>
    private async Task<bool> IsConfiguredAsync(string device, CancellationToken ct)
    {
        try
        {
            return (await _local.Value.ResolveAsync(device, ct).ConfigureAwait(false)).Name is not null;
        }
        catch (LucrehulkApiException e) when (e.Code == ErrorCodes.UnknownDevice && context.Wait is not null)
        {
            return false;
        }
    }
}
