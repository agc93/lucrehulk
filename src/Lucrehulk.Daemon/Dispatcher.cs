using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Devices;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;

namespace Lucrehulk.Daemon;

/// <summary>
/// The daemon's request logic, independent of transport. Resolves configured devices (by name or serial, through
/// <see cref="DeviceDirectory"/>) and mode names, validates requests, and reports every expected failure as a
/// <see cref="LucrehulkApiException"/> with one of the <see cref="ErrorCodes"/>. Anything else is unexpected and propagates for the transport to turn into a generic internal error.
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

    private readonly DeviceDirectory _devices = new(options);

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => Task.FromResult(Devices());

    public Task<StatusResponse> GetStatusAsync(CancellationToken ct) =>
        Task.FromResult(new StatusResponse(Devices(), supervisor.GetAll()));

    public async Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct)
    {
        var (_, serial) = _devices.Resolve(device);
        if (request is null) throw ApiErrors.BadRequest("A request body is required.");
        var run = await AdHocActions.BuildAsync(ops, request);

        if (supervisor.TryGetOwner(serial, out var owner) && !request.Force)
            throw InMode(device, owner);
        if (tracker.GetConnection(serial) != DeviceConnection.Online)
            throw ApiErrors.Unavailable(device);

        Task Work(CancellationToken t) => ActAsync(device, serial, owner, request.Force, run, t);
        try
        {
            // Without force nothing is committed until the command runs, so the caller's token may drop it from the lane.
            await (owner is null ? Work(ct) : Committed(Work, ct)).ConfigureAwait(false);
        }
        catch (ArgumentException ex)
        {
            throw ApiErrors.BadRequest(ex.Message); // validation that only the device layer can do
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
            if (tracker.GetConnection(serial) != DeviceConnection.Online) throw ApiErrors.Unavailable(device);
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
        if (request is null) throw ApiErrors.BadRequest("A request body is required.");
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
        var (_, serial) = _devices.Resolve(device);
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
        _devices.List(tracker, serial => supervisor.TryGetOwner(serial, out var owner) ? owner : null);

    private ModeOptions RequireMode(string mode) =>
        mode is not null && options.Modes.TryGetValue(mode, out var m)
            ? m
            : throw new LucrehulkApiException(ErrorCodes.UnknownMode, $"Unknown mode '{mode}'.");

    private Lease ParseLease(string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            throw ApiErrors.BadRequest("A lease is required (for example 30s, 5m, 1h or infinite).");
        if (text == "infinite") return Lease.Infinite;
        var duration = TimeSpan.Zero;
        var valid = text.Length <= MaxLeaseTextLength && DurationParser.TryParse(text, out duration);
        if (!valid)
            throw ApiErrors.BadRequest($"Invalid lease '{Truncate(text)}'. Use a positive duration such as 30s, 5m or 1h, or 'infinite'.");
        if (duration > MaxLease)
            throw ApiErrors.BadRequest($"Lease '{text}' is longer than the maximum of {MaxLease.TotalDays:0} days.");
        return Lease.For(duration, time);
    }

    private static string Truncate(string s) => s.Length <= 40 ? s : s[..40] + "...";

    private static LucrehulkApiException InMode(string device, string mode) =>
        new(ErrorCodes.DeviceInMode, $"Device '{device}' belongs to active mode '{mode}'; stop the mode or force the action.");

    private static LucrehulkApiException NotActive(string mode, string action) =>
        new(ErrorCodes.ModeNotActive, $"Mode '{mode}' is not active; start it before running '{action}'.");

    /// <summary>
    /// Maps the expected failures of the supervisor (<see cref="ModeErrors"/>), the device layer and the adb client
    /// (<see cref="ApiErrors.Translate"/>); null leaves the exception alone (an unexpected failure, answered as a generic
    /// internal error).
    /// </summary>
    private LucrehulkApiException? Translate(Exception ex, CancellationToken ct) =>
        ApiErrors.Translate(ex, ct, lifetime, ModeErrors);

    private static LucrehulkApiException? ModeErrors(Exception ex) => ex switch
    {
        ModeNotActiveException e => new(ErrorCodes.ModeNotActive, e.Message),
        UnknownModeException e => new(ErrorCodes.UnknownMode, e.Message),
        UnknownActionException e => new(ErrorCodes.UnknownAction, e.Message),
        ModeConflictException e => new(ErrorCodes.ModeConflict, e.Message),
        _ => null,
    };
}
