using Lucrehulk.Daemon;

namespace Lucrehulk.Daemon.Tests;

public class DeviceQueueTests
{
    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    [Fact]
    public async Task Runs_work_for_one_serial_in_fifo_order()
    {
        var queue = new DeviceQueue();
        var log = new List<string>();
        var gate = new TaskCompletionSource();

        var first = queue.RunAsync("a", async _ => { await gate.Task; log.Add("1"); return 1; }, Bounded);
        var second = queue.RunAsync("a", _ => { log.Add("2"); return Task.FromResult(2); }, Bounded);
        var third = queue.RunAsync("a", _ => { log.Add("3"); return Task.FromResult(3); }, Bounded);

        Assert.False(second.IsCompleted);
        gate.SetResult();
        var results = await Task.WhenAll(first, second, third).WaitAsync(Bounded);
        Assert.Equal(new[] { 1, 2, 3 }, results);
        Assert.Equal(["1", "2", "3"], log);
    }

    [Fact]
    public async Task Different_serials_run_concurrently()
    {
        var queue = new DeviceQueue();
        var aStarted = new TaskCompletionSource();
        var releaseA = new TaskCompletionSource();

        var a = queue.RunAsync("a", async _ => { aStarted.SetResult(); await releaseA.Task; return "a"; }, Bounded);
        await aStarted.Task.WaitAsync(Bounded);
        var b = await queue.RunAsync("b", _ => Task.FromResult("b"), Bounded).WaitAsync(Bounded);

        Assert.Equal("b", b);
        Assert.False(a.IsCompleted);
        releaseA.SetResult();
        Assert.Equal("a", await a.WaitAsync(Bounded));
    }

    [Fact]
    public async Task Exception_in_one_item_does_not_block_the_next()
    {
        var queue = new DeviceQueue();
        var failing = queue.RunAsync<int>("a", _ => throw new InvalidOperationException("boom"), Bounded);
        var next = queue.RunAsync("a", _ => Task.FromResult(7), Bounded);

        await Assert.ThrowsAsync<InvalidOperationException>(() => failing);
        Assert.Equal(7, await next.WaitAsync(Bounded));
    }

    [Fact]
    public async Task Cancelling_a_queued_item_cancels_it_without_running_it()
    {
        var queue = new DeviceQueue();
        var gate = new TaskCompletionSource();
        var ran = false;
        using var cts = new CancellationTokenSource();

        var first = queue.RunAsync("a", async _ => { await gate.Task; return 1; }, Bounded);
        var queued = queue.RunAsync("a", _ => { ran = true; return Task.FromResult(2); }, cts.Token);
        var last = queue.RunAsync("a", _ => Task.FromResult(3), Bounded);

        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => queued);
        Assert.False(last.IsCompleted); // still ordered behind the running first item

        gate.SetResult();
        Assert.Equal(1, await first.WaitAsync(Bounded));
        Assert.Equal(3, await last.WaitAsync(Bounded));
        Assert.False(ran);
    }

    [Fact]
    public async Task Idle_queue_holds_no_per_serial_state()
    {
        var queue = new DeviceQueue();
        for (var i = 0; i < 20; i++)
            await queue.RunAsync($"serial-{i}", _ => Task.FromResult(i), Bounded).WaitAsync(Bounded);

        Assert.Equal(0, queue.ActiveSerialCount);
    }
}
