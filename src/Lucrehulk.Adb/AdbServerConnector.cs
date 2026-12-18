using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb;

/// <summary>
/// Makes sure an adb server is reachable. External mode (no <c>StartCommand</c>) only probes. Command mode runs
/// the configured argv once when the probe fails, then re-probes until reachable or a 10s timeout.
/// Never kills or restarts a server: configured argv containing <c>kill-server</c> is refused (an ordinal, case-insensitive substring check over each element; a heuristic safeguard, not a sandbox).
/// </summary>
public sealed class AdbServerConnector(IAdbServer server, AdbOptions options, IProcessRunner runner, TimeProvider time)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    /// <summary>Why the last call returned false, when the cause was the start command; otherwise null.</summary>
    public string? LastFailure { get; private set; }

    public async Task<bool> TryEnsureReachableAsync(CancellationToken ct)
    {
        LastFailure = null;
        if (await server.IsReachableAsync(ct)) return true;

        var argv = options.StartCommand;
        if (argv is not { Length: > 0 }) return false;

        if (argv.Any(a => a.Contains("kill-server", StringComparison.OrdinalIgnoreCase)))
        {
            LastFailure = "refusing to run start_command containing 'kill-server'";
            return false;
        }

        try
        {
            var exit = await runner.RunAsync(argv, ct);
            if (exit != 0)
            {
                LastFailure = $"start_command failed (exit code {exit})";
                return false;
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            LastFailure = $"start_command could not be run: {e.Message}";
            return false;
        }

        var deadline = time.GetUtcNow() + Timeout;
        while (time.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, time, ct);
            if (await server.IsReachableAsync(ct)) return true;
        }
        return false;
    }
}
