using System.Threading.Channels;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Testing;

/// <summary>
/// In-memory <see cref="IAdbServer"/>. Reverse/forward rules are cleared when a device leaves Online and on
/// <see cref="RestartServer"/>, as verified on real devices.
/// </summary>
public sealed class FakeAdbServer : IAdbServer
{
    private readonly object _gate = new();
    private readonly List<FakeDevice> _devices = [];
    private readonly List<Channel<IReadOnlyList<DeviceSnapshot>>> _trackers = [];

    public FakeDevice AddDevice(string serial, DeviceConnection c = DeviceConnection.Online)
    {
        lock (_gate)
        {
            var device = new FakeDevice(serial, c);
            _devices.Add(device);
            Publish();
            return device;
        }
    }

    public void SetConnection(string serial, DeviceConnection c)
    {
        lock (_gate)
        {
            var device = Find(serial);
            if (device.Connection == c) return;
            device.Connection = c;
            if (c != DeviceConnection.Online) device.ClearRules();
            Publish();
        }
    }

    /// <summary>
    /// Simulates an adb server restart: all rules are cleared and every active <see cref="TrackDevicesAsync"/>
    /// stream ends (as the real socket drops). Callers re-subscribe and receive the current list first.
    /// Devices keep their connection state.
    /// </summary>
    public void RestartServer()
    {
        lock (_gate)
        {
            foreach (var d in _devices) d.ClearRules();
            foreach (var t in _trackers) t.Writer.TryComplete();
            _trackers.Clear();
        }
    }

    /// <summary>
    /// When false, <see cref="IsReachableAsync"/> reports the server as down and <see cref="ListDevicesAsync"/> throws
    /// like a refused connection.
    /// </summary>
    public bool Reachable { get; set; } = true;

    public Task<bool> IsReachableAsync(CancellationToken ct) => Task.FromResult(Reachable);

    /// <summary>The current devices; when <see cref="Reachable"/> is false throws like a refused connection.</summary>
    public Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (!Reachable) throw new System.Net.Sockets.SocketException((int)System.Net.Sockets.SocketError.ConnectionRefused);
        lock (_gate) return Task.FromResult(Snapshot());
    }

    public IAdbDevice GetDevice(string serial)
    {
        lock (_gate) return Find(serial);
    }

    public async IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        var channel = Channel.CreateUnbounded<IReadOnlyList<DeviceSnapshot>>();
        lock (_gate)
        {
            channel.Writer.TryWrite(Snapshot());
            _trackers.Add(channel);
        }
        try
        {
            await foreach (var list in channel.Reader.ReadAllAsync(ct))
                yield return list;
        }
        finally
        {
            lock (_gate) _trackers.Remove(channel);
        }
    }

    private FakeDevice Find(string serial) =>
        _devices.FirstOrDefault(d => d.Serial == serial)
        ?? throw new KeyNotFoundException($"no such device '{serial}'");

    private IReadOnlyList<DeviceSnapshot> Snapshot() =>
        [.. _devices.Select(d => new DeviceSnapshot(d.Serial, d.Connection))];

    private void Publish()
    {
        var snapshot = Snapshot();
        foreach (var t in _trackers) t.Writer.TryWrite(snapshot);
    }
}
