using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class LaunchAction : IDeviceAction
{
    public string Name => "launch";

    public string Description => "Launch an app or intent on the device.";

    public EntryRules.Problem? Check(ActionArgs args) =>
        args.Launch is null ? new("launch", EntryRules.LaunchActionNeedsLaunch)
        : EntryRules.LaunchError(args.Launch) is { } message ? new("launch", message)
        : null;

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) =>
        ops.LaunchAsync(device, args.Launch ?? throw new ArgumentException(EntryRules.LaunchActionNeedsLaunch), ct);

    public string Describe(ActionArgs args) => Name;
}
