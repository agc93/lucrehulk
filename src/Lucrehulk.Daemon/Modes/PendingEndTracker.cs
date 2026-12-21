using Lucrehulk.Core.Modes;

namespace Lucrehulk.Daemon.Modes;

/// <summary>
/// The persisted <see cref="PendingEnd"/> records: a mode that opted in to <c>on_return_after_end =
/// "run_end_actions"</c> ended while one of its devices was away, and its end actions are owed to that device if it
/// returns within the mode's <c>return_window</c>. Not thread-safe: every caller holds the supervisor's bookkeeping
/// lock. Methods that say so save; the others leave saving to the caller.
/// </summary>
internal sealed class PendingEndTracker(ModePersistence persistence)
{
    private List<PendingEnd> Ends => persistence.State.PendingEnds;

    public bool Any(string serial) => Ends.Exists(e => e.Serial == serial);

    public IReadOnlyList<PendingEnd> For(string serial) => [.. Ends.Where(e => e.Serial == serial)];

    /// <summary>Records (or replaces) the mode's record for the device and saves.</summary>
    public void Record(string mode, string serial, DateTimeOffset endedAt)
    {
        Ends.RemoveAll(e => e.Mode == mode && e.Serial == serial);
        Ends.Add(new PendingEnd(mode, serial, endedAt));
        persistence.Save();
    }

    /// <summary>Removes the mode's records for these devices without saving; returns them for <see cref="Restore"/>.</summary>
    public List<PendingEnd> RemoveFor(string mode, IEnumerable<string> serials)
    {
        var set = serials.ToHashSet(StringComparer.Ordinal);
        var removed = Ends.FindAll(e => e.Mode == mode && set.Contains(e.Serial));
        Ends.RemoveAll(removed.Contains);
        return removed;
    }

    public void Restore(IEnumerable<PendingEnd> removed) => Ends.AddRange(removed);

    /// <summary>Removes the record (if still there) and saves.</summary>
    public void Remove(PendingEnd end)
    {
        if (Ends.Remove(end)) persistence.Save();
    }

    /// <summary>Removes every record matching <paramref name="drop"/> without saving; returns them.</summary>
    public List<PendingEnd> RemoveWhere(Predicate<PendingEnd> drop)
    {
        var removed = Ends.FindAll(drop);
        Ends.RemoveAll(removed.Contains);
        return removed;
    }

    /// <summary>
    /// True while the return is within the window: <c>now &lt;= EndedAt + window</c>. Computed as
    /// <c>now - EndedAt &lt;= window</c>, which cannot overflow, so a window too large to add to a date saturates
    /// (always due) instead of throwing.
    /// </summary>
    public static bool IsDue(PendingEnd end, TimeSpan window, DateTimeOffset now) => now - end.EndedAt <= window;
}
