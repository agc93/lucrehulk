using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

public static class StateFactory
{
    public static IState Create(string mode, StateEntry e, DeviceOps ops, ISavedSettings saved)
    {
        ArgumentNullException.ThrowIfNull(e);
        var kind = e.State?.Trim().ToLowerInvariant() ?? "";
        return kind switch
        {
            "awake" => new AwakeState(ops),
            "asleep" => new AsleepState(ops),
            "reverse" => new ReverseState(RequirePorts(e, kind)),
            "forward" => new ForwardState(RequirePorts(e, kind)),
            "foreground" => new ForegroundState(ops, ToSpec(e.Launch
                ?? throw new ArgumentException(EntryRules.ForegroundNeedsLaunch)), RequireValidFocus(e.Focus)),
            "setting" => new SettingState(mode, saved,
                Require(e.Namespace, "namespace"), Require(e.Key, "key"), Require(e.Value, "value")),
            "" => throw new ArgumentException("State kind is empty."),
            _ => throw new ArgumentException($"Unknown state kind '{e.State}'."),
        };
    }

    private static string? RequireValidFocus(string? focus) =>
        EntryRules.FocusError(focus) is { } error ? throw new ArgumentException(error) : focus;

    private static string[] RequirePorts(StateEntry e, string kind) =>
        e.Ports is { Length: > 0 } p ? p : throw new ArgumentException(EntryRules.StateRequires(kind, "Ports"));

    private static string Require(string? v, string field) =>
        v ?? throw new ArgumentException(EntryRules.StateRequires("setting", field));

    private static LaunchSpec ToSpec(LaunchOptions l) => EntryRules.ToSpec(l);
}
