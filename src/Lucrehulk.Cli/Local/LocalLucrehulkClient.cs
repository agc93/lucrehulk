using System.Net.Sockets;
using Lucrehulk.Adb;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Devices;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Cli.Local;

/// <summary>
/// Runs <c>devices</c>, <c>status</c> and the ad-hoc device commands in this process, straight against the adb server,
/// for when no daemon is running. Built from the pieces the daemon uses: <see cref="DeviceDirectory"/> to resolve and
/// list devices (given the adb device list, so a serial adb lists works too), <see cref="AdHocActions"/> to check and run a command, <see cref="ApiErrors"/> to report failures. Modes
/// need the daemon.
/// </summary>
/// <remarks>
/// Every call that talks to adb first makes sure the server is reachable through <paramref name="connector"/> (which
/// may start it), then reads the device list once (<see cref="IAdbServer.ListDevicesAsync"/>). With
/// <see cref="RunContext.Wait"/> a device command instead reads the list until the device is online, also while the
/// server does not answer yet (the start command still runs at most once). There is no owner of a device here, so a
/// forced command is the same as a plain one.
/// </remarks>
public sealed class LocalLucrehulkClient(LucrehulkOptions options, IAdbServer server, AdbServerConnector connector,
    DeviceOps ops, RunContext context, TimeProvider time) : ILucrehulkClient
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly DeviceDirectory _devices = new(options);

    /// <summary>
    /// Whether the config names <paramref name="argument"/>, as a device name or a configured serial. Reads only the
    /// config: no adb traffic.
    /// </summary>
    public bool IsConfigured(string argument) => _devices.IsConfigured(argument);

    public async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct)
    {
        var devices = await DevicesAsync(ct).ConfigureAwait(false);
        MarkRan();
        return devices;
    }

    public async Task<StatusResponse> GetStatusAsync(CancellationToken ct)
    {
        var devices = await DevicesAsync(ct).ConfigureAwait(false);
        IReadOnlyList<ModeStatus> modes =
        [
            .. options.Modes.Keys.Order(StringComparer.Ordinal)
                .Select(m => new ModeStatus(m, false, null, new Dictionary<string, DeviceModeStatus>())),
        ];
        MarkRan();
        return new StatusResponse(devices, modes);
    }

    /// <summary>
    /// Checks the request (before any adb traffic), waits up to <see cref="RunContext.Wait"/> for the adb server to
    /// answer and the device to resolve and be online (one look without a wait: a serial adb does not list yet may
    /// appear while waiting) and runs the command on it.
    /// </summary>
    public async Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct)
    {
        var run = await AdHocActions.BuildAsync(ops, request).ConfigureAwait(false);
        await WithAdbAsync(async () =>
        {
            var list = await WaitReadyAsync(device, ct).ConfigureAwait(false);
            var (_, serial) = _devices.Resolve(device, list);
            await AdHocActions.RunAsync(run, server, list, device, serial, ct).ConfigureAwait(false);
            return true;
        }, waitsForServer: context.Wait is not null, ct).ConfigureAwait(false);
        MarkRan();
    }

    public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) =>
        Task.FromException<ModeStatus>(NeedsDaemon());

    public Task StopModeAsync(string mode, CancellationToken ct) => Task.FromException(NeedsDaemon());

    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) => Task.FromException(NeedsDaemon());

    public Task RecheckAsync(string device, CancellationToken ct) => Task.FromException(NeedsDaemon());

    private static DaemonUnavailableException NeedsDaemon() =>
        new("Modes need the lucrehulk daemon, which is not running. " + ExitCodes.StartHint);

    /// <summary>
    /// Makes sure the adb server is reachable (which may start it, once; a problem that did not stop it is a warning),
    /// then runs <paramref name="work"/>; failures are mapped like the daemon's. An unreachable server fails at once, unless <paramref name="waitsForServer"/>: then
    /// <paramref name="work"/> runs anyway and waits for it.
    /// </summary>
    private async Task<T> WithAdbAsync<T>(Func<Task<T>> work, bool waitsForServer, CancellationToken ct)
    {
        try
        {
            if (await connector.TryEnsureReachableAsync(ct).ConfigureAwait(false))
            {
                // Such as a start command that never exits: it cost its wait limit, and the user should fix it.
                if (connector.LastWarning is { } warning) context.Warn(warning);
            }
            else if (!waitsForServer)
                throw ApiErrors.AdbServerUnreachable(connector.LastFailure ?? "unknown reason");
            return await work().ConfigureAwait(false);
        }
        catch (Exception ex) when (ApiErrors.Translate(ex, ct, CancellationToken.None) is { } mapped)
        {
            throw mapped;
        }
    }

    private async Task<AdbList> ListAsync(CancellationToken ct) =>
        new(await server.ListDevicesAsync(ct).ConfigureAwait(false));

    private Task<IReadOnlyList<DeviceInfo>> DevicesAsync(CancellationToken ct) =>
        WithAdbAsync(async () => _devices.List(await ListAsync(ct).ConfigureAwait(false), includeUnconfigured: true),
            waitsForServer: false, ct);

    /// <summary>
    /// Reads the device list, then again every <see cref="PollInterval"/> until the device resolves and is online or the
    /// wait is over; returns the last list read. An adb server that does not answer (the list fails to connect, or the
    /// connection breaks) is not ready yet either: the wait goes on, and if the server still does not answer when it
    /// is over, that is the error.
    /// </summary>
    private async Task<AdbList> WaitReadyAsync(string device, CancellationToken ct)
    {
        var deadline = time.GetUtcNow() + (context.Wait ?? TimeSpan.Zero);
        while (true)
        {
            var (list, failure) = await TryListAsync(ct).ConfigureAwait(false);
            if (list is not null && _devices.TryResolve(device, list, out _, out var serial)
                && list.GetConnection(serial) == DeviceConnection.Online)
                return list;
            if (time.GetUtcNow() >= deadline)
                return list ?? throw ApiErrors.AdbServerUnreachable(connector.LastFailure ?? failure!);
            await Task.Delay(PollInterval, time, ct).ConfigureAwait(false);
        }
    }

    /// <summary>One read of the device list, or why the adb server did not answer.</summary>
    private async Task<(AdbList? List, string? Failure)> TryListAsync(CancellationToken ct)
    {
        try
        {
            return (await ListAsync(ct).ConfigureAwait(false), null);
        }
        catch (Exception e) when (e is SocketException or IOException)
        {
            return (null, e.Message);
        }
    }

    /// <summary>Records what the config defines, after a successful run, for the closing note.</summary>
    private void MarkRan() => context.ConfigDefined = options.Devices.Count + options.Modes.Count > 0;

    /// <summary>One read of the adb device list, as the connection view the shared pieces take.</summary>
    private sealed class AdbList(IReadOnlyList<DeviceSnapshot> devices) : IDeviceConnections
    {
        public IEnumerable<string> ListedSerials => devices.Select(d => d.Serial);

        public DeviceConnection GetConnection(string serial) =>
            devices.FirstOrDefault(d => d.Serial == serial)?.Connection ?? DeviceConnection.Offline;
    }
}
