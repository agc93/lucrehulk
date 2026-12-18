using System.ComponentModel;
using System.Diagnostics;

namespace Lucrehulk.Adb;

public interface IProcessRunner
{
    /// <summary>Runs <paramref name="argv"/> (executable first) and returns its exit code.</summary>
    Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct);
}

/// <summary>
/// Runs a process directly from an argument list (no shell). Stdout/stderr are inherited (not redirected) so a daemonizing child cannot block the wait; stdin is closed. A binary that cannot be
/// started returns <see cref="StartFailed"/> (-1) rather than throwing. Cancellation kills the process and
/// throws <see cref="OperationCanceledException"/>.
/// </summary>
public sealed class ProcessRunner : IProcessRunner
{
    public const int StartFailed = -1;

    public async Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
    {
        if (argv.Count == 0) throw new ArgumentException("argv must not be empty", nameof(argv));
        var psi = new ProcessStartInfo(argv[0])
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
        };
        foreach (var a in argv.Skip(1)) psi.ArgumentList.Add(a);

        using var process = new Process { StartInfo = psi };
        try
        {
            if (!process.Start()) return StartFailed;
        }
        catch (Exception e) when (e is Win32Exception or InvalidOperationException or FileNotFoundException)
        {
            return StartFailed;
        }

        process.StandardInput.Close();
        try
        {
            await process.WaitForExitAsync(ct);
        }
        catch (OperationCanceledException)
        {
            try { process.Kill(entireProcessTree: true); } catch (InvalidOperationException) { }
            throw;
        }
        return process.ExitCode;
    }
}
