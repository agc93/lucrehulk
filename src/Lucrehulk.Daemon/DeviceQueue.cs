namespace Lucrehulk.Daemon;

/// <summary>
/// Serialises work per device serial (FIFO) while letting different serials run concurrently. Per-serial state
/// exists only while work is queued or running.
/// </summary>
public sealed class DeviceQueue
{
    private readonly object _gate = new();
    private readonly Dictionary<string, Task> _tails = [];

    /// <summary>Number of serials with queued or running work (0 when idle).</summary>
    public int ActiveSerialCount
    {
        get { lock (_gate) return _tails.Count; }
    }

    public Task<T> RunAsync<T>(string serial, Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        var mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Task previous;
        lock (_gate)
        {
            previous = _tails.GetValueOrDefault(serial, Task.CompletedTask);
            _tails[serial] = mine.Task;
        }
        return ExecuteAsync(serial, previous, mine, work, ct);
    }

    private async Task<T> ExecuteAsync<T>(string serial, Task previous, TaskCompletionSource mine,
        Func<CancellationToken, Task<T>> work, CancellationToken ct)
    {
        try
        {
            await previous.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            return await work(ct).ConfigureAwait(false);
        }
        finally
        {
            // Release the lane only once everything ahead of us has finished, so a cancelled queued item
            // never lets its successor overtake a still-running predecessor.
            if (previous.IsCompleted) Release(serial, mine);
            else _ = previous.ContinueWith(_ => Release(serial, mine), TaskScheduler.Default);
        }
    }

    private void Release(string serial, TaskCompletionSource mine)
    {
        mine.SetResult();
        lock (_gate)
        {
            if (_tails.TryGetValue(serial, out var tail) && ReferenceEquals(tail, mine.Task))
                _tails.Remove(serial);
        }
    }
}
