using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Daemon.Modes;

/// <summary>Maps a configured <see cref="ActionEntry"/> (an end action or a named action) to a <see cref="DeviceOps"/> call.</summary>
internal static class ModeActions
{
    public static Task RunAsync(DeviceOps ops, IAdbDevice d, ActionEntry a, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(a);
        var kind = a.Action?.Trim().ToLowerInvariant();
        return kind switch
        {
            "wake" => ops.WakeAsync(d, ct),
            "sleep" => ops.SleepAsync(d, ct),
            "launch" => ops.LaunchAsync(d, ToSpec(a.Launch ?? throw new ArgumentException("Action 'launch' requires a Launch.")), ct),
            "key" => ops.KeyAsync(d, a.Key ?? throw new ArgumentException("Action 'key' requires a Key."), ct),
            null or "" when a.Key is not null => ops.KeyAsync(d, a.Key, ct),
            null or "" when a.Launch is not null => ops.LaunchAsync(d, ToSpec(a.Launch), ct),
            null or "" => throw new ArgumentException("Action entry has no action, key or launch."),
            _ => throw new ArgumentException($"Unknown action '{a.Action}'."),
        };
    }

    /// <summary>A short label for errors and logs, e.g. <c>sleep</c> or <c>key KEYCODE_HOME</c>.</summary>
    public static string Describe(ActionEntry a) =>
        a.Action?.Trim() is { Length: > 0 } action ? action
        : a.Key is not null ? $"key {a.Key}"
        : a.Launch is not null ? "launch"
        : "(empty)";

    private static LaunchSpec ToSpec(LaunchOptions l) =>
        new(l.Component, l.Action, l.Data, l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);
}
