using System.Net.Sockets;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Contracts;

/// <summary>The mapping of expected device and adb failures to <see cref="LucrehulkApiException"/>s, and shared error factories.</summary>
public static class ApiErrors
{
    /// <summary>
    /// Maps the expected failures of the device layer and the adb client; null leaves the exception alone (an
    /// unexpected failure, answered as a generic internal error). The message passed on is the exception's own, never
    /// more. <paramref name="extra"/> is asked first, for each failure, and maps failures of the caller's own kinds.
    /// </summary>
    /// <param name="caller">The caller's token: a cancellation it asked for is left alone.</param>
    /// <param name="lifetime">The daemon-lifetime token: a cancellation because the daemon is stopping is daemon_unavailable.</param>
    /// <remarks>
    /// The adb server gone or the connection to it broken (<see cref="SocketException"/>, <see cref="IOException"/>
    /// including <see cref="EndOfStreamException"/>) is <see cref="ErrorCodes.DeviceUnavailable"/>, like an unavailable
    /// device. A refused or malformed adb reply (<see cref="AdbException"/>) and a timeout (<see cref="TimeoutException"/>,
    /// or an <see cref="OperationCanceledException"/> neither the caller nor the daemon asked for: the client's request
    /// timeout) are <see cref="ErrorCodes.DeviceError"/>. A cancellation because the daemon is stopping is
    /// <see cref="ErrorCodes.DaemonUnavailable"/>; one of the caller's own is left alone. Several device failures at once
    /// (an <see cref="AggregateException"/>) are unavailable when every one is, a device error when they are mapped but
    /// mixed, and unexpected if any one is.
    /// </remarks>
    public static LucrehulkApiException? Translate(Exception ex, CancellationToken caller, CancellationToken lifetime,
        Func<Exception, LucrehulkApiException?>? extra = null) => ex switch
    {
        AggregateException { InnerExceptions: var inner } => TranslateAll(inner, caller, lifetime, extra),
        _ => TranslateOne(ex, caller, lifetime, extra),
    };

    /// <summary><see cref="ErrorCodes.DeviceUnavailable"/>: the device is not online.</summary>
    public static LucrehulkApiException Unavailable(string device) =>
        new(ErrorCodes.DeviceUnavailable, $"Device '{device}' is not online.");

    /// <summary><see cref="ErrorCodes.UnknownDevice"/>: <paramref name="argument"/> names no device.</summary>
    /// <param name="includesListedSerials">
    /// Whether a serial adb lists was also accepted (the CLI's local runs): the message then says what was looked for.
    /// </param>
    public static LucrehulkApiException UnknownDevice(string argument, bool includesListedSerials) =>
        new(ErrorCodes.UnknownDevice, includesListedSerials
            ? $"Unknown device '{argument}' (not a configured name or a connected serial)"
            : $"Unknown device '{argument}'.");

    /// <summary><see cref="ErrorCodes.DeviceUnavailable"/>: the adb server cannot be reached, for <paramref name="reason"/>.</summary>
    public static LucrehulkApiException AdbServerUnreachable(string reason) =>
        new(ErrorCodes.DeviceUnavailable, $"The adb server cannot be reached: {reason}");

    /// <summary><see cref="ErrorCodes.BadRequest"/> with <paramref name="message"/>.</summary>
    public static LucrehulkApiException BadRequest(string message) => new(ErrorCodes.BadRequest, message);

    private static LucrehulkApiException? TranslateOne(Exception ex, CancellationToken caller, CancellationToken lifetime,
        Func<Exception, LucrehulkApiException?>? extra) => extra?.Invoke(ex) ?? ex switch
    {
        LucrehulkApiException api => api,
        AdbDeviceUnavailableException e => new(ErrorCodes.DeviceUnavailable, e.Message),
        DeviceOperationException e => new(ErrorCodes.DeviceError, e.Message),
        SocketException or IOException => AdbServerUnreachable(ex.Message),
        AdbException e => new(ErrorCodes.DeviceError, e.Message),
        TimeoutException e => new(ErrorCodes.DeviceError, e.Message),
        OperationCanceledException when caller.IsCancellationRequested => null, // the caller went away
        OperationCanceledException when lifetime.IsCancellationRequested =>
            new(ErrorCodes.DaemonUnavailable, "The daemon is stopping."),
        OperationCanceledException => new(ErrorCodes.DeviceError, "The device or the adb server did not respond in time."),
        _ => null,
    };

    private static LucrehulkApiException? TranslateAll(IReadOnlyCollection<Exception> inner, CancellationToken caller,
        CancellationToken lifetime, Func<Exception, LucrehulkApiException?>? extra)
    {
        var mapped = inner.Select(e => TranslateOne(e, caller, lifetime, extra)).ToList();
        if (mapped.Count == 0 || mapped.Any(m => m is null)) return null;
        var code = mapped.All(m => m!.Code == ErrorCodes.DeviceUnavailable) ? ErrorCodes.DeviceUnavailable : ErrorCodes.DeviceError;
        return new(code, string.Join("; ", mapped.Select(m => m!.Message)));
    }
}
