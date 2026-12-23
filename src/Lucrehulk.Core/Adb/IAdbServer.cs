namespace Lucrehulk.Core.Adb;

public enum DeviceConnection { Offline, Unauthorized, Online }

public sealed record DeviceSnapshot(string Serial, DeviceConnection Connection);

public interface IAdbServer
{
    Task<bool> IsReachableAsync(CancellationToken ct);

    /// <summary>
    /// One-shot list of the devices the server knows now (any connection state). Throws like the server's other
    /// calls when the server cannot be reached; does not start it.
    /// </summary>
    Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct);

    IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct);
    IAdbDevice GetDevice(string serial);
}
