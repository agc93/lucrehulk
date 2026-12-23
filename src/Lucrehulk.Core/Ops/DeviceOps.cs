using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Ops;

public sealed class DeviceOperationException(string message) : Exception(message);

public sealed partial class DeviceOps(TimeProvider? time = null)
{
    // All waits and polls, in one place. Time comes from the injected TimeProvider, never a bare Task.Delay.
    public static readonly TimeSpan AwakePoll = TimeSpan.FromMilliseconds(250);
    public static readonly TimeSpan AwakeWait = TimeSpan.FromSeconds(5);
    public static readonly TimeSpan LeaveForegroundWait = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan KillWait = TimeSpan.FromSeconds(2);
    public static readonly TimeSpan ProcessPoll = TimeSpan.FromMilliseconds(200);

    private readonly TimeProvider _time = time ?? TimeProvider.System;

    [GeneratedRegex(@"mWakefulness=(\w+)")]
    private static partial Regex WakefulnessPattern();

    [GeneratedRegex(@"mCurrentFocus=Window\{\S+(?: u\d+)? (?<c>[^}\s]+)\}")]
    private static partial Regex FocusPattern();

    public Task WakeAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_WAKEUP", ct);

    public Task SleepAsync(IAdbDevice d, CancellationToken ct) => KeyAsync(d, "KEYCODE_SLEEP", ct);

    /// <summary>
    /// Goes to the home screen. HOME does not wake a sleeping device, so a device that is not awake is woken first; if it
    /// never reports awake within <see cref="AwakeWait"/> nothing is sent.
    /// </summary>
    public async Task HomeAsync(IAdbDevice d, CancellationToken ct)
    {
        if (await GetWakefulnessAsync(d, ct) != Wakefulness.Awake)
        {
            await WakeAsync(d, ct);
            if (!await WaitUntilAwakeAsync(d, ct))
                throw new DeviceOperationException("The device did not wake within 5 seconds; not pressing home.");
        }
        await KeyAsync(d, "KEYCODE_HOME", ct);
    }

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
    /// Polls the wakefulness every <see cref="AwakePoll"/> for up to <see cref="AwakeWait"/>; true as soon as the device
    /// reports <see cref="Wakefulness.Awake"/>, false if it never does within the wait.
    /// </summary>
    public async Task<bool> WaitUntilAwakeAsync(IAdbDevice d, CancellationToken ct)
    {
        var start = _time.GetTimestamp();
        while (true)
        {
            if (await GetWakefulnessAsync(d, ct) == Wakefulness.Awake) return true;
            if (_time.GetElapsedTime(start) >= AwakeWait) return false;
            await Task.Delay(AwakePoll, _time, ct);
        }
    }

    /// <summary>Ends every process of the package (<c>am force-stop</c>); silent success when it is not running.</summary>
    public Task ForceStopAsync(IAdbDevice d, string package, CancellationToken ct) => AmPackageAsync(d, "force-stop", package, ct);

    /// <summary>
    /// Asks the system to kill the package's background processes (<c>am kill</c>). It ends a backgrounded app but
    /// leaves the foreground app running (verified on a real device); silent success when it is not running.
    /// </summary>
    public Task KillAsync(IAdbDevice d, string package, CancellationToken ct) => AmPackageAsync(d, "kill", package, ct);

    private static async Task AmPackageAsync(IAdbDevice d, string verb, string package, CancellationToken ct)
    {
        RequirePackage(package);
        var result = await d.ShellAsync(["am", verb, package], ct);
        if (result.ExitCode != 0)
            throw new DeviceOperationException($"am {verb} {package} failed (exit {result.ExitCode}): {Output(result)}");
    }

    /// <summary>
    /// Closes an app. <paramref name="package"/> null means the app in front. Refuses the system packages and the home
    /// app. <paramref name="now"/> force-stops at once; otherwise the app is sent home (only if it holds focus),
    /// asked to be killed (which only works once it is in the background) and force-stopped if it is still running
    /// afterwards. An app that is not running needs nothing and succeeds.
    /// </summary>
    public async Task CloseAsync(IAdbDevice d, string? package, bool now, CancellationToken ct)
    {
        if (package is not null) RequirePackage(package);
        var target = await ResolveCloseTargetAsync(d, package, ct);

        if (now)
        {
            await ForceStopAsync(d, target, ct);
            return;
        }
        if (!await IsRunningAsync(d, target, ct)) return;

        // am kill only works on a background app, so HOME is pressed only when the target holds focus; a target that is
        // already in the background is killed without disturbing whatever is in front.
        bool InFront(IEnumerable<string> focused) => focused.Any(c => c.StartsWith(target + "/", StringComparison.Ordinal));
        if (InFront(await GetFocusedComponentsAsync(d, ct)))
        {
            await KeyAsync(d, "KEYCODE_HOME", ct);
            await WaitAsync(LeaveForegroundWait, async () => !InFront(await GetFocusedComponentsAsync(d, ct)), ct);
        }
        await KillAsync(d, target, ct);
        if (!await WaitAsync(KillWait, async () => !await IsRunningAsync(d, target, ct), ct))
            await ForceStopAsync(d, target, ct);
    }

