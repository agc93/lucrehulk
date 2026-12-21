using Lucrehulk.Core.Modes;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Modes;

public sealed partial class ModeSupervisor
{
    /// <summary>The longest a timer is armed for; well under the ~49.7-day limit of system timers.</summary>
    internal static readonly TimeSpan MaxArm = TimeSpan.FromDays(30);

    /// <summary>
    /// Creates (but does not install) the timer for a finite lease, or returns null for an infinite one. A timer's due
    /// time is limited (about 49.7 days on <see cref="TimeProvider.System"/>), so it is armed for at most
    /// <see cref="MaxArm"/>. When it fires before the lease has passed it re-arms for the remainder (see
    /// <see cref="ExpireAsync"/>). Caller holds _sync.
    /// </summary>
    private ITimer? CreateLeaseTimer(ModeRuntime m, Lease lease, long generation)
    {
        if (lease.ExpiresAt is not { } expiresAt) return null;
        var due = expiresAt - _time.GetUtcNow();
        if (due < TimeSpan.Zero) due = TimeSpan.Zero;
        if (due > MaxArm) due = MaxArm;
        return _time.CreateTimer(OnLeaseTimer, (m, generation), due, Timeout.InfiniteTimeSpan);
    }

    // Caller holds _sync. Installs the new timer first, then disposes the old one.
    private static void ReplaceTimer(ModeRuntime m, ITimer? timer)
    {
        var old = m.Timer;
        m.Timer = timer;
        if (!ReferenceEquals(old, timer)) old?.Dispose();
    }

    /// <summary>
    /// True when the mode's finite lease has passed by the wall clock. Then it also starts the normal expiry (at most
    /// once per generation, off this thread) and the caller must apply nothing. Caller holds _sync.
    /// </summary>
    /// <remarks>
    /// Lease timers alone are not enough: .NET timers run on the monotonic clock, which does not advance while the
    /// machine is suspended (and ignores wall-clock jumps), so after a resume the timer can still be minutes or hours
    /// away from firing although <see cref="Lease.ExpiresAt"/> is long past. Every enforcement path therefore compares
    /// the lease with <see cref="TimeProvider.GetUtcNow"/> before applying anything.
    /// </remarks>
    private bool ExpireIfPastLocked(ModeRuntime m)
    {
        if (m.Lease is not { } lease || !lease.IsExpired(_time)) return false;
        if (m.ExpiryStarted != m.Generation)
        {
            m.ExpiryStarted = m.Generation;
            var generation = m.Generation;
            // Off this thread: ExpireAsync may run device work synchronously, and the caller holds _sync.
            _ = Task.Run(() => ExpireAsync(m, generation));
        }
        return true;
    }

    // ExpireAsync catches and logs everything, so the task is safe to drop.
    private void OnLeaseTimer(object? state)
    {
        var (m, generation) = ((ModeRuntime, long))state!;
        _ = ExpireAsync(m, generation);
    }

    private async Task ExpireAsync(ModeRuntime m, long generation)
    {
        try
        {
            await m.Lock.WaitAsync(_shutdown.Token).ConfigureAwait(false);
            try
            {
                lock (_sync)
                {
                    // A renewal, restart or stop since this timer was armed: not ours to act on.
                    if (!m.Active || m.Generation != generation || m.Lease?.ExpiresAt is not { } expiresAt) return;
                    if (_time.GetUtcNow() < expiresAt)
                    {
                        // Armed for less than the whole lease (MaxArm): wait for the remainder, same generation.
                        ReplaceTimer(m, CreateLeaseTimer(m, m.Lease, generation));
                        return;
                    }
                }
                _logger?.LogInformation("mode {Mode}: lease expired", m.Name);
                await StopLockedAsync(m, generation).ConfigureAwait(false);
            }
            finally
            {
                m.Lock.Release();
            }
        }
        catch (OperationCanceledException) when (_shutdown.IsCancellationRequested)
        {
        }
        catch (ObjectDisposedException) when (_disposed)
        {
        }
        catch (Exception ex)
        {
            _logger?.LogError(ex, "mode {Mode}: ending on lease expiry failed", m.Name);
        }
    }
}
