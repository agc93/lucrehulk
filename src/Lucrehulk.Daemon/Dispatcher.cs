using System.Net.Sockets;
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
/// <remarks>
/// Ad-hoc device commands run in the device's <see cref="DeviceQueue"/> lane, like the supervisor's own work.
/// <para>
/// Cancellation. State-changing work (start, stop, named actions, rechecks, and a forced release with its action) runs
/// under the daemon-lifetime token given to the constructor. The per-call token only bounds how long the caller waits:
/// a client that disconnects abandons the wait, never a committed start or stop. A plain (non-forced) ad-hoc command
/// has committed nothing while it is queued, so the per-call token still removes it from the lane.
/// </para>
/// <para>
/// Force. A forced action releases the device from its owning mode and then runs the action. If the action then fails
/// (or the daemon stops), the device stays released: the release is not rolled back, and the mode's next check no
/// longer applies to that device.
/// </para>
/// </remarks>
public sealed class Dispatcher(LucrehulkOptions options, ModeSupervisor supervisor, IDeviceTracker tracker,
    IAdbServer server, DeviceOps ops, DeviceQueue queue, TimeProvider time,
    CancellationToken lifetime = default) : ILucrehulkClient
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
            throw InMode(device, owner);
        if (tracker.GetConnection(serial) != DeviceConnection.Online)
            throw Unavailable(device);

        Task Work(CancellationToken t) => ActAsync(device, serial, owner, request.Force, run, t);
        try
        {
            // Without force nothing is committed until the command runs, so the caller's token may drop it from the lane.
            await (owner is null ? Work(ct) : Committed(Work, ct)).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw BadRequest(ex.Message); // validation that only the device layer can do
        }
        catch (Exception ex) when (Translate(ex, ct) is { } mapped)
        {
            throw mapped;
        }
    }

    private async Task ActAsync(string device, string serial, string? owner, bool force,
        Func<IAdbDevice, CancellationToken, Task> run, CancellationToken ct)
    {
        if (owner is not null)
        {
            try
            {
                await supervisor.ReleaseDeviceAsync(owner, serial, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is UnknownModeException or ModeNotActiveException)
            {
                // The mode went away first: the device is free either way.
            }
        }
        await queue.RunAsync(serial, async t =>
        {
            // A mode may have claimed the device while a plain (non-forced) action waited in the lane; its states are
            // applied in the same lane after this, so refusing here keeps the action out of the mode.
            if (!force && supervisor.TryGetOwner(serial, out var claimedBy)) throw InMode(device, claimedBy);
            // The connection may have dropped while the work waited in the lane.
            if (tracker.GetConnection(serial) != DeviceConnection.Online) throw Unavailable(device);
            await run(server.GetDevice(serial), t).ConfigureAwait(false);
            return true;
        }, ct).ConfigureAwait(false);
    }

    /// <summary>Runs state-changing work under the daemon lifetime; <paramref name="ct"/> only bounds the wait.</summary>
    private Task Committed(Func<CancellationToken, Task> work, CancellationToken ct)
    {
        var task = Task.Run(() => work(lifetime), CancellationToken.None);
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default); // observed even if the caller stopped waiting
        return task.WaitAsync(ct);
    }

    private async Task<T> Committed<T>(Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var task = Task.Run(() => work(lifetime), CancellationToken.None);
        _ = task.ContinueWith(t => _ = t.Exception, CancellationToken.None, TaskContinuationOptions.OnlyOnFaulted,
            TaskScheduler.Default);
        return await task.WaitAsync(ct).ConfigureAwait(false);
    }

    public async Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct)
    {
        RequireMode(mode);
        if (request is null) throw BadRequest("A request body is required.");
        var lease = ParseLease(request.Lease);
        try
        {
            return await Committed(t => supervisor.StartAsync(mode, lease, t), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex, ct) is { } mapped)
        {
            throw mapped;
        }
    }

    public async Task StopModeAsync(string mode, CancellationToken ct)
    {
        RequireMode(mode);
        try
        {
            await Committed(t => supervisor.StopAsync(mode, t), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex, ct) is { } mapped)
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
            await Committed(t => supervisor.RunNamedActionAsync(mode, action, t), ct).ConfigureAwait(false);
        }
        catch (ModeNotActiveException)
        {
            throw NotActive(mode, action); // stopped between the check and the run
        }
        catch (Exception ex) when (Translate(ex, ct) is { } mapped)
        {
            throw mapped;
        }
    }

    /// <summary>Allowed on a device inside an active mode: it is a hint, not an ad-hoc action.</summary>
    public async Task RecheckAsync(string device, CancellationToken ct)
    {
        var serial = SerialOf(device);
        try
        {
            await Committed(t => supervisor.RecheckAsync(serial, t), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (Translate(ex, ct) is { } mapped)
        {
            throw mapped;
        }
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
        var valid = text.Length <= MaxLeaseTextLength && DurationParser.TryParse(text, out duration);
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

    private static LucrehulkApiException InMode(string device, string mode) =>
        new(ErrorCodes.DeviceInMode, $"Device '{device}' belongs to active mode '{mode}'; stop the mode or force the action.");

    private static LucrehulkApiException Unavailable(string device) =>
        new(ErrorCodes.DeviceUnavailable, $"Device '{device}' is not online.");

    private static LucrehulkApiException NotActive(string mode, string action) =>
        new(ErrorCodes.ModeNotActive, $"Mode '{mode}' is not active; start it before running '{action}'.");

    /// <summary>
    /// Maps the expected failures of the supervisor, the device layer and the adb client; null leaves the exception
    /// alone (an unexpected failure, answered as a generic internal error). The message passed on is the exception's
    /// own, never more.
    /// </summary>
    /// <remarks>
    /// The adb server gone or the connection to it broken (<see cref="SocketException"/>, <see cref="IOException"/>
    /// including <see cref="EndOfStreamException"/>) is <see cref="ErrorCodes.DeviceUnavailable"/>, like an unavailable
    /// device. A refused or malformed adb reply (<see cref="AdbException"/>) and a timeout (<see cref="TimeoutException"/>,
    /// or an <see cref="OperationCanceledException"/> neither the caller nor the daemon asked for: the client's request
    /// timeout) are <see cref="ErrorCodes.DeviceError"/>. A cancellation because the daemon is stopping is
    /// <see cref="ErrorCodes.DaemonUnavailable"/>; one of the caller's own is left alone. Several device failures at once
    /// (an <see cref="AggregateException"/>) are unavailable when every one is, a device error when they are mapped but
    /// mixed, and unexpected if any one is.
    /// </remarks>
    private LucrehulkApiException? Translate(Exception ex, CancellationToken ct) => ex switch
    {
        AggregateException { InnerExceptions: var inner } => TranslateAll(inner, ct),
        _ => TranslateOne(ex, ct),
    };

    private LucrehulkApiException? TranslateOne(Exception ex, CancellationToken ct) => ex switch
    {
        LucrehulkApiException api => api,
        ModeNotActiveException e => new(ErrorCodes.ModeNotActive, e.Message),
        UnknownModeException e => new(ErrorCodes.UnknownMode, e.Message),
        UnknownActionException e => new(ErrorCodes.UnknownAction, e.Message),
        ModeConflictException e => new(ErrorCodes.ModeConflict, e.Message),
        AdbDeviceUnavailableException e => new(ErrorCodes.DeviceUnavailable, e.Message),
        DeviceOperationException e => new(ErrorCodes.DeviceError, e.Message),
        SocketException or IOException => new(ErrorCodes.DeviceUnavailable, $"The adb server cannot be reached: {ex.Message}"),
        AdbException e => new(ErrorCodes.DeviceError, e.Message),
        TimeoutException e => new(ErrorCodes.DeviceError, e.Message),
        OperationCanceledException when ct.IsCancellationRequested => null, // the caller went away
        OperationCanceledException when lifetime.IsCancellationRequested =>
            new(ErrorCodes.DaemonUnavailable, "The daemon is stopping."),
        OperationCanceledException => new(ErrorCodes.DeviceError, "The device or the adb server did not respond in time."),
        _ => null,
    };

    private LucrehulkApiException? TranslateAll(IReadOnlyCollection<Exception> inner, CancellationToken ct)
    {
        var mapped = inner.Select(e => TranslateOne(e, ct)).ToList();
        if (mapped.Count == 0 || mapped.Any(m => m is null)) return null;
        var code = mapped.All(m => m!.Code == ErrorCodes.DeviceUnavailable) ? ErrorCodes.DeviceUnavailable : ErrorCodes.DeviceError;
        return new(code, string.Join("; ", mapped.Select(m => m!.Message)));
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
