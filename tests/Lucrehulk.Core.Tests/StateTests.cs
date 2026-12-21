using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Ops;
using Lucrehulk.Core.States;
using Lucrehulk.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class StateTests
{
    private const string Mode = "m";
    private readonly DeviceOps _ops = new();
    private readonly FakeAdbServer _server = new();
    private readonly FakeDevice _device;
    private readonly MemorySavedSettings _saved = new();
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public StateTests() => _device = _server.AddDevice("SER1");

    private IState Create(StateEntry e) => StateFactory.Create(Mode, e, _ops, _saved);

    private sealed class MemorySavedSettings : ISavedSettings
    {
        public Dictionary<(string, string, string), string?> Items { get; } = [];
        public string? Get(string mode, string serial, string key) => Items.GetValueOrDefault((mode, serial, key));
        public bool SaveIfAbsent(string mode, string serial, string key, string? value) => Items.TryAdd((mode, serial, key), value);
        public void Remove(string mode, string serial, string key) => Items.Remove((mode, serial, key));
    }

    [Fact]
    public async Task Awake_CheckFalseThenTrueAfterApply()
    {
        _device.Wakefulness = FakeWakefulness.Dozing;
        var s = Create(new StateEntry { State = "awake" });
        Assert.Equal("awake", s.Kind);
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Awake_WhileDreaming_NotSatisfied_ApplyWakes()
    {
        _device.Wakefulness = FakeWakefulness.Dreaming;
        var s = Create(new StateEntry { State = "awake" });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.Equal(FakeWakefulness.Awake, _device.Wakefulness);
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Theory]
    [InlineData(FakeWakefulness.Asleep, true)]
    [InlineData(FakeWakefulness.Dozing, true)]
    [InlineData(FakeWakefulness.Dreaming, false)]
    [InlineData(FakeWakefulness.Awake, false)]
    public async Task Asleep_CheckMatrix(FakeWakefulness w, bool expected)
    {
        _device.Wakefulness = w;
        Assert.Equal(expected, await Create(new StateEntry { State = "asleep" }).CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Asleep_ApplySleepsDevice()
    {
        var s = Create(new StateEntry { State = "asleep" });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Reverse_CheckFalseThenTrue_AddsOnlyMissing_FalseAfterDisconnect()
    {
        var s = Create(new StateEntry { State = "reverse", Ports = ["tcp:8888", "tcp:9999"] });
        Assert.False(await s.CheckAsync(_device, Ct));
        await _device.AddReverseAsync(new PortRule("tcp:8888", "tcp:8888"), Ct);
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
        Assert.Equal(2, _device.Reverses.Count);
        Assert.Contains(new PortRule("tcp:9999", "tcp:9999"), _device.Reverses);

        _server.SetConnection("SER1", DeviceConnection.Offline);
        _server.SetConnection("SER1", DeviceConnection.Online);
        Assert.False(await s.CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Forward_CheckFalseThenTrue()
    {
        var s = Create(new StateEntry { State = "forward", Ports = ["tcp:7777"] });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
        Assert.Equal([new PortRule("tcp:7777", "tcp:7777")], _device.Forwards);
        _server.RestartServer();
        Assert.False(await s.CheckAsync(_device, Ct));
    }

    private static StateEntry Foreground(string component) =>
        new() { State = "foreground", Launch = new LaunchOptions { Component = component, ForceStop = true } };

    [Fact]
    public async Task Foreground_CheckFalseThenTrue_LaunchesWithSpec()
    {
        _device.AddKnownComponent("pkg/pkg.Main");
        var s = Create(Foreground("pkg/pkg.Main"));
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
        Assert.Contains(_device.ShellCalls, c => c.SequenceEqual(["am", "start", "-S", "-n", "pkg/pkg.Main"]));
    }

    [Fact]
    public async Task Foreground_ToleratesShorthandVersusQualified()
    {
        _device.AddKnownComponent("pkg/pkg.Main");
        _device.FocusedComponent = "pkg/pkg.Main";
        Assert.True(await Create(Foreground("pkg/.Main")).CheckAsync(_device, Ct));

        _device.FocusedComponent = "pkg/.Other";
        Assert.True(await Create(Focused("pkg/pkg.Other")).CheckAsync(_device, Ct));
        Assert.False(await Create(Focused("pkg/pkg.Main")).CheckAsync(_device, Ct));
    }

    private static StateEntry Focused(string focus, string component = "pkg/.Main") =>
        new() { State = "foreground", Launch = new LaunchOptions { Component = component }, Focus = focus };

    // Real output from a rig: the app launched through .MainActivity hands over to .DashActivity.
    [Fact]
    public async Task Foreground_AnotherActivityOfTheLaunchedPackage_IsSatisfied()
    {
        _device.FocusedComponent = "com.simhub.client/com.simhub.client.DashActivity";
        Assert.True(await Create(Foreground("com.simhub.client/.MainActivity")).CheckAsync(_device, Ct));
    }

    [Theory]
    [InlineData("com.ss.squarehome2/com.ss.squarehome2.MainActivity")]
    [InlineData("com.simhub.client.other/.MainActivity")]
    [InlineData("com.simhub/.MainActivity")]
    [InlineData("NotificationShade")]
    public async Task Foreground_AnotherPackage_IsNotSatisfied(string focused)
    {
        _device.FocusedComponent = focused;
        Assert.False(await Create(Foreground("com.simhub.client/.MainActivity")).CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Foreground_FocusActivity_RequiresThatActivity()
    {
        var s = Create(Focused("com.simhub.client/.DashActivity", "com.simhub.client/.MainActivity"));
        _device.FocusedComponent = "com.simhub.client/.MainActivity";
        Assert.False(await s.CheckAsync(_device, Ct));
        _device.FocusedComponent = "com.simhub.client/com.simhub.client.DashActivity";
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Foreground_FocusPackage_MakesAnActionOnlyLaunchCheckable()
    {
        var s = Create(new StateEntry
        {
            State = "foreground",
            Launch = new LaunchOptions { Action = "android.intent.action.VIEW", Data = "http://x/y" },
            Focus = "org.mozilla.firefox",
        });
        Assert.False(await s.CheckAsync(_device, Ct));
        _device.FocusedComponent = "org.mozilla.firefox/.App";
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Theory]
    [InlineData("")]
    [InlineData("-S")]
    [InlineData("a b/c")]
    public void Foreground_InvalidFocus_IsRejected(string focus) =>
        Assert.Contains("focus", Assert.Throws<ArgumentException>(() => Create(Focused(focus))).Message);

    [Fact]
    public async Task Foreground_ActionOnly_NeverSatisfied_AlwaysLaunches()
    {
        _device.OnShell(a => a.Contains("-a"), new ShellResult(0, "Starting: Intent\n", ""));
        var s = Create(new StateEntry { State = "foreground", Launch = new LaunchOptions { Action = "android.settings.SETTINGS" } });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.False(await s.CheckAsync(_device, Ct));
        Assert.Contains(_device.ShellCalls, c => c.SequenceEqual(["am", "start", "-a", "android.settings.SETTINGS"]));
    }

    [Fact]
    public async Task Foreground_LockScreenFocus_DoesNotLaunch()
    {
        _device.AddKnownComponent("pkg/pkg.Main");
        _device.FocusedComponent = "NotificationShade"; // the keyguard (real fixture)
        var s = Create(Foreground("pkg/pkg.Main")); // with force_stop

        Assert.False(await s.CheckAsync(_device, Ct));
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => s.ApplyAsync(_device, Ct));

        Assert.Contains("locked", ex.Message);
        Assert.Contains("notification shade", ex.Message);
        Assert.DoesNotContain(_device.ShellCalls, c => c is ["am", ..]);
        Assert.Empty(_device.ForceStopped);
        Assert.Equal("NotificationShade", _device.FocusedComponent);
    }

    [Fact]
    public async Task Foreground_ActionOnly_LockScreenFocus_DoesNotLaunch()
    {
        _device.FocusedComponent = "NotificationShade";
        var s = Create(new StateEntry { State = "foreground", Launch = new LaunchOptions { Action = "android.settings.SETTINGS" } });

        await Assert.ThrowsAsync<DeviceOperationException>(() => s.ApplyAsync(_device, Ct));

        Assert.DoesNotContain(_device.ShellCalls, c => c is ["am", ..]);
    }

    // Real output from a foldable: one mCurrentFocus line per display, and the idle display's null comes first.
    private void Foldable(string posture) =>
        _device.OnShell(a => string.Join(' ', a).Contains("dumpsys window"),
            new ShellResult(0, FakeDevice.Fixture($"dumpsys-window-currentfocus.foldable-{posture}"), ""));

    [Theory]
    [InlineData("unlocked-closed-simhub")]
    [InlineData("unlocked-open-simhub")]
    public async Task Foreground_Foldable_AppOnEitherDisplay_IsSatisfied(string posture)
    {
        Foldable(posture);
        Assert.True(await Create(Foreground("com.simhub.client/.MainActivity")).CheckAsync(_device, Ct));
    }

    [Theory]
    [InlineData("locked-closed-aod")]
    [InlineData("locked-open-aod")]
    public async Task Foreground_Foldable_Locked_DoesNotLaunch(string posture)
    {
        Foldable(posture);
        var s = Create(Foreground("com.simhub.client/.MainActivity"));

        Assert.False(await s.CheckAsync(_device, Ct));
        await Assert.ThrowsAsync<DeviceOperationException>(() => s.ApplyAsync(_device, Ct));
        Assert.DoesNotContain(_device.ShellCalls, c => c is ["am", ..]);
    }

    [Theory]
    [InlineData("NotificationShade", true)]
    [InlineData("StatusBar", true)]
    [InlineData("Keyguard", true)]
    [InlineData("CliPanel", true)]
    [InlineData("com.ss.squarehome2/com.ss.squarehome2.MainActivity", false)]
    [InlineData("com.android.dreams.basic/android.service.dreams.DreamActivity", false)]
    [InlineData(null, false)]
    public void IsLockScreenFocus_RecognisesKeyguardWindows(string? focus, bool locked) =>
        Assert.Equal(locked, DeviceOps.IsLockScreenFocus(focus));

    [Fact]
    public async Task Foreground_MapsDataAndExtras()
    {
        _device.AddKnownComponent("pkg/.Main");
        var launch = new LaunchOptions { Component = "pkg/.Main", Data = "http://x/y", Extras = new() { ["k"] = "v" } };
        await Create(new StateEntry { State = "foreground", Launch = launch }).ApplyAsync(_device, Ct);
        Assert.Contains(_device.ShellCalls, c => c.SequenceEqual(["am", "start", "-n", "pkg/.Main", "-d", "http://x/y", "--es", "k", "v"]));
    }

    private static StateEntry Setting(string value = "600000") =>
        new() { State = "setting", Namespace = "system", Key = "screen_off_timeout", Value = value };

    [Fact]
    public async Task Setting_SavesOriginalOnce_RevertRestoresAndClears()
    {
        _device.SetSetting("system", "screen_off_timeout", "30000");
        var s = Create(Setting());
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.True(await s.CheckAsync(_device, Ct));
        Assert.Equal("v:30000", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));

        await s.ApplyAsync(_device, Ct);
        Assert.Equal("v:30000", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));

        await s.RevertAsync(_device, Ct);
        Assert.Equal("30000", _device.GetSetting("system", "screen_off_timeout"));
        Assert.Empty(_saved.Items);
    }

    [Fact]
    public async Task Setting_OriginalNull_RevertDeletes()
    {
        var s = Create(Setting());
        await s.ApplyAsync(_device, Ct);
        Assert.Equal("600000", _device.GetSetting("system", "screen_off_timeout"));
        await s.RevertAsync(_device, Ct);
        Assert.Null(_device.GetSetting("system", "screen_off_timeout"));
        Assert.Contains(_device.ShellCalls, c => c.SequenceEqual(["settings", "delete", "system", "screen_off_timeout"]));
        Assert.Empty(_saved.Items);
    }

    [Fact]
    public async Task Setting_RevertWithoutSavedRecord_IsNoOp()
    {
        await Create(Setting()).RevertAsync(_device, Ct);
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task Setting_ValueIsLiteralArgvEntry()
    {
        await Create(Setting("a b; rm -rf /")).ApplyAsync(_device, Ct);
        Assert.Contains(_device.ShellCalls, c => c.SequenceEqual(["settings", "put", "system", "screen_off_timeout", "a b; rm -rf /"]));
    }

    [Theory]
    [InlineData("bogus", "k")]
    [InlineData("system", "bad key")]
    [InlineData("system", "k;x")]
    [InlineData("system", "")]
    public void Setting_InvalidNamespaceOrKey_Throws(string ns, string key) =>
        Assert.Throws<ArgumentException>(() => Create(new StateEntry { State = "setting", Namespace = ns, Key = key, Value = "1" }));

    [Fact]
    public async Task NonSettingStates_RevertIsNoOp()
    {
        foreach (var e in new[] { new StateEntry { State = "awake" }, new StateEntry { State = "reverse", Ports = ["tcp:1"] } })
            await Create(e).RevertAsync(_device, Ct);
        Assert.Empty(_device.ShellCalls);
        Assert.Empty(_device.Reverses);
    }

    [Theory]
    [InlineData("bogus")]
    [InlineData("")]
    public void Factory_UnknownKind_Throws(string kind) =>
        Assert.Throws<ArgumentException>(() => Create(new StateEntry { State = kind }));

    [Theory]
    [InlineData("reverse", "Ports")]
    [InlineData("forward", "Ports")]
    [InlineData("foreground", "Launch")]
    [InlineData("setting", "Namespace")]
    public void Factory_MissingRequiredField_NamesField(string kind, string field)
    {
        var ex = Assert.Throws<ArgumentException>(() => Create(new StateEntry { State = kind }));
        Assert.Contains(field, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Theory]
    [InlineData("key")]
    [InlineData("value")]
    public void Factory_SettingMissingKeyOrValue_NamesField(string field)
    {
        var e = new StateEntry { State = "setting", Namespace = "system", Key = field == "key" ? null : "k", Value = field == "value" ? null : "1" };
        var ex = Assert.Throws<ArgumentException>(() => Create(e));
        Assert.Contains(field, ex.Message, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Factory_KindIsCaseInsensitive() =>
        Assert.Equal("awake", Create(new StateEntry { State = "Awake" }).Kind);

    [Fact]
    public async Task Setting_OriginalRealNullString_TreatedAsUnset_RevertDeletes()
    {
        _device.SetSetting("system", "screen_off_timeout", "null"); // indistinguishable from unset on a device
        var s = Create(Setting());
        await s.ApplyAsync(_device, Ct);
        Assert.Equal("unset", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));
        await s.RevertAsync(_device, Ct);
        Assert.Null(_device.GetSetting("system", "screen_off_timeout"));
    }

    [Fact]
    public async Task Setting_SavedRecordEncoding_ValueIsPrefixed()
    {
        _device.SetSetting("system", "screen_off_timeout", "unset");
        await Create(Setting()).ApplyAsync(_device, Ct);
        Assert.Equal("v:unset", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));
        await Create(Setting()).RevertAsync(_device, Ct);
        Assert.Equal("unset", _device.GetSetting("system", "screen_off_timeout"));
    }

    [Fact]
    public async Task Setting_FailedPut_RemovesRecordCreatedByThisApply()
    {
        _device.OnShell(a => a.Contains("put"), new ShellResult(1, "", "boom"));
        await Assert.ThrowsAsync<DeviceOperationException>(() => Create(Setting()).ApplyAsync(_device, Ct));
        Assert.Empty(_saved.Items);
    }

    [Fact]
    public async Task Setting_FailedPut_KeepsPreexistingRecord()
    {
        _saved.Items[(Mode, "SER1", "system/screen_off_timeout")] = "v:30000";
        _device.OnShell(a => a.Contains("put"), new ShellResult(1, "", "boom"));
        await Assert.ThrowsAsync<DeviceOperationException>(() => Create(Setting()).ApplyAsync(_device, Ct));
        Assert.Equal("v:30000", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));
    }

    [Fact]
    public async Task Setting_Revert_RestoresEvenWhenDeviceValueChanged()
    {
        _device.SetSetting("system", "screen_off_timeout", "30000");
        var s = Create(Setting());
        await s.ApplyAsync(_device, Ct);
        _device.SetSetting("system", "screen_off_timeout", "12345");
        await s.RevertAsync(_device, Ct);
        Assert.Equal("30000", _device.GetSetting("system", "screen_off_timeout"));
    }

    [Fact]
    public async Task Reverse_ConflictingRule_UnsatisfiedAndReplacedByApply()
    {
        await _device.AddReverseAsync(new PortRule("tcp:8888", "tcp:9000"), Ct);
        var s = Create(new StateEntry { State = "reverse", Ports = ["tcp:8888"] });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], _device.Reverses);
        Assert.True(await s.CheckAsync(_device, Ct));
    }

    [Fact]
    public async Task Forward_ConflictingRule_UnsatisfiedAndReplacedByApply()
    {
        await _device.AddForwardAsync(new PortRule("tcp:9000", "tcp:7777"), Ct);
        var s = Create(new StateEntry { State = "forward", Ports = ["tcp:7777"] });
        Assert.False(await s.CheckAsync(_device, Ct));
        await s.ApplyAsync(_device, Ct);
        Assert.Equal([new PortRule("tcp:7777", "tcp:7777")], _device.Forwards);
    }

    [Fact]
    public async Task ReverseAndForward_UnrelatedExtraRule_ToleratedAndLeftAlone()
    {
        var extra = new PortRule("tcp:1111", "tcp:2222");
        await _device.AddReverseAsync(extra, Ct);
        await _device.AddForwardAsync(extra, Ct);
        var r = Create(new StateEntry { State = "reverse", Ports = ["tcp:8888"] });
        var f = Create(new StateEntry { State = "forward", Ports = ["tcp:8888"] });
        await r.ApplyAsync(_device, Ct);
        await f.ApplyAsync(_device, Ct);
        Assert.True(await r.CheckAsync(_device, Ct));
        Assert.True(await f.CheckAsync(_device, Ct));
        Assert.Contains(extra, _device.Reverses);
        Assert.Contains(extra, _device.Forwards);
        Assert.Equal(2, _device.Reverses.Count);
        Assert.Equal(2, _device.Forwards.Count);
    }

    [Theory]
    [InlineData("reverse", "tcp:8888;x")]
    [InlineData("reverse", "tcp:")]
    [InlineData("forward", "tcp: 8888")]
    [InlineData("forward", "tcp:8888 ")]
    [InlineData("reverse", "8888")]
    [InlineData("forward", "tcp:123456")]
    [InlineData("reverse", "tcp:8888\n")]
    [InlineData("reverse", "tcp:\u0668\u0668\u0668\u0668")]
    [InlineData("reverse", "tcp:0")]
    [InlineData("forward", "tcp:00000")]
    [InlineData("forward", "tcp:65536")]
    [InlineData("reverse", "tcp:99999")]
    public void PortState_InvalidEndpoint_Throws(string kind, string port)
    {
        var ex = Assert.Throws<ArgumentException>(() => Create(new StateEntry { State = kind, Ports = [port] }));
        Assert.Contains("Ports", ex.Message);
    }

    [Theory]
    [InlineData("tcp:1")]
    [InlineData("tcp:65535")]
    [InlineData("tcp:08888")]
    public void PortState_PortsAtTheEdgesOfTheRange_AreAccepted(string port)
    {
        Assert.True(EntryRules.IsPort(port));
        Assert.Equal("reverse", Create(new StateEntry { State = "reverse", Ports = [port] }).Kind);
    }

    [Fact]
    public async Task Setting_Revert_UnrecognisedRecord_ThrowsAndKeepsRecord()
    {
        _saved.Items[(Mode, "SER1", "system/screen_off_timeout")] = "garbage-secret";
        var ex = await Assert.ThrowsAsync<DeviceOperationException>(() => Create(Setting()).RevertAsync(_device, Ct));
        Assert.Contains("system/screen_off_timeout", ex.Message);
        Assert.DoesNotContain("garbage-secret", ex.Message);
        Assert.Equal("garbage-secret", _saved.Get(Mode, "SER1", "system/screen_off_timeout"));
        Assert.Empty(_device.ShellCalls);
    }
}
