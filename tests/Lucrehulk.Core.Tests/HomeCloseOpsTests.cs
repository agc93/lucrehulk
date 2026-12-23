using Lucrehulk.Core.Actions;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class HomeCloseOpsTests
{
    private readonly FakeTimeProvider _time = new();
    private readonly DeviceOps _ops;
    private readonly FakeDevice _device = new FakeAdbServer().AddDevice("SER1");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public HomeCloseOpsTests() => _ops = new DeviceOps(_time);

    // A clock step that divides every poll (AwakePoll, ProcessPoll), so no wait runs past its bound; and more fake time
    // than any operation here waits.
    private static readonly TimeSpan ClockStep = TimeSpan.FromMilliseconds(50);
    private static readonly TimeSpan ClockBudget = TimeSpan.FromMinutes(1);

    // Drives the fake clock under an operation until it finishes. The fake device answers at once, so each step runs the
    // operation up to its next wait. One still running after the budget of fake time is hung: it fails the test after
    // 10 s of real time instead of blocking it.
    private async Task RunWithClock(Task op)
    {
        for (var spent = TimeSpan.Zero; !op.IsCompleted && spent < ClockBudget; spent += ClockStep)
        {
            _time.Advance(ClockStep);
            await Task.Yield();
        }
        await op.WaitAsync(TimeSpan.FromSeconds(10), Ct);
    }

    [Fact]
    public async Task WaitUntilAwake_ReturnsTrueAtOnce_WhenAwake()
    {
        Assert.True(await _ops.WaitUntilAwakeAsync(_device, Ct));
    }

    [Fact]
    public async Task WaitUntilAwake_ReturnsTrue_WhenDeviceWakesDuringTheWait()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        var polls = 0;
        _device.BeforeShell = (_, _) =>
        {
            if (++polls == 4) _device.Wakefulness = FakeWakefulness.Awake;
            return Task.CompletedTask;
        };
        var wait = _ops.WaitUntilAwakeAsync(_device, Ct);
        await RunWithClock(wait);
        Assert.True(await wait);
        Assert.Equal(4, polls);
    }

    [Fact]
    public async Task WaitUntilAwake_ReturnsFalse_AfterTheWaitOfDozing()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        var start = _time.GetUtcNow();
        var wait = _ops.WaitUntilAwakeAsync(_device, Ct);
        await RunWithClock(wait);
        Assert.False(await wait);
        Assert.True(_time.GetUtcNow() - start >= DeviceOps.AwakeWait);
    }

    [Fact]
    public void Timing_ConstantsAreTheDocumentedValues()
    {
        Assert.Equal(TimeSpan.FromMilliseconds(250), DeviceOps.AwakePoll);
        Assert.Equal(TimeSpan.FromSeconds(5), DeviceOps.AwakeWait);
        Assert.Equal(TimeSpan.FromSeconds(2), DeviceOps.LeaveForegroundWait);
        Assert.Equal(TimeSpan.FromSeconds(2), DeviceOps.KillWait);
        Assert.Equal(TimeSpan.FromMilliseconds(200), DeviceOps.ProcessPoll);
    }

    [Fact]
    public async Task ForceStop_RunsAmForceStop_AndRecordsIt()
    {
        _device.StartProcess("com.example.app");
        await _ops.ForceStopAsync(_device, "com.example.app", Ct);
        Assert.Equal([new[] { "am", "force-stop", "com.example.app" }], _device.ShellCalls);
        Assert.Equal(["com.example.app"], _device.ForceStopped);
        Assert.Empty(_device.RunningPackages);
    }

    [Fact]
    public async Task ForceStop_OfPackageNotRunning_Succeeds()
    {
        await _ops.ForceStopAsync(_device, "com.example.app", Ct);
        Assert.Single(_device.ShellCalls);
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData("a;id")]
    [InlineData("")]
    [InlineData("a")]
    [InlineData("com.-x")]
    public async Task ForceStopAndKill_RejectInvalidPackage_WithoutAShellCall(string package)
    {
        var ex = await Assert.ThrowsAsync<ArgumentException>(() => _ops.ForceStopAsync(_device, package, Ct));
        Assert.Contains(EntryRules.InvalidPackage(package), ex.Message);
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.KillAsync(_device, package, Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task ForceStopAndKill_ThrowDeviceOperationException_OnNonZeroExit()
    {
        _device.OnShell(a => a[0] == "am", new ShellResult(255, "", "boom"));
        await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.ForceStopAsync(_device, "com.example.app", Ct));
        await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.KillAsync(_device, "com.example.app", Ct));
    }

    [Fact]
    public async Task Kill_RunsAmKill_AndEndsABackgroundedApp()
    {
        _device.StartProcess("com.example.app");
        await _ops.KillAsync(_device, "com.example.app", Ct);
        Assert.Equal([new[] { "am", "kill", "com.example.app" }], _device.ShellCalls);
        Assert.Empty(_device.RunningPackages);
        Assert.Empty(_device.ForceStopped);
    }

    [Fact]
    public async Task Kill_LeavesTheForegroundAppRunning()
    {
        _device.AddKnownComponent("com.example.app/.Main");
        _device.FocusedComponent = "com.example.app/.Main";
        _device.StartProcess("com.example.app");
        await _ops.KillAsync(_device, "com.example.app", Ct);
        Assert.Equal(["com.example.app"], _device.RunningPackages);
    }

    [Fact]
    public async Task Kill_DoesNothing_WhenKillWorksIsFalse()
    {
        _device.KillWorks = false;
        _device.StartProcess("com.example.app");
        await _ops.KillAsync(_device, "com.example.app", Ct);
        Assert.Equal(["com.example.app"], _device.RunningPackages);
    }

    [Fact]
    public async Task IsRunning_FollowsTheProcessTable()
    {
        Assert.False(await _ops.IsRunningAsync(_device, "com.example.app", Ct));
        _device.StartProcess("com.example.app");
        Assert.True(await _ops.IsRunningAsync(_device, "com.example.app", Ct));
        Assert.Equal(new[] { "pidof", "com.example.app" }, _device.ShellCalls[0]);
    }

    [Fact]
    public async Task IsRunning_IsTrue_WhenPidofIsNotSupported()
    {
        _device.PidofSupported = false;
        Assert.True(await _ops.IsRunningAsync(_device, "com.example.app", Ct));
    }

    [Fact]
    public async Task IsRunning_RejectsInvalidPackage()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.IsRunningAsync(_device, "-x", Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task Fake_PidofPrintsPidsAndExitsPerRealDevice()
    {
        _device.StartProcess("com.example.app");
        var running = await _device.ShellAsync(["pidof", "com.example.app"], Ct);
        Assert.Equal(0, running.ExitCode);
        Assert.Matches(@"^\d+( \d+)*\n?$", running.StdOut);
        var gone = await _device.ShellAsync(["pidof", "com.other.app"], Ct);
        Assert.Equal(1, gone.ExitCode);
        Assert.Equal("", gone.StdOut + gone.StdErr);
    }

    [Fact]
    public async Task GetHomePackage_ReturnsTheHomePackage()
    {
        Assert.Equal("com.ss.squarehome2", await _ops.GetHomePackageAsync(_device, Ct));
        _device.HomePackage = "com.other.launcher";
        Assert.Equal("com.other.launcher", await _ops.GetHomePackageAsync(_device, Ct));
        Assert.Equal(["cmd", "package", "resolve-activity", "--brief", "-c", "android.intent.category.HOME",
            "-a", "android.intent.action.MAIN"], _device.ShellCalls[0]);
    }

    [Fact]
    public async Task GetHomePackage_IsNull_WhenOutputIsEmpty()
    {
        _device.OnShell(a => a[0] == "cmd", new ShellResult(0, "", ""));
        Assert.Null(await _ops.GetHomePackageAsync(_device, Ct));
    }

    // With no default launcher set, HOME resolves to the system chooser (package "android").
    private const string ChooserResolution =
        "priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=false\nandroid/com.android.internal.app.ResolverActivity\n";

    [Fact]
    public async Task GetHomePackage_IsNull_WhenHomeResolvesToTheSystemChooser()
    {
        _device.OnShell(a => a[0] == "cmd", new ShellResult(0, ChooserResolution, ""));
        Assert.Null(await _ops.GetHomePackageAsync(_device, Ct));
    }

    [Fact]
    public async Task Close_WithNoPackage_RefusesALauncherInFront_WhenHomeResolvesToTheSystemChooser()
    {
        _device.OnShell(a => a[0] == "cmd", new ShellResult(0, ChooserResolution, ""));
        StartForegroundApp("com.ss.squarehome2"); // a launcher picked "just once"
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Equal("cannot tell which app is the home app, so not closing com.ss.squarehome2; name the package", ex.Message);
        Assert.Empty(Mutations());
        Assert.Contains("com.ss.squarehome2", _device.RunningPackages);
    }

    [Fact]
    public async Task Fake_ResolveActivityMatchesTheRealFormat()
    {
        var r = await _device.ShellAsync(["cmd", "package", "resolve-activity", "--brief"], Ct);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("priority=0 preferredOrder=0 match=0x108000 specificIndex=-1 isDefault=true\ncom.ss.squarehome2/.MainActivity\n", r.StdOut);
    }

    [Fact]
    public async Task Fake_KillAndForceStopAreSilentSuccesses_EvenForAppNotRunning()
    {
        foreach (var cmd in new[] { "kill", "force-stop" })
        {
            var r = await _device.ShellAsync(["am", cmd, "com.never.ran"], Ct);
            Assert.Equal(new ShellResult(0, "", ""), r);
        }
    }

    [Fact]
    public async Task Fake_HomeKey_FocusesHome_ButNotOnTheLockScreenOrASleepingDevice()
    {
        _device.AddKnownComponent("com.example.app/.Main");
        _device.FocusedComponent = "com.example.app/.Main";
        await _device.ShellAsync(["input", "keyevent", "KEYCODE_HOME"], Ct);
        Assert.Contains("com.ss.squarehome2", await FocusAsync());

        _device.FocusedComponent = "com.example.app/.Main";
        _device.Locked = true;
        await _device.ShellAsync(["input", "keyevent", "KEYCODE_HOME"], Ct);
        Assert.Contains("NotificationShade", await FocusAsync());
        Assert.Equal("com.example.app/.Main", _device.FocusedComponent);

        _device.Locked = false;
        _device.Wakefulness = FakeWakefulness.Dozing;
        await _device.ShellAsync(["input", "keyevent", "KEYCODE_HOME"], Ct);
        Assert.Equal(FakeWakefulness.Dozing, _device.Wakefulness);
        Assert.Equal("com.example.app/.Main", _device.FocusedComponent);
        Assert.Equal(3, _device.HomePressed);
    }

    [Fact]
    public async Task Fake_AmStartOfKnownComponent_StartsItsProcess()
    {
        _device.AddKnownComponent("com.example.app/.Main");
        await _device.ShellAsync(["am", "start", "-n", "com.example.app/.Main"], Ct);
        Assert.Equal(["com.example.app"], _device.RunningPackages);
    }

    private async Task<string> FocusAsync() =>
        (await _device.ShellAsync(["sh", "-c", "dumpsys window | grep mCurrentFocus"], Ct)).StdOut;

    [Theory]
    [InlineData("com.simhub.client", true)]
    [InlineData("com.ss.squarehome2", true)]
    [InlineData("a.b", true)]
    [InlineData("A1_b.c_2.d", true)]
    [InlineData("a", false)]
    [InlineData("", false)]
    [InlineData(null, false)]
    [InlineData("-x", false)]
    [InlineData("-a.b", false)]
    [InlineData("1a.b", false)]
    [InlineData("a b.c", false)]
    [InlineData("a;id.b", false)]
    [InlineData("a.", false)]
    [InlineData("a..b", false)]
    [InlineData("com.example.app\n", false)]
    public void IsPackageName_Table(string? value, bool expected) =>
        Assert.Equal(expected, EntryRules.IsPackageName(value));

    [Fact]
    public void IsPackageName_LimitsLengthTo255()
    {
        var ok = "a." + new string('b', 253);
        Assert.Equal(255, ok.Length);
        Assert.True(EntryRules.IsPackageName(ok));
        Assert.False(EntryRules.IsPackageName(ok + "b"));
    }

    [Fact]
    public void InvalidPackage_IsTheSharedMessage() =>
        Assert.Equal("Invalid package 'a b'.", EntryRules.InvalidPackage("a b"));

    [Fact]
    public async Task WaitUntilAwake_PropagatesCancellation_DuringTheWait()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var wait = _ops.WaitUntilAwakeAsync(_device, cts.Token);
        _time.Advance(DeviceOps.AwakePoll);
        await Task.Yield();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => wait);
    }

    [Fact]
    public async Task Home_OnAnAwakeDevice_SendsOnlyHome()
    {
        _device.FocusedComponent = "a.b/.C";
        await _ops.HomeAsync(_device, Ct);
        Assert.Equal([new[] { "input", "keyevent", "KEYCODE_HOME" }], _device.ShellCalls.Where(c => c[0] == "input"));
        Assert.Equal(1, _device.HomePressed);
    }

    [Fact]
    public async Task Home_OnADozingDevice_WakesThenPressesHome()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        _device.FocusedComponent = "a.b/.C";
        await _ops.HomeAsync(_device, Ct);
        var keys = _device.ShellCalls.Where(c => c[0] == "input").Select(c => c[2]).ToList();
        Assert.Equal(["KEYCODE_WAKEUP", "KEYCODE_HOME"], keys);
        Assert.StartsWith("com.ss.squarehome2/", _device.FocusedComponent);
    }

    [Fact]
    public async Task Home_OnADeviceThatStaysDozing_ThrowsAndSendsNoHome()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        _device.OnShell(c => c.Contains("KEYCODE_WAKEUP"), new ShellResult(0, "", ""));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => RunWithClock(_ops.HomeAsync(_device, Ct)));
        Assert.Equal("The device did not wake within 5 seconds; not pressing home.", ex.Message);
        Assert.DoesNotContain(_device.ShellCalls, c => c.Contains("KEYCODE_HOME"));
        Assert.Equal(0, _device.HomePressed);
    }

    // ---- IsRunning odd outcomes ----

    [Fact]
    public async Task IsRunning_IsTrue_WhenPidofExits1WithErrorOutput()
    {
        _device.OnShell(a => a[0] == "pidof", new ShellResult(1, "", "pidof: permission denied"));
        Assert.True(await _ops.IsRunningAsync(_device, "com.example.app", Ct));
    }

    [Fact]
    public async Task IsRunning_IsTrue_WhenPidofExits0WithNoOutput()
    {
        _device.OnShell(a => a[0] == "pidof", new ShellResult(0, "", ""));
        Assert.True(await _ops.IsRunningAsync(_device, "com.example.app", Ct));
    }

    // ---- close ----

    private const string App = "com.example.app";

    private void StartForegroundApp(string package = App)
    {
        _device.AddKnownComponent($"{package}/.Main");
        _device.FocusedComponent = $"{package}/.Main";
        _device.StartProcess(package);
    }

    private Task CloseAsync(string? package, bool now = false) => RunWithClock(_ops.CloseAsync(_device, package, now, Ct));

    private IEnumerable<string> Mutations() =>
        _device.ShellCalls.Where(c => c[0] == "input" || (c[0] == "am" && c[1] is "kill" or "force-stop"))
            .Select(c => string.Join(' ', c));

    [Fact]
    public async Task Close_Graceful_SendsHomeThenKills_AndDoesNotForceStop()
    {
        StartForegroundApp();
        await CloseAsync(App);
        Assert.Equal(["input keyevent KEYCODE_HOME", $"am kill {App}"], Mutations());
        Assert.DoesNotContain(App, _device.RunningPackages);
        Assert.Empty(_device.ForceStopped);
    }

    [Fact]
    public async Task Close_Graceful_OfABackgroundApp_SkipsHomeAndKills()
    {
        StartForegroundApp();
        _device.FocusedComponent = "com.ss.squarehome2/com.ss.squarehome2.MainActivity"; // the app is running but something else has focus
        await CloseAsync(App);
        Assert.Equal([$"am kill {App}"], Mutations());
        Assert.DoesNotContain(App, _device.RunningPackages);
        Assert.Empty(_device.ForceStopped);
    }

    [Fact]
    public async Task Close_ForegroundAppWithNoPackage_IsClosed()
    {
        StartForegroundApp();
        await CloseAsync(null);
        Assert.Equal(["input keyevent KEYCODE_HOME", $"am kill {App}"], Mutations());
        Assert.DoesNotContain(App, _device.RunningPackages);
    }

    [Fact]
    public async Task Close_EscalatesToForceStop_WhenKillDoesNotWork()
    {
        _device.KillWorks = false;
        StartForegroundApp();
        await CloseAsync(App);
        Assert.Equal(["input keyevent KEYCODE_HOME", $"am kill {App}", $"am force-stop {App}"], Mutations());
        Assert.DoesNotContain(App, _device.RunningPackages);
    }

    [Fact]
    public async Task Close_EscalatesToForceStop_WhenPidofIsNotSupported()
    {
        _device.PidofSupported = false;
        StartForegroundApp();
        // Unknown outcome counts as running, so even the start-of-sequence check passes and the kill wait times out.
        await CloseAsync(App);
        Assert.Equal(["input keyevent KEYCODE_HOME", $"am kill {App}", $"am force-stop {App}"], Mutations());
    }

    [Fact]
    public async Task Close_OfAPackageThatIsNotRunning_DoesNothing()
    {
        await CloseAsync(App);
        Assert.Empty(Mutations());
    }

    [Fact]
    public async Task Close_Now_OnlyForceStops()
    {
        StartForegroundApp();
        await CloseAsync(App, now: true);
        Assert.Equal([$"am force-stop {App}"], Mutations());
        Assert.DoesNotContain(App, _device.RunningPackages);
    }

    [Fact]
    public async Task Close_Now_OfAPackageNotRunning_ForceStopsAnyway()
    {
        await CloseAsync(App, now: true);
        Assert.Equal([$"am force-stop {App}"], Mutations());
    }

    [Fact]
    public async Task Close_WithNoPackage_RefusesOnTheLockScreen()
    {
        StartForegroundApp();
        _device.Locked = true;
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Equal("nothing to close: no app has focus (the lock screen or a system window is showing)", ex.Message);
        Assert.Empty(Mutations());
    }

    [Fact]
    public async Task Close_WithNoPackage_RefusesWhenNothingIsFocused()
    {
        _device.OnShell(a => a[^1].Contains("dumpsys window"), new ShellResult(1, "", ""));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.StartsWith("nothing to close", ex.Message);
        Assert.Empty(Mutations());
    }

    [Fact]
    public async Task Close_WithNoPackage_RefusesWhenTwoAppsAreInFront_NamingBoth()
    {
        _device.StartProcess("com.a.app");
        _device.StartProcess("com.b.app");
        _device.OnShell(a => a[^1].Contains("dumpsys window"), new ShellResult(0,
            "  mCurrentFocus=Window{1a2b u0 com.a.app/com.a.app.Main}\n  mCurrentFocus=Window{3c4d u0 com.b.app/com.b.app.Main}\n", ""));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Equal("more than one app has focus: com.a.app, com.b.app; name one", ex.Message);
        Assert.Empty(Mutations());
        Assert.Equal(["com.a.app", "com.b.app"], _device.RunningPackages);
    }

    [Theory]
    [InlineData("foo/.X", "foo")]
    [InlineData("a;id.b/.C", "a;id.b")]
    public async Task Close_WithNoPackage_RefusesWhenTheFocusedWindowIsNotAPackage(string focus, string package)
    {
        _device.FocusedComponent = focus;
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Equal($"nothing to close: the focused window '{package}' is not an app package", ex.Message);
        Assert.Empty(Mutations());
        Assert.DoesNotContain(_device.ShellCalls, c => c[0] is "am" or "pidof");
    }

    [Fact]
    public async Task Close_WithNoPackage_RefusesWhenTheHomePackageIsUnknown()
    {
        StartForegroundApp();
        _device.OnShell(a => a[0] == "cmd", new ShellResult(0, "", ""));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Contains("home app", ex.Message);
        Assert.Empty(Mutations());
    }

    [Fact]
    public async Task Close_WithAPackage_ProceedsWhenTheHomePackageIsUnknown()
    {
        StartForegroundApp();
        _device.OnShell(a => a[0] == "cmd", new ShellResult(0, "", ""));
        await CloseAsync(App);
        Assert.DoesNotContain(App, _device.RunningPackages);
    }

    [Theory]
    [InlineData("com.ss.squarehome2")]
    [InlineData("com.android.systemui")]
    [InlineData("android")]
    public async Task Close_NeverClosesTheHomeAppOrSystemPackages_GivenOrInFront(string package)
    {
        // Given. ("android" has no dot, so it is not a valid package name and never reaches the device.)
        _device.StartProcess(package);
        foreach (var now in new[] { false, true })
        {
            if (package == "android")
            {
                await Assert.ThrowsAsync<ArgumentException>(() => CloseAsync(package, now));
                continue;
            }
            var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(package, now));
            Assert.Contains(package, ex.Message);
        }
        // In front.
        _device.AddKnownComponent($"{package}/.Main");
        _device.FocusedComponent = $"{package}/.Main";
        await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Empty(Mutations());
        Assert.Contains(package, _device.RunningPackages);
    }

    [Theory]
    [InlineData("-x")]
    [InlineData("a b")]
    [InlineData("a;id")]
    [InlineData("")]
    [InlineData("a")]
    public async Task Close_RejectsAHostilePackage_WithoutAnyShellCall(string package)
    {
        foreach (var now in new[] { false, true })
            await Assert.ThrowsAsync<ArgumentException>(() => _ops.CloseAsync(_device, package, now, Ct));
        Assert.Empty(_device.ShellCalls);
        var problem = ActionCatalog.TryGet("close")!.Check(new ActionArgs(Package: package));
        Assert.Equal(("package", EntryRules.InvalidPackage(package)), (problem!.Value.Field, problem.Value.Message));
    }

    [Fact]
    public void CloseAction_CheckAcceptsNoPackageAndAValidOne_AndDescribesItself()
    {
        var action = ActionCatalog.TryGet("close")!;
        Assert.Null(action.Check(new ActionArgs()));
        Assert.Null(action.Check(new ActionArgs(Package: App, Now: true)));
        Assert.Equal("close", action.Describe(new ActionArgs()));
        Assert.Equal($"close {App}", action.Describe(new ActionArgs(Package: App)));
    }

    [Theory]
    [InlineData("com.android.systemui")]
    [InlineData("android")]
    public async Task CloseAction_CheckRefusesTheSystemPackages_WithTheRuntimeMessage(string package)
    {
        var problem = ActionCatalog.TryGet("close")!.Check(new ActionArgs(Package: package));
        Assert.Equal(("package", EntryRules.NeverClosed(package)), (problem!.Value.Field, problem.Value.Message));

        // The same message when the package is the one in front.
        _device.AddKnownComponent($"{package}/.Main");
        _device.FocusedComponent = $"{package}/.Main";
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => CloseAsync(null));
        Assert.Equal(EntryRules.NeverClosed(package), ex.Message);
    }

    [Fact]
    public async Task Close_PropagatesCancellation_DuringAWait()
    {
        _device.KillWorks = false;
        StartForegroundApp();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);
        var op = _ops.CloseAsync(_device, App, false, cts.Token);
        _time.Advance(DeviceOps.ProcessPoll);
        await Task.Yield();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => op);
    }
}
