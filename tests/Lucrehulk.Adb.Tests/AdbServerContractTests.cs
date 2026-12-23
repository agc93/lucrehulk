using Lucrehulk.Core.Adb;

namespace Lucrehulk.Adb.Tests;

/// <summary>What a contract run needs: a server, an online device serial, and optional hooks.</summary>
/// <param name="Server">The server under test.</param>
/// <param name="Serial">Serial of an online device.</param>
/// <param name="UnavailableSerial">Serial of a device that is not online (offline in the fake, unknown on a real server).</param>
/// <param name="RemoveReverse">Removes a reverse rule; removing an absent rule must be silent.</param>
/// <param name="RemoveForward">Removes a forward rule; removing an absent rule must be silent.</param>
/// <param name="TriggerChange">Causes a device list change; null when the target cannot be disturbed.</param>
/// <param name="IsReal">True when commands really run on a device.</param>
/// <param name="ScriptExit3">Teaches a non-executing fake to answer <c>sh -c 'exit 3'</c> with exit code 3.</param>
public sealed record ContractTarget(
    IAdbServer Server,
    string Serial,
    string UnavailableSerial,
    Func<PortRule, Task> RemoveReverse,
    Func<PortRule, Task> RemoveForward,
    Action? TriggerChange = null,
    bool IsReal = false,
    Action? ScriptExit3 = null);

public abstract class AdbServerContractTests
{
    protected static readonly PortRule ReverseRule = new("tcp:18888", "tcp:18888");
    protected static readonly PortRule ForwardRule = new("tcp:19999", "tcp:19999");

    protected abstract ContractTarget Create();

    [Fact]
    public async Task IsReachable_True()
    {
        var t = Create();
        Assert.True(await t.Server.IsReachableAsync(TestContext.Current.CancellationToken));
    }

    [Fact]
    public async Task ListDevices_ContainsOnlineDevice()
    {
        var t = Create();
        var list = await t.Server.ListDevicesAsync(TestContext.Current.CancellationToken);
        Assert.Contains(new DeviceSnapshot(t.Serial, DeviceConnection.Online), list);
    }

    [Fact]
    public async Task AddReverse_ThenListContainsRule()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.Serial);
        try
        {
            await dev.AddReverseAsync(ReverseRule, ct);
            Assert.Contains(ReverseRule, await dev.ListReversesAsync(ct));
        }
        finally
        {
            await t.RemoveReverse(ReverseRule);
        }
    }

    [Fact]
    public async Task AddReverse_Twice_DoesNotThrow()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.Serial);
        try
        {
            await dev.AddReverseAsync(ReverseRule, ct);
            await dev.AddReverseAsync(ReverseRule, ct);
            Assert.Single(await dev.ListReversesAsync(ct), ReverseRule);
        }
        finally
        {
            await t.RemoveReverse(ReverseRule);
        }
    }

    [Fact]
    public async Task AddForward_ThenListContainsRule()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.Serial);
        try
        {
            await dev.AddForwardAsync(ForwardRule, ct);
            Assert.Contains(ForwardRule, await dev.ListForwardsAsync(ct));
        }
        finally
        {
            await t.RemoveForward(ForwardRule);
        }
    }

    [Fact]
    public async Task Shell_QuotesArgs()
    {
        var t = Create();
        var r = await t.Server.GetDevice(t.Serial).ShellAsync(["echo", "a b"], TestContext.Current.CancellationToken);
        Assert.Equal(0, r.ExitCode);
        // The fake does not execute commands; the real device must echo the literal argument.
        if (t.IsReal) Assert.Equal("a b\n", r.StdOut);
    }

    [Fact]
    public async Task Shell_ReturnsExitCode()
    {
        var t = Create();
        var dev = t.Server.GetDevice(t.Serial);
        t.ScriptExit3?.Invoke();
        var r = await dev.ShellAsync(["sh", "-c", "exit 3"], TestContext.Current.CancellationToken);
        Assert.Equal(3, r.ExitCode);
    }

    [Fact]
    public async Task Track_EmitsInitialListThenChanges()
    {
        var t = Create();
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        cts.CancelAfter(TimeSpan.FromSeconds(15));
        await using var e = t.Server.TrackDevicesAsync(cts.Token).GetAsyncEnumerator(cts.Token);

        Assert.True(await e.MoveNextAsync());
        Assert.Contains(new DeviceSnapshot(t.Serial, DeviceConnection.Online), e.Current);

        if (t.TriggerChange is null) return; // the real device is never disturbed
        t.TriggerChange();
        Assert.True(await e.MoveNextAsync());
        Assert.NotEqual(DeviceConnection.Online, e.Current.Single(d => d.Serial == t.Serial).Connection);
    }

    [Fact]
    public async Task AddReverse_ThenRemove_ListIsEmpty()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.Serial);
        try
        {
            await dev.AddReverseAsync(ReverseRule, ct);
            await t.RemoveReverse(ReverseRule);
            Assert.DoesNotContain(ReverseRule, await dev.ListReversesAsync(ct));
        }
        finally
        {
            await t.RemoveReverse(ReverseRule);
        }
    }

    [Fact]
    public async Task AddForward_ThenRemove_ListIsEmpty()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.Serial);
        try
        {
            await dev.AddForwardAsync(ForwardRule, ct);
            await t.RemoveForward(ForwardRule);
            Assert.DoesNotContain(ForwardRule, await dev.ListForwardsAsync(ct));
        }
        finally
        {
            await t.RemoveForward(ForwardRule);
        }
    }

    [Fact]
    public async Task RemoveAbsentRules_DoesNotThrow()
    {
        var t = Create();
        await t.RemoveReverse(ReverseRule);
        await t.RemoveReverse(ReverseRule);
        await t.RemoveForward(ForwardRule);
        await t.RemoveForward(ForwardRule);
    }

    [Fact]
    public async Task UnavailableDevice_CallsThrowInvalidOperation()
    {
        var t = Create();
        var ct = TestContext.Current.CancellationToken;
        var dev = t.Server.GetDevice(t.UnavailableSerial);
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => dev.ShellAsync(["echo"], ct));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => dev.AddReverseAsync(ReverseRule, ct));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => dev.ListReversesAsync(ct));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => dev.AddForwardAsync(ForwardRule, ct));
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => dev.ListForwardsAsync(ct));
    }
}
