using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Devices;

/// <summary>Where a device's connection state comes from: the daemon's tracker, or a one-shot adb device list.</summary>
public interface IDeviceConnections
{
    /// <summary>The device's current connection; <see cref="DeviceConnection.Offline"/> when it is not known.</summary>
    DeviceConnection GetConnection(string serial);
}
