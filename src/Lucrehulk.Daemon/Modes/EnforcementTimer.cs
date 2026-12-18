namespace Lucrehulk.Daemon.Modes;

/// <summary>
/// Runs a mode's enforcement tick every <see cref="Interval"/> on the injected <see cref="TimeProvider"/>. The timer is
/// one-shot and re-armed only after a tick has finished, so a tick never overlaps itself; the interval is measured from
/// the end of one tick to the start of the next. A tick's exceptions go to <c>onError</c> and never escape.
/// </summary>
internal sealed class EnforcementTimer : IDisposable
{
    private readonly object _gate = new();
    private readonly Func<Task> _tick;
    private readonly Action<Exception> _onError;
    private readonly ITimer _timer;
    private bool _disposed;

    public EnforcementTimer(TimeProvider time, TimeSpan interval, Func<Task> tick, Action<Exception> onError)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(interval, TimeSpan.Zero);
        Interval = interval > ModeSupervisor.MaxArm ? ModeSupervisor.MaxArm : interval;
        _tick = tick;
        _onError = onError;
        // Held while creating, so a callback on another thread cannot re-arm before _timer is assigned.
        lock (_gate) _timer = time.CreateTimer(OnTimer, null, Interval, Timeout.InfiniteTimeSpan);
    }

    public TimeSpan Interval { get; }

    // Never runs the tick on the timer's (or a fake clock's Advance) thread.
    private void OnTimer(object? state) => _ = Task.Run(RunAsync);

    private async Task RunAsync()
    {
        lock (_gate)
            if (_disposed) return;
        try
        {
            await _tick().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            try { _onError(ex); } catch { /* the error sink must not take the timer down */ }
        }
        lock (_gate)
            if (!_disposed) _timer.Change(Interval, Timeout.InfiniteTimeSpan);
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            _timer.Dispose();
        }
    }
}
