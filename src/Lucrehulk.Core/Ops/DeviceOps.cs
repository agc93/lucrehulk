using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Ops;

public sealed class DeviceOperationException(string message) : Exception(message);

public sealed partial class DeviceOps
{
    [GeneratedRegex(@"mWakefulness=(\w+)")]
    private static partial Regex WakefulnessPattern();

    [GeneratedRegex(@"mCurrentFocus=Window\{\S+(?: u\d+)? (?<c>[^}\s]+)\}")]
    private static partial Regex FocusPattern();

    public Task WakeAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_WAKEUP", ct);

    public Task SleepAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_SLEEP", ct);

    public async Task KeyAsync(IAdbDevice d, string keycode, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(keycode);
        if (!Config.EntryRules.IsKeycode(keycode))
            throw new ArgumentException(Config.EntryRules.InvalidKeycode(keycode), nameof(keycode));
        var result = await d.ShellAsync(["input", "keyevent", keycode], ct);
        if (result.ExitCode != 0)
            throw new DeviceOperationException($"input keyevent {keycode} failed (exit {result.ExitCode}): {Output(result)}");
    }

    public async Task LaunchAsync(IAdbDevice d, LaunchSpec spec, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(spec);
        if (Config.EntryRules.LaunchError(spec) is { } problem)
            throw new ArgumentException(problem, nameof(spec));
        if (spec.Extras is not null)
            foreach (var (_, value) in spec.Extras)
                ArgumentNullException.ThrowIfNull(value);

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

    /// <summary>
    /// The focused window of every display, as <c>package/Activity</c> or a system window name. There is one
    /// <c>mCurrentFocus</c> line per display (a foldable has two); displays with nothing focused are left out.
    /// </summary>
    public async Task<IReadOnlyList<string>> GetFocusedComponentsAsync(IAdbDevice d, CancellationToken ct)
    {
        var result = await d.ShellAsync(["sh", "-c", "dumpsys window | grep mCurrentFocus"], ct);
        ThrowIfCheckFailed(result, "dumpsys window");
        return
        [
            .. result.StdOut.Split('\n')
                .Select(line => FocusPattern().Match(line))
                .Where(m => m.Success)
                .Select(m => m.Groups["c"].Value)
                .Distinct(),
        ];
    }

    /// <summary>
    /// True for the focused windows of the lock screen and the pulled-down notification shade: <c>NotificationShade</c>
    /// (Android 12 and later; real fixture), <c>StatusBar</c> (the keyguard's window on older releases) and any
    /// window named like <c>Keyguard</c>, and <c>CliPanel</c> (the cover screen of a locked, folded Motorola foldable; real
    /// fixture). They are system windows, not activities, so they have no <c>/</c>.
    /// </summary>
    public static bool IsLockScreenFocus(string? focus) =>
        focus is not null && !focus.Contains('/')
        && (focus is "NotificationShade" or "StatusBar" or "CliPanel" || focus.Contains("Keyguard", StringComparison.OrdinalIgnoreCase));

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
