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
                ?? throw new ArgumentException("State 'foreground' requires a Launch."))),
            "setting" => new SettingState(mode, saved,
                Require(e.Namespace, "namespace"), Require(e.Key, "key"), Require(e.Value, "value")),
            "" => throw new ArgumentException("State kind is empty."),
            _ => throw new ArgumentException($"Unknown state kind '{e.State}'."),
        };
    }

    private static string[] RequirePorts(StateEntry e, string kind) =>
        e.Ports is { Length: > 0 } p ? p : throw new ArgumentException($"State '{kind}' requires Ports.");

    private static string Require(string? v, string field) =>
        v ?? throw new ArgumentException($"State 'setting' requires {field}.");

    private static LaunchSpec ToSpec(LaunchOptions l) =>
        new(l.Component, l.Action, l.Data, l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);
}
