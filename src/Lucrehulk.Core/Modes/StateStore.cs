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

    public PersistedState Load() => Load(null);

    /// <summary>
    /// Loads the state; a missing file is an empty state. A file that is not valid JSON, or not a valid state, is
    /// moved aside to <c>state.json.corrupt-&lt;UTC time&gt;</c> (or left in place if that move fails; the next save
    /// replaces it) and an empty state is returned. <paramref name="onCorrupt"/> is then called with a one-line
    /// description naming the file, the reason and where it went, for the caller to log.
    /// </summary>
    /// <exception cref="IOException">The file exists but cannot be read.</exception>
    /// <exception cref="UnauthorizedAccessException">The file exists but cannot be read.</exception>
    public PersistedState Load(Action<string>? onCorrupt)
    {
        lock (_gate)
        {
            if (!File.Exists(FilePath)) return new PersistedState();
            string reason;
            try
            {
                var state = JsonSerializer.Deserialize<PersistedState>(File.ReadAllBytes(FilePath), Json);
                if (IsValid(state)) return state!;
                reason = "it is not a valid state (unknown version or missing entries)";
            }
            catch (JsonException ex)
            {
                reason = $"it is not valid JSON ({ex.Message})";
            }

            string outcome;
            try
            {
                outcome = $"moved aside to '{MoveAside()}'";
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                // The bad file stays in place; the next atomic Save overwrites it.
                outcome = $"it could not be moved aside ({ex.Message}) and is replaced at the next save";
            }
            onCorrupt?.Invoke($"The state file '{FilePath}' was ignored because {reason}; {outcome}.");
            return new PersistedState();
        }
    }

    /// <exception cref="StateStoreException">The file could not be written; the previous file is left intact.</exception>
    public void Save(PersistedState s)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(s, Json);
        lock (_gate)
        {
            var tmp = Path.Combine(stateDir, $"{FileName}.{Guid.NewGuid():N}.tmp");
            try
            {
                Directory.CreateDirectory(stateDir);
                using (var fs = new FileStream(tmp, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    fs.Write(bytes);
                    fs.Flush(flushToDisk: true);
                }
                File.Move(tmp, FilePath, overwrite: true);
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                DeleteQuietly(tmp);
                throw new StateStoreException($"Could not save the state file '{FilePath}': {ex.Message}", ex);
            }
            catch
            {
                DeleteQuietly(tmp);
                throw;
            }
        }
    }

    private static void DeleteQuietly(string path)
    {
        try { File.Delete(path); } catch (IOException) { } catch (UnauthorizedAccessException) { }
    }

    private static bool IsValid(PersistedState? s) =>
        s is { Version: PersistedState.CurrentVersion, ActiveModes: not null, PendingEnds: not null, SavedSettings: not null }
        && s.ActiveModes.TrueForAll(m => m is { Mode: not null, Lease: not null })
        && s.PendingEnds.TrueForAll(p => p is { Mode: not null, Serial: not null })
        && s.SavedSettings.TrueForAll(v => v is { Mode: not null, Serial: not null, Key: not null });

    private string MoveAside()
    {
        var stamp = DateTime.UtcNow.ToString("yyyyMMdd'T'HHmmssfff'Z'");
        var target = Path.Combine(stateDir, $"{FileName}.corrupt-{stamp}");
        for (var i = 1; File.Exists(target); i++) target = Path.Combine(stateDir, $"{FileName}.corrupt-{stamp}-{i}");
        File.Move(FilePath, target);
        return target;
    }
}
