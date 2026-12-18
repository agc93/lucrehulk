using Xdg.Directories;

namespace Lucrehulk.Core;

/// <summary>
/// Thin adapter over <see cref="BaseDirectory"/> that appends the application directory name
/// and requires a runtime directory for the daemon socket.
/// </summary>
public sealed class LucrehulkPaths
{
    private const string AppName = "lucrehulk";

    public string ConfigDir => Path.Combine(BaseDirectory.ConfigHome, AppName);

    public string StateDir => Path.Combine(BaseDirectory.StateHome, AppName);

    public string CacheDir => Path.Combine(BaseDirectory.CacheHome, AppName);

    /// <exception cref="XdgRuntimeDirUnsetException">XDG_RUNTIME_DIR is unset, empty or relative.</exception>
    public string RuntimeDir
    {
        get
        {
            // Read directly: Xdg.Directories falls back to /run/user/<uid>, but we must fail clearly.
            var runtimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
            return !string.IsNullOrEmpty(runtimeDir) && Path.IsPathRooted(runtimeDir)
                ? Path.Combine(runtimeDir, AppName)
                : throw new XdgRuntimeDirUnsetException();
        }
    }

    public string SocketPath => Path.Combine(RuntimeDir, "lucrehulk.sock");
}
