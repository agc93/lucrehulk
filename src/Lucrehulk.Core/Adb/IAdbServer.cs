namespace Lucrehulk.Core.Adb;

public enum DeviceConnection { Offline, Unauthorized, Online }

public sealed record DeviceSnapshot(string Serial, DeviceConnection Connection);

public interface IAdbServer
{
    Task<bool> IsReachableAsync(CancellationToken ct);
    IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct);
    IAdbDevice GetDevice(string serial);
}
