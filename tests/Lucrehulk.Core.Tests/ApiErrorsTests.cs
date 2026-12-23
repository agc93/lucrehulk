using System.Net.Sockets;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Tests;

public sealed class ApiErrorsTests
{
    private static Exception Failure(string kind) => kind switch
    {
        "socket" => new SocketException((int)SocketError.ConnectionRefused),
        "io" => new IOException("Connection reset by peer."),
        "eof" => new EndOfStreamException("adb server closed the connection mid-reply"),
        "unavailable" => new AdbDeviceUnavailableException("device 'DASH1' not found"),
        "device" => new DeviceOperationException("input keyevent KEYCODE_WAKEUP failed (exit 1): boom"),
        "adb" => new AdbException("unexpected reply from adb server: WHAT"),
        "timeout" => new TimeoutException("adb shell command did not finish within 120s"),
        "api" => new LucrehulkApiException(ErrorCodes.BadRequest, "already mapped"),
        _ => new NotSupportedException("/secret/path unexpected"),
    };

    private static LucrehulkApiException? Translate(Exception ex, Func<Exception, LucrehulkApiException?>? extra = null) =>
        ApiErrors.Translate(ex, CancellationToken.None, CancellationToken.None, extra);

    [Theory]
    [InlineData("unavailable", ErrorCodes.DeviceUnavailable, "device 'DASH1' not found")]
    [InlineData("device", ErrorCodes.DeviceError, "input keyevent KEYCODE_WAKEUP failed (exit 1): boom")]
    [InlineData("adb", ErrorCodes.DeviceError, "unexpected reply from adb server: WHAT")]
    [InlineData("timeout", ErrorCodes.DeviceError, "adb shell command did not finish within 120s")]
    [InlineData("io", ErrorCodes.DeviceUnavailable, "The adb server cannot be reached: Connection reset by peer.")]
    [InlineData("eof", ErrorCodes.DeviceUnavailable, "The adb server cannot be reached: adb server closed the connection mid-reply")]
    [InlineData("api", ErrorCodes.BadRequest, "already mapped")]
    public void ExpectedFailuresAreMappedWithTheirOwnMessage(string kind, string code, string message)
    {
        var mapped = Translate(Failure(kind));

        Assert.NotNull(mapped);
        Assert.Equal(code, mapped.Code);
        Assert.Equal(message, mapped.Message);
    }

    [Fact]
    public void ASocketFailureIsUnavailable()
    {
        var socket = Failure("socket");

        var mapped = Translate(socket);

        Assert.Equal(ErrorCodes.DeviceUnavailable, mapped?.Code);
        Assert.Equal($"The adb server cannot be reached: {socket.Message}", mapped?.Message);
    }

    [Fact]
    public void AnUnreachableAdbServerIsUnavailableWithTheReason()
    {
        var error = ApiErrors.AdbServerUnreachable("nothing answers at 127.0.0.1:5037");

        Assert.Equal(ErrorCodes.DeviceUnavailable, error.Code);
        Assert.Equal("The adb server cannot be reached: nothing answers at 127.0.0.1:5037", error.Message);
    }

    [Fact]
    public void AnAlreadyMappedErrorIsPassedOnAsItIs()
    {
        var api = Failure("api");

        Assert.Same(api, Translate(api));
    }

    [Fact]
    public void AnUnexpectedFailureIsNotMapped()
    {
        Assert.Null(Translate(Failure("other")));
        Assert.Null(Translate(new ArgumentException("x")));
    }

    [Fact]
    public void ACancellationByTheCallerIsLeftAlone()
    {
        using var caller = new CancellationTokenSource();
        caller.Cancel();
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel(); // the caller's own cancellation wins

        Assert.Null(ApiErrors.Translate(new OperationCanceledException(caller.Token), caller.Token, lifetime.Token));
    }

    [Fact]
    public void ACancellationWhileStoppingIsDaemonUnavailable()
    {
        using var lifetime = new CancellationTokenSource();
        lifetime.Cancel();

        var mapped = ApiErrors.Translate(new OperationCanceledException(lifetime.Token), CancellationToken.None, lifetime.Token);

        Assert.Equal(ErrorCodes.DaemonUnavailable, mapped?.Code);
        Assert.Equal("The daemon is stopping.", mapped?.Message);
    }

    [Fact]
    public void AnyOtherCancellationIsADeviceErrorTimeout()
    {
        var mapped = Translate(new TaskCanceledException("The operation was canceled."));

        Assert.Equal(ErrorCodes.DeviceError, mapped?.Code);
        Assert.Equal("The device or the adb server did not respond in time.", mapped?.Message);
    }

    [Theory]
    [InlineData("unavailable", "socket", ErrorCodes.DeviceUnavailable)]
    [InlineData("unavailable", "eof", ErrorCodes.DeviceUnavailable)]
    [InlineData("unavailable", "timeout", ErrorCodes.DeviceError)]
    [InlineData("device", "adb", ErrorCodes.DeviceError)]
    public void SeveralFailuresMapByTheirKinds(string first, string second, string code)
    {
        var a = Failure(first);
        var b = Failure(second);

        var mapped = Translate(new AggregateException(a, b));

        Assert.Equal(code, mapped?.Code);
        Assert.Equal($"{Translate(a)!.Message}; {Translate(b)!.Message}", mapped?.Message);
    }

    [Fact]
    public void SeveralFailuresWithAnUnexpectedOneAreNotMapped()
    {
        Assert.Null(Translate(new AggregateException(Failure("unavailable"), Failure("other"))));
        Assert.Null(Translate(new AggregateException()));
    }

    private sealed class Custom(string message) : Exception(message);

    private static LucrehulkApiException? Extra(Exception ex) => ex switch
    {
        Custom c => new(ErrorCodes.ModeConflict, c.Message),
        TimeoutException t => new(ErrorCodes.ModeNotActive, t.Message),
        _ => null,
    };

    [Fact]
    public void TheExtraMappingIsAskedFirst()
    {
        Assert.Equal(ErrorCodes.ModeConflict, Translate(new Custom("mine"), Extra)?.Code);
        Assert.Equal(ErrorCodes.ModeNotActive, Translate(Failure("timeout"), Extra)?.Code); // wins over the built-in
        Assert.Equal(ErrorCodes.DeviceError, Translate(Failure("adb"), Extra)?.Code); // falls through when it declines
        Assert.Null(Translate(new Custom("mine"))); // unexpected without it
    }

    [Fact]
    public void TheExtraMappingAppliesInsideSeveralFailures()
    {
        var mapped = Translate(new AggregateException(new Custom("a"), Failure("unavailable")), Extra);

        Assert.Equal(ErrorCodes.DeviceError, mapped?.Code);
        Assert.Equal("a; device 'DASH1' not found", mapped?.Message);
    }

    [Fact]
    public void UnavailableNamesTheDevice()
    {
        var ex = ApiErrors.Unavailable("dash");

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal("Device 'dash' is not online.", ex.Message);
    }

    [Theory]
    [InlineData(false, "Unknown device 'kitchen'.")]
    [InlineData(true, "Unknown device 'kitchen' (not a configured name or a connected serial)")]
    public void UnknownDeviceSaysWhatWasLookedFor(bool includesListedSerials, string message)
    {
        var ex = ApiErrors.UnknownDevice("kitchen", includesListedSerials);

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal(message, ex.Message);
    }

    [Fact]
    public void BadRequestCarriesTheMessage()
    {
        var ex = ApiErrors.BadRequest("nope");

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Equal("nope", ex.Message);
    }
}
