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

    [GeneratedRegex(@"mCurrentFocus=Window\{\S+ \S+ (?<c>[^}\s]+)\}")]
    private static partial Regex FocusPattern();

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
        var m = FocusPattern().Match(result.StdOut);
        return m.Success ? m.Groups["c"].Value : null;
    }

    private static string Output(ShellResult r) => $"{r.StdOut}{r.StdErr}".Trim();
}
