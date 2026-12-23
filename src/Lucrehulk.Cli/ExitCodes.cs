using Lucrehulk.Core;

namespace Lucrehulk.Cli;

/// <summary>The process exit codes of the CLI.</summary>
public static class ExitCodes
{
    public const int Ok = 0;
    public const int Failure = 1;
    public const int DaemonUnavailable = 2;
    public const int Refused = 3;
    public const int Unknown = 4;

    public const string StartHint = "Start it with: systemctl --user start lucrehulkd";

    /// <summary>Maps an exception to its exit code and a single-line message.</summary>
    public static (int Code, string Message) FromException(Exception exception)
    {
        for (var e = exception; e is not null; e = e.InnerException)
        {
            switch (e)
            {
                case Core.Config.ConfigException cfg:
                    return (Failure, cfg.Message);
                case UsageException u:
                    return (Failure, u.Message);
                case XdgRuntimeDirUnsetException:
                    return (DaemonUnavailable,
                        $"The lucrehulk daemon socket cannot be located because XDG_RUNTIME_DIR is not set to an absolute path, so the daemon is not running for this session. {StartHint}");
                case DaemonConnectException c:
                    return (DaemonUnavailable, $"The lucrehulk daemon is not running. {StartHint} ({c.Message})");
                case DaemonUnavailableException d:
                    return (DaemonUnavailable, d.Message);
                case LucrehulkApiException a:
                    return FromApi(a);
            }
        }

        return exception switch
        {
            Spectre.Console.Cli.CommandRuntimeException or Spectre.Console.Cli.CommandParseException => (Failure, exception.Message),
            _ => (Failure, $"Unexpected error: {exception.Message}"),
        };
    }

    private static (int, string) FromApi(LucrehulkApiException e) => e.Code switch
    {
        Core.Contracts.ErrorCodes.DeviceInMode =>
            (Refused, $"{e.Message} (use --force to override)"),
        Core.Contracts.ErrorCodes.ModeConflict or Core.Contracts.ErrorCodes.ModeNotActive => (Refused, e.Message),
        Core.Contracts.ErrorCodes.UnknownDevice or Core.Contracts.ErrorCodes.UnknownMode
            or Core.Contracts.ErrorCodes.UnknownAction => (Unknown, e.Message),
        Core.Contracts.ErrorCodes.DaemonUnavailable =>
            (DaemonUnavailable, $"The lucrehulk daemon is not taking requests: {e.Message}"),
        _ => (Failure, e.Message),
    };
}

/// <summary>A command line usage error.</summary>
public sealed class UsageException(string message) : Exception(message);
