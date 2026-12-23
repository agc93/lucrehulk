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

    // Advances the fake clock in poll-sized steps while the operation under test waits on it.
    private async Task<T> RunWithClock<T>(Task<T> op, TimeSpan max)
    {
        var spent = TimeSpan.Zero;
        while (!op.IsCompleted && spent < max)
        {
            _time.Advance(DeviceOps.AwakePoll);
            spent += DeviceOps.AwakePoll;
            await Task.Yield();
        }
        return await op;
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
        Assert.True(await RunWithClock(_ops.WaitUntilAwakeAsync(_device, Ct), DeviceOps.AwakeWait));
        Assert.Equal(4, polls);
    }

    [Fact]
    public async Task WaitUntilAwake_ReturnsFalse_AfterTheWaitOfDozing()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        var start = _time.GetUtcNow();
        Assert.False(await RunWithClock(_ops.WaitUntilAwakeAsync(_device, Ct), DeviceOps.AwakeWait * 3));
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
        var op = _ops.HomeAsync(_device, Ct);
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => RunWithClock(op.ContinueWith(t => { t.GetAwaiter().GetResult(); return true; }, TaskScheduler.Default), DeviceOps.AwakeWait * 3));
        Assert.Equal("The device did not wake within 5 seconds; not pressing home.", ex.Message);
        Assert.DoesNotContain(_device.ShellCalls, c => c.Contains("KEYCODE_HOME"));
        Assert.Equal(0, _device.HomePressed);
    }
}
