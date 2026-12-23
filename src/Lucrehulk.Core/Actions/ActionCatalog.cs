using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

/// <summary>The single place where an action kind is defined. Every surface (API, local CLI, config validation, modes) reads it.</summary>
public static class ActionCatalog
{
    public static IReadOnlyList<IDeviceAction> All { get; } =
    [
        new WakeAction(),
        new SleepAction(),
        new HomeAction(),
        new CloseAction(),
        new LaunchAction(),
        new KeyAction(),
    ];

    public static IReadOnlyList<string> Names { get; } = [.. All.Select(a => a.Name)];

    /// <summary>"Unknown action. Use a, b or c." built from <see cref="Names"/>.</summary>
    public static string UnknownMessage { get; } =
        $"Unknown action. Use {string.Join(", ", Names.Take(Names.Count - 1))} or {Names[^1]}.";

    /// <summary>The action called <paramref name="name"/> (trimmed, case-insensitive), or null.</summary>
    public static IDeviceAction? TryGet(string? name)
    {
        var n = name?.Trim();
        return string.IsNullOrEmpty(n) ? null : All.FirstOrDefault(a => string.Equals(a.Name, n, StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>The kind of an entry: its action, else the shorthand (only a key is <c>key</c>, only a launch is <c>launch</c>).</summary>
    public static string? InferName(ActionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        if (entry.Action?.Trim() is { Length: > 0 } action) return action.ToLowerInvariant();
        if (entry.Key is not null) return "key";
        if (entry.Launch is not null) return "launch";
        return null;
    }

    public static ActionArgs ToArgs(ActionEntry entry)
    {
        ArgumentNullException.ThrowIfNull(entry);
        return new ActionArgs(entry.Key, entry.Launch is null ? null : EntryRules.ToSpec(entry.Launch), entry.Package, entry.Now);
    }

    public static ActionArgs ToArgs(AdHocActionRequest request)
    {
        ArgumentNullException.ThrowIfNull(request);
        var l = request.Launch;
        var launch = l is null ? null
            : new LaunchSpec(l.Component, l.Action, l.Data,
                l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);
        return new ActionArgs(string.IsNullOrEmpty(request.Key) ? null : request.Key, launch, request.Package, request.Now);
    }
}
