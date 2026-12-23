using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Actions;

/// <summary>The shared argument shape of a device action, whether it came from a config entry, an API request or the CLI.</summary>
public sealed record ActionArgs(string? Key = null, LaunchSpec? Launch = null, string? Package = null, bool Now = false);
