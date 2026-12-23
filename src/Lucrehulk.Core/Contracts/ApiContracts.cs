using System.Text.Json.Serialization;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Core.Contracts;

/// <summary>
/// An ad-hoc action on one device. <see cref="Action"/> is the name of an action in the action catalogue; the other
/// fields are the arguments that action reads (<see cref="Package"/> and <see cref="Now"/> are for <c>close</c>) and
/// are optional on the wire. They are left out when they hold their default, because a daemon from before they existed
/// rejects unknown members.
/// </summary>
public sealed record AdHocActionRequest(string Action, string? Key, LaunchRequest? Launch, bool Force,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] string? Package = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool Now = false);

public sealed record LaunchRequest(string? Component, string? Action, string? Data,
    Dictionary<string, string>? Extras, bool ForceStop);

/// <summary><see cref="Lease"/> is a positive duration such as <c>30s</c>, <c>5m</c> or <c>1h</c>, or <c>infinite</c>.</summary>
public sealed record StartModeRequest(string Lease);

public sealed record ErrorResponse(string Code, string Message);

/// <summary>A configured device. <see cref="Mode"/> is the active mode that owns it, if any.</summary>
public sealed record DeviceInfo(string Name, string Serial, DeviceConnection Connection, string? Mode);

public sealed record StatusResponse(IReadOnlyList<DeviceInfo> Devices, IReadOnlyList<ModeStatus> Modes);

/// <summary>The error codes of <see cref="ErrorResponse"/>.</summary>
public static class ErrorCodes
{
    public const string DeviceInMode = "device_in_mode";
    public const string ModeConflict = "mode_conflict";
    public const string ModeNotActive = "mode_not_active";
    public const string UnknownDevice = "unknown_device";
    public const string UnknownMode = "unknown_mode";
    public const string UnknownAction = "unknown_action";
    public const string DeviceUnavailable = "device_unavailable";
    public const string DeviceError = "device_error";
    public const string BadRequest = "bad_request";
    public const string NotFound = "not_found";

    /// <summary>The daemon is stopping, or did not finish starting, so it is not taking requests.</summary>
    public const string DaemonUnavailable = "daemon_unavailable";
    public const string Internal = "internal";
}
