using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class SleepAction : IDeviceAction
{
    public string Name => "sleep";

    public string Description => "Put the device to sleep.";

    public EntryRules.Problem? Check(ActionArgs args) => null;

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) => ops.SleepAsync(device, ct);

    public string Describe(ActionArgs args) => Name;
}
