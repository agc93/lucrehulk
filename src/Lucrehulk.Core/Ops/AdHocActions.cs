using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Core.Ops;

/// <summary>Turns an <see cref="AdHocActionRequest"/> into a checked device call.</summary>
public static class AdHocActions
{
    /// <summary>
    /// Checks the request and builds the device call. The built call is dry-run against a device that rejects any
    /// command, so the argument validation of <see cref="DeviceOps"/> runs before anything is released or sent.
    /// </summary>
    /// <exception cref="LucrehulkApiException">
    /// <see cref="ErrorCodes.BadRequest"/>: a missing or unknown action, or an argument <see cref="DeviceOps"/> rejects.
    /// </exception>
    public static async Task<Func<IAdbDevice, CancellationToken, Task>> BuildAsync(DeviceOps ops, AdHocActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(ops);
        ArgumentNullException.ThrowIfNull(request);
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
