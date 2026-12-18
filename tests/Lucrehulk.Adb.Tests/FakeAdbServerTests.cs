using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class FakeAdbServerTests
{
    private static readonly CancellationToken Ct = CancellationToken.None;

    [Fact]
    public async Task Rules_ClearedWhenDeviceLeavesOnline()
    {
        var server = new FakeAdbServer();
        var dev = server.AddDevice("S1");
        await dev.AddReverseAsync(new PortRule("8888", "8888"), Ct);
        await dev.AddForwardAsync(new PortRule("9999", "9999"), Ct);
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
        await dev.AddReverseAsync(new PortRule("8888", "8888"), Ct);
        await dev.AddForwardAsync(new PortRule("9999", "9999"), Ct);

        server.RestartServer();

        Assert.Empty(await dev.ListReversesAsync(Ct));
        Assert.Empty(await dev.ListForwardsAsync(Ct));
    }

    [Fact]
    public async Task ReAddingExistingRule_IsSilent()
    {
        var dev = new FakeAdbServer().AddDevice("S1");
        var rule = new PortRule("8888", "8888");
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
        Assert.Contains("mWakefulness=Dozing", power.StdOut);

        await dev.ShellAsync(["input", "keyevent", "KEYCODE_WAKEUP"], Ct);
        Assert.Equal(FakeWakefulness.Awake, dev.Wakefulness);
        power = await dev.ShellAsync(["sh", "-c", "dumpsys power | grep mWakefulness"], Ct);
        Assert.Contains("mWakefulness=Awake", power.StdOut);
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
        Assert.Contains("com.android.settings/com.android.settings.SubSettings", focus.StdOut);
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
