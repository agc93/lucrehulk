namespace Lucrehulk.Core.Modes;

/// <summary>
/// The state file could not be written (full disk, unwritable or broken state directory). Deliberately not an
/// <see cref="IOException"/>: callers that treat I/O failures as "the adb server is unreachable" must not mistake
/// this for one. The underlying error is the <see cref="Exception.InnerException"/>.
/// </summary>
public sealed class StateStoreException(string message, Exception inner) : Exception(message, inner);
