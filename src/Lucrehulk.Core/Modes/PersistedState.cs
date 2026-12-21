using Lucrehulk.Core.States;

namespace Lucrehulk.Core.Modes;

/// <summary>
/// An active mode. <see cref="ReleasedSerials"/> lists the serials taken out of the mode with <c>--force</c>
/// (null when none), so a resumed mode does not reclaim them.
/// </summary>
public sealed record ActiveMode(string Mode, Lease Lease, DateTimeOffset StartedAt,
    IReadOnlyList<string>? ReleasedSerials = null);

public sealed record PendingEnd(string Mode, string Serial, DateTimeOffset EndedAt);

public sealed record SavedSetting(string Mode, string Serial, string Key, string? Value);

/// <summary>
/// The daemon's on-disk state. Not thread-safe: callers mutate it under their own lock
/// (the same lock must cover <see cref="StateStore.Save"/> serialising it).
/// </summary>
public sealed class PersistedState
{
    public const int CurrentVersion = 1;

    public int Version { get; set; } = CurrentVersion;

    public List<ActiveMode> ActiveModes { get; set; } = [];

    public List<PendingEnd> PendingEnds { get; set; } = [];

    public List<SavedSetting> SavedSettings { get; set; } = [];
}

/// <summary>Backs <see cref="SettingState"/> revert with <see cref="PersistedState.SavedSettings"/>.</summary>
public sealed class PersistedSavedSettings(PersistedState state, Action save) : ISavedSettings
{
    public string? Get(string mode, string serial, string key) =>
        state.SavedSettings.FirstOrDefault(s => Matches(s, mode, serial, key))?.Value;

    public bool SaveIfAbsent(string mode, string serial, string key, string? value)
    {
        if (state.SavedSettings.Exists(s => Matches(s, mode, serial, key))) return false;
        state.SavedSettings.Add(new SavedSetting(mode, serial, key, value));
        save();
        return true;
    }

    public void Remove(string mode, string serial, string key)
    {
        state.SavedSettings.RemoveAll(s => Matches(s, mode, serial, key));
        save();
    }

    private static bool Matches(SavedSetting s, string mode, string serial, string key) =>
        s.Mode == mode && s.Serial == serial && s.Key == key;
}
