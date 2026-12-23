using Lucrehulk.Core.Actions;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Daemon.Modes;

/// <summary>Runs a configured <see cref="ActionEntry"/> (an end action or a named action) through the <see cref="ActionCatalog"/>.</summary>
internal static class ModeActions
{
    public static Task RunAsync(DeviceOps ops, IAdbDevice d, ActionEntry a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        var name = ActionCatalog.InferName(a) ?? throw new ArgumentException(EntryRules.EmptyAction);
        var action = ActionCatalog.TryGet(name) ?? throw new ArgumentException(EntryRules.UnknownAction(a.Action));
        return action.RunAsync(ops, d, ActionCatalog.ToArgs(a), ct);
    }

    /// <summary>A short label for errors and logs, e.g. <c>sleep</c> or <c>key KEYCODE_HOME</c>.</summary>
    public static string Describe(ActionEntry a) =>
        ActionCatalog.InferName(a) is not { } name ? "(empty)"
        : ActionCatalog.TryGet(name) is { } action ? action.Describe(ActionCatalog.ToArgs(a))
        : name;
}