    // Polls the condition every ProcessPoll for up to max; true as soon as it holds.
    private async Task<bool> WaitAsync(TimeSpan max, Func<Task<bool>> condition, CancellationToken ct)
    {
        var start = _time.GetTimestamp();
        while (true)
        {
            if (await condition()) return true;
            if (_time.GetElapsedTime(start) >= max) return false;
            await Task.Delay(ProcessPoll, _time, ct);
        }
    }

    private async Task<string> ResolveCloseTargetAsync(IAdbDevice d, string? package, CancellationToken ct)
    {
        var target = package;
        if (target is null)
        {
            var packages = (await GetFocusedComponentsAsync(d, ct))
                .Where(c => !IsLockScreenFocus(c) && c.Contains('/'))
                .Select(c => c[..c.IndexOf('/')])
                .Distinct()
                .ToList();
            if (packages.Count == 0)
                throw new DeviceOperationException("nothing to close: no app has focus (the lock screen or a system window is showing)");
            if (packages.Count > 1)
                throw new DeviceOperationException($"more than one app has focus: {string.Join(", ", packages)}; name one");
            target = packages[0];
        }

        // A given system package is refused earlier (CloseAction.Check); this catches the one in front.
        if (Config.EntryRules.IsNeverClosed(target))
            throw new DeviceOperationException(Config.EntryRules.NeverClosed(target));
        if (!Config.EntryRules.IsPackageName(target))
            throw new DeviceOperationException($"nothing to close: the focused window '{target}' is not an app package");
        var home = await GetHomePackageAsync(d, ct);
        if (home is null && package is null)
            throw new DeviceOperationException($"cannot tell which app is the home app, so not closing {target}; name the package");
        if (target == home)
            throw new DeviceOperationException($"{target} is the home app and is never closed");
        return target;
    }

    /// <summary>
    /// <c>pidof &lt;package&gt;</c>: exit 0 with pids is running, exit 1 with no output is not running. Anything else
    /// (command missing, error output) is unknown, which counts as still running.
    /// </summary>
    public async Task<bool> IsRunningAsync(IAdbDevice d, string package, CancellationToken ct)
    {
        RequirePackage(package);
        var result = await d.ShellAsync(["pidof", package], ct);
        if (result.ExitCode == 0 && result.StdOut.Trim().Length > 0) return true;
        if (result.ExitCode == 1 && result.StdOut.Trim().Length == 0 && result.StdErr.Trim().Length == 0) return false;
        return true;
    }

    /// <summary>
    /// The package of the default HOME activity: the text before <c>/</c> on the last non-empty line of
    /// <c>cmd package resolve-activity --brief</c> (short form <c>com.ss.squarehome2/.MainActivity</c>, after a
    /// <c>priority=0 ...</c> line); null when there is no such line, or when it names a system package: with no default
    /// launcher set, HOME resolves to the system chooser (<c>android/com.android.internal.app.ResolverActivity</c>), so
    /// which app is the home app is unknown.
    /// </summary>
    public async Task<string?> GetHomePackageAsync(IAdbDevice d, CancellationToken ct)
    {
        var result = await d.ShellAsync(
            ["cmd", "package", "resolve-activity", "--brief", "-c", "android.intent.category.HOME", "-a", "android.intent.action.MAIN"], ct);
        ThrowIfCheckFailed(result, "cmd package resolve-activity");
        var last = result.StdOut.Split('\n').Select(l => l.Trim()).LastOrDefault(l => l.Length > 0);
        var slash = last?.IndexOf('/') ?? -1;
        var home = slash > 0 ? last![..slash] : null;
        return Config.EntryRules.IsNeverClosed(home) ? null : home;
    }

    private static void RequirePackage(string package)
    {
        if (!Config.EntryRules.IsPackageName(package))
            throw new ArgumentException(Config.EntryRules.InvalidPackage(package), nameof(package));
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
