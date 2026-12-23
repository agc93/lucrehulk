using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Devices;

namespace Lucrehulk.Daemon;

/// <summary>The part of <see cref="DeviceTracker"/> the mode supervisor depends on.</summary>
public interface IDeviceTracker : IDeviceConnections
{
    /// <summary>Raised sequentially, in order, for every <see cref="DeviceEvent"/>.</summary>
    event Func<DeviceEvent, Task>? Changed;
}
