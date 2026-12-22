using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>
/// Satisfied when the app has focus on any display. By default any activity of the launch component's package counts, because apps
/// often hand over from the launched activity to another one. <c>focus</c> narrows this to one activity
/// (<c>package/Activity</c>; shorthand <c>pkg/.Main</c> and qualified <c>pkg/pkg.Main</c> compare equal) or names the
/// package to expect. A launch without a Component (action-only) and without <c>focus</c> cannot be checked, so the
/// check is always false and apply always launches.
/// </summary>
public sealed class ForegroundState(DeviceOps ops, LaunchSpec spec, string? focus = null) : IState
{
    // A package, or package/Activity when one particular activity is required.
    private readonly string? _expected =
        focus ?? (string.IsNullOrEmpty(spec.Component) ? null : PackageOf(spec.Component));

    public string Kind => "foreground";

    /// <summary>
    /// True when the state can be checked (something is expected to have focus). Otherwise it never checks true, so
    /// there is no point waiting for it to.
    /// </summary>
    public bool IsCheckable => _expected is not null;

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct)
    {
        if (_expected is null) return false;
        return (await ops.GetFocusedComponentsAsync(d, ct)).Any(Matches);
    }

    private bool Matches(string focused) => _expected!.Contains('/')
        ? Normalize(focused) == Normalize(_expected)
        : PackageOf(focused) == _expected;

    /// <summary>
    /// Launches the spec, unless the lock screen (or the notification shade) has focus: an app started behind the
    /// keyguard never gets focus, so launching would only repeat at every check (and with <c>force_stop</c> restart the
    /// app each time). That case throws a <see cref="DeviceOperationException"/> naming the cause instead.
    /// </summary>
    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        var focused = await ops.GetFocusedComponentsAsync(d, ct);
        if (focused.Count > 0 && focused.All(DeviceOps.IsLockScreenFocus))
            throw new DeviceOperationException(LockedMessage);
        await ops.LaunchAsync(d, spec, ct);
    }

    /// <summary>The error recorded while the keyguard or notification shade has focus.</summary>
    public const string LockedMessage =
        "the device is locked or the notification shade has focus; unlock it or remove the lock screen";

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;

    private static string PackageOf(string component)
    {
        var slash = component.IndexOf('/');
        return slash < 0 ? component : component[..slash];
    }

    internal static string Normalize(string component)
    {
        var slash = component.IndexOf('/');
        if (slash < 0) return component;
        var pkg = component[..slash];
        var activity = component[(slash + 1)..];
        return activity.StartsWith('.') ? $"{pkg}/{pkg}{activity}" : component;
    }
}
