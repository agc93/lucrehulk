using Lucrehulk.Adb;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Cli.Local;

/// <summary>Builds the <see cref="LocalLucrehulkClient"/> for a run without the daemon.</summary>
public static class LocalClientFactory
{
    /// <summary>
    /// The client over the user's configuration (<see cref="ConfigLoader.LoadValidated(LucrehulkPaths, IEnumerable{KeyValuePair{string, string}})"/>,
    /// checked like the daemon checks it) and the real adb server, reporting adb start progress through
    /// <paramref name="context"/>. Nothing is contacted until the client is used.
    /// </summary>
    /// <exception cref="ConfigException">The configuration cannot be used (exit 1, with its key paths).</exception>
    public static LocalLucrehulkClient Create(RunContext context) =>
        Create(context, ConfigLoader.LoadValidated(new LucrehulkPaths()));

    /// <summary>As <see cref="Create(RunContext)"/>, with the given options.</summary>
    /// <param name="server">Creates the adb server client. Default: <see cref="AdbServerClient"/>.</param>
    public static LocalLucrehulkClient Create(RunContext context, LucrehulkOptions options,
        Func<AdbOptions, IAdbServer>? server = null)
    {
        var time = TimeProvider.System;
        var adb = AdbServerAccess.Create(options.Adb, time, context.Progress, server);
        return new LocalLucrehulkClient(options, adb.Server, adb.Connector, new DeviceOps(time), context, time);
    }
}
