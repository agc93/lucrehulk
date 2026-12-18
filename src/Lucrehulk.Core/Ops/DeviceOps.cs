using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Ops;

public sealed class DeviceOperationException(string message) : Exception(message);

public sealed partial class DeviceOps
{
    [GeneratedRegex(@"^KEYCODE_[A-Z0-9_]+\z")]
    private static partial Regex KeycodePattern();

    [GeneratedRegex(@"mWakefulness=(\w+)")]
    private static partial Regex WakefulnessPattern();

    [GeneratedRegex(@"mCurrentFocus=Window\{\S+(?: u\d+)? (?<c>[^}\s]+)\}")]
    private static partial Regex FocusPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.$]+(/[A-Za-z0-9_.$]+)?\z")]
    private static partial Regex ComponentPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.]+\z")]
    private static partial Regex NamePattern();

    public Task WakeAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_WAKEUP", ct);

    public Task SleepAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_SLEEP", ct);

    public async Task KeyAsync(IAdbDevice d, string keycode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keycode);
        if (!KeycodePattern().IsMatch(keycode))
            throw new ArgumentException($"Invalid keycode '{keycode}'.", nameof(keycode));
        var result = await d.ShellAsync(["input", "keyevent", keycode], ct);
        if (result.ExitCode != 0)
            throw new DeviceOperationException($"input keyevent {keycode} failed (exit {result.ExitCode}): {Output(result)}");
    }

    public async Task LaunchAsync(IAdbDevice d, LaunchSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (string.IsNullOrEmpty(spec.Component) && string.IsNullOrEmpty(spec.Action))
            throw new ArgumentException("A launch spec needs a Component or an Action.", nameof(spec));

        if (!string.IsNullOrEmpty(spec.Component) && (spec.Component[0] == '-' || !ComponentPattern().IsMatch(spec.Component)))
            throw new ArgumentException($"Invalid component '{spec.Component}'.", nameof(spec));
        if (string.IsNullOrEmpty(spec.Component) && (spec.Action![0] == '-' || !NamePattern().IsMatch(spec.Action)))
            throw new ArgumentException($"Invalid action '{spec.Action}'.", nameof(spec));
        if (spec.Extras is not null)
            foreach (var (key, value) in spec.Extras)
            {
                if (key.Length == 0 || key[0] == '-' || !NamePattern().IsMatch(key))
                    throw new ArgumentException($"Invalid extra key '{key}'.", nameof(spec));
                ArgumentNullException.ThrowIfNull(value);
            }

        var argv = new List<string> { "am", "start" };
        if (spec.ForceStop) argv.Add("-S");
        if (!string.IsNullOrEmpty(spec.Component)) argv.AddRange(["-n", spec.Component]);
        else argv.AddRange(["-a", spec.Action!]);
        if (spec.DataUri is not null) argv.AddRange(["-d", spec.DataUri]);
        if (spec.Extras is not null)
            foreach (var (key, value) in spec.Extras.OrderBy(e => e.Key, StringComparer.Ordinal))
                argv.AddRange(["--es", key, value]);

        var result = await d.ShellAsync(argv, ct);
        if (result.ExitCode != 0 || result.StdOut.Contains("Error:", StringComparison.Ordinal)
            || result.StdErr.Contains("Error:", StringComparison.Ordinal))
            throw new DeviceOperationException($"am start failed (exit {result.ExitCode}): {Output(result)}");
    }

    public async Task<Wakefulness> GetWakefulnessAsync(IAdbDevice d, CancellationToken ct)
    {
        var result = await d.ShellAsync(["sh", "-c", "dumpsys power | grep mWakefulness"], ct);
        ThrowIfCheckFailed(result, "dumpsys power");
        var m = WakefulnessPattern().Match(result.StdOut);
        return m.Success
            ? m.Groups[1].Value switch
            {
                "Awake" => Wakefulness.Awake,
                "Asleep" => Wakefulness.Asleep,
                "Dreaming" => Wakefulness.Dreaming,
                "Dozing" => Wakefulness.Dozing,
                _ => Wakefulness.Unknown,
            }
            : Wakefulness.Unknown;
    }

    public async Task<string?> GetFocusedComponentAsync(IAdbDevice d, CancellationToken ct)
    {
        var result = await d.ShellAsync(["sh", "-c", "dumpsys window | grep mCurrentFocus"], ct);
        ThrowIfCheckFailed(result, "dumpsys window");
        // The first mCurrentFocus line wins.
        var line = result.StdOut.Split('\n').FirstOrDefault(l => l.Contains("mCurrentFocus=", StringComparison.Ordinal));
        var m = line is null ? null : FocusPattern().Match(line);
        return m is { Success: true } ? m.Groups["c"].Value : null;
    }

    // The pipeline's exit status is grep's (no pipefail), so a failing dumpsys (e.g. "Can't find service") also
    // exits 1, the same as a genuine grep no-match. A genuine no-match has empty stderr, so: exit 0 is parsed,
    // exit 1 with empty stderr is a legitimate Unknown/no-focus, and exit > 1 or a non-zero exit with stderr output is a failure.
    private static void ThrowIfCheckFailed(ShellResult r, string what)
    {
        if (r.ExitCode > 1 || (r.ExitCode != 0 && r.StdErr.Trim().Length > 0))
            throw new DeviceOperationException($"{what} failed (exit {r.ExitCode}): {Output(r)}");
    }

    private static string Output(ShellResult r) => $"{r.StdOut}{r.StdErr}".Trim();
}
