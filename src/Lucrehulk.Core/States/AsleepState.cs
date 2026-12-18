using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>Satisfied by Asleep or Dozing (real devices only reach Dozing after KEYCODE_SLEEP); Dreaming and Awake are not.</summary>
public sealed class AsleepState(DeviceOps ops) : IState
{
    public string Kind => "asleep";

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct) =>
        await ops.GetWakefulnessAsync(d, ct) is Wakefulness.Asleep or Wakefulness.Dozing;

    public Task ApplyAsync(IAdbDevice d, CancellationToken ct) => ops.SleepAsync(d, ct);

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;
}
