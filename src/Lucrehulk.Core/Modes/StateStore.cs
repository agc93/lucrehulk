using System.Text.Json;

namespace Lucrehulk.Core.Modes;

/// <summary>
/// Persists <see cref="PersistedState"/> as <c>state.json</c>. <see cref="Save"/> is atomic and safe to call
/// concurrently; callers must still guard mutation of the <see cref="PersistedState"/> itself.
/// </summary>
public sealed class StateStore(string stateDir)
{
    private const string FileName = "state.json";
    private static readonly JsonSerializerOptions Json = new() { WriteIndented = true };
    private readonly object _gate = new();
    private string FilePath => Path.Combine(stateDir, FileName);

    public PersistedState Load()
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath)) return new PersistedState();
            try
            {
                var state = JsonSerializer.Deserialize<PersistedState>(File.ReadAllBytes(FilePath), Json);
                if (IsValid(state)) return state!;
            }
            catch (JsonException) { }

            try { MoveAside(); }
            catch (IOException) { } // bad file stays in place; the next atomic Save overwrites it
            catch (UnauthorizedAccessException) { }
            return new PersistedState();
        }
    }

    public void Save(PersistedState s)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, Json);
        lock (_gate)
        {
            Directory.CreateDirectory(stateDir);
            var tmp = Path.Combine(stateDir, $"{FileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch
            {
                try { File.Delete(tmp); } catch (IOException) { } catch (UnauthorizedAccessException) { }
                throw;
            }
        }
    }

    private static bool IsValid(PersistedState? s) =>
        s is { Version: PersistedState.CurrentVersion, ActiveModes: not null, PendingEnds: not null, SavedSettings: not null }
        && s.ActiveModes.TrueForAll(m => m is { Mode: not null, Lease: not null })
        && s.PendingEnds.TrueForAll(p => p is { Mode: not null, Serial: not null })
        && s.SavedSettings.TrueForAll(v => v is { Mode: not null, Serial: not null, Key: not null });

    private void MoveAside()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'");
        var target = Path.Combine(stateDir, $"{FileName}.corrupt-{stamp}");
        for (var i = 1; File.Exists(target); i++) target = Path.Combine(stateDir, $"{FileName}.corrupt-{stamp}-{i}");
        File.Move(FilePath, target);
    }
}
