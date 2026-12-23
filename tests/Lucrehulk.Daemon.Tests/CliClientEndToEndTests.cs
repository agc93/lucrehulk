using System.Runtime.Versioning;
using Lucrehulk.Cli;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

/// <summary>
/// The CLI's <see cref="SocketLucrehulkClient"/> (one connection per request, <c>Connection: close</c>, no resend of a
/// command) against the whole daemon (<see cref="DaemonHostBuilder"/>, Kestrel on its Unix socket) over the fake adb
/// server, with temporary config, state and runtime directories.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class CliClientEndToEndTests : IAsyncLifetime
{
    private const string Serial = "DDU1";
    private const string Wakeup = "shell input keyevent KEYCODE_WAKEUP";
    private const string Sleep = "shell input keyevent KEYCODE_SLEEP";
    private const string Next = "shell input keyevent KEYCODE_DPAD_RIGHT";

    private const string Config = """
        [devices.ddu]
        serial = "DDU1"

        [modes.ddu]
        devices = ["ddu"]
        [[modes.ddu.keep]]
        state = "awake"
        [[modes.ddu.end]]
        action = "sleep"
        [modes.ddu.actions]
        next = { key = "KEYCODE_DPAD_RIGHT" }
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-cli-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeAdbServer _fake = new();
    private readonly RecordingServer _server;
    private readonly ListLoggerProvider _logs = new();
    private DaemonHost? _host;
    private SocketLucrehulkClient? _client;

    public CliClientEndToEndTests()
    {
        _server = new RecordingServer(_fake);
        _fake.AddDevice(Serial).Wakefulness = FakeWakefulness.Dozing;
    }

    private DaemonPaths Paths => new(
        Path.Combine(_root, "config"), Path.Combine(_root, "state"), Path.Combine(_root, "run", "lucrehulk", "lucrehulk.sock"));

    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private SocketLucrehulkClient Client => _client!;

    public async ValueTask InitializeAsync()
    {
        Directory.CreateDirectory(Paths.ConfigDir);
        await File.WriteAllTextAsync(Path.Combine(Paths.ConfigDir, "config.toml"), Config, Bounded);
        _host = new DaemonHostBuilder
        {
            Paths = Paths,
            AdbServerFactory = _ => _server,
            TimeProvider = new FakeTimeProvider(),
            ConfigureLogging = l => l.AddProvider(_logs),
        }.Build();
        await _host.StartAsync(Bounded);
        _client = new SocketLucrehulkClient(Paths.SocketPath, requestTimeout: TimeSpan.FromSeconds(10));
    }

    public async ValueTask DisposeAsync()
    {
        _client?.Dispose();
        if (_host is not null) await _host.DisposeAsync();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private int Count(string call) => _server.Calls(Serial).Count(c => c == call);

    private void AssertNoErrorsLogged()
    {
        var errors = _logs.Entries.Where(e => e.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Category}: {e.Message}")));
    }

    [Fact]
    public async Task DevicesAndStatusAreRead()
    {
        var devices = await Client.GetDevicesAsync(Bounded);
        var status = await Client.GetStatusAsync(Bounded);

        Assert.Equal([new DeviceInfo("ddu", Serial, DeviceConnection.Online, null)], devices);
        Assert.Equal(devices, status.Devices);
        var mode = Assert.Single(status.Modes);
        Assert.Equal("ddu", mode.Mode);
        Assert.False(mode.Active);
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task AWakeReachesTheDeviceExactlyOnce()
    {
        await Client.RunActionAsync("ddu", new AdHocActionRequest("wake", null, null, false), Bounded);

        Assert.Equal(1, Count(Wakeup));
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task AModeIsStartedDrivenRecheckedAndStopped()
    {
        var started = await Client.StartModeAsync("ddu", new StartModeRequest("infinite"), Bounded);
        Assert.True(started.Active);
        Assert.Equal("ddu", (await Client.GetDevicesAsync(Bounded)).Single().Mode);

        // A bodiless POST: it reaches the device exactly once.
        await Client.RunModeActionAsync("ddu", "next", Bounded);
        Assert.Equal(1, Count(Next));

        await Client.RecheckAsync("ddu", Bounded);

        await Client.StopModeAsync("ddu", Bounded);
        Assert.False(Assert.Single((await Client.GetStatusAsync(Bounded)).Modes).Active);
        Assert.Equal(1, Count(Sleep));
        Assert.Equal(1, Count(Next));
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task AnUnknownDeviceIsTheDaemonsUnknownDeviceAndExit4()
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client.RunActionAsync("kitchen", new AdHocActionRequest("wake", null, null, false), Bounded));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal("Unknown device 'kitchen'.", ex.Message);
        Assert.Equal(4, ExitCodes.FromException(ex).Code);
        Assert.Equal(0, Count(Wakeup));
    }

    [Fact]
    public async Task ADeviceInAModeIsRefusedAndExit3()
    {
        await Client.StartModeAsync("ddu", new StartModeRequest("infinite"), Bounded);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client.RunActionAsync("ddu", new AdHocActionRequest("sleep", null, null, false), Bounded));

        Assert.Equal(ErrorCodes.DeviceInMode, ex.Code);
        Assert.Equal(3, ExitCodes.FromException(ex).Code);
        Assert.Equal(0, Count(Sleep));
    }
}
