namespace Lucrehulk.Core.Adb;

public sealed record ShellResult(int ExitCode, string StdOut, string StdErr);

/// <summary>reverse tcp:Device tcp:Host ; forward tcp:Host tcp:Device. Fields carry full endpoint strings as the protocol prints them, e.g. <c>tcp:8888</c>.</summary>
public sealed record PortRule(string Device, string Host);

public interface IAdbDevice
{
    string Serial { get; }
    Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct);
    Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct);
    Task AddReverseAsync(PortRule rule, CancellationToken ct);
    Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct);
    Task AddForwardAsync(PortRule rule, CancellationToken ct);
}
