using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;

namespace Lucrehulk.Daemon;

/// <summary>
/// The daemon's request logic, independent of transport. Resolves configured device and mode names, validates requests,
/// and reports every expected failure as a <see cref="LucrehulkApiException"/> with one of the <see cref="ErrorCodes"/>.
/// Anything else is unexpected and propagates for the transport to turn into a generic internal error.
/// </summary>
/// <remarks>Ad-hoc device commands run in the device's <see cref="DeviceQueue"/> lane, like the supervisor's own work.</remarks>
public sealed class Dispatcher(LucrehulkOptions options, ModeSupervisor supervisor, IDeviceTracker tracker,
    IAdbServer server, DeviceOps ops, DeviceQueue queue, TimeProvider time) : ILucrehulkClient
{
    /// <summary>Longest accepted lease. Longer values are far more likely a typo than an intent.</summary>
    public static readonly TimeSpan MaxLease = TimeSpan.FromDays(366);

    private const int MaxLeaseTextLength = 32;

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => Task.FromResult(Devices());

    public Task<StatusResponse> GetStatusAsync(CancellationToken ct) =>
        Task.FromResult(new StatusResponse(Devices(), supervisor.GetAll()));

    public async Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct)
    {
        var serial = SerialOf(device);
        if (request is null) throw BadRequest("A request body is required.");
        var run = await ParseActionAsync(request);

        if (supervisor.TryGetOwner(serial, out var owner) && !request.Force)
            throw new LucrehulkApiException(ErrorCodes.DeviceInMode,
                $"Device '{device}' belongs to active mode '{owner}'; stop the mode or force the action.");
        if (tracker.GetConnection(serial) != DeviceConnection.Online)
            throw Unavailable(device);

        if (owner is not null)
            await supervisor.ReleaseDeviceAsync(owner, serial, ct).ConfigureAwait(false);

        try
        {
            await queue.RunAsync(serial, async t =>
            {
                // The connection may have dropped while the work waited in the lane.
                if (tracker.GetConnection(serial) != DeviceConnection.Online) throw Unavailable(device);
                await run(server.GetDevice(serial), t).ConfigureAwait(false);
                return true;
            }, ct).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw BadRequest(ex.Message); // validation that only the device layer can do
        }
        catch (Exception ex) when (Translate(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    public async Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct)
    {
        RequireMode(mode);
        if (request is null) throw BadRequest("A request body is required.");
        var lease = ParseLease(request.Lease);
        try
        {
            return await supervisor.StartAsync(mode, lease, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    public async Task StopModeAsync(string mode, CancellationToken ct)
    {
        RequireMode(mode);
        try
        {
            await supervisor.StopAsync(mode, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    public async Task RunModeActionAsync(string mode, string action, CancellationToken ct)
    {
        var m = RequireMode(mode);
        if (!m.Actions.ContainsKey(action))
            throw new LucrehulkApiException(ErrorCodes.UnknownAction, $"Mode '{mode}' has no action named '{action}'.");
        if (supervisor.GetStatus(mode) is not { Active: true })
            throw NotActive(mode, action);
        try
        {
            await supervisor.RunNamedActionAsync(mode, action, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex is not AdbDeviceUnavailableException)
        {
            throw NotActive(mode, action); // stopped between the check and the run
        }
        catch (Exception ex) when (Translate(ex) is { } mapped)
        {
            throw mapped;
        }
    }

    /// <summary>Allowed on a device inside an active mode: it is a hint, not an ad-hoc action.</summary>
    public async Task RecheckAsync(string device, CancellationToken ct)
    {
        var serial = SerialOf(device);
        await supervisor.RecheckAsync(serial, ct).ConfigureAwait(false);
    }

    private IReadOnlyList<DeviceInfo> Devices() =>
    [
        .. options.Devices.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d =>
            new DeviceInfo(d.Key, d.Value.Serial, tracker.GetConnection(d.Value.Serial),
                supervisor.TryGetOwner(d.Value.Serial, out var owner) ? owner : null)),
    ];

    private string SerialOf(string device) =>
        device is not null && options.Devices.TryGetValue(device, out var d)
            ? d.Serial
            : throw new LucrehulkApiException(ErrorCodes.UnknownDevice, $"Unknown device '{device}'.");

    private ModeOptions RequireMode(string mode) =>
        mode is not null && options.Modes.TryGetValue(mode, out var m)
            ? m
            : throw new LucrehulkApiException(ErrorCodes.UnknownMode, $"Unknown mode '{mode}'.");

    private Lease ParseLease(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw BadRequest("A lease is required (for example 30s, 5m, 1h or infinite).");
        if (text == "infinite") return Lease.Infinite;
        var duration = TimeSpan.Zero;
        var valid = text.Length <= MaxLeaseTextLength;
        try
        {
            valid = valid && DurationParser.TryParse(text, out duration);
        }
        catch (OverflowException)
        {
            valid = false; // DurationParser does not guard a value too large for a TimeSpan
        }
        if (!valid)
            throw BadRequest($"Invalid lease '{Truncate(text)}'. Use a positive duration such as 30s, 5m or 1h, or 'infinite'.");
        if (duration > MaxLease)
            throw BadRequest($"Lease '{text}' is longer than the maximum of {MaxLease.TotalDays:0} days.");
        return Lease.For(duration, time);
    }

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40] + "...";

    /// <summary>
    /// Checks the request and builds the device call. The built call is dry-run against a device that rejects any
    /// command, so the argument validation of <see cref="DeviceOps"/> runs before anything is released or sent.
    /// </summary>
    private async Task<Func<IAdbDevice, CancellationToken, Task>> ParseActionAsync(AdHocActionRequest r)
    {
        Func<IAdbDevice, CancellationToken, Task> run = r.Action?.Trim().ToLowerInvariant() switch
        {
            "wake" => ops.WakeAsync,
            "sleep" => ops.SleepAsync,
            "key" => string.IsNullOrEmpty(r.Key)
                ? throw BadRequest("Action 'key' requires a key.")
                : (d, t) => ops.KeyAsync(d, r.Key, t),
            "launch" => r.Launch is null
                ? throw BadRequest("Action 'launch' requires a launch object.")
                : LaunchCall(r.Launch),
            _ => throw BadRequest("Unknown action. Use wake, sleep, launch or key."),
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
            throw BadRequest(ex.Message);
        }
        return run;
    }

    private Func<IAdbDevice, CancellationToken, Task> LaunchCall(LaunchRequest l)
    {
        var spec = new LaunchSpec(l.Component, l.Action, l.Data,
            l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);
        return (d, t) => ops.LaunchAsync(d, spec, t);
    }

    private static LucrehulkApiException BadRequest(string message) => new(ErrorCodes.BadRequest, message);

    private static LucrehulkApiException Unavailable(string device) =>
        new(ErrorCodes.DeviceUnavailable, $"Device '{device}' is not online.");

    private static LucrehulkApiException NotActive(string mode, string action) =>
        new(ErrorCodes.ModeNotActive, $"Mode '{mode}' is not active; start it before running '{action}'.");

    /// <summary>Maps the expected failures of the supervisor and the device layer; null leaves the exception alone.</summary>
    private static LucrehulkApiException? Translate(Exception ex) => ex switch
    {
        LucrehulkApiException api => api,
        UnknownModeException e => new(ErrorCodes.UnknownMode, e.Message),
        UnknownActionException e => new(ErrorCodes.UnknownAction, e.Message),
        ModeConflictException e => new(ErrorCodes.ModeConflict, e.Message),
        AdbDeviceUnavailableException e => new(ErrorCodes.DeviceUnavailable, e.Message),
        DeviceOperationException e => new(ErrorCodes.DeviceError, e.Message),
        AggregateException { InnerExceptions: var inner } when inner.All(i => i is DeviceOperationException) =>
            new(ErrorCodes.DeviceError, string.Join("; ", inner.Select(i => i.Message))),
        _ => null,
    };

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
