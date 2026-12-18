using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>Holds an Android setting at a value, remembering the original so <see cref="RevertAsync"/> can restore it.</summary>
public sealed partial class SettingState : IState
{
    private const string NullOutput = "null";

    [GeneratedRegex(@"^[A-Za-z0-9_.]+\z")]
    private static partial Regex KeyPattern();

    private readonly string _mode;
    private readonly ISavedSettings _saved;
    private readonly string _ns;
    private readonly string _key;
    private readonly string _value;

    public SettingState(string mode, ISavedSettings saved, string ns, string key, string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        if (ns is not ("system" or "secure" or "global"))
            throw new ArgumentException($"Invalid setting namespace '{ns}' (expected system, secure or global).", nameof(ns));
        if (!KeyPattern().IsMatch(key))
            throw new ArgumentException($"Invalid setting key '{key}'.", nameof(key));
        _mode = mode;
        _saved = saved;
        _ns = ns;
        _key = key;
        _value = value;
    }

    public string Kind => "setting";

    private string SavedKey => $"{_ns}/{_key}";

    public async Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct) => await ReadAsync(d, ct) == _value;

    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        // The original is recorded literally ("null" when unset) so a null original is distinguishable from "nothing saved".
        _saved.SaveIfAbsent(_mode, d.Serial, SavedKey, await ReadAsync(d, ct));
        await RunAsync(d, ["settings", "put", _ns, _key, _value], ct);
    }

    public async Task RevertAsync(IAdbDevice d, CancellationToken ct)
    {
        var original = _saved.Get(_mode, d.Serial, SavedKey);
        if (original is null) return;
        await RunAsync(d, original == NullOutput
            ? ["settings", "delete", _ns, _key]
            : ["settings", "put", _ns, _key, original], ct);
        _saved.Remove(_mode, d.Serial, SavedKey);
    }

    private async Task<string> ReadAsync(IAdbDevice d, CancellationToken ct) =>
        (await RunAsync(d, ["settings", "get", _ns, _key], ct)).StdOut.Trim();

    private static async Task<ShellResult> RunAsync(IAdbDevice d, string[] argv, CancellationToken ct)
    {
        var r = await d.ShellAsync(argv, ct);
        if (r.ExitCode != 0)
            throw new DeviceOperationException($"{string.Join(' ', argv.Take(2))} failed (exit {r.ExitCode}): {r.StdOut}{r.StdErr}".Trim());
        return r;
    }
}
