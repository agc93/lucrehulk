using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.States;

public interface IState
{
    string Kind { get; }

    Task<bool> CheckAsync(IAdbDevice d, CancellationToken ct);

    Task ApplyAsync(IAdbDevice d, CancellationToken ct);

    /// <summary>No-op for every state except <see cref="SettingState"/>.</summary>
    Task RevertAsync(IAdbDevice d, CancellationToken ct);
}

public interface ISavedSettings
{
    string? Get(string mode, string serial, string key);

    /// <summary>Returns false (and keeps the existing record) when a value is already saved.</summary>
    bool SaveIfAbsent(string mode, string serial, string key, string? value);

    void Remove(string mode, string serial, string key);
}
