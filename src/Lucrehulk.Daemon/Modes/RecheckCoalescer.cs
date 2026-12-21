namespace Lucrehulk.Daemon.Modes;

/// <summary>
/// Coalesces runs of an action per key: at most one run in progress and one pending. A call while nothing runs starts a
/// run; a call while one runs schedules (or joins) the single pending run, which starts after the current one ends, so
/// every caller's request is covered by a run that began after the call. Runs are started off the caller's thread.
/// </summary>
internal sealed class RecheckCoalescer(Func<string, Task> run)
{
    private sealed class Slot
    {
        public TaskCompletionSource? Running;
        public TaskCompletionSource? Pending;
    }

    private readonly object _gate = new();
    private readonly Dictionary<string, Slot> _slots = new(StringComparer.Ordinal);

    /// <summary>Completes when the run covering this call has finished; faults or cancels as that run did.</summary>
    public Task RunAsync(string key)
    {
        TaskCompletionSource mine;
        lock (_gate)
        {
            if (!_slots.TryGetValue(key, out var slot)) _slots[key] = slot = new Slot();
            if (slot.Pending is { } pending) return pending.Task;
            mine = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            if (slot.Running is not null)
            {
                slot.Pending = mine;
                return mine.Task;
            }
            slot.Running = mine;
        }
        _ = Task.Run(() => LoopAsync(key));
        return mine.Task;
    }

    private async Task LoopAsync(string key)
    {
        while (true)
        {
            TaskCompletionSource current;
            lock (_gate) current = _slots[key].Running!;
            try
            {
                await run(key).ConfigureAwait(false);
                current.TrySetResult();
            }
            catch (OperationCanceledException ex)
            {
                current.TrySetCanceled(ex.CancellationToken);
            }
            catch (Exception ex)
            {
                current.TrySetException(ex);
            }

            lock (_gate)
            {
                var slot = _slots[key];
                if (slot.Pending is null)
                {
                    _slots.Remove(key);
                    return;
                }
                slot.Running = slot.Pending;
                slot.Pending = null;
            }
        }
    }
}
