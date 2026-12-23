using Lucrehulk.Core;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Cli;

namespace Lucrehulk.Cli.Commands;

/// <summary>
/// Runs a command against an <see cref="ILucrehulkClient"/> (the daemon, or a local one when there is no daemon):
/// honours --wait and Ctrl-C, notes a local run, and maps failures to exit codes.
/// </summary>
public abstract class ClientCommand<TSettings>(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime, RunContext run)
    : AsyncCommand<TSettings> where TSettings : CommonSettings
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    protected ILucrehulkClient Client => client;

    protected CliOutput Output => output;

    /// <summary>
    /// Whether --wait retries a failed connection to the daemon until the wait is over. True for the commands that
    /// need the daemon; the ones that run locally without it derive from <see cref="AdHocCommand{TSettings}"/>, which
    /// makes it false (their --wait is a wait for the device instead).
    /// </summary>
    protected virtual bool WaitsForDaemon => true;

    protected abstract Task RunAsync(TSettings settings, CancellationToken ct);

    public sealed override async Task<int> ExecuteAsync(CommandContext context, TSettings settings, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        run.Quiet = settings.Quiet;
        run.Wait = settings.WaitDuration;
        var deadline = WaitsForDaemon && run.Wait is { } wait ? DateTime.UtcNow + wait : (DateTime?)null;
        try
        {
            while (true)
            {
                try
                {
                    await RunAsync(settings, cts.Token);
                    if (run is { RanWithoutDaemon: true, ConfigDefined: true })
                        run.Note($"lucrehulk: daemon not running; ran '{Describe(context, settings)}' directly");
                    return ExitCodes.Ok;
                }
                catch (DaemonConnectException) when (deadline is { } d && DateTime.UtcNow + PollInterval < d)
                {
                    await Task.Delay(PollInterval, cts.Token);
                }
            }
        }
        catch (OperationCanceledException) when (cts.IsCancellationRequested)
        {
            output.Err.WriteLine("Cancelled.");
            return ExitCodes.Failure;
        }
        catch (Exception e)
        {
            var (code, message) = ExitCodes.FromException(e);
            output.Err.WriteLine(message);
            return code;
        }
    }

    /// <summary>The command as the note names it: only devices, status and the device commands run without the daemon.</summary>
    private static string Describe(CommandContext context, TSettings settings) =>
        settings is DeviceSettings d ? $"{context.Name} {d.Device}" : context.Name;
}
