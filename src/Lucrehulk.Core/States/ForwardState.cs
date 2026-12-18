using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.States;

/// <summary>Keeps <c>adb forward</c> rules in place. Each port string (e.g. <c>tcp:8888</c>) is the same endpoint on both sides.</summary>
public sealed class ForwardState : IState
{
    private readonly PortRule[] _rules;

    public ForwardState(IEnumerable<string> ports) => _rules = PortRules.From(ports);

    public string Kind => "forward";

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct)
    {
        var present = await d.ListForwardsAsync(ct);
        return _rules.All(present.Contains);
    }

    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        var present = await d.ListForwardsAsync(ct);
        foreach (var rule in _rules.Where(r => !present.Contains(r)))
            await d.AddForwardAsync(rule, ct);
    }

    public Task RevertAsync(IAdbDevice d, CancellationToken ct) => Task.CompletedTask;
}
