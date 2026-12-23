using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb;

/// <summary>
/// The adb server client, the runner for the configured start command and the <see cref="AdbServerConnector"/> that
/// uses them, built from <see cref="AdbOptions"/> the one way the daemon and the CLI's local runs both use.
/// </summary>
public sealed record AdbServerAccess(IAdbServer Server, IProcessRunner Runner, AdbServerConnector Connector)
{
    /// <param name="options">Where the adb server listens and how to start it.</param>
    /// <param name="time">The clock of the connector's probes and the runner's wait limit.</param>
    /// <param name="progress">Passed to the connector: told when it starts the server and when the server answers.</param>
    /// <param name="server">Creates the server client from <paramref name="options"/>. Default: <see cref="AdbServerClient"/>.</param>
    /// <param name="runner">Runs the start command. Default: a <see cref="ProcessRunner"/> on <paramref name="time"/>.</param>
    public static AdbServerAccess Create(AdbOptions options, TimeProvider time, Action<string>? progress = null,
        Func<AdbOptions, IAdbServer>? server = null, IProcessRunner? runner = null)
    {
        var client = server is null ? new AdbServerClient(options) : server(options);
        runner ??= new ProcessRunner(time);
        return new AdbServerAccess(client, runner, new AdbServerConnector(client, options, runner, time, progress));
    }
}
