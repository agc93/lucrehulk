using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

internal sealed class KeyAction : IDeviceAction
{
    public string Name => "key";

    public string Description => "Send a key event to the device.";

    public EntryRules.Problem? Check(ActionArgs args) =>
        args.Key is null ? new("key", EntryRules.KeyActionNeedsKey)
        : EntryRules.IsKeycode(args.Key) ? null
        : new("key", EntryRules.InvalidKeycode(args.Key));

    public Task RunAsync(DeviceOps ops, IAdbDevice device, ActionArgs args, CancellationToken ct) =>
        ops.KeyAsync(device, args.Key ?? throw new ArgumentException(EntryRules.KeyActionNeedsKey), ct);

    public string Describe(ActionArgs args) => args.Key is null ? Name : $"{Name} {args.Key}";
}
