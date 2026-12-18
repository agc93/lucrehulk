using Spectre.Console;

namespace Lucrehulk.Cli;

/// <summary>Where the commands write: tables and confirmations to <see cref="Out"/>, errors to <see cref="Err"/>.</summary>
public sealed record CliOutput(IAnsiConsole Out, TextWriter Err)
{
    public static CliOutput ForProcess() => new(AnsiConsole.Console, Console.Error);
}
