using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Contracts;

/// <summary>One device of a mode. <see cref="Device"/> is the configured device name.</summary>
public sealed record DeviceModeStatus(string Device, DeviceConnection Connection, bool Satisfied, string? LastError);

/// <summary>A configured mode. <see cref="Devices"/> is keyed by configured device name.</summary>
public sealed record ModeStatus(string Mode, bool Active, DateTimeOffset? LeaseExpiresAt,
    IReadOnlyDictionary<string, DeviceModeStatus> Devices);
