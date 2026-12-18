using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text;
using System.Text.Json;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Daemon.Api;
using Lucrehulk.Daemon.Modes;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lucrehulk.Daemon.Tests;

[UnsupportedOSPlatform("windows")]
public sealed class UnixSocketApiTests : IAsyncLifetime
{
    private readonly TestStack _s = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-api-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly List<IAsyncDisposable> _toDispose = [];
    private string SocketDir => Path.Combine(_root, "run");
    private string SocketPath => Path.Combine(SocketDir, "lucrehulk.sock");
    private UnixSocketApi _api = null!;
    private HttpClient _http = null!;

    private const UnixFileMode Rwx = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private static readonly JsonSerializerOptions Json = LucrehulkJson.Options;

    public async ValueTask InitializeAsync()
    {
        _api = await StartAsync(_s.Dispatcher);
        _http = ClientFor(SocketPath);
    }

    public async ValueTask DisposeAsync()
    {
        _http.Dispose();
        foreach (var d in _toDispose) await d.DisposeAsync();
        _s.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private async Task<UnixSocketApi> StartAsync(Dispatcher dispatcher, string? path = null)
    {
        var api = await UnixSocketApi.StartAsync(dispatcher, path ?? SocketPath, NullLoggerFactory.Instance,
            TestContext.Current.CancellationToken);
        _toDispose.Add(api);
        return api;
    }

    private static HttpClient ClientFor(string socketPath) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    })
    { BaseAddress = new Uri("http://lucrehulk/"), Timeout = TimeSpan.FromSeconds(15) };

    private static StringContent Body(string json) => new(json, Encoding.UTF8, "application/json");

    private static async Task<ErrorResponse> ErrorOf(HttpResponseMessage r) =>
        (await r.Content.ReadFromJsonAsync<ErrorResponse>(Json, TestContext.Current.CancellationToken))!;

    private async Task<HttpResponseMessage> Post(string path, string? json = null) =>
        await _http.PostAsync(path, json is null ? null : Body(json), TestContext.Current.CancellationToken);

    // ---- routes

    [Fact]
    public async Task GetDevicesListsConfiguredDevices()
    {
        var r = await _http.GetAsync("v1/devices", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        Assert.Contains("\"connection\":\"online\"", text); // enums as strings, camelCase names
        var devices = JsonSerializer.Deserialize<List<DeviceInfo>>(text, Json)!;
        Assert.Equal(["dash", "phone"], devices.Select(d => d.Name));
        Assert.Equal(TestStack.DashSerial, devices[0].Serial);
    }

    [Fact]
    public async Task StartStatusActionAndStopRoundTrip()
    {
        var start = await Post("v1/modes/dash/start", """{"lease":"infinite"}""");
        Assert.Equal(HttpStatusCode.OK, start.StatusCode);
        var status = (await start.Content.ReadFromJsonAsync<ModeStatus>(Json, TestContext.Current.CancellationToken))!;
        Assert.True(status.Active);
        Assert.True(status.Devices["dash"].Satisfied); // dictionary keys are not renamed

        var all = await _http.GetFromJsonAsync<StatusResponse>("v1/status", Json, TestContext.Current.CancellationToken);
        Assert.Equal("dash", all!.Devices.Single(d => d.Name == "dash").Mode);
        Assert.True(all.Modes.Single(m => m.Mode == "dash").Active);

        var action = await Post("v1/modes/dash/actions/next");
        Assert.Equal(HttpStatusCode.NoContent, action.StatusCode);
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_DPAD_RIGHT"));

        var stop = await Post("v1/modes/dash/stop");
        Assert.Equal(HttpStatusCode.NoContent, stop.StatusCode);
        Assert.False(_s.Supervisor.GetStatus("dash")!.Active);
    }

    [Fact]
    public async Task AdHocActionRuns()
    {
        var r = await Post("v1/devices/dash/actions", """{"action":"key","key":"KEYCODE_HOME","force":false}""");

        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal(1, TestStack.Count(_s.Dash, "KEYCODE_HOME"));
    }

    [Fact]
    public async Task AdHocLaunchWithExtrasRuns()
    {
        var r = await Post("v1/devices/dash/actions",
            """{"action":"launch","launch":{"component":"com.example.app/.Main","extras":{"a":"b"},"forceStop":true}}""");

        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal(1, TestStack.Count(_s.Dash, "am start"));
    }

    [Fact]
    public async Task RecheckReturnsNoContent()
    {
        await Post("v1/modes/dash/start", """{"lease":"infinite"}""");
        _s.Dash.Wakefulness = FakeWakefulness.Dozing;

        var r = await Post("v1/devices/dash/recheck");

        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Equal(FakeWakefulness.Awake, _s.Dash.Wakefulness);
    }

    // ---- error mapping

    [Theory]
    [InlineData("v1/devices/nope/actions", """{"action":"wake"}""", 404, "unknown_device")]
    [InlineData("v1/devices/nope/recheck", null, 404, "unknown_device")]
    [InlineData("v1/modes/nope/start", """{"lease":"30s"}""", 404, "unknown_mode")]
    [InlineData("v1/modes/nope/stop", null, 404, "unknown_mode")]
    [InlineData("v1/modes/dash/actions/nope", null, 404, "unknown_action")]
    [InlineData("v1/modes/dash/actions/next", null, 409, "mode_not_active")]
    [InlineData("v1/modes/dash/start", """{"lease":"0s"}""", 400, "bad_request")]
    [InlineData("v1/modes/dash/start", """{}""", 400, "bad_request")]
    [InlineData("v1/modes/dash/start", """null""", 400, "bad_request")]
    [InlineData("v1/modes/dash/start", """{"lease":"30s","extra":1}""", 400, "bad_request")]
    [InlineData("v1/modes/dash/start", """{"lease":5}""", 400, "bad_request")]
    [InlineData("v1/devices/dash/actions", """{"action":"key"}""", 400, "bad_request")]
    [InlineData("v1/devices/dash/actions", """{"action":"reboot"}""", 400, "bad_request")]
    [InlineData("v1/devices/dash/actions", """{"action":"wake","force":"yes"}""", 400, "bad_request")]
    public async Task ErrorsMapToStatusAndCode(string path, string? body, int status, string code)
    {
        var r = await Post(path, body);

        Assert.Equal(status, (int)r.StatusCode);
        var e = await ErrorOf(r);
        Assert.Equal(code, e.Code);
        Assert.False(string.IsNullOrWhiteSpace(e.Message));
    }

    [Fact]
    public async Task DeviceInModeAndModeConflictAre409()
    {
        await Post("v1/modes/dash/start", """{"lease":"infinite"}""");

        var inMode = await Post("v1/devices/dash/actions", """{"action":"sleep"}""");
        var conflict = await Post("v1/modes/other/start", """{"lease":"infinite"}""");

        Assert.Equal(HttpStatusCode.Conflict, inMode.StatusCode);
        Assert.Equal("device_in_mode", (await ErrorOf(inMode)).Code);
        Assert.Equal(HttpStatusCode.Conflict, conflict.StatusCode);
        Assert.Equal("mode_conflict", (await ErrorOf(conflict)).Code);
    }

    [Fact]
    public async Task OfflineDeviceIs503()
    {
        _s.Tracker.Set(TestStack.DashSerial, DeviceConnection.Offline);

        var r = await Post("v1/devices/dash/actions", """{"action":"wake"}""");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal("device_unavailable", (await ErrorOf(r)).Code);
    }

    [Fact]
    public async Task NamedActionWithItsDeviceOfflineIs503()
    {
        await _s.Dispatcher.StartModeAsync("dash", new StartModeRequest("infinite"), TestContext.Current.CancellationToken);
        _s.Tracker.Set(TestStack.DashSerial, DeviceConnection.Offline);

        var r = await Post("v1/modes/dash/actions/next");

        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        var e = await ErrorOf(r);
        Assert.Equal("device_unavailable", e.Code);
        Assert.Contains("'dash'", e.Message);
        Assert.Equal(0, TestStack.Count(_s.Dash, "KEYCODE_DPAD_RIGHT"));
    }

    [Fact]
    public async Task DeviceFailureIs502()
    {
        _s.Dash.OnShell(a => a.Contains("KEYCODE_SLEEP"), new ShellResult(1, "", "boom"));

        var r = await Post("v1/devices/dash/actions", """{"action":"sleep"}""");

        Assert.Equal(HttpStatusCode.BadGateway, r.StatusCode);
        Assert.Equal("device_error", (await ErrorOf(r)).Code);
    }

    [Theory]
    [InlineData("refused", HttpStatusCode.ServiceUnavailable, "device_unavailable")]
    [InlineData("adb", HttpStatusCode.BadGateway, "device_error")]
    [InlineData("timeout", HttpStatusCode.BadGateway, "device_error")]
    public async Task AdbTransportFailuresAreNotInternalErrors(string kind, HttpStatusCode status, string code)
    {
        Exception failure = kind switch
        {
            "refused" => new SocketException((int)SocketError.ConnectionRefused),
            "adb" => new AdbException("unexpected reply from adb server"),
            _ => new TimeoutException("adb shell command did not finish within 120s"),
        };
        var path = Path.Combine(_root, "run3", "x.sock");
        var dispatcher = new Dispatcher(_s.Options, _s.Supervisor, _s.Tracker, new ThrowingAdbServer(_s.Fake, _ => failure),
            new(), _s.Queue, _s.Time);
        await StartAsync(dispatcher, path);
        using var http = ClientFor(path);

        var r = await http.PostAsync("v1/devices/dash/actions", Body("""{"action":"wake"}"""), TestContext.Current.CancellationToken);

        Assert.Equal(status, r.StatusCode);
        Assert.Equal(code, (await ErrorOf(r)).Code);
    }

    [Fact]
    public async Task UnexpectedFailureIsAGeneric500WithoutLeaks()
    {
        var path = Path.Combine(_root, "run2", "x.sock");
        var failing = new Dispatcher(_s.Options, _s.Supervisor, _s.Tracker, new ThrowingServer(), new(), _s.Queue, _s.Time);
        await StartAsync(failing, path);
        using var http = ClientFor(path);

        var r = await http.PostAsync("v1/devices/dash/actions", Body("""{"action":"wake"}"""), TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.InternalServerError, r.StatusCode);
        var text = await r.Content.ReadAsStringAsync(TestContext.Current.CancellationToken);
        var e = JsonSerializer.Deserialize<ErrorResponse>(text, Json)!;
        Assert.Equal("internal", e.Code);
        Assert.DoesNotContain("/secret", text);
        Assert.DoesNotContain("ThrowingServer", text);
        Assert.DoesNotContain(" at ", text);
    }

    [Fact]
    public async Task MalformedJsonIs400()
    {
        var r = await Post("v1/modes/dash/start", "{not json");

        Assert.Equal(HttpStatusCode.BadRequest, r.StatusCode);
        Assert.Equal("bad_request", (await ErrorOf(r)).Code);
    }

    [Fact]
    public async Task OversizeBodyIsRejectedAndNothingRuns()
    {
        var big = $$"""{"action":"wake","key":"{{new string('x', 100_000)}}"}""";

        var r = await Post("v1/devices/dash/actions", big);

        Assert.Equal(HttpStatusCode.RequestEntityTooLarge, r.StatusCode);
        Assert.Equal("bad_request", (await ErrorOf(r)).Code);
        Assert.Empty(_s.Dash.ShellCalls);
    }

    [Fact]
    public async Task UnknownPathIs404WithErrorBody()
    {
        var r = await _http.GetAsync("v1/nothing", TestContext.Current.CancellationToken);
        var root = await _http.GetAsync("", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.NotFound, r.StatusCode);
        Assert.Equal("not_found", (await ErrorOf(r)).Code);
        Assert.Equal(HttpStatusCode.NotFound, root.StatusCode);
    }

    [Fact]
    public async Task WrongMethodIsRejected()
    {
        var r = await _http.GetAsync("v1/modes/dash/stop", TestContext.Current.CancellationToken);

        Assert.Equal(HttpStatusCode.MethodNotAllowed, r.StatusCode);
    }

    [Fact]
    public async Task NoCorsHeadersAreSent()
    {
        using var req = new HttpRequestMessage(HttpMethod.Get, "v1/devices");
        req.Headers.Add("Origin", "http://evil.example");

        var r = await _http.SendAsync(req, TestContext.Current.CancellationToken);

        Assert.False(r.Headers.Contains("Access-Control-Allow-Origin"));
    }

    [Fact]
    public async Task ClientDisconnectMidStartStillCompletesTheStartAndIsNotAnError()
    {
        var release = new TaskCompletionSource();
        var blocker = _s.Queue.RunAsync(TestStack.DashSerial, async _ => { await release.Task; return 0; }, TestContext.Current.CancellationToken);
        using var cts = new CancellationTokenSource();

        var request = _http.PostAsync("v1/modes/dash/start", Body("""{"lease":"infinite"}"""), cts.Token);
        await Task.Delay(200, TestContext.Current.CancellationToken);
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => request);

        release.SetResult();
        await blocker;
        var deadline = DateTime.UtcNow.AddSeconds(10);
        while (!(_s.Supervisor.GetStatus("dash") is { Active: true } st && st.Devices["dash"].Satisfied))
        {
            Assert.True(DateTime.UtcNow < deadline, "the start never completed");
            await Task.Delay(5, TestContext.Current.CancellationToken);
        }
        Assert.Single(_s.Store.Load().ActiveModes, m => m.Mode == "dash");
        var after = await _http.GetAsync("v1/devices", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, after.StatusCode);
    }

    // ---- socket

    [Fact]
    public void SocketIs0600AndItsDirectory0700()
    {
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(SocketPath));
        Assert.Equal(Rwx, File.GetUnixFileMode(SocketDir));
    }

    [Fact]
    public async Task ExistingWideDirectoryIsTightenedTo0700()
    {
        var dir = Path.Combine(_root, "wide");
        Directory.CreateDirectory(dir);
        File.SetUnixFileMode(dir, Rwx | UnixFileMode.GroupRead | UnixFileMode.OtherRead);

        await StartAsync(_s.Dispatcher, Path.Combine(dir, "s.sock"));

        Assert.Equal(Rwx, File.GetUnixFileMode(dir));
    }

    [Fact]
    public async Task StaleSocketFileIsReplaced()
    {
        var path = Path.Combine(_root, "stale", "s.sock");
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        // Bound but never listening: the file exists (and stays, while this is open) but nothing answers.
        using var dead = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        dead.Bind(new UnixDomainSocketEndPoint(path));
        Assert.True(File.Exists(path));

        await StartAsync(_s.Dispatcher, path);
        using var http = ClientFor(path);

        var r = await http.GetAsync("v1/devices", TestContext.Current.CancellationToken);
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task LiveListenerMakesStartupFailClearlyAndLeavesItsSocketAlone()
    {
        var ex = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            UnixSocketApi.StartAsync(_s.Dispatcher, SocketPath, NullLoggerFactory.Instance, TestContext.Current.CancellationToken));

        Assert.Contains("already running", ex.Message);
        var r = await _http.GetAsync("v1/devices", TestContext.Current.CancellationToken); // the first daemon still answers
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task RequestsWaitForReadinessAndGet503WhenItIsAbandoned()
    {
        var path = Path.Combine(SocketDir, "gated.sock");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = await UnixSocketApi.StartAsync(_s.Dispatcher, path, NullLoggerFactory.Instance, ready.Task,
            TestContext.Current.CancellationToken);
        _toDispose.Add(api);
        using var http = ClientFor(path);

        var waiting = http.GetAsync("v1/devices", TestContext.Current.CancellationToken);
        await Task.WhenAny(waiting, Task.Delay(300, TestContext.Current.CancellationToken));
        Assert.False(waiting.IsCompleted);
        ready.SetCanceled(TestContext.Current.CancellationToken);

        using var r = await waiting;
        Assert.Equal(HttpStatusCode.ServiceUnavailable, r.StatusCode);
        Assert.Equal(ErrorCodes.DaemonUnavailable, (await ErrorOf(r)).Code);
    }

    [Fact]
    public async Task RequestsRunOnceReady()
    {
        var path = Path.Combine(SocketDir, "gated.sock");
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var api = await UnixSocketApi.StartAsync(_s.Dispatcher, path, NullLoggerFactory.Instance, ready.Task,
            TestContext.Current.CancellationToken);
        _toDispose.Add(api);
        using var http = ClientFor(path);

        var waiting = http.GetAsync("v1/devices", TestContext.Current.CancellationToken);
        ready.SetResult();

        using var r = await waiting;
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    [Fact]
    public async Task StopRemovesTheSocket()
    {
        await _api.DisposeAsync();

        Assert.False(File.Exists(SocketPath));
    }

    [Fact]
    public void ListensOnlyOnTheUnixSocket()
    {
        var addresses = _api.Addresses;

        Assert.NotEmpty(addresses);
        Assert.All(addresses, a => Assert.StartsWith("http://unix:", a));
    }

    private sealed class ThrowingServer : IAdbServer
    {
        public Task<bool> IsReachableAsync(CancellationToken ct) => Task.FromResult(true);

        public IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct) =>
            throw new NotSupportedException();

        public IAdbDevice GetDevice(string serial) => throw new NotSupportedException("/secret/path/ThrowingServer failed");
    }
}
