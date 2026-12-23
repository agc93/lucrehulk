using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Devices;

/// <summary>Where a device's connection state comes from: the daemon's tracker, or a one-shot adb device list.</summary>
public interface IDeviceConnections
{
    /// <summary>The device's current connection; <see cref="DeviceConnection.Offline"/> when it is not known.</summary>
    DeviceConnection GetConnection(string serial);

    /// <summary>
    /// The serials this source lists right now, in any connection state: what lets <see cref="DeviceDirectory"/>
    /// resolve and list a device that has no config entry.
    /// </summary>
    /// <remarks>
    /// Default: none. The daemon's tracker keeps the default: the daemon addresses configured devices only, so it
    /// never resolves or lists a device by what adb lists.
    /// </remarks>
    IEnumerable<string> ListedSerials => [];
}
