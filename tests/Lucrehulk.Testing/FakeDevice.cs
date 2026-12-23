using System.Reflection;
using System.Text.RegularExpressions;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Testing;

public enum FakeWakefulness { Awake, Dozing, Dreaming, Asleep }

/// <summary>In-memory adb device mirroring behaviour verified on real hardware.</summary>
public sealed class FakeDevice : IAdbDevice
{
    private const string HomeComponent = "com.ss.squarehome2/com.ss.squarehome2.MainActivity";

    private static readonly Dictionary<string, string> FocusFixtures = new()
    {
        [HomeComponent] = "home",
        ["com.android.settings/com.android.settings.SubSettings"] = "settings",
        ["NotificationShade"] = "lockscreen",
        ["com.android.dreams.basic/android.service.dreams.DreamActivity"] = "dreaming",
    };

    private readonly object _gate = new();
    private readonly List<IReadOnlyList<string>> _shellCalls = [];
    private readonly List<PortRule> _reverses = [];
    private readonly List<PortRule> _forwards = [];
    private readonly List<(Func<IReadOnlyList<string>, bool> Match, ShellResult Result)> _scripts = [];
    private readonly HashSet<string> _knownComponents = new(FocusFixtures.Keys);
    private readonly List<string> _forceStopped = [];
    private readonly Dictionary<string, string> _settings = [];
    private readonly Dictionary<string, int> _processes = [];
    private int _nextPid = 4100;

    internal FakeDevice(string serial, DeviceConnection connection)
    {
        Serial = serial;
        Connection = connection;
    }

    public string Serial { get; }
    public DeviceConnection Connection { get; internal set; }
    public FakeWakefulness Wakefulness { get; set; } = FakeWakefulness.Awake;
    public string FocusedComponent { get; set; } = HomeComponent;

    /// <summary>The lock screen is showing: the focus is <c>NotificationShade</c> and <c>KEYCODE_HOME</c> does nothing.</summary>
    public bool Locked { get; set; }

    /// <summary>Whether <c>am kill</c> actually ends a backgrounded app's processes (it does on the real device verified).</summary>
    public bool KillWorks { get; set; } = true;

    /// <summary>False makes <c>pidof</c> a missing command (exit 127), as on devices without it.</summary>
    public bool PidofSupported { get; set; } = true;

    /// <summary>The package the HOME intent resolves to; the default is the package of the existing home component.</summary>
    public string HomePackage { get; set; } = HomeComponent.Split('/')[0];

    /// <summary>How many times <c>KEYCODE_HOME</c> was sent (whether or not it had an effect).</summary>
    public int HomePressed { get; private set; }

    /// <summary>The packages with a live process.</summary>
    public IReadOnlyList<string> RunningPackages { get { lock (_gate) return [.. _processes.Keys]; } }

    /// <summary>Starts a process for <paramref name="package"/> (idempotent) and returns its pid.</summary>
    public int StartProcess(string package)
    {
        lock (_gate) return StartProcessCore(package);
    }

    private int StartProcessCore(string package)
    {
        if (!_processes.TryGetValue(package, out var pid))
            _processes[package] = pid = _nextPid++;
        return pid;
    }

    private string ForegroundPackage => FocusedComponent.Contains('/') ? FocusedComponent.Split('/')[0] : "";

    /// <summary>
    /// How many focus reads (<c>dumpsys window</c>) after a successful <c>am start</c> still show the previous focus,
    /// as on a real device where an app takes hundreds of milliseconds or more to come to the front. 0 (default):
    /// the focus changes at once.
    /// </summary>
    public int FocusChangeDelayReads { get; set; }

    private string? _pendingFocus;
    private int _readsUntilFocus;

    public IReadOnlyList<IReadOnlyList<string>> ShellCalls { get { lock (_gate) return [.. _shellCalls]; } }
    public IReadOnlyList<PortRule> Reverses { get { lock (_gate) return [.. _reverses]; } }
    public IReadOnlyList<PortRule> Forwards { get { lock (_gate) return [.. _forwards]; } }
    public IReadOnlyList<string> ForceStopped { get { lock (_gate) return [.. _forceStopped]; } }

    /// <summary>Sets a system setting directly (key is <c>namespace/key</c>); a null value removes it.</summary>
    public void SetSetting(string ns, string key, string? value)
    {
        lock (_gate)
        {
            if (value is null) _settings.Remove($"{ns}/{key}");
            else _settings[$"{ns}/{key}"] = value;
        }
    }

