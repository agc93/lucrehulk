using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.States;

/// <summary>Holds an Android setting at a value, remembering the original so <see cref="RevertAsync"/> can restore it.</summary>
public sealed partial class SettingState : IState
{
    private const string NullOutput = "null";
    private const string UnsetRecord = "unset";
    private const string ValuePrefix = "v:";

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

    // Android prints the literal "null" for an unset key, so the device cannot distinguish an unset setting from one
    // whose real value is the string "null"; both are recorded as "unset" and revert deletes the key.
    // The record is "unset" or "v:<value>", so it is never ambiguous with "nothing saved" (Get returns null).
    public async Task ApplyAsync(IAdbDevice d, CancellationToken ct)
    {
        var original = await ReadAsync(d, ct);
        var created = _saved.SaveIfAbsent(_mode, d.Serial, SavedKey, original == NullOutput ? UnsetRecord : ValuePrefix + original);
        try
        {
            await RunAsync(d, ["settings", "put", _ns, _key, _value], ct);
        }
        catch
        {
            // Only drop a record this call created; a pre-existing record still describes the true original.
            if (created) _saved.Remove(_mode, d.Serial, SavedKey);
            throw;
        }
    }

    // Revert restores the saved original unconditionally, even if the device no longer holds the managed value.
    public async Task RevertAsync(IAdbDevice d, CancellationToken ct)
    {
        var record = _saved.Get(_mode, d.Serial, SavedKey);
        if (record is null) return;
        if (record != UnsetRecord && !record.StartsWith(ValuePrefix, StringComparison.Ordinal))
            throw new DeviceOperationException($"Unrecognised saved record for '{SavedKey}'; not reverting.");
        await RunAsync(d, record == UnsetRecord
            ? ["settings", "delete", _ns, _key]
            : ["settings", "put", _ns, _key, record[ValuePrefix.Length..]], ct);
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
