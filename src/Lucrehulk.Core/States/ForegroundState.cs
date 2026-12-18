using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>
/// Satisfied when the focused component equals the launch component (shorthand <c>pkg/.Main</c> and qualified
/// <c>pkg/pkg.Main</c> compare equal). A launch without a Component (action-only) cannot be checked by component
/// equality, so the check is always false and apply always launches.
/// </summary>
public sealed class ForegroundState(DeviceOps ops, LaunchSpec spec) : IState
{
    public string Kind => "foreground";

    /// <summary>
    /// True when the state can be checked (the launch names a component). An action-only launch never checks true,
    /// so there is no point waiting for it to.
    /// </summary>
    public bool IsCheckable => !string.IsNullOrEmpty(spec.Component);

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(spec.Component)) return false;
        var focused = await ops.GetFocusedComponentAsync(d, ct);
        return focused is not null && Normalize(focused) == Normalize(spec.Component);
    }

    /// <summary>
    /// Launches the spec, unless the lock screen (or the notification shade) has focus: an app started behind the
    /// keyguard never gets focus, so launching would only repeat at every check (and with <c>force_stop</c> restart the
    /// app each time). That case throws a <see cref="DeviceOperationException"/> naming the cause instead.
    /// </summary>
    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        if (DeviceOps.IsLockScreenFocus(await ops.GetFocusedComponentAsync(d, ct)))
            throw new DeviceOperationException(LockedMessage);
        await ops.LaunchAsync(d, spec, ct);
    }

    /// <summary>The error recorded while the keyguard or notification shade has focus.</summary>
    public const string LockedMessage =
        "the device is locked or the notification shade has focus; unlock it or remove the lock screen";

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;

    internal static string Normalize(string component)
    {
        var slash = component.IndexOf('/');
        if (slash < 0) return component;
        var pkg = component[..slash];
        var activity = component[(slash + 1)..];
        return activity.StartsWith('.') ? $"{pkg}/{pkg}{activity}" : component;
    }
}
