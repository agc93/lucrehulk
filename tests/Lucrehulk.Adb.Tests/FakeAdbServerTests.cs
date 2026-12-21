using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class FakeAdbServerTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Settings_GetPutDelete_AreEmulated()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        Assert.Equal("null\n", (await dev.ShellAsync(["settings", "get", "system", "k"], Ct)).StdOut);
        await dev.ShellAsync(["settings", "put", "system", "k", "42"], Ct);
        Assert.Equal("42\n", (await dev.ShellAsync(["settings", "get", "system", "k"], Ct)).StdOut);
        Assert.Equal("42", dev.GetSetting("system", "k"));
        await dev.ShellAsync(["settings", "delete", "system", "k"], Ct);
        Assert.Null(dev.GetSetting("system", "k"));
        Assert.Equal("null\n", (await dev.ShellAsync(["settings", "get", "system", "k"], Ct)).StdOut);
    }

    [Fact]
    public async Task Add_RebindsRuleOnSameKeyEndpoint()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        await dev.AddReverseAsync(new PortRule("tcp:8888", "tcp:9000"), Ct);
        await dev.AddReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Ct);
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], await dev.ListReversesAsync(Ct));
        await dev.AddForwardAsync(new PortRule("tcp:9000", "tcp:7777"), Ct);
        await dev.AddForwardAsync(new PortRule("tcp:8000", "tcp:7777"), Ct);
        Assert.Equal([new PortRule("tcp:8000", "tcp:7777")], await dev.ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task Rules_ClearedWhenDeviceLeavesOnline()
    {
        var server = new FakeAdbServer();
        var dev = server.AddDevice("S1");
        await dev.AddReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Ct);
        await dev.AddForwardAsync(new PortRule("tcp:9999", "tcp:9999"), Ct);
        Assert.Single(await dev.ListReversesAsync(Ct));

        server.SetConnection("S1", DeviceConnection.Offline);
        server.SetConnection("S1", DeviceConnection.Online);

        Assert.Empty(await dev.ListReversesAsync(Ct));
        Assert.Empty(await dev.ListForwardsAsync(Ct));
        Assert.Empty(dev.Reverses);
        Assert.Empty(dev.Forwards);
    }

    [Fact]
    public async Task Rules_ClearedOnServerRestart()
    {
        var server = new FakeAdbServer();
        var dev = server.AddDevice("S1");
        await dev.AddReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Ct);
        await dev.AddForwardAsync(new PortRule("tcp:9999", "tcp:9999"), Ct);

        server.RestartServer();

        Assert.Empty(await dev.ListReversesAsync(Ct));
        Assert.Empty(await dev.ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task ReAddingExistingRule_IsSilent()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        var rule = new PortRule("tcp:8888", "tcp:8888");
        await dev.AddReverseAsync(rule, Ct);
        await dev.AddReverseAsync(rule, Ct);
        await dev.AddForwardAsync(rule, Ct);
        await dev.AddForwardAsync(rule, Ct);
        Assert.Equal([rule], await dev.ListReversesAsync(Ct));
        Assert.Equal([rule], await dev.ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task KeyEvents_DriveWakefulness()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        await dev.ShellAsync(["input", "keyevent", "KEYCODE_SLEEP"], Ct);
        Assert.Equal(FakeWakefulness.Dozing, dev.Wakefulness);
        var power = await dev.ShellAsync(["dumpsys", "power"], Ct);
        Assert.Equal(0, power.ExitCode);
        Assert.Equal(FakeDevice.Fixture("dumpsys-power-wakefulness.dozing-settled"), power.StdOut);

        await dev.ShellAsync(["input", "keyevent", "KEYCODE_WAKEUP"], Ct);
        Assert.Equal(FakeWakefulness.Awake, dev.Wakefulness);
        power = await dev.ShellAsync(["sh", "-c", "dumpsys power | grep mWakefulness"], Ct);
        Assert.Equal(FakeDevice.Fixture("dumpsys-power-wakefulness.awake"), power.StdOut);
    }

    [Fact]
    public async Task AmStart_SetsFocusAndHonoursForceStop()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        var r = await dev.ShellAsync(
            ["am", "start", "-S", "-n", "com.android.settings/com.android.settings.SubSettings"], Ct);
        Assert.Equal(0, r.ExitCode);
        Assert.Equal("com.android.settings/com.android.settings.SubSettings", dev.FocusedComponent);
        Assert.Equal(["com.android.settings"], dev.ForceStopped);

        var focus = await dev.ShellAsync(["dumpsys window | grep mCurrentFocus"], Ct);
        Assert.Equal(FakeDevice.Fixture("dumpsys-window-currentfocus.settings"), focus.StdOut);
    }

    [Theory]
    [InlineData(FakeWakefulness.Awake, "dumpsys-power-wakefulness.awake")]
    [InlineData(FakeWakefulness.Dozing, "dumpsys-power-wakefulness.dozing-settled")]
    [InlineData(FakeWakefulness.Dreaming, "dumpsys-power-wakefulness.dreaming")]
    public async Task Dumpsys_Power_ServesRealFixtureForEachState(FakeWakefulness state, string fixture)
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        dev.Wakefulness = state;
        var r = await dev.ShellAsync(["dumpsys", "power"], Ct);
        Assert.Equal(FakeDevice.Fixture(fixture), r.StdOut);
    }

    [Fact]
    public async Task Dumpsys_Power_AsleepIsExplicitSyntheticText()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        dev.Wakefulness = FakeWakefulness.Asleep;
        var r = await dev.ShellAsync(["dumpsys", "power"], Ct);
        Assert.Equal(FakeDevice.SyntheticAsleepPowerText, r.StdOut);
    }

    [Theory]
    [InlineData("com.ss.squarehome2/com.ss.squarehome2.MainActivity", "home")]
    [InlineData("com.android.settings/com.android.settings.SubSettings", "settings")]
    [InlineData("NotificationShade", "lockscreen")]
    [InlineData("com.android.dreams.basic/android.service.dreams.DreamActivity", "dreaming")]
    public async Task Dumpsys_Window_ServesRealFixtureForEachFocus(string component, string fixture)
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        dev.FocusedComponent = component;
        var r = await dev.ShellAsync(["dumpsys", "window"], Ct);
        Assert.Equal(FakeDevice.Fixture("dumpsys-window-currentfocus." + fixture), r.StdOut);
    }

    [Fact]
    public void Fixture_MissingName_Throws() =>
        Assert.Throws<InvalidOperationException>(() => FakeDevice.Fixture("no-such-fixture"));

    [Theory]
    [InlineData(DeviceConnection.Offline)]
    [InlineData(DeviceConnection.Unauthorized)]
    public async Task NonOnlineDevice_CallsThrow_AndRulesAreCleared(DeviceConnection state)
    {
        var server = new FakeAdbServer();
        var dev = server.AddDevice("S1");
        await dev.AddReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Ct);
        await dev.AddForwardAsync(new PortRule("tcp:9999", "tcp:9999"), Ct);

        server.SetConnection("S1", state);

        Assert.Empty(dev.Reverses);
        Assert.Empty(dev.Forwards);
        await Assert.ThrowsAsync<InvalidOperationException>(() => dev.ShellAsync(["echo"], Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dev.AddReverseAsync(new PortRule("tcp:1", "tcp:1"), Ct));
        await Assert.ThrowsAsync<InvalidOperationException>(() => dev.ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task AmStart_UnknownComponent_ExitsZeroWithErrorText()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        var before = dev.FocusedComponent;
        var r = await dev.ShellAsync(["am", "start", "-n", "no.such/no.such.Activity"], Ct);
        Assert.Equal(0, r.ExitCode);
        Assert.Contains("Error:", r.StdOut);
        Assert.Equal(before, dev.FocusedComponent);
    }

    [Fact]
    public async Task OtherShell_IsRecordedAndEmptyUnlessScripted()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        var r = await dev.ShellAsync(["echo", "hi"], Ct);
        Assert.Equal(new ShellResult(0, "", ""), r);

        dev.OnShell(argv => argv[0] == "getprop", new ShellResult(0, "x\n", ""));
        r = await dev.ShellAsync(["getprop", "a"], Ct);
        Assert.Equal("x\n", r.StdOut);
        Assert.Equal(2, dev.ShellCalls.Count);
        Assert.Equal(["echo", "hi"], dev.ShellCalls[0]);
    }

    [Fact]
    public async Task TrackDevices_YieldsCurrentThenChanges()
    {
        var server = new FakeAdbServer();
        server.AddDevice("S1");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var e = server.TrackDevicesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await e.MoveNextAsync());
        Assert.Equal([new DeviceSnapshot("S1", DeviceConnection.Online)], e.Current);

        server.SetConnection("S1", DeviceConnection.Offline);
        Assert.True(await e.MoveNextAsync());
        Assert.Equal([new DeviceSnapshot("S1", DeviceConnection.Offline)], e.Current);

        server.AddDevice("S2", DeviceConnection.Unauthorized);
        Assert.True(await e.MoveNextAsync());
        Assert.Equal(2, e.Current.Count);
    }

    [Fact]
    public async Task TrackDevices_EndsOnRestart_AndReconnectGetsCurrentList()
    {
        var server = new FakeAdbServer();
        server.AddDevice("S1");
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        await using var e = server.TrackDevicesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e.MoveNextAsync());

        server.RestartServer();
        Assert.False(await e.MoveNextAsync());

        await using var e2 = server.TrackDevicesAsync(cts.Token).GetAsyncEnumerator(cts.Token);
        Assert.True(await e2.MoveNextAsync());
        Assert.Single(e2.Current);
    }

    [Fact]
    public async Task IsReachable_AndGetDevice()
    {
        var server = new FakeAdbServer();
        var dev = server.AddDevice("S1");
        Assert.True(await server.IsReachableAsync(Ct));
        Assert.Same(dev, server.GetDevice("S1"));
    }
}
