using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>Satisfied only when fully <see cref="Wakefulness.Awake"/>; Dreaming and Dozing are not satisfied, so applying wakes the device.</summary>
public sealed class AwakeState(DeviceOps ops) : IState
{
    public string Kind => "awake";

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct) =>
        await ops.GetWakefulnessAsync(d, ct) == Wakefulness.Awake;

    public Task ApplyAsync(IAdbDevice d, CancellationToken ct) => ops.WakeAsync(d, ct);

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;
}
