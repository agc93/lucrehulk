using Lucrehulk.Core.States;

namespace Lucrehulk.Daemon.Modes;

/// <summary>Serialises setting-state bookkeeping with the supervisor's other <c>PersistedState</c> use.</summary>
internal sealed class LockedSavedSettings(object gate, ISavedSettings inner) : ISavedSettings
{
    public string? Get(string mode, string serial, string key)
    {
        lock (gate) return inner.Get(mode, serial, key);
    }

    public bool SaveIfAbsent(string mode, string serial, string key, string? value)
    {
        lock (gate) return inner.SaveIfAbsent(mode, serial, key, value);
    }

    public void Remove(string mode, string serial, string key)
    {
        lock (gate) inner.Remove(mode, serial, key);
    }
}
