namespace Lucrehulk.Cli;

/// <summary>State of one CLI run: the options every command shares and what the run did, for the closing note.</summary>
public sealed class RunContext(CliOutput output)
{
    public bool Quiet { get; set; }

    public TimeSpan? Wait { get; set; }

    /// <summary>
    /// The command ran in this process because no daemon could be reached, and succeeded. Set by the
    /// <see cref="RoutingClient"/>, the only one that knows why a run was local: an unconfigured serial run here after
    /// a daemon answered that it does not know it does not count (a daemon is running).
    /// </summary>
    public bool RanWithoutDaemon { get; set; }

    /// <summary>The config defines any device or mode. Set by a successful local run, which read the config.</summary>
    public bool ConfigDefined { get; set; }

    /// <summary>Writes a progress line to stderr unless quiet. Never throws: reporting must not change a command's result.</summary>
    public void Progress(string line) => Inform("* " + line);

    /// <summary>Writes a closing note to stderr unless quiet. Never throws: reporting must not change a command's result.</summary>
    public void Note(string line) => Inform(line);

    /// <summary>
    /// Writes <c>warning: </c> and the line to stderr, also when quiet: a problem, not progress. Never throws: reporting
    /// must not change a command's result.
    /// </summary>
    public void Warn(string line) => Write("warning: " + line);

    private void Inform(string line)
    {
        if (!Quiet) Write(line);
    }

    private void Write(string line)
    {
        try
        {
            output.Err.WriteLine(line);
        }
        catch (Exception)
        {
            // A broken stderr must not fail the command.
        }
    }
}
