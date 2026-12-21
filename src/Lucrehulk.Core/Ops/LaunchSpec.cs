namespace Lucrehulk.Core.Ops;

public sealed record LaunchSpec(string? Component = null, string? Action = null, string? DataUri = null,
    IReadOnlyDictionary<string, string>? Extras = null, bool ForceStop = false);
