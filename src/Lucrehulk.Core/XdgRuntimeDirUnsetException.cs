namespace Lucrehulk.Core;

/// <summary><c>XDG_RUNTIME_DIR</c> is unset, empty or not an absolute path.</summary>
public sealed class XdgRuntimeDirUnsetException()
    : InvalidOperationException("XDG_RUNTIME_DIR must be set to an absolute path; the lucrehulk daemon socket needs a runtime directory.");
