using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class CloseAction : IDeviceAction
{
    public string Name => "close";

    public string Description => "Close an app (the one in front if none is named): gracefully by default, immediately with now.";

    // The never-close list and the home app depend on the device, so they are checked when the action runs.
    public EntryRules.Problem? Check(ActionArgs args) =>
        args.Package is not null && !EntryRules.IsPackageName(args.Package) ? new("package", EntryRules.InvalidPackage(args.Package)) : null;

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) =>
        ops.CloseAsync(device, args.Package, args.Now, ct);

    public string Describe(ActionArgs args) => args.Package is null ? Name : $"{Name} {args.Package}";
}
