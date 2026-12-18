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

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(spec.Component)) return false;
        var focused = await ops.GetFocusedComponentAsync(d, ct);
        return focused is not null && Normalize(focused) == Normalize(spec.Component);
    }

    public Task ApplyAsync(IAdbDevice d, CancellationToken ct) => ops.LaunchAsync(d, spec, ct);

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
