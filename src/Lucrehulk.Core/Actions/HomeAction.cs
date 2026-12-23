using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class HomeAction : IDeviceAction
{
    public string Name => "home";

    public string Description => "Wake the device if needed and go to the home screen.";

    public EntryRules.Problem? Check(ActionArgs args) => null;

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) => ops.HomeAsync(device, ct);

    public string Describe(ActionArgs args) => Name;
}
