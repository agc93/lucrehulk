namespace Lucrehulk.Daemon.Modes;

public sealed class UnknownModeException(string mode) : Exception($"Unknown mode '{mode}'.")
{
    public string Mode { get; } = mode;
}

public sealed class UnknownActionException(string mode, string action)
    : Exception($"Mode '{mode}' has no action named '{action}'.")
{
    public string Mode { get; } = mode;

    public string Action { get; } = action;
}

public sealed class ModeConflictException(string mode, string owner)
    : Exception($"Mode '{mode}' cannot start: one of its devices belongs to active mode '{owner}'.")
{
    public string Mode { get; } = mode;

    public string Owner { get; } = owner;
}

/// <summary>A named action was requested for a mode that is not active (or is ending).</summary>
public sealed class ModeNotActiveException(string mode, string action)
    : InvalidOperationException($"Mode '{mode}' is not active; start it before running '{action}'.")
{
    public string Mode { get; } = mode;
}
