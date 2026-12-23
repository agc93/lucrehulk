using System.Diagnostics.CodeAnalysis;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Core.Devices;

/// <summary>
/// The configured devices: resolves a device argument (a configured name, else a configured serial, else, when given
/// a device list, a serial it lists) and lists the devices.
/// </summary>
/// <remarks>
/// Names and serials match exactly (ordinal). Serials are unique (<see cref="OptionsValidator"/>). The one resolution
/// function for the daemon (which passes no device list: configured devices only) and the CLI's local runs (which pass
/// the adb device list).
/// </remarks>
public sealed class DeviceDirectory(LucrehulkOptions options)
{
    /// <summary>The name a listed device without a config entry is listed under.</summary>
    public const string UnconfiguredName = "-";

    /// <summary>
    /// A configured device name, else a configured serial, else a serial <paramref name="listed"/> lists (with
    /// <paramref name="name"/> null: it has no config entry). False for anything else.
    /// </summary>
    /// <param name="listed">The devices adb lists, or null to resolve configured devices only.</param>
    public bool TryResolve(string argument, IDeviceConnections? listed, out string? name,
        [NotNullWhen(true)] out string? serial)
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
            if (listed is not null && listed.ListedSerials.Contains(argument, StringComparer.Ordinal))
            {
                (name, serial) = (null, argument);
                return true;
            }
        }
        (name, serial) = (null, null);
        return false;
    }

    /// <summary>As <see cref="TryResolve"/>.</summary>
    /// <exception cref="LucrehulkApiException">
    /// <see cref="ApiErrors.UnknownDevice"/>: no configured device by that name or serial, and no serial
    /// <paramref name="listed"/> lists.
    /// </exception>
    public (string? Name, string Serial) Resolve(string argument, IDeviceConnections? listed = null) =>
        TryResolve(argument, listed, out var name, out var serial)
            ? (name, serial)
            : throw ApiErrors.UnknownDevice(argument, includesListedSerials: listed is not null);

    /// <summary>Whether the config names <paramref name="argument"/>, as a device name or a configured serial.</summary>
    public bool IsConfigured(string argument) => TryResolve(argument, null, out _, out _);

    /// <summary>
    /// Every configured device, ordered by name (ordinal), with its connection and owning mode (null if none); then,
    /// with <paramref name="includeUnconfigured"/>, every serial <paramref name="connections"/> lists that no
    /// configured device has, ordered by serial (ordinal) and named <see cref="UnconfiguredName"/>.
    /// </summary>
    /// <param name="ownerOf">The active mode that owns the device with this serial, or null. Default: none.</param>
    public IReadOnlyList<DeviceInfo> List(IDeviceConnections connections, Func<string, string?>? ownerOf = null,
        bool includeUnconfigured = false)
    {
        var configured = options.Devices.OrderBy(d => d.Key, StringComparer.Ordinal)
            .Select(d => new DeviceInfo(d.Key, d.Value.Serial, connections.GetConnection(d.Value.Serial),
                ownerOf?.Invoke(d.Value.Serial)))
            .ToList();
        if (!includeUnconfigured) return configured;

        var configuredSerials = options.Devices.Values.Select(d => d.Serial).ToHashSet(StringComparer.Ordinal);
        // No mode can own a device without a config entry: modes name configured devices.
        return
        [
            .. configured,
            .. connections.ListedSerials.Where(s => !configuredSerials.Contains(s)).Distinct(StringComparer.Ordinal)
                .Order(StringComparer.Ordinal)
                .Select(s => new DeviceInfo(UnconfiguredName, s, connections.GetConnection(s), null)),
        ];
    }
}
