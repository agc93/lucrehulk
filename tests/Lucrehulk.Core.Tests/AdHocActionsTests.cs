using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class AdHocActionsTests
{
    private const string Component = "com.example.app/.Main";

    private readonly DeviceOps _ops = new();
    private readonly FakeDevice _device = new FakeAdbServer().AddDevice("SER1");
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    public AdHocActionsTests() => _device.AddKnownComponent(Component);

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
    [InlineData("key", null, "Action 'key' requires a key.")]
    [InlineData("key", "", "Action 'key' requires a key.")]
    [InlineData("launch", null, "Action 'launch' requires a launch object.")]
    [InlineData("reboot", null, "Unknown action. Use wake, sleep, launch or key.")]
    [InlineData("", null, "Unknown action. Use wake, sleep, launch or key.")]
    [InlineData(null, null, "Unknown action. Use wake, sleep, launch or key.")]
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
}
