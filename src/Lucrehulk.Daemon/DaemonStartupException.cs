namespace Lucrehulk.Daemon;

/// <summary>
/// The exit codes of <c>lucrehulkd</c>. 0 is a clean stop (including on SIGTERM). Expected startup failures print one
/// message per line on stderr, with no stack trace.
/// </summary>
public static class DaemonExitCodes
{
    /// <summary>The configuration cannot be used: a malformed or unreadable file, a value of the wrong type, or
    /// options that fail validation (each error is listed with its key path).</summary>
    public const int Configuration = 1;

    /// <summary>The environment does not allow the daemon to run: <c>XDG_RUNTIME_DIR</c> unset, empty or relative,
    /// another <c>lucrehulkd</c> already listening on the socket, or the socket cannot be created.</summary>
    public const int Environment = 2;

    /// <summary>Anything else: a bug or an unforeseen failure. Its details (with stack trace) are printed.</summary>
    public const int Unexpected = 3;
}

/// <summary>An expected startup failure, with a message meant for a person and the process exit code to use.</summary>
public sealed class DaemonStartupException(string message, int exitCode, Exception? inner = null)
    : Exception(message, inner)
{
    public int ExitCode { get; } = exitCode;
}
