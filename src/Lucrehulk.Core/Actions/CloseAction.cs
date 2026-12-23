using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class CloseAction : IDeviceAction
{
    public string Name => "close";

    public string Description => "Close an app (the one in front if none is named): gracefully by default, immediately with now.";

    // The system packages are refused here, before any device traffic (checked before the pattern so that "android",
    // which has no dot, gets the reason). The home app depends on the device, so it is checked when the action runs.
    public EntryRules.Problem? Check(ActionArgs args) =>
        args.Package is not { } package ? null
        : EntryRules.IsNeverClosed(package) ? new("package", EntryRules.NeverClosed(package))
        : EntryRules.IsPackageName(package) ? null
        : new("package", EntryRules.InvalidPackage(package));

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) =>
        ops.CloseAsync(device, args.Package, args.Now, ct);

    public string Describe(ActionArgs args) => args.Package is null ? Name : $"{Name} {args.Package}";
}
