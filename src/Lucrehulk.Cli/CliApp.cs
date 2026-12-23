using Lucrehulk.Cli.Commands;
using Lucrehulk.Cli.Local;
using Lucrehulk.Core;
using Lucrehulk.Core.Actions;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Lucrehulk.Cli;

public static class CliApp
{
    /// <summary>
    /// Runs the CLI. Without <paramref name="client"/> the commands go to the daemon through its socket, or run locally
    /// when there is no daemon to reach (<see cref="RoutingClient"/>); both are created on first use, so help and usage
    /// errors need neither a runtime directory nor a config. A given <paramref name="client"/> is used as is.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, CliOutput output, ILucrehulkClient? client = null,
        RunContext? context = null, CancellationToken ct = default)
    {
        var run = context ?? new RunContext(output);
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(output);
        builder.Services.AddSingleton(run);
        builder.Services.AddSingleton(client ?? new RoutingClient(
            new LazyClient(() => new SocketLucrehulkClient(new LucrehulkPaths().SocketPath)),
            () => LocalClientFactory.Create(run), run));
        builder.Services.AddSpectreCommandApp(Configure(output));
        try
        {
            return await builder.BuildAndRunCommandAppAsync(args, ct);
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            // Usage and parse errors (and anything unexpected) surface here because exceptions are propagated.
            var (code, message) = ExitCodes.FromException(e);
            output.Err.WriteLine(message);
            return code;
        }
    }

    // The help text of a device verb is its action's description in the catalogue.
    private static string Help(string name) => ActionCatalog.TryGet(name)!.Description;

    private static Action<IConfigurator> Configure(CliOutput output) => config =>
    {
        config.SetApplicationName("lucrehulk");
        config.ConfigureConsole(output.Out);
        config.PropagateExceptions();
        config.AddCommand<DevicesCommand>("devices").WithDescription("List the configured devices (without the daemon, also the other devices adb sees).");
        config.AddCommand<StatusCommand>("status").WithDescription("Show devices and modes.");
        config.AddCommand<WakeCommand>("wake").WithDescription(Help("wake"));
        config.AddCommand<SleepCommand>("sleep").WithDescription(Help("sleep"));
        config.AddCommand<HomeCommand>("home").WithDescription(Help("home"));
        config.AddCommand<CloseCommand>("close").WithDescription(Help("close"));
        config.AddCommand<KeyCommand>("key").WithDescription(Help("key"));
        config.AddCommand<LaunchCommand>("launch").WithDescription(Help("launch"));
        config.AddCommand<RecheckCommand>("recheck").WithDescription("Ask the daemon to re-check a device now.");
        config.AddBranch("mode", mode =>
        {
            mode.SetDescription("Start, stop and drive modes.");
            mode.AddCommand<ModeStartCommand>("start").WithDescription("Start a mode.");
            mode.AddCommand<ModeStopCommand>("stop").WithDescription("Stop a mode.");
            mode.AddCommand<ModeActionCommand>("action").WithDescription("Run a mode's named action.");
        });
    };
}
