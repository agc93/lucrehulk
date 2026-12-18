using Lucrehulk.Core;

namespace Lucrehulk.Daemon;

/// <summary>Where the daemon reads its configuration, keeps its state file and listens.</summary>
/// <param name="ConfigDir">Directory of the configuration files (<c>*.toml</c>, <c>*.json</c>, <c>*.yaml</c>).</param>
/// <param name="StateDir">Directory of the persisted state file.</param>
/// <param name="SocketPath">The Unix socket of the API; its directory is created with mode 0700.</param>
public sealed record DaemonPaths(string ConfigDir, string StateDir, string SocketPath)
{
    /// <summary>The XDG locations (see <see cref="LucrehulkPaths"/>).</summary>
    /// <exception cref="XdgRuntimeDirUnsetException">XDG_RUNTIME_DIR is unset, empty or relative.</exception>
    public static DaemonPaths FromXdg(LucrehulkPaths paths)
    {
        ArgumentNullException.ThrowIfNull(paths);
        return new DaemonPaths(paths.ConfigDir, paths.StateDir, paths.SocketPath);
    }
}
