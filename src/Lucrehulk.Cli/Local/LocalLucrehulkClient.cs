using System.Diagnostics.CodeAnalysis;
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
/// for when no daemon is running. Built from the pieces the daemon uses: <see cref="DeviceDirectory"/> for names and
/// listing, <see cref="AdHocActions"/> to check and run a command, <see cref="ApiErrors"/> to report failures. Modes
/// need the daemon.
/// </summary>
/// <remarks>
/// Every call that talks to adb first makes sure the server is reachable through <paramref name="connector"/> (which
/// may start it), then reads the device list once (<see cref="IAdbServer.ListDevicesAsync"/>). There is no owner of a
/// device here, so a forced command is the same as a plain one.
/// </remarks>
public sealed class LocalLucrehulkClient(LucrehulkOptions options, IAdbServer server, AdbServerConnector connector,
    DeviceOps ops, RunContext context, TimeProvider time) : ILucrehulkClient
{
    /// <summary>The name an adb device without a config entry is listed under.</summary>
    public const string UnconfiguredName = "-";

    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private readonly DeviceDirectory _devices = new(options);

    /// <summary>
    /// A configured device name, else a configured serial (<see cref="DeviceDirectory"/>), else a serial the adb server
    /// lists now (Name null). An argument that is none of these is never sent to adb.
    /// </summary>
    /// <exception cref="LucrehulkApiException"><see cref="ErrorCodes.UnknownDevice"/>: none of these.</exception>
    public Task<(string? Name, string Serial)> ResolveAsync(string argument, CancellationToken ct) =>
        WithAdbAsync(async () => Resolve(argument, await ListAsync(ct).ConfigureAwait(false)), ct);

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
    /// Checks the request (before any adb traffic), waits up to <see cref="RunContext.Wait"/> for the device to resolve
    /// and be online (one look without a wait: a serial adb does not list yet may appear while waiting) and runs the
    /// command on it.
    /// </summary>
    public async Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct)
    {
        var run = await AdHocActions.BuildAsync(ops, request).ConfigureAwait(false);
        await WithAdbAsync(async () =>
        {
            var list = await WaitReadyAsync(device, ct).ConfigureAwait(false);
            var (_, serial) = Resolve(device, list);
            await AdHocActions.RunAsync(run, server, list, device, serial, ct).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
        MarkRan();
    }

    public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) =>
        Task.FromException<ModeStatus>(NeedsDaemon());

    public Task StopModeAsync(string mode, CancellationToken ct) => Task.FromException(NeedsDaemon());

    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) => Task.FromException(NeedsDaemon());

    public Task RecheckAsync(string device, CancellationToken ct) => Task.FromException(NeedsDaemon());

    private static DaemonUnavailableException NeedsDaemon() =>
        new("Modes need the lucrehulk daemon, which is not running. " + ExitCodes.StartHint);

    /// <summary>Makes sure the adb server is reachable, then runs <paramref name="work"/>; failures are mapped like the daemon's.</summary>
    private async Task<T> WithAdbAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        try
        {
            if (!await connector.TryEnsureReachableAsync(ct).ConfigureAwait(false))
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

    /// <summary>The resolution of <see cref="ResolveAsync"/> against one device list; false when it fails.</summary>
    private bool TryResolve(string argument, AdbList list, out string? name, [NotNullWhen(true)] out string? serial)
    {
        if (_devices.TryResolve(argument, out name, out serial)) return true;
        (name, serial) = (null, list.Lists(argument) ? argument : null);
        return serial is not null;
    }

    private (string? Name, string Serial) Resolve(string argument, AdbList list) =>
        TryResolve(argument, list, out var name, out var serial)
            ? (name, serial)
            : throw new LucrehulkApiException(ErrorCodes.UnknownDevice,
                $"Unknown device '{argument}' (not a configured name or a connected serial)");

    private Task<IReadOnlyList<DeviceInfo>> DevicesAsync(CancellationToken ct) =>
        WithAdbAsync(async () => Devices(await ListAsync(ct).ConfigureAwait(false)), ct);

    /// <summary>The configured devices, then the listed devices without a config entry (by serial).</summary>
    private IReadOnlyList<DeviceInfo> Devices(AdbList list)
    {
        var configured = _devices.List(list, _ => null);
        var configuredSerials = configured.Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);
        return
        [
            .. configured,
            .. list.Devices.Where(d => !configuredSerials.Contains(d.Serial)).OrderBy(d => d.Serial, StringComparer.Ordinal)
                .Select(d => new DeviceInfo(UnconfiguredName, d.Serial, d.Connection, null)),
        ];
    }

    /// <summary>
    /// Reads the device list, then again every <see cref="PollInterval"/> until the device resolves and is online or the
    /// wait is over; returns the last list read.
    /// </summary>
    private async Task<AdbList> WaitReadyAsync(string device, CancellationToken ct)
    {
        var deadline = time.GetUtcNow() + (context.Wait ?? TimeSpan.Zero);
        var list = await ListAsync(ct).ConfigureAwait(false);
        while (!(TryResolve(device, list, out _, out var serial) && list.GetConnection(serial) == DeviceConnection.Online)
            && time.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, time, ct).ConfigureAwait(false);
            list = await ListAsync(ct).ConfigureAwait(false);
        }
        return list;
    }

    /// <summary>Records a successful local run, for the closing note.</summary>
    private void MarkRan()
    {
        context.RanLocally = true;
        context.ConfigDefined = options.Devices.Count + options.Modes.Count > 0;
    }

    /// <summary>One read of the adb device list, as the connection view the shared pieces take.</summary>
    private sealed class AdbList(IReadOnlyList<DeviceSnapshot> devices) : IDeviceConnections
    {
        public IReadOnlyList<DeviceSnapshot> Devices => devices;

        public bool Lists(string serial) => devices.Any(d => d.Serial == serial);

        public DeviceConnection GetConnection(string serial) =>
            devices.FirstOrDefault(d => d.Serial == serial)?.Connection ?? DeviceConnection.Offline;
    }
}
