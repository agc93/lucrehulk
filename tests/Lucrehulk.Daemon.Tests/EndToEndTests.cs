using System.Diagnostics;
using System.Net;
using System.Net.Http.Json;
using System.Runtime.Versioning;
using System.Text;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Modes;
using Lucrehulk.Testing;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Daemon.Tests;

/// <summary>
/// The whole daemon (<see cref="DaemonHostBuilder"/>) over the fake adb server, with temporary config, state and
/// runtime directories and a real <see cref="HttpClient"/> on the Unix socket.
/// </summary>
[UnsupportedOSPlatform("windows")]
public sealed class EndToEndTests : IAsyncLifetime
{
    private const string Serial = "DDU1";
    private const string Component = "com.simhub.client/.MainActivity";
    private const string HomeComponent = "com.ss.squarehome2/com.ss.squarehome2.MainActivity";
    private const string Wakeup = "shell input keyevent KEYCODE_WAKEUP";
    private const string Sleep = "shell input keyevent KEYCODE_SLEEP";
    private const string AddReverse = "reverse-add tcp:8888 tcp:8888";
    private const string Launch = $"shell am start -n {Component}";
    private static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(10);

    internal const string Config = """
        [daemon]
        check_interval = "10s"

        [devices.ddu]
        serial = "DDU1"

        [modes.ddu]
        devices = ["ddu"]
        [[modes.ddu.keep]]
        state = "awake"
        [[modes.ddu.keep]]
        state = "reverse"
        ports = ["tcp:8888"]
        [[modes.ddu.keep]]
        state = "foreground"
        launch = { component = "com.simhub.client/.MainActivity" }
        [[modes.ddu.end]]
        action = "sleep"
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-e2e-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly FakeAdbServer _fake = new();
    private readonly RecordingServer _server;
    private readonly FakeTimeProvider _time = new();
    private readonly ListLoggerProvider _logs = new();
    private readonly FakeDevice _ddu;
    private readonly List<DaemonHost> _hosts = [];
    private HttpClient? _http;

    public EndToEndTests()
    {
        _server = new RecordingServer(_fake);
        _ddu = _fake.AddDevice(Serial);
        _ddu.AddKnownComponent(Component);
        _ddu.Wakefulness = FakeWakefulness.Dozing;
        Directory.CreateDirectory(Paths.ConfigDir);
        File.WriteAllText(Path.Combine(Paths.ConfigDir, "config.toml"), Config);
    }

    private DaemonPaths Paths => new(
        Path.Combine(_root, "config"), Path.Combine(_root, "state"), Path.Combine(_root, "run", "lucrehulk", "lucrehulk.sock"));

    private string SocketDir => Path.GetDirectoryName(Paths.SocketPath)!;

    public ValueTask InitializeAsync() => ValueTask.CompletedTask;

    public async ValueTask DisposeAsync()
    {
        _http?.Dispose();
        foreach (var h in _hosts) await h.DisposeAsync();
        if (Directory.Exists(_root))
        {
            // A test may have made the state file unreadable.
            foreach (var f in Directory.EnumerateFiles(_root, "*", SearchOption.AllDirectories))
                File.SetUnixFileMode(f, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            Directory.Delete(_root, true);
        }
    }

    private static CancellationToken Bounded => new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token;

    private DaemonHostBuilder Builder(TimeSpan? initialListTimeout = null) => new()
    {
        Paths = Paths,
        AdbServerFactory = _ => _server,
        TimeProvider = _time,
        InitialDeviceListTimeout = initialListTimeout ?? TimeSpan.FromSeconds(10),
        ConfigureLogging = l => l.AddProvider(_logs),
    };

    private DaemonHost Build(DaemonHostBuilder? builder = null)
    {
        var host = (builder ?? Builder()).Build();
        _hosts.Add(host);
        return host;
    }

    private async Task<DaemonHost> StartAsync(DaemonHostBuilder? builder = null)
    {
        var host = Build(builder);
        await host.StartAsync(Bounded);
        _http ??= UnixHttp.Client(Paths.SocketPath);
        return host;
    }

    private async Task<HttpResponseMessage> Post(string path, string json) =>
        await _http!.PostAsync(path, new StringContent(json, Encoding.UTF8, "application/json"), Bounded);

    private async Task<StatusResponse> Status() =>
        (await _http!.GetFromJsonAsync<StatusResponse>("/v1/status", LucrehulkJson.Options, Bounded))!;

    private async Task<ModeStatus> ModeStatus() => (await Status()).Modes.Single(m => m.Mode == "ddu");

    private async Task StartModeAsync(string lease)
    {
        using var r = await Post("/v1/modes/ddu/start", $$"""{"lease":"{{lease}}"}""");
        Assert.Equal(HttpStatusCode.OK, r.StatusCode);
    }

    private static async Task WaitForAsync(Func<bool> condition)
    {
        var ct = Bounded;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5, ct);
        }
    }

    private static async Task WaitForAsync(Func<Task<bool>> condition)
    {
        var ct = Bounded;
        while (!await condition())
        {
            ct.ThrowIfCancellationRequested();
            await Task.Delay(5, ct);
        }
    }

    // Moves fake time on in one-second steps until the condition holds (10s of real time at most).
    private async Task AdvanceUntilAsync(Func<bool> condition)
    {
        var ct = Bounded;
        while (!condition())
        {
            ct.ThrowIfCancellationRequested();
            _time.Advance(TimeSpan.FromSeconds(1));
            await Task.Delay(5, ct);
        }
    }

    private void SeedState(Action<PersistedState> configure)
    {
        var state = new PersistedState();
        configure(state);
        new StateStore(Paths.StateDir).Save(state);
    }

    private void AssertNoErrorsLogged()
    {
        var errors = _logs.Entries.Where(e => e.Level >= LogLevel.Error).ToList();
        Assert.True(errors.Count == 0, string.Join("\n", errors.Select(e => $"{e.Category}: {e.Message}")));
    }

    // ---- (a) ad-hoc wake ----------------------------------------------------------------------------------------

    [Fact]
    public async Task WakeViaTheApiSendsKeycodeWakeup()
    {
        await StartAsync();

        using var r = await Post("/v1/devices/ddu/actions", """{"action":"wake"}""");

        Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);
        Assert.Contains(Wakeup, _server.Calls(Serial));
        Assert.Equal(FakeWakefulness.Awake, _ddu.Wakefulness);
        var device = Assert.Single((await Status()).Devices);
        Assert.Equal(new DeviceInfo("ddu", Serial, DeviceConnection.Online, null), device);
        AssertNoErrorsLogged();
    }

    // ---- (b) start, (c) kill and restore ------------------------------------------------------------------------

    [Fact]
    public async Task DduModeAppliesItsStatesInOrderAndReappliesThemWhenTheDeviceReturns()
    {
        await StartAsync();

        await StartModeAsync("infinite");

        Assert.Equal([Wakeup, AddReverse, Launch], _server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Awake, _ddu.Wakefulness);
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], _ddu.Reverses);
        Assert.Equal(Component, _ddu.FocusedComponent);
        Assert.True((await ModeStatus()).Devices["ddu"].Satisfied);

        // The device drops off the bus and comes back rebooted: rules gone, asleep, on the home screen.
        _server.Clear();
        _fake.SetConnection(Serial, DeviceConnection.Offline);
        await WaitForAsync(async () => (await Status()).Devices[0].Connection == DeviceConnection.Offline);
        _time.Advance(TimeSpan.FromSeconds(5)); // past the disconnect debounce
        await WaitForAsync(async () => !(await ModeStatus()).Devices["ddu"].Satisfied);
        _ddu.Wakefulness = FakeWakefulness.Dozing;
        _ddu.FocusedComponent = HomeComponent;
        Assert.Empty(_ddu.Reverses);
        _fake.SetConnection(Serial, DeviceConnection.Online);

        await WaitForAsync(async () => (await ModeStatus()).Devices["ddu"].Satisfied);
        Assert.Equal([Wakeup, AddReverse, Launch], _server.Mutations(Serial));
        Assert.Equal([new PortRule("tcp:8888", "tcp:8888")], _ddu.Reverses);
        Assert.Equal(Component, _ddu.FocusedComponent);
        Assert.True((await ModeStatus()).Active);
        AssertNoErrorsLogged();
    }

    // ---- (d) refuse and force -----------------------------------------------------------------------------------

    [Fact]
    public async Task AnAdHocActionOnAModeDeviceIsRefusedUnlessForced()
    {
        await StartAsync();
        await StartModeAsync("infinite");
        _server.Clear();

        using (var refused = await Post("/v1/devices/ddu/actions", """{"action":"sleep"}"""))
        {
            Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
            var error = await refused.Content.ReadFromJsonAsync<ErrorResponse>(LucrehulkJson.Options, Bounded);
            Assert.Equal(ErrorCodes.DeviceInMode, error!.Code);
        }
        Assert.Empty(_server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Awake, _ddu.Wakefulness);

        using (var forced = await Post("/v1/devices/ddu/actions", """{"action":"sleep","force":true}"""))
            Assert.Equal(HttpStatusCode.NoContent, forced.StatusCode);

        Assert.Equal([Sleep], _server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Dozing, _ddu.Wakefulness);
        Assert.Null((await Status()).Devices[0].Mode); // released from the mode
        AssertNoErrorsLogged();
    }

    // ---- (e) stop -----------------------------------------------------------------------------------------------

    [Fact]
    public async Task StoppingTheModeSleepsTheDevice()
    {
        await StartAsync();
        await StartModeAsync("infinite");
        _server.Clear();

        using (var r = await Post("/v1/modes/ddu/stop", "{}"))
            Assert.Equal(HttpStatusCode.NoContent, r.StatusCode);

        Assert.Equal([Sleep], _server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Dozing, _ddu.Wakefulness);
        Assert.False((await ModeStatus()).Active);
        Assert.Empty(new StateStore(Paths.StateDir).Load().ActiveModes);
        AssertNoErrorsLogged();
    }

    // ---- (f) restart --------------------------------------------------------------------------------------------

    [Fact]
    public async Task AnInfiniteLeaseModeResumesAfterARestartAndIsEnforced()
    {
        var first = await StartAsync();
        await StartModeAsync("infinite");
        await first.DisposeAsync();
        Assert.False(File.Exists(Paths.SocketPath));
        Assert.Equal(FakeWakefulness.Awake, _ddu.Wakefulness); // stopping the daemon does not end the mode

        // While the daemon is down the adb server restarts (rules gone) and the device goes back to sleep.
        _fake.RestartServer();
        _ddu.Wakefulness = FakeWakefulness.Dozing;
        _ddu.FocusedComponent = HomeComponent;
        _server.Clear();

        await StartAsync();

        await WaitForAsync(async () => (await ModeStatus()).Devices["ddu"].Satisfied);
        var status = await ModeStatus();
        Assert.True(status.Active);
        Assert.Null(status.LeaseExpiresAt);
        Assert.Equal([Wakeup, AddReverse, Launch], _server.Mutations(Serial));
        Assert.Equal("ddu", (await Status()).Devices[0].Mode);

        // Enforced: the interval check relaunches the app.
        _ddu.FocusedComponent = HomeComponent;
        _time.Advance(CheckInterval);
        await WaitForAsync(() => _ddu.FocusedComponent == Component);
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task AFiniteLeaseThatExpiredWhileTheDaemonWasDownEndsAtResume()
    {
        var first = await StartAsync();
        await StartModeAsync("1h");
        await first.DisposeAsync();
        _server.Clear();
        _time.Advance(TimeSpan.FromHours(2));

        await StartAsync(); // returns once modes have been resumed

        Assert.Equal([Sleep], _server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Dozing, _ddu.Wakefulness);
        Assert.False((await ModeStatus()).Active);
        Assert.Empty(new StateStore(Paths.StateDir).Load().ActiveModes);
        AssertNoErrorsLogged();
    }

    // ---- (g) permissions ----------------------------------------------------------------------------------------

    [Fact]
    public async Task TheSocketIsOwnerOnlyInAnOwnerOnlyDirectoryAndIsRemovedOnStop()
    {
        var host = await StartAsync();

        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite, File.GetUnixFileMode(Paths.SocketPath));
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute,
            File.GetUnixFileMode(SocketDir));

        await host.DisposeAsync();
        Assert.False(File.Exists(Paths.SocketPath));
    }

    // ---- startup ordering and (j) an unreachable adb server -----------------------------------------------------

    [Fact]
    public async Task ResumeWaitsForTheFirstDeviceListSoAnExpiredLeaseEndsOnAnAttachedDevice()
    {
        SeedState(s => s.ActiveModes.Add(new ActiveMode("ddu", new Lease(_time.GetUtcNow() - TimeSpan.FromMinutes(1)),
            _time.GetUtcNow() - TimeSpan.FromHours(1))));
        _ddu.Wakefulness = FakeWakefulness.Awake;
        var firstList = _server.HoldFirstDeviceList();
        var host = Build();

        var start = host.StartAsync(Bounded);
        await Task.Delay(100, TestContext.Current.CancellationToken);
        Assert.False(start.IsCompleted); // no device list yet, and no (fake) time has passed
        firstList.SetResult();
        await start;

        Assert.Equal([Sleep], _server.Mutations(Serial));
        Assert.Equal(FakeWakefulness.Dozing, _ddu.Wakefulness);
        Assert.DoesNotContain(_logs.Entries, e => e.Level >= LogLevel.Warning);
    }

    [Fact]
    public async Task RequestsDuringStartupWaitUntilPersistedModesAreBackInForce()
    {
        SeedState(s => s.ActiveModes.Add(new ActiveMode("ddu", Lease.Infinite, _time.GetUtcNow())));
        var firstList = _server.HoldFirstDeviceList();
        var host = Build();
        var start = host.StartAsync(Bounded);
        await WaitForAsync(() => File.Exists(Paths.SocketPath)); // the socket is claimed straight away
        _http = UnixHttp.Client(Paths.SocketPath);

        var request = Post("/v1/devices/ddu/actions", """{"action":"sleep"}""");
        // Once the server has the request, give it ample time: it must still be waiting.
        await WaitForAsync(() => _logs.Entries.Any(e => e.Message.Contains("Request starting", StringComparison.Ordinal)));
        await Task.WhenAny(request, Task.Delay(500, TestContext.Current.CancellationToken));
        Assert.False(request.IsCompleted);
        firstList.SetResult();
        await start;

        using var r = await request;
        Assert.Equal(HttpStatusCode.Conflict, r.StatusCode); // the resumed mode owns the device
        Assert.Equal(ErrorCodes.DeviceInMode,
            (await r.Content.ReadFromJsonAsync<ErrorResponse>(LucrehulkJson.Options, Bounded))!.Code);
        Assert.DoesNotContain(Sleep, _server.Mutations(Serial));
    }

    [Fact]
    public async Task StartupWithTheAdbServerDownWarnsResumesAndRecoversWhenItComesUp()
    {
        SeedState(s => s.ActiveModes.Add(new ActiveMode("ddu", Lease.Infinite, _time.GetUtcNow())));
        _fake.Reachable = false;
        var host = Build(Builder(initialListTimeout: TimeSpan.FromSeconds(10)));

        var start = host.StartAsync(Bounded);
        await AdvanceUntilAsync(() => start.IsCompleted);
        await start;
        _http = UnixHttp.Client(Paths.SocketPath);

        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning
            && e.Category == "Lucrehulk.Daemon.DaemonStartup" && e.Message.Contains("device list"));
        var status = await ModeStatus();
        Assert.True(status.Active); // resumed, waiting for its device
        Assert.Equal(DeviceConnection.Offline, status.Devices["ddu"].Connection);
        Assert.Empty(_server.Mutations(Serial));

        _fake.Reachable = true;
        await AdvanceUntilAsync(() => _ddu.FocusedComponent == Component);
        await WaitForAsync(async () => (await ModeStatus()).Devices["ddu"].Satisfied);
        Assert.Equal([Wakeup, AddReverse, Launch], _server.Mutations(Serial));
        AssertNoErrorsLogged();
    }

    // ---- (k) prompt shutdown ------------------------------------------------------------------------------------

    [Fact]
    public async Task AStopRequestedLikeSigtermEndsPromptlyDuringAnInFlightCheckAndKeepsTheMode()
    {
        var host = Build();
        var run = host.RunAsync(Bounded);
        await WaitForAsync(() => File.Exists(Paths.SocketPath));
        _http = UnixHttp.Client(Paths.SocketPath);
        await StartModeAsync("infinite");
        var held = _server.HoldNext(Serial, "dumpsys power");
        _time.Advance(CheckInterval);
        await held.WaitAsync(Bounded); // an interval check is now stuck in device I/O

        var clock = Stopwatch.StartNew();
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication(); // what SIGTERM does
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"stop took {clock.Elapsed}");
        Assert.False(File.Exists(Paths.SocketPath));
        Assert.Equal("ddu", Assert.Single(new StateStore(Paths.StateDir).Load().ActiveModes).Mode);
        Assert.Equal(FakeWakefulness.Awake, _ddu.Wakefulness); // no end actions on shutdown
    }

    [Fact]
    public async Task AStopRequestedWhileStartupWaitsForTheDeviceListEndsPromptlyAndCleanly()
    {
        SeedState(s => s.ActiveModes.Add(new ActiveMode("ddu", Lease.Infinite, _time.GetUtcNow())));
        _server.HoldFirstDeviceList(); // never released; no fake time passes, so startup waits indefinitely
        var host = Build();
        var run = host.RunAsync(TestContext.Current.CancellationToken);
        await WaitForAsync(() => File.Exists(Paths.SocketPath));

        var clock = Stopwatch.StartNew();
        host.Services.GetRequiredService<IHostApplicationLifetime>().StopApplication();
        await run.WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken); // no exception: a clean stop

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"stop took {clock.Elapsed}");
        Assert.False(File.Exists(Paths.SocketPath));
        Assert.Equal("ddu", Assert.Single(new StateStore(Paths.StateDir).Load().ActiveModes).Mode);
        Assert.Empty(_server.Mutations(Serial));    AssertNoErrorsLogged(); // a stop is not a failure to start
    }

    [Fact]
    public async Task DisposingWhileStartupWaitsEndsPromptly()
    {
        _server.HoldFirstDeviceList();
        var host = Build();
        var start = host.StartAsync(TestContext.Current.CancellationToken);
        await WaitForAsync(() => File.Exists(Paths.SocketPath));

        var clock = Stopwatch.StartNew();
        await host.DisposeAsync().AsTask().WaitAsync(TimeSpan.FromSeconds(10), TestContext.Current.CancellationToken);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"dispose took {clock.Elapsed}");
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => start);
        Assert.False(File.Exists(Paths.SocketPath));
    }

    [Fact]
    public async Task StopEndsPromptlyWithAnApiRequestStuckOnTheDevice()
    {
        var host = await StartAsync();
        var held = _server.HoldNext(Serial, "KEYCODE_WAKEUP");
        var request = Post("/v1/devices/ddu/actions", """{"action":"wake"}""");
        await held.WaitAsync(Bounded);

        var clock = Stopwatch.StartNew();
        await host.StopAsync(Bounded);

        Assert.True(clock.Elapsed < TimeSpan.FromSeconds(5), $"stop took {clock.Elapsed}");
        try
        {
            using var r = await request;
            Assert.NotEqual(HttpStatusCode.NoContent, r.StatusCode);
        }
        catch (HttpRequestException)
        {
            // The connection was closed under the request: also fine.
        }
    }

    // ---- another daemon, unreadable state -----------------------------------------------------------------------

    [Fact]
    public async Task ASecondDaemonOnTheSameSocketFailsClearlyAndLeavesTheFirstRunning()
    {
        await StartAsync();
        var second = Build();

        var ex = await Assert.ThrowsAsync<DaemonStartupException>(() => second.StartAsync(Bounded));

        Assert.Equal(DaemonExitCodes.Environment, ex.ExitCode);
        Assert.Contains("already running", ex.Message);
        Assert.Contains(Paths.SocketPath, ex.Message);
        Assert.True(File.Exists(Paths.SocketPath));
        Assert.Single((await Status()).Devices); // the first daemon still answers
    }

    [Fact]
    public async Task AnUnreadableStateFileIsAWarningAndTheDaemonStartsEmpty()
    {
        SeedState(s => s.ActiveModes.Add(new ActiveMode("ddu", Lease.Infinite, _time.GetUtcNow())));
        var file = Path.Combine(Paths.StateDir, "state.json");
        File.SetUnixFileMode(file, UnixFileMode.None);
        if (CanRead(file)) Assert.Skip("running with privileges that ignore file permissions");

        await StartAsync();

        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(file));
        Assert.False((await ModeStatus()).Active);
        Assert.Empty(_server.Mutations(Serial));
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task ACorruptStateFileIsMovedAsideWithAWarningNamingTheAsideFile()
    {
        Directory.CreateDirectory(Paths.StateDir);
        File.WriteAllText(Path.Combine(Paths.StateDir, "state.json"), "{ not json");

        await StartAsync();

        var aside = Assert.Single(Directory.GetFiles(Paths.StateDir, "state.json.corrupt-*"));
        Assert.Contains(_logs.Entries, e => e.Level == LogLevel.Warning && e.Message.Contains(aside));
        Assert.False((await ModeStatus()).Active);
        AssertNoErrorsLogged();
    }

    [Fact]
    public async Task CommandLineArgumentsNeverAddAListenerBesideTheSocket()
    {
        var builder = new DaemonHostBuilder(
            ["--urls=http://127.0.0.1:0", "--http_ports=0", "--Kestrel:Endpoints:Tcp:Url=http://127.0.0.1:0"])
        {
            Paths = Paths,
            AdbServerFactory = _ => _server,
            TimeProvider = _time,
            ConfigureLogging = l => l.AddProvider(_logs),
        };

        var host = await StartAsync(builder);

        var address = Assert.Single(host.ApiAddresses);
        Assert.StartsWith("http://unix:", address);
    }

    private static bool CanRead(string path)
    {
        try
        {
            File.ReadAllBytes(path);
            return true;
        }
        catch (UnauthorizedAccessException)
        {
            return false;
        }
    }
}
