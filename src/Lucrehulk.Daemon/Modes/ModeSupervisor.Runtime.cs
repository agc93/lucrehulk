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
        IReadOnlyList<(string Name, string Serial)> configured, TimeSpan checkInterval)
    {
        public string Name { get; } = name;
        public ModeOptions Options { get; } = options;
        public IReadOnlyList<IState> States { get; } = states;
        public IReadOnlyList<(string Name, string Serial)> Configured { get; } = configured;
        public SemaphoreSlim Lock { get; } = new(1, 1);

        /// <summary>The mode's <c>check_interval</c>, else the daemon's.</summary>
        public TimeSpan CheckInterval { get; } = checkInterval;

        /// <summary><c>on_return_after_end = "run_end_actions"</c>: owe end actions to devices away at the end.</summary>
        public bool RunsEndActionsOnReturn { get; } = options.OnReturnAfterEnd == "run_end_actions";

        public TimeSpan ReturnWindow { get; } = DurationParser.Parse(options.ReturnWindow);

        // Guarded by the supervisor's _sync.
        public bool Active;

        /// <summary>
        /// Set (under _sync, before any end step is queued) while a stop is ending the mode's devices. Nothing new may
        /// be queued for the mode once it is set, and re-checks that reach a device after it do nothing.
        /// </summary>
        public bool Ending;

        public EnforcementTimer? Enforcer;
        public Lease? Lease;
        public DateTimeOffset StartedAt;
        public long Generation;

        /// <summary>The generation whose wall-clock expiry has been started (see ExpireIfPastLocked); -1 for none.</summary>
        public long ExpiryStarted = -1;

        public ITimer? Timer;
        public List<DeviceRuntime> Devices = [];
        public List<string> Released = [];
    }

    private static List<DeviceRuntime> Fresh(ModeRuntime m) => [.. m.Configured.Select(c => new DeviceRuntime(c.Name, c.Serial))];

    private static IReadOnlyList<string>? ReleasedOrNull(ModeRuntime m) => m.Released.Count == 0 ? null : [.. m.Released];
}
