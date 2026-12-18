using Lucrehulk.Cli.Commands;
using Lucrehulk.Core;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Spectre.Console.Cli;

namespace Lucrehulk.Cli;

public static class CliApp
{
    /// <summary>
    /// Runs the CLI. Without <paramref name="client"/> the real socket client is used, resolved lazily so that
    /// help and usage errors work without a runtime directory.
    /// </summary>
    public static async Task<int> RunAsync(string[] args, CliOutput output, ILucrehulkClient? client = null,
        CancellationToken ct = default)
    {
        var builder = Host.CreateApplicationBuilder(new HostApplicationBuilderSettings { DisableDefaults = true });
        builder.Logging.ClearProviders();
        builder.Services.AddSingleton(output);
        builder.Services.AddSingleton<ILucrehulkClient>(client ?? new LazySocketClient());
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

    private static Action<IConfigurator> Configure(CliOutput output) => config =>
    {
        config.SetApplicationName("lucrehulk");
        config.ConfigureConsole(output.Out);
        config.PropagateExceptions();
        config.AddCommand<DevicesCommand>("devices").WithDescription("List the configured devices.");
        config.AddCommand<StatusCommand>("status").WithDescription("Show devices and modes.");
        config.AddCommand<WakeCommand>("wake").WithDescription("Wake a device.");
        config.AddCommand<SleepCommand>("sleep").WithDescription("Put a device to sleep.");
        config.AddCommand<KeyCommand>("key").WithDescription("Send a key event to a device.");
        config.AddCommand<LaunchCommand>("launch").WithDescription("Launch an app or intent on a device.");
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

/// <summary>Creates the socket client on first use, so a missing XDG_RUNTIME_DIR surfaces as a command failure.</summary>
internal sealed class LazySocketClient : ILucrehulkClient, IDisposable
{
    private readonly Lazy<SocketLucrehulkClient> _inner = new(() => new SocketLucrehulkClient(new LucrehulkPaths().SocketPath));

    public Task<IReadOnlyList<Core.Contracts.DeviceInfo>> GetDevicesAsync(CancellationToken ct) => Run(c => c.GetDevicesAsync(ct));
    public Task RunActionAsync(string device, Core.Contracts.AdHocActionRequest request, CancellationToken ct) => Run(c => c.RunActionAsync(device, request, ct));
    public Task<Core.Contracts.ModeStatus> StartModeAsync(string mode, Core.Contracts.StartModeRequest request, CancellationToken ct) => Run(c => c.StartModeAsync(mode, request, ct));
    public Task StopModeAsync(string mode, CancellationToken ct) => Run(c => c.StopModeAsync(mode, ct));
    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) => Run(c => c.RunModeActionAsync(mode, action, ct));
    public Task<Core.Contracts.StatusResponse> GetStatusAsync(CancellationToken ct) => Run(c => c.GetStatusAsync(ct));
    public Task RecheckAsync(string device, CancellationToken ct) => Run(c => c.RecheckAsync(device, ct));

    // Resolve inside the task so XdgRuntimeDirUnsetException is a faulted task, not a synchronous throw.
    private Task<T> Run<T>(Func<SocketLucrehulkClient, Task<T>> call) => Task.Run(() => call(_inner.Value));
    private Task Run(Func<SocketLucrehulkClient, Task> call) => Task.Run(() => call(_inner.Value));

    public void Dispose()
    {
        if (_inner.IsValueCreated) _inner.Value.Dispose();
    }
}
