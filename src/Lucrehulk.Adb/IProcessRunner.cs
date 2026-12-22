using System.ComponentModel;
using System.Diagnostics;

namespace Lucrehulk.Adb;

public interface IProcessRunner
{
    /// <summary>
    /// Runs <paramref name="argv"/> (executable first) and returns its exit code, <see cref="ProcessRunner.StartFailed"/>
    /// when it could not be started, or <see cref="ProcessRunner.StillRunning"/> when it had not exited by the
    /// runner's wait limit (it is then left running).
    /// </summary>
    Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct);

    /// <summary>How long a run waits for the process to exit before leaving it running.</summary>
    TimeSpan WaitLimit => ProcessRunner.DefaultWaitLimit;
}

/// <summary>
/// Runs a process directly from an argument list (no shell). Stdout/stderr are inherited (not redirected) so a daemonizing child cannot block the wait; stdin is closed. A binary that cannot be
/// started returns <see cref="StartFailed"/> (-1) rather than throwing. A process still running after the wait limit
/// (default 30 seconds, on the given <see cref="TimeProvider"/>) is left running and <see cref="StillRunning"/> (-2) is
/// returned: it may be the adb server itself (<c>adb nodaemon server</c>), which must not be killed. Cancellation
/// before that kills the process and throws <see cref="OperationCanceledException"/>. A command left running is
/// remembered: running the same argv again while that process lives returns <see cref="StillRunning"/> at once instead
/// of starting a second copy (the tracker retries a failing start command indefinitely).
/// </summary>
/// <param name="time">The clock for the wait limit. Default <see cref="TimeProvider.System"/>.</param>
/// <param name="waitLimit">How long to wait for the process to exit. Default <see cref="DefaultWaitLimit"/>.</param>
public sealed class ProcessRunner(TimeProvider? time = null, TimeSpan? waitLimit = null) : IProcessRunner
{
    public const int StartFailed = -1;

    /// <summary>The process had not exited by the wait limit and was left running.</summary>
    public const int StillRunning = -2;

    public static readonly TimeSpan DefaultWaitLimit = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _time = time ?? TimeProvider.System;
    private readonly TimeSpan _waitLimit = waitLimit ?? DefaultWaitLimit;
    private readonly Lock _gate = new();
    private readonly Dictionary<string, Process> _lingering = [];

    public TimeSpan WaitLimit => _waitLimit;

    public async Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (argv.Count == 0) throw new ArgumentException("argv must not be empty", nameof(argv));
        var key = string.Join('\0', argv);
        lock (_gate)
            if (_lingering.TryGetValue(key, out var alive) && !HasExited(alive)) return StillRunning;
        var psi = new ProcessStartInfo(argv[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);

        var process = new Process { StartInfo = psi };
        var leftRunning = false;
        try
        {
            try
            {
                if (!process.Start()) return StartFailed;
            }
            catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
            {
                return StartFailed;
            }

            process.StandardInput.Close();
            var exited = process.WaitForExitAsync(ct);
            try
            {
                await exited.WaitAsync(_waitLimit, _time, ct);
            }
            catch (TimeoutException)
            {
                // Stop waiting, but never kill: the process may be the server we wanted started. Remember it so the
                // same command is not started a second time while it lives; the handle is released when it exits.
                _ = exited.ContinueWith(t => _ = t.Exception, CancellationToken.None,
                    TaskContinuationOptions.OnlyOnFaulted, TaskScheduler.Default);
                leftRunning = true;
                lock (_gate) _lingering[key] = process;
                _ = exited.ContinueWith(_ => Forget(key, process), CancellationToken.None,
                    TaskContinuationOptions.None, TaskScheduler.Default);
                return StillRunning;
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
                throw;
            }
            return process.ExitCode;
        }
        finally
        {
            if (!leftRunning) process.Dispose();
        }
    }

    private void Forget(string key, Process process)
    {
        lock (_gate)
            if (_lingering.TryGetValue(key, out var current) && ReferenceEquals(current, process)) _lingering.Remove(key);
        process.Dispose();
    }

    private static bool HasExited(Process p)
    {
        try { return p.HasExited; }
        catch (InvalidOperationException) { return true; }
    }
}
