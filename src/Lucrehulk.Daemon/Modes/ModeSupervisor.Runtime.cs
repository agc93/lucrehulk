using Lucrehulk.Core.Config;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.States;

namespace Lucrehulk.Daemon.Modes;

public sealed partial class ModeSupervisor
{
    private sealed class DeviceRuntime(string name, string serial)
    {
        public string Name { get; } = name;
        public string Serial { get; } = serial;
        public bool Satisfied;
        public string? LastError;
    }

    private sealed class ModeRuntime(string name, ModeOptions options, IReadOnlyList<IState> states,
        IReadOnlyList<(string Name, string Serial)> configured)
    {
        public string Name { get; } = name;
        public ModeOptions Options { get; } = options;
        public IReadOnlyList<IState> States { get; } = states;
        public IReadOnlyList<(string Name, string Serial)> Configured { get; } = configured;
        public SemaphoreSlim Lock { get; } = new(1, 1);

        // Guarded by the supervisor's _sync.
        public bool Active;
        public Lease? Lease;
        public DateTimeOffset StartedAt;
        public long Generation;
        public ITimer? Timer;
        public List<DeviceRuntime> Devices = [];
        public List<string> Released = [];
    }

    private static List<DeviceRuntime> Fresh(ModeRuntime m) => [.. m.Configured.Select(c => new DeviceRuntime(c.Name, c.Serial))];

    private static IReadOnlyList<string>? ReleasedOrNull(ModeRuntime m) => m.Released.Count == 0 ? null : [.. m.Released];
}
