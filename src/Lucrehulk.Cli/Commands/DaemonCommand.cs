using Lucrehulk.Core;
using Microsoft.Extensions.Hosting;
using Spectre.Console.Cli;

namespace Lucrehulk.Cli.Commands;

/// <summary>Runs a command against the daemon: honours --wait and Ctrl-C and maps failures to exit codes.</summary>
public abstract class DaemonCommand<TSettings>(ILucrehulkClient client, CliOutput output, IHostApplicationLifetime lifetime)
    : AsyncCommand<TSettings> where TSettings : CommonSettings
{
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(100);

    protected ILucrehulkClient Client => client;

    protected CliOutput Output => output;

    protected abstract Task RunAsync(TSettings settings, CancellationToken ct);

    public sealed override async Task<int> ExecuteAsync(CommandContext context, TSettings settings, CancellationToken cancellationToken)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, lifetime.ApplicationStopping);
        var deadline = settings.WaitDuration is { } wait ? DateTime.UtcNow + wait : (DateTime?)null;
        try
        {
            while (true)
            {
                try
                {
                    await RunAsync(settings, cts.Token);
                    return ExitCodes.Ok;
                }
                catch (DaemonUnavailableException) when (deadline is { } d && DateTime.UtcNow + PollInterval < d)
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
}
