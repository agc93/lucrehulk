using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Devices;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class AdHocActionsTests
{
    private const string Component = "com.example.app/.Main";

    private readonly DeviceOps _ops = new();
    private readonly FakeAdbServer _server = new();
    private readonly FakeDevice _device;
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AdHocActionsTests()
    {
        _device = _server.AddDevice("SER1");
        _device.AddKnownComponent(Component);
    }

    private sealed class Connections(DeviceConnection connection) : IDeviceConnections
    {
        public DeviceConnection GetConnection(string serial) => serial == "SER1" ? connection : DeviceConnection.Offline;
    }

    private static AdHocActionRequest Req(string action, string? key = null, LaunchRequest? launch = null) =>
        new(action, key, launch, Force: false);

    private static LaunchRequest Launch(string? component, bool forceStop = false) =>
        new(component, null, null, null, forceStop);

    private static string[] Argv(params string[] a) => a;

    [Theory]
    [InlineData("wake", null, "KEYCODE_WAKEUP")]
    [InlineData("sleep", null, "KEYCODE_SLEEP")]
    [InlineData("key", "KEYCODE_HOME", "KEYCODE_HOME")]
    [InlineData(" Wake ", null, "KEYCODE_WAKEUP")]
    public async Task KeyActionsIssueTheirKeyevent(string action, string? key, string keycode)
    {
        var run = await AdHocActions.BuildAsync(_ops, Req(action, key));
        Assert.Empty(_device.ShellCalls); // building sends nothing

        await run(_device, Ct);

        Assert.Equal([Argv("input", "keyevent", keycode)], _device.ShellCalls);
    }

    [Fact]
    public async Task LaunchIssuesAmStart()
    {
        var run = await AdHocActions.BuildAsync(_ops, Req("launch", launch: Launch(Component, forceStop: true)));
        Assert.Empty(_device.ShellCalls);

        await run(_device, Ct);

        Assert.Equal([Argv("am", "start", "-S", "-n", Component)], _device.ShellCalls);
    }

    [Theory]
    [InlineData("key", null, "Action 'key' requires a Key.")]
    [InlineData("key", "", "Action 'key' requires a Key.")]
    [InlineData("launch", null, "Action 'launch' requires a Launch.")]
    [InlineData("reboot", null, "Unknown action. Use wake, sleep, home, close, launch or key.")]
    [InlineData("", null, "Unknown action. Use wake, sleep, home, close, launch or key.")]
    [InlineData(null, null, "Unknown action. Use wake, sleep, home, close, launch or key.")]
    public async Task MissingOrUnknownPartsAreBadRequests(string? action, string? key, string message)
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => AdHocActions.BuildAsync(_ops, Req(action!, key)));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Equal(message, ex.Message);
        Assert.Empty(_device.ShellCalls);
    }

    [Theory]
    [InlineData("KEYCODE_X; id")]
    [InlineData("-x")]
    public async Task AHostileKeyIsABadRequest(string key)
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => AdHocActions.BuildAsync(_ops, Req("key", key)));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Contains(key, ex.Message);
        Assert.Empty(_device.ShellCalls);
    }

    [Theory]
    [InlineData("-S")]
    [InlineData("com.example/.Main; id")]
    [InlineData(null)] // neither a component nor an action
    public async Task AHostileOrEmptyLaunchIsABadRequest(string? component)
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(
            () => AdHocActions.BuildAsync(_ops, Req("launch", launch: Launch(component))));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task LaunchExtrasAreCopiedAtBuildTime()
    {
        var extras = new Dictionary<string, string> { ["k"] = "v" };
        var run = await AdHocActions.BuildAsync(_ops,
            Req("launch", launch: new LaunchRequest(Component, null, null, extras, false)));
        extras["k"] = "changed";

        await run(_device, Ct);

        Assert.Equal([Argv("am", "start", "-n", Component, "--es", "k", "v")], _device.ShellCalls);
    }

    [Fact]
    public async Task AMissingRequestIsABadRequest()
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => AdHocActions.BuildAsync(_ops, null));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Equal("A request body is required.", ex.Message);
    }

    [Fact]
    public async Task RunSendsTheCallToAnOnlineDevice()
    {
        var run = await AdHocActions.BuildAsync(_ops, Req("wake"));

        await AdHocActions.RunAsync(run, _server, new Connections(DeviceConnection.Online), "tablet", "SER1", Ct);

        Assert.Equal([Argv("input", "keyevent", "KEYCODE_WAKEUP")], _device.ShellCalls);
    }

    [Theory]
    [InlineData(DeviceConnection.Offline)]
    [InlineData(DeviceConnection.Unauthorized)]
    public async Task RunRefusesADeviceThatIsNotOnlineAndSendsNothing(DeviceConnection connection)
    {
        var run = await AdHocActions.BuildAsync(_ops, Req("wake"));

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            AdHocActions.RunAsync(run, _server, new Connections(connection), "tablet", "SER1", Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal("Device 'tablet' is not online.", ex.Message);
        Assert.Empty(_device.ShellCalls);
    }

    [Fact]
    public async Task AnArgumentOnlyTheDeviceLayerRejectsIsABadRequest()
    {
        var run = await AdHocActions.BuildAsync(_ops, Req("wake"));
        _device.BeforeShell = (_, _) => throw new ArgumentException("adb request too long");

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            AdHocActions.RunAsync(run, _server, new Connections(DeviceConnection.Online), "tablet", "SER1", Ct));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Equal("adb request too long", ex.Message);
    }

    [Fact]
    public async Task OtherRunFailuresAreLeftForTheCallerToTranslate()
    {
        var run = await AdHocActions.BuildAsync(_ops, Req("wake"));
        _device.BeforeShell = (_, _) => throw new TimeoutException("slow");

        await Assert.ThrowsAsync<TimeoutException>(() =>
            AdHocActions.RunAsync(run, _server, new Connections(DeviceConnection.Online), "tablet", "SER1", Ct));
    }
}
