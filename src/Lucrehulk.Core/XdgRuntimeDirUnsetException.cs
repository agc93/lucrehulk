namespace Lucrehulk.Core;

public sealed class XdgRuntimeDirUnsetException()
    : InvalidOperationException("XDG_RUNTIME_DIR is not set; the lucrehulk daemon socket needs a runtime directory.");
