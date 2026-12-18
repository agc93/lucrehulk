using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.States;

/// <summary>Keeps <c>adb reverse</c> rules in place. Each port string (e.g. <c>tcp:8888</c>) is the same endpoint on both sides.</summary>
public sealed class ReverseState : IState
{
    private readonly PortRule[] _rules;

    public ReverseState(IEnumerable<string> ports) => _rules = PortRules.From(ports);

    public string Kind => "reverse";

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct)
    {
        var present = await d.ListReversesAsync(ct);
        return _rules.All(present.Contains);
    }

    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        var present = await d.ListReversesAsync(ct);
        foreach (var rule in _rules.Where(r => !present.Contains(r)))
            await d.AddReverseAsync(rule, ct);
    }

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;
}

internal static partial class PortRules
{
    [System.Text.RegularExpressions.GeneratedRegex(@"^tcp:[0-9]{1,5}\z")]
    private static partial System.Text.RegularExpressions.Regex EndpointPattern();

    public static PortRule[] From(IEnumerable<string> ports) =>
        [.. ports.Select(p => EndpointPattern().IsMatch(p ?? "")
            ? new PortRule(p!, p!)
            : throw new ArgumentException($"Invalid Ports entry '{p}' (expected tcp:<port>).", "Ports"))];
}
