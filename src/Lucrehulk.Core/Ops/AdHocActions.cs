using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Devices;

namespace Lucrehulk.Core.Ops;

/// <summary>
/// Turns an <see cref="AdHocActionRequest"/> into a checked device call and runs it: the steps of an ad-hoc request
/// that the daemon and the local client share.
/// </summary>
public static class AdHocActions
{
    /// <summary>
    /// Checks the request and builds the device call. The built call is dry-run against a device that rejects any
    /// command, so the argument validation of <see cref="DeviceOps"/> runs before anything is released or sent.
    /// </summary>
    /// <exception cref="LucrehulkApiException">
    /// <see cref="ErrorCodes.BadRequest"/>: no request, a missing or unknown action, or an argument <see cref="DeviceOps"/>
    /// rejects.
    /// </exception>
    public static async Task<Func<IAdbDevice, CancellationToken, Task>> BuildAsync(DeviceOps ops, AdHocActionRequest? request)
    {
        ArgumentNullException.ThrowIfNull(ops);
        if (request is null) throw ApiErrors.BadRequest("A request body is required.");
        Func<IAdbDevice, CancellationToken, Task> run = request.Action?.Trim().ToLowerInvariant() switch
        {
            "wake" => ops.WakeAsync,
            "sleep" => ops.SleepAsync,
            "key" => string.IsNullOrEmpty(request.Key)
                ? throw ApiErrors.BadRequest("Action 'key' requires a key.")
                : (d, t) => ops.KeyAsync(d, request.Key, t),
            "launch" => request.Launch is null
                ? throw ApiErrors.BadRequest("Action 'launch' requires a launch object.")
                : LaunchCall(ops, request.Launch),
            _ => throw ApiErrors.BadRequest("Unknown action. Use wake, sleep, launch or key."),
        };

        try
        {
            await run(new RejectingDevice(), CancellationToken.None).ConfigureAwait(false);
        }
        catch (RejectingDevice.CommandReached)
        {
        }
        catch (ArgumentException ex)
        {
            throw ApiErrors.BadRequest(ex.Message);
        }
        return run;
    }

    /// <summary>
    /// Runs a call built by <see cref="BuildAsync"/> on the device with <paramref name="serial"/>, if
    /// <paramref name="connections"/> has it online. Other failures propagate unchanged, for the caller to map with
    /// <see cref="ApiErrors.Translate"/> under its own tokens.
    /// </summary>
    /// <param name="device">The device as the caller named it, for the error message.</param>
    /// <exception cref="LucrehulkApiException">
    /// <see cref="ErrorCodes.DeviceUnavailable"/>: the device is not online (nothing is sent).
    /// <see cref="ErrorCodes.BadRequest"/>: an argument that only the device layer can reject (an
    /// <see cref="ArgumentException"/> from the call, such as a request too long for adb).
    /// </exception>
    public static async Task RunAsync(Func<IAdbDevice, CancellationToken, Task> run, IAdbServer server,
        IDeviceConnections connections, string device, string serial, CancellationToken ct)
    {
        RequireOnline(connections, device, serial);
        try
        {
            await run(server.GetDevice(serial), ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw ApiErrors.BadRequest(ex.Message);
        }
    }

    /// <summary>Throws <see cref="ApiErrors.Unavailable"/> unless <paramref name="connections"/> has the device online.</summary>
    /// <param name="device">The device as the caller named it, for the error message.</param>
    public static void RequireOnline(IDeviceConnections connections, string device, string serial)
    {
        ArgumentNullException.ThrowIfNull(connections);
        if (connections.GetConnection(serial) != DeviceConnection.Online) throw ApiErrors.Unavailable(device);
    }

    private static Func<IAdbDevice, CancellationToken, Task> LaunchCall(DeviceOps ops, LaunchRequest l)
    {
        var spec = new LaunchSpec(l.Component, l.Action, l.Data,
            l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);
        return (d, t) => ops.LaunchAsync(d, spec, t);
    }

    private sealed class RejectingDevice : IAdbDevice
    {
        public sealed class CommandReached : Exception;

        public string Serial => "";

        public Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct) => throw new CommandReached();

        public Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct) => throw new CommandReached();

        public Task AddReverseAsync(PortRule rule, CancellationToken ct) => throw new CommandReached();

        public Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct) => throw new CommandReached();

        public Task AddForwardAsync(PortRule rule, CancellationToken ct) => throw new CommandReached();
    }
}
