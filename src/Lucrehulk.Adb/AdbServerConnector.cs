using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb;

/// <summary>
/// Makes sure an adb server is reachable. External mode (no <c>StartCommand</c>) only probes. Command mode runs
/// the configured argv once when the probe fails, then re-probes until reachable or a 10s timeout.
/// Never kills or restarts a server: configured argv containing <c>kill-server</c> is refused (an ordinal, case-insensitive substring check over each element; a heuristic safeguard, not a sandbox).
/// </summary>
/// <remarks>
/// A start command must start the server in the background and exit (<c>adb start-server</c>). One that runs the
/// server in the foreground (<c>adb nodaemon server</c>) never exits: the runner stops waiting at its limit (leaving
/// it running) and the server is probed as usual, so tracking still proceeds once it answers; the reason is reported
/// in <see cref="LastFailure"/> or <see cref="LastWarning"/>.
/// </remarks>
/// <param name="progress">Told when the connector starts the server ("adb server not running; starting it: ...") and
/// when the server then answers ("adb server started"); never called when the server is already up, and failures are
/// reported through <see cref="LastFailure"/> instead.</param>
public sealed class AdbServerConnector(IAdbServer server, AdbOptions options, IProcessRunner runner, TimeProvider time,
    Action<string>? progress = null)
{
    private static readonly TimeSpan Timeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan PollInterval = TimeSpan.FromMilliseconds(250);

    private volatile string? _lastFailure;
    private volatile string? _lastWarning;

    /// <summary>Why the last call returned false; null when it returned true. Safe to read from any thread.</summary>
    public string? LastFailure => _lastFailure;

    /// <summary>
    /// A problem of the last call that did not stop the server from becoming reachable (a start command that is still
    /// running); null when there was none. Safe to read from any thread.
    /// </summary>
    public string? LastWarning => _lastWarning;

    public async Task<bool> TryEnsureReachableAsync(CancellationToken ct)
    {
        _lastWarning = null;
        if (await server.IsReachableAsync(ct)) return Reachable();

        var argv = options.StartCommand;
        if (argv is not { Length: > 0 })
            return Fail($"nothing answers at {options.Host}:{options.Port} and no adb.start_command is configured");

        if (argv.Any(a => a.Contains("kill-server", StringComparison.OrdinalIgnoreCase)))
            return Fail("refusing to run start_command containing 'kill-server'");

        string? stillRunning = null;
        try
        {
            progress?.Invoke("adb server not running; starting it: " + string.Join(' ', argv));
            var exit = await runner.RunAsync(argv, ct);
            if (exit == ProcessRunner.StartFailed)
                return Fail($"start_command could not be started (is '{argv[0]}' installed and on PATH?)");
            if (exit == ProcessRunner.StillRunning)
                stillRunning = $"start_command did not exit within {(int)Math.Round(runner.WaitLimit.TotalSeconds)}s; "
                    + "it must start the server in the background (e.g. `adb start-server`), not run it";
            else if (exit != 0)
            {
                // Two starters can race: the loser exits non-zero although the server is now up. That is success,
                // but a start this connector did not cause is not reported as "started".
                if (await server.IsReachableAsync(ct)) return Reachable();
                return Fail($"start_command failed (exit code {exit})");
            }
        }
        catch (Exception e) when (e is not OperationCanceledException)
        {
            return Fail($"start_command could not be run: {e.Message}");
        }

        var deadline = time.GetUtcNow() + Timeout;
        while (time.GetUtcNow() < deadline)
        {
            await Task.Delay(PollInterval, time, ct);
            if (await server.IsReachableAsync(ct))
            {
                _lastWarning = stillRunning;
                progress?.Invoke("adb server started");
                return Reachable();
            }
        }
        return Fail(stillRunning ?? "start_command ran but the adb server did not answer within 10s");
    }

    private bool Reachable()
    {
        _lastFailure = null;
        return true;
    }

    private bool Fail(string reason)
    {
        _lastFailure = reason;
        return false;
    }
}
