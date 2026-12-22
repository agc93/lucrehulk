using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

/// <summary>A real supervisor, queue and dispatcher over the fake adb server and a settable tracker.</summary>
internal sealed class TestStack : IDisposable
{
    public const string DashSerial = "DASH1";
    public const string PhoneSerial = "PHONE1";

    internal string StateDir => _dir;

    private readonly string _dir = Path.Combine(Path.GetTempPath(), "lucrehulk-ds-" + Guid.NewGuid().ToString("N"));

    public FakeAdbServer Fake { get; } = new();
    public FakeTracker Tracker { get; } = new();
    public FakeTimeProvider Time { get; } = new();
    public DeviceQueue Queue { get; } = new();
    public FakeDevice Dash { get; }
    public FakeDevice Phone { get; }
    public LucrehulkOptions Options { get; } = CreateOptions();
    public StateStore Store { get; }
    public ModeSupervisor Supervisor { get; }
    public Dispatcher Dispatcher { get; }

    public TestStack()
    {
        Dash = Fake.AddDevice(DashSerial);
        Phone = Fake.AddDevice(PhoneSerial);
        Dash.Wakefulness = FakeWakefulness.Dozing;
        Phone.Wakefulness = FakeWakefulness.Dozing;
        Dash.AddKnownComponent("com.example.app/.Main");
        Tracker.Set(DashSerial, DeviceConnection.Online);
        Tracker.Set(PhoneSerial, DeviceConnection.Online);
        var store = Store = new StateStore(_dir);
        var ops = new DeviceOps();
        Supervisor = new ModeSupervisor(Options, Fake, Tracker, ops, Queue, store, store.Load(), Time);
        Dispatcher = new Dispatcher(Options, Supervisor, Tracker, Fake, ops, Queue, Time);
    }

    public void Dispose()
    {
        Supervisor.Dispose();
        if (Directory.Exists(_dir)) Directory.Delete(_dir, true);
    }

    public static int Count(FakeDevice d, string needle) =>
        d.ShellCalls.Count(c => string.Join(' ', c).Contains(needle, StringComparison.Ordinal));

    private static LucrehulkOptions CreateOptions() => new()
    {
        Devices =
        {
            ["dash"] = new DeviceOptions { Serial = DashSerial },
            ["phone"] = new DeviceOptions { Serial = PhoneSerial },
        },
        Modes =
        {
            ["dash"] = new ModeOptions
            {
                Devices = ["dash"],
                Keep = [new StateEntry { State = "awake" }],
                Actions = { ["next"] = new ActionEntry { Key = "KEYCODE_DPAD_RIGHT" } },
            },
            ["other"] = new ModeOptions
            {
                Devices = ["dash", "phone"],
                Keep = [new StateEntry { State = "awake" }],
            },
        },
    };

    internal sealed class FakeTracker : IDeviceTracker
    {
        private readonly Dictionary<string, DeviceConnection> _connections = [];

        public event Func<DeviceEvent, Task>? Changed
        {
            add { }
            remove { }
        }

        public void Set(string serial, DeviceConnection c)
        {
            lock (_connections) _connections[serial] = c;
        }

        public DeviceConnection GetConnection(string serial)
        {
            lock (_connections) return _connections.GetValueOrDefault(serial, DeviceConnection.Offline);
        }
    }
}
