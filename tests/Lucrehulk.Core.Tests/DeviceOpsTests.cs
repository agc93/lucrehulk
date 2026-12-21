using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class DeviceOpsTests
{
    private readonly DeviceOps _ops = new();
    private readonly FakeDevice _device = new FakeAdbServer().AddDevice("SER1");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    // The fake only emulates component launches; action launches get a scripted success.
    private void AcceptActionLaunches() =>
        _device.OnShell(a => a.Contains("-a"), new ShellResult(0, "Starting: Intent\n", ""));

    private static string[] Argv(params string[] a) => a;

    [Fact]
    public async Task Wake_IssuesWakeupKeyevent()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        await _ops.WakeAsync(_device, Ct);
        Assert.Equal([Argv("input", "keyevent", "KEYCODE_WAKEUP")], _device.ShellCalls);
    }

    [Fact]
    public async Task Sleep_IssuesSleepKeyevent_NeverPower()
    {
        await _ops.SleepAsync(_device, Ct);
        Assert.Equal([Argv("input", "keyevent", "KEYCODE_SLEEP")], _device.ShellCalls);
        Assert.DoesNotContain(_device.ShellCalls, c => c.Contains("KEYCODE_POWER"));
    }

    [Fact]
    public async Task Key_AcceptsValidKeycode()
    {
        await _ops.KeyAsync(_device, "KEYCODE_DPAD_UP", Ct);
        Assert.Equal([Argv("input", "keyevent", "KEYCODE_DPAD_UP")], _device.ShellCalls);
    }

    [Theory]
    [InlineData("KEYCODE_X; rm -rf /")]
    [InlineData("keycode_x")]
    [InlineData("KEYCODE_")]
    [InlineData("KEYCODE_A\n")]
    [InlineData("")]
    public async Task Key_RejectsInvalidKeycode(string keycode)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.KeyAsync(_device, keycode, Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task Launch_Component_BuildsArgv()
    {
        _device.AddKnownComponent("pkg/.Main");
        await _ops.LaunchAsync(_device, new LaunchSpec(Component: "pkg/.Main"), Ct);
        Assert.Equal([Argv("am", "start", "-n", "pkg/.Main")], _device.ShellCalls);
    }

    [Fact]
    public async Task Launch_ForceStop_AddsDashS()
    {
        _device.AddKnownComponent("pkg/.Main");
        await _ops.LaunchAsync(_device, new LaunchSpec(Component: "pkg/.Main", ForceStop: true), Ct);
        Assert.Equal([Argv("am", "start", "-S", "-n", "pkg/.Main")], _device.ShellCalls);
    }

    [Fact]
    public async Task Launch_ActionDataAndExtras_BuildsArgvInDeterministicOrder()
    {
        AcceptActionLaunches();
        var extras = new Dictionary<string, string> { ["zeta"] = "1", ["alpha"] = "two words" };
        await _ops.LaunchAsync(_device,
            new LaunchSpec(Action: "android.intent.action.VIEW", DataUri: "https://x.test/", Extras: extras), Ct);
        Assert.Equal(
            [Argv("am", "start", "-a", "android.intent.action.VIEW", "-d", "https://x.test/",
                "--es", "alpha", "two words", "--es", "zeta", "1")],
            _device.ShellCalls);
    }

    [Fact]
    public async Task Launch_DataUri_IsSingleLiteralArgvEntry()
    {
        AcceptActionLaunches();
        const string uri = "https://x.test/a b?c=$(id);d";
        await _ops.LaunchAsync(_device, new LaunchSpec(Action: "android.intent.action.VIEW", DataUri: uri), Ct);
        var call = Assert.Single(_device.ShellCalls);
        Assert.Equal(uri, call[call.ToList().IndexOf("-d") + 1]);
        Assert.Single(call, e => e.Contains("$(id)"));
    }

    [Fact]
    public async Task Launch_NeitherComponentNorAction_Throws()
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.LaunchAsync(_device, new LaunchSpec(DataUri: "x"), Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task Launch_ErrorTextWithExitZero_Throws()
    {
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(
            () => _ops.LaunchAsync(_device, new LaunchSpec(Component: "no/.Such"), Ct));
        Assert.Contains("Error:", ex.Message);
    }

    [Fact]
    public async Task Launch_NonZeroExit_Throws()
    {
        _device.OnShell(a => a.Contains("am"), new ShellResult(255, "", "boom"));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(
            () => _ops.LaunchAsync(_device, new LaunchSpec(Component: "pkg/.Main"), Ct));
        Assert.Contains("boom", ex.Message);
    }

    [Theory]
    [InlineData(FakeWakefulness.Awake, Wakefulness.Awake)]
    [InlineData(FakeWakefulness.Dozing, Wakefulness.Dozing)]
    [InlineData(FakeWakefulness.Dreaming, Wakefulness.Dreaming)]
    [InlineData(FakeWakefulness.Asleep, Wakefulness.Asleep)]
    public async Task GetWakefulness_ParsesFixtures(FakeWakefulness fake, Wakefulness expected)
    {
        _device.Wakefulness = fake;
        Assert.Equal(expected, await _ops.GetWakefulnessAsync(_device, Ct));
        Assert.Equal(["sh", "-c", "dumpsys power | grep mWakefulness"], Assert.Single(_device.ShellCalls));
    }

    [Fact]
    public async Task GetWakefulness_TransitioningDozingFixture_IsDozing()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"),
            new ShellResult(0, FakeDevice.Fixture("dumpsys-power-wakefulness.dozing"), ""));
        Assert.Equal(Wakefulness.Dozing, await _ops.GetWakefulnessAsync(_device, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("  mWakefulness=Bogus\n")]
    [InlineData("  mWakefulnessChanging=false\n")]
    public async Task GetWakefulness_UnrecognisedOutput_IsUnknown(string output)
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"), new ShellResult(0, output, ""));
        Assert.Equal(Wakefulness.Unknown, await _ops.GetWakefulnessAsync(_device, Ct));
    }

    [Theory]
    [InlineData("com.ss.squarehome2/com.ss.squarehome2.MainActivity")]
    [InlineData("com.android.settings/com.android.settings.SubSettings")]
    [InlineData("com.android.dreams.basic/android.service.dreams.DreamActivity")]
    [InlineData("NotificationShade")]
    public async Task GetFocusedComponents_ParsesFixtures(string component)
    {
        _device.FocusedComponent = component;
        Assert.Equal([component], await _ops.GetFocusedComponentsAsync(_device, Ct));
        Assert.Equal(["sh", "-c", "dumpsys window | grep mCurrentFocus"], Assert.Single(_device.ShellCalls));
    }

    [Theory]
    [InlineData("  mCurrentFocus=null\n")]
    [InlineData("")]
    public async Task GetFocusedComponents_NoFocus_IsEmpty(string output)
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"), new ShellResult(0, output, ""));
        Assert.Empty(await _ops.GetFocusedComponentsAsync(_device, Ct));
    }

    [Theory]
    [InlineData("-S")]
    [InlineData("--user")]
    [InlineData("pkg/.Main extra")]
    [InlineData("pkg/.Main;id")]
    [InlineData("pkg/a/b")]
    public async Task Launch_HostileComponent_Throws(string component)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.LaunchAsync(_device, new LaunchSpec(Component: component), Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Theory]
    [InlineData("-a")]
    [InlineData("--user")]
    [InlineData("a b")]
    [InlineData("a;b")]
    public async Task Launch_HostileAction_Throws(string action)
    {
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.LaunchAsync(_device, new LaunchSpec(Action: action), Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Theory]
    [InlineData("a b")]
    [InlineData("a=b")]
    [InlineData("-k")]
    [InlineData("")]
    public async Task Launch_HostileExtraKey_Throws(string key)
    {
        var spec = new LaunchSpec(Component: "pkg/.Main", Extras: new Dictionary<string, string> { [key] = "v" });
        await Assert.ThrowsAsync<ArgumentException>(() => _ops.LaunchAsync(_device, spec, Ct));
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task Launch_ExtraValueStartingWithDash_IsPassedLiterally()
    {
        _device.AddKnownComponent("pkg/.Main");
        var spec = new LaunchSpec(Component: "pkg/.Main", Extras: new Dictionary<string, string> { ["k"] = "-S $(id)" });
        await _ops.LaunchAsync(_device, spec, Ct);
        Assert.Equal([Argv("am", "start", "-n", "pkg/.Main", "--es", "k", "-S $(id)")], _device.ShellCalls);
    }

    [Theory]
    [InlineData("  mCurrentFocus=Window{abc pkg/.Act}\n", "pkg/.Act")]
    [InlineData("  mCurrentFocus=Window{abc u10 pkg/.Act}\n", "pkg/.Act")]
    [InlineData("  mCurrentFocus=Window{abc u0 pkg/.Act}\r\n", "pkg/.Act")]
    [InlineData("  mCurrentFocus=Window{abc u0 pkg/.Act}  \r\n\r\n", "pkg/.Act")]
    [InlineData("  mCurrentFocus=Window{abc u0 first/.A}\n  mCurrentFocus=Window{def u0 second/.B}\n", "first/.A,second/.B")]
    [InlineData("  mCurrentFocus=null\n  mCurrentFocus=Window{def u0 second/.B}\n", "second/.B")]
    public async Task GetFocusedComponents_ToleratesFormats(string output, string expected)
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"), new ShellResult(0, output, ""));
        Assert.Equal(expected.Split(','), await _ops.GetFocusedComponentsAsync(_device, Ct));
    }

    [Fact]
    public async Task GetFocusedComponents_GrepNoMatchExit1_IsEmpty()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"), new ShellResult(1, "", ""));
        Assert.Empty(await _ops.GetFocusedComponentsAsync(_device, Ct));
    }

    [Fact]
    public async Task GetWakefulness_GrepNoMatchExit1_IsUnknown()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"), new ShellResult(1, "", ""));
        Assert.Equal(Wakefulness.Unknown, await _ops.GetWakefulnessAsync(_device, Ct));
    }

    [Fact]
    public async Task GetWakefulness_DumpsysFailure_Throws()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"), new ShellResult(127, "", "dumpsys: not found"));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.GetWakefulnessAsync(_device, Ct));
        Assert.Contains("not found", ex.Message);
    }

    [Fact]
    public async Task GetFocusedComponents_DumpsysFailure_Throws()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"), new ShellResult(2, "", "boom"));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.GetFocusedComponentsAsync(_device, Ct));
        Assert.Contains("boom", ex.Message);
    }

    [Fact]
    public async Task GetWakefulness_Exit1WithStderr_Throws()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"), new ShellResult(1, "", "Can't find service: power\n"));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.GetWakefulnessAsync(_device, Ct));
        Assert.Contains("Can't find service: power", ex.Message);
    }

    [Fact]
    public async Task GetFocusedComponents_Exit1WithStderr_Throws()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"), new ShellResult(1, "", "Can't find service: window\n"));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => _ops.GetFocusedComponentsAsync(_device, Ct));
        Assert.Contains("Can't find service: window", ex.Message);
    }

    [Fact]
    public async Task Checks_Exit0WithStderrNoise_StillParse()
    {
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys power"),
            new ShellResult(0, "  mWakefulness=Awake\n", "noise"));
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"),
            new ShellResult(0, "  mCurrentFocus=Window{abc u0 pkg/.Act}\n", "noise"));
        Assert.Equal(Wakefulness.Awake, await _ops.GetWakefulnessAsync(_device, Ct));
        Assert.Equal(["pkg/.Act"], await _ops.GetFocusedComponentsAsync(_device, Ct));
    }
}
