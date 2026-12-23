using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class WakeAction : IDeviceAction
{
    public string Name => "wake";

    public string Description => "Wake the device.";

    public EntryRules.Problem? Check(ActionArgs args) => null;

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) => ops.WakeAsync(device, ct);

    public string Describe(ActionArgs args) => Name;
}
