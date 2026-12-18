using Lucrehulk.Core.Modes;

namespace Lucrehulk.Daemon.Modes;

/// <summary>
/// The supervisor's writes to <see cref="PersistedState.ActiveModes"/>. Not thread-safe: every caller holds the
/// supervisor's bookkeeping lock, which also covers <see cref="StateStore.Save"/>.
/// </summary>
internal sealed class ModePersistence(PersistedState state, StateStore store)
{
    public PersistedState State => state;

    public void Save() => store.Save(state);

    /// <summary>
    /// Writes the mode's entry and saves. A failed save restores the previous entry and propagates, so the caller can
    /// leave its in-memory state untouched.
    /// </summary>
    public void Upsert(ActiveMode entry)
    {
        var i = state.ActiveModes.FindIndex(a => a.Mode == entry.Mode);
        var previous = i >= 0 ? state.ActiveModes[i] : null;
        if (i >= 0) state.ActiveModes[i] = entry;
        else state.ActiveModes.Add(entry);
        try
        {
            store.Save(state);
        }
        catch
        {
            if (previous is not null) state.ActiveModes[i] = previous;
            else state.ActiveModes.Remove(entry);
            throw;
        }
    }

    /// <summary>Removes the mode's entry and saves; the entry stays removed even if the save fails.</summary>
    public void Remove(string mode)
    {
        state.ActiveModes.RemoveAll(a => a.Mode == mode);
        store.Save(state);
    }
}
