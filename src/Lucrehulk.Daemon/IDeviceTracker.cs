using Lucrehulk.Core.Adb;

namespace Lucrehulk.Daemon;

/// <summary>The part of <see cref="DeviceTracker"/> the mode supervisor depends on.</summary>
public interface IDeviceTracker
{
    /// <summary>The device's current connection; <see cref="DeviceConnection.Offline"/> when it is not known.</summary>
    DeviceConnection GetConnection(string serial);

    /// <summary>Raised sequentially, in order, for every <see cref="DeviceEvent"/>.</summary>
    event Func<DeviceEvent, Task>? Changed;
}