    /// <summary>Reads a setting directly; null when unset.</summary>
    public string? GetSetting(string ns, string key)
    {
        lock (_gate) return _settings.GetValueOrDefault($"{ns}/{key}");
    }

    /// <summary>Registers an activity that <c>am start -n</c> will accept.</summary>
    public void AddKnownComponent(string component) { lock (_gate) _knownComponents.Add(component); }

    /// <summary>Scripts a response for shell calls matching <paramref name="match"/> (first registered wins; checked before emulation).</summary>
    public void OnShell(Func<IReadOnlyList<string>, bool> match, ShellResult result)
    {
        lock (_gate) _scripts.Add((match, result));
    }

    internal void ClearRules()
    {
        lock (_gate)
        {
            _reverses.Clear();
            _forwards.Clear();
        }
    }

    /// <summary>
    /// Awaited before each shell call is handled (outside the device lock), with the call's token. Lets a test hold a
    /// call, for example until its token is cancelled, to stand in for a command that never returns.
    /// </summary>
    public Func<IReadOnlyList<string>, CancellationToken, Task>? BeforeShell { get; set; }

    public Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct) =>
        BeforeShell is { } hook ? HookedShellAsync(hook, argv, ct) : ShellCore(argv, ct);

    private async Task<ShellResult> HookedShellAsync(Func<IReadOnlyList<string>, CancellationToken, Task> hook,
        IReadOnlyList<string> argv, CancellationToken ct)
    {
        await hook(argv, ct);
        return await ShellCore(argv, ct);
    }

    private Task<ShellResult> ShellCore(IReadOnlyList<string> argv, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        lock (_gate)
        {
            EnsureOnline();
            _shellCalls.Add([.. argv]);
            foreach (var (match, result) in _scripts)
                if (match(argv)) return Task.FromResult(result);
            return Task.FromResult(Emulate(argv));
        }
    }

    public Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct) => UnderLock(() => Reverses);
    public Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct) => UnderLock(() => Forwards);

    // Re-adding an existing rule is silent; a rule for the same device port (reverse) or host port (forward) is rebound.
    public Task AddReverseAsync(PortRule rule, CancellationToken ct) =>
        UnderLock(() => { _reverses.RemoveAll(r => r.Device == rule.Device); _reverses.Add(rule); return 0; });

    public Task AddForwardAsync(PortRule rule, CancellationToken ct) =>
        UnderLock(() => { _forwards.RemoveAll(r => r.Host == rule.Host); _forwards.Add(rule); return 0; });

    /// <summary>Removing an absent rule is a silent no-op, as with the real client.</summary>
    public Task RemoveReverseAsync(PortRule rule, CancellationToken ct) =>
        UnderLock(() => _reverses.RemoveAll(r => r.Device == rule.Device));

    /// <summary>Removing an absent rule is a silent no-op, as with the real client.</summary>
    public Task RemoveForwardAsync(PortRule rule, CancellationToken ct) =>
        UnderLock(() => _forwards.RemoveAll(r => r.Host == rule.Host));

    private Task<T> UnderLock<T>(Func<T> action)
    {
        lock (_gate)
        {
            EnsureOnline();
            return Task.FromResult(action());
        }
    }

    private void EnsureOnline()
    {
        if (Connection != DeviceConnection.Online)
            throw new InvalidOperationException($"device '{Serial}' is {Connection}");
    }

    private ShellResult Emulate(IReadOnlyList<string> argv)
    {
        var text = string.Join(' ', argv);

        if (text.Contains("dumpsys power", StringComparison.Ordinal))
            return Ok(PowerText());
        if (text.Contains("dumpsys window", StringComparison.Ordinal))
        {
            if (_pendingFocus is not null && _readsUntilFocus-- <= 0)
            {
                FocusedComponent = _pendingFocus;
                _pendingFocus = null;
            }
            return Ok(FocusText());
        }

        var m = Regex.Match(text, @"^input keyevent (KEYCODE_\w+)");
        if (m.Success)
        {
            switch (m.Groups[1].Value)
            {
                case "KEYCODE_HOME":
                    HomePressed++;
                    // On the lock screen HOME does nothing, and it never wakes a sleeping device (verified on a real device).
                    if (!Locked && Wakefulness == FakeWakefulness.Awake)
                    {
                        FocusedComponent = HomePackage == HomeComponent.Split('/')[0]
                            ? HomeComponent
                            : $"{HomePackage}/{HomePackage}.MainActivity";
                        StartProcessCore(HomePackage);
                    }
                    break;
                case "KEYCODE_WAKEUP": Wakefulness = FakeWakefulness.Awake; break;
                case "KEYCODE_SLEEP": Wakefulness = FakeWakefulness.Dozing; break; // real devices only reach Dozing
            }
            return Ok("");
        }

        if (argv.Count == 4 && argv[0] == "settings" && argv[1] == "get")
            return Ok((_settings.GetValueOrDefault($"{argv[2]}/{argv[3]}") ?? "null") + "\n");
        if (argv.Count == 5 && argv[0] == "settings" && argv[1] == "put")
        {
            _settings[$"{argv[2]}/{argv[3]}"] = argv[4];
            return Ok("");
        }
        if (argv.Count == 4 && argv[0] == "settings" && argv[1] == "delete")
        {
            var existed = _settings.Remove($"{argv[2]}/{argv[3]}");
            return Ok($"{(existed ? 1 : 0)}\n");
        }

        if (argv.Count >= 2 && argv[0] == "am" && argv[1] == "start")
            return AmStart(argv);

        // Format verified on a real device (Android 16, 2026-12-23): pidof prints space-separated pids and exits 0, or
        // prints nothing and exits 1; am kill and am force-stop are silent with exit 0, running or not.
        if (argv is ["pidof", var pidPackage])
        {
            if (!PidofSupported) return new ShellResult(127, "", "/system/bin/sh: pidof: inaccessible or not found\n");
            return _processes.TryGetValue(pidPackage, out var pid) ? Ok($"{pid}\n") : new ShellResult(1, "", "");
        }
        if (argv is ["am", "kill", var killPackage])
        {
            if (KillWorks && killPackage != ForegroundPackage) _processes.Remove(killPackage);
            return Ok("");
        }
        if (argv is ["am", "force-stop", var stopPackage])
        {
            _processes.Remove(stopPackage);
            _forceStopped.Add(stopPackage);
            return Ok("");
        }
        if (argv.Count > 2 && argv[0] == "cmd" && argv[1] == "package" && argv[2] == "resolve-activity")
            return Ok(Fixture("cmd-package-resolve-activity.home").Replace("com.ss.squarehome2", HomePackage, StringComparison.Ordinal));

        return Ok("");
    }

    private ShellResult AmStart(IReadOnlyList<string> argv)
    {
        var n = argv.ToList().IndexOf("-n");
        var component = n >= 0 && n + 1 < argv.Count ? argv[n + 1] : null;
        if (component is null || !_knownComponents.Contains(component))
            return Ok($"Error: Activity class {{{component}}} does not exist.\n");

        var package = component.Split('/')[0];
        if (argv.Contains("-S"))
        {
            _forceStopped.Add(package);
            _processes.Remove(package);
        }
        StartProcessCore(package);
        if (FocusChangeDelayReads > 0)
        {
            _pendingFocus = component;
            _readsUntilFocus = FocusChangeDelayReads;
        }
        else
        {
            FocusedComponent = component;
        }
        return Ok($"Starting: Intent {{ cmp={component} }}\n");
    }

    // Asleep has no real-device fixture (real devices only reach Dozing), so it is an explicit synthetic constant.
    public const string SyntheticAsleepPowerText = "  mWakefulness=Asleep\n  mWakefulnessChanging=false\n";

    private string PowerText() =>
        Wakefulness switch
        {
            FakeWakefulness.Awake => Fixture("dumpsys-power-wakefulness.awake"),
            FakeWakefulness.Dozing => Fixture("dumpsys-power-wakefulness.dozing-settled"),
            FakeWakefulness.Dreaming => Fixture("dumpsys-power-wakefulness.dreaming"),
            _ => SyntheticAsleepPowerText,
        };

    // Components without a fixture (registered via AddKnownComponent) get a synthetic line in the real format.
    private string FocusText() =>
        Locked ? Fixture("dumpsys-window-currentfocus.lockscreen") :
        FocusFixtures.TryGetValue(FocusedComponent, out var slug)
            ? Fixture("dumpsys-window-currentfocus." + slug)
            : $"  mCurrentFocus=Window{{1a2b3c u0 {FocusedComponent}}}\n";

    private static ShellResult Ok(string stdout) => new(0, stdout, "");

    public static string Fixture(string name)
    {
        using var s = typeof(FakeDevice).Assembly.GetManifestResourceStream($"Fixtures.{name}.txt")
            ?? throw new InvalidOperationException($"fixture '{name}' is not embedded in Lucrehulk.Testing");
        using var r = new StreamReader(s);
        return r.ReadToEnd();
    }
}
