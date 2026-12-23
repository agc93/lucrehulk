using System.Diagnostics.CodeAnalysis;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Core.Devices;

/// <summary>
/// The configured devices: resolves a device argument (a configured name, else a configured serial) and lists them.
/// </summary>
/// <remarks>Names and serials match exactly (ordinal). Serials are unique (<see cref="OptionsValidator"/>).</remarks>
public sealed class DeviceDirectory(LucrehulkOptions options)
{
    /// <summary>A configured device name, else a configured serial. False for anything else.</summary>
    public bool TryResolve(string argument, [MaybeNullWhen(false)] out string name, [MaybeNullWhen(false)] out string serial)
    {
        if (!string.IsNullOrEmpty(argument))
        {
            if (options.Devices.TryGetValue(argument, out var byName))
            {
                (name, serial) = (argument, byName.Serial);
                return true;
            }
            foreach (var (n, d) in options.Devices)
            {
                if (string.Equals(d.Serial, argument, StringComparison.Ordinal))
                {
                    (name, serial) = (n, d.Serial);
                    return true;
                }
            }
        }
        (name, serial) = (null, null);
        return false;
    }

    /// <summary>As <see cref="TryResolve"/>.</summary>
    /// <exception cref="LucrehulkApiException"><see cref="ErrorCodes.UnknownDevice"/>: no configured device by that name or serial.</exception>
    public (string Name, string Serial) Resolve(string argument) =>
        TryResolve(argument, out var name, out var serial)
            ? (name, serial)
            : throw new LucrehulkApiException(ErrorCodes.UnknownDevice, $"Unknown device '{argument}'.");

    /// <summary>Every configured device, ordered by name (ordinal), with its connection and owning mode (null if none).</summary>
    /// <param name="ownerOf">The active mode that owns the device with this serial, or null.</param>
    public IReadOnlyList<DeviceInfo> List(IDeviceConnections connections, Func<string, string?> ownerOf) =>
    [
        .. options.Devices.OrderBy(d => d.Key, StringComparer.Ordinal).Select(d =>
            new DeviceInfo(d.Key, d.Value.Serial, connections.GetConnection(d.Value.Serial), ownerOf(d.Value.Serial))),
    ];
}
