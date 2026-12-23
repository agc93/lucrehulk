using Lucrehulk.Cli.Local;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Testing;

namespace Lucrehulk.Cli.Tests;

/// <summary>
/// The CLI with the <see cref="RoutingClient"/> in front: the daemon first, a local run over a fake adb server only when
/// nothing could have been sent to it.
/// </summary>
public sealed class RoutingTests : IDisposable
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private static readonly string[] WakeArgv = ["input", "keyevent", "KEYCODE_WAKEUP"];

    private readonly FakeAdbServer _adb = new();
    private readonly string _root = Directory.CreateTempSubdirectory("lh-routing").FullName;
    private LucrehulkOptions _options = Configured();
    private int _localCreated;
    private RunContext? _context;

    public void Dispose() => Directory.Delete(_root, recursive: true);

    /// <summary>A config naming <c>tv</c> (serial SER1) and a mode.</summary>
    private static LucrehulkOptions Configured() => new()
    {
        Devices = new() { ["tv"] = new DeviceOptions { Serial = "SER1" } },
        Modes = new() { ["movie"] = new ModeOptions { Devices = ["tv"] } },
    };

    /// <summary>A config directory that fails validation with two key-path errors.</summary>
    private string BrokenConfigDir()
    {
        var dir = Path.Combine(_root, "broken");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "config.toml"), "[devices.a]\ntags = [\"x\"]\n[devices.b]\ntags = [\"y\"]\n");
        return dir;
    }

    private const string BrokenConfigMessage =
        "Invalid configuration (2 errors):\n  devices:a:serial: serial is required\n  devices:b:serial: serial is required";

    /// <summary>Runs the CLI through a routing client; the local client is the real one over the fake adb server.</summary>
    private Task<RunResult> Run(ILucrehulkClient daemon, params string[] args) =>
        Run(daemon, ctx => LocalClientFactory.Create(ctx, _options, _ => _adb), args);

    private Task<RunResult> Run(ILucrehulkClient daemon, Func<RunContext, LocalLucrehulkClient> local, params string[] args) =>
        Cli.RunAsync(ctx =>
        {
            _context = ctx;
            return new RoutingClient(daemon, () =>
            {
                _localCreated++;
                return local(ctx);
            }, ctx);
        }, args);

    /// <summary>A daemon whose socket does not exist: connecting fails, so nothing is sent.</summary>
    private static SocketLucrehulkClient NoSocket() => new(StubServer.TempPath());

    /// <summary>A daemon whose socket path cannot be resolved, as the production composition sees it.</summary>
    private static LazyClient NoRuntimeDir() => new(() => throw new XdgRuntimeDirUnsetException());

    private static ILucrehulkClient NoDaemon(string kind) => kind == "connect" ? NoSocket() : NoRuntimeDir();

    private static string Note(string command) => $"lucrehulk: daemon not running; ran '{command}' directly" + Environment.NewLine;

    public static TheoryData<string> EveryCommand =>
    [
        "devices", "status", "wake tv", "sleep tv", "home tv", "close tv com.simhub.client --now", "key tv K", "launch tv --component a/.B",
        "recheck tv", "mode start movie --infinite", "mode stop movie", "mode action movie dim",
    ];

    [Theory]
    [MemberData(nameof(EveryCommand))]
    public async Task WhenTheDaemonAnswersTheLocalClientAndTheConfigAreNeverTouched(string command)
    {
        var daemon = new FakeClient();
        var broken = BrokenConfigDir();

        var r = await Run(daemon, ctx => LocalClientFactory.Create(ctx, ConfigLoader.LoadValidated(broken)), command.Split(' '));

        Assert.Equal(0, r.Exit);
        Assert.Single(daemon.Calls);
        Assert.Equal(0, _localCreated);
        Assert.False(_context!.RanWithoutDaemon);
        Assert.Equal("", r.Err);
    }

    [Fact]
    public async Task AConfiguredSerialIsSentToTheDaemonAsGiven()
    {
        var daemon = new FakeClient();

        var r = await Run(daemon, "wake", "SER1");

        Assert.Equal(0, r.Exit);
        Assert.Equal(["action SER1"], daemon.Calls);
        Assert.Equal(0, _localCreated);
        Assert.Equal("Woke SER1." + Environment.NewLine, r.Out);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("runtime-dir")]
    public async Task WithNoDaemonDevicesRunsLocallyAndNotesIt(string kind)
    {
        _adb.AddDevice("SER1");
        _adb.AddDevice("SER9");

        var r = await Run(NoDaemon(kind), "devices");

        Assert.Equal(0, r.Exit);
        Assert.Equal(1, _localCreated);
        Assert.Contains("tv", r.Out);
        Assert.Contains("SER9", r.Out);
        Assert.True(_context!.RanWithoutDaemon);
        Assert.Equal(Note("devices"), r.Err);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("runtime-dir")]
    public async Task WithNoDaemonStatusRunsLocallyAndNotesIt(string kind)
    {
        _adb.AddDevice("SER1");

        var r = await Run(NoDaemon(kind), "status");

        Assert.Equal(0, r.Exit);
        Assert.Equal(1, _localCreated);
        Assert.Contains("movie", r.Out);
        Assert.Contains("inactive", r.Out);
        Assert.Equal(Note("status"), r.Err);
    }

    [Theory]
    [InlineData("connect")]
    [InlineData("runtime-dir")]
    public async Task WithNoDaemonAnActionRunsLocallyAndNotesIt(string kind)
    {
        var tv = _adb.AddDevice("SER1");

        var r = await Run(NoDaemon(kind), "wake", "tv");

        Assert.Equal(0, r.Exit);
        Assert.Equal([WakeArgv], tv.ShellCalls);
        Assert.Equal("Woke tv." + Environment.NewLine, r.Out);
        Assert.True(_context!.RanWithoutDaemon);
        Assert.Equal(Note("wake tv"), r.Err);
    }

    [Theory]
    [InlineData("home tv", "Took tv to the home screen.", "input keyevent KEYCODE_HOME")]
    [InlineData("close tv com.simhub.client --now", "Closed com.simhub.client on tv.", "am force-stop com.simhub.client")]
    public async Task WithNoDaemonHomeAndCloseRunLocally(string command, string message, string sent)
    {
        var tv = _adb.AddDevice("SER1");

        var r = await Run(NoDaemon("connect"), command.Split(' '));

        Assert.Equal(0, r.Exit);
        // The commands that change the device (the others only read it): home presses HOME, close --now force-stops.
        Assert.Equal([sent], tv.ShellCalls.Where(c => c[0] is "input" or "am").Select(c => string.Join(' ', c)));
        Assert.Equal(message + Environment.NewLine, r.Out);
        Assert.True(_context!.RanWithoutDaemon);
        Assert.Equal(Note(command.Split(' ')[0] + " tv"), r.Err);
    }

    [Fact]
    public async Task WithNoDaemonAndNoConfigOnlyTheResultIsPrinted()
    {
        _options = new LucrehulkOptions();
        var other = _adb.AddDevice("SER9");

        var devices = await Run(NoSocket(), "devices");
        var wake = await Run(NoSocket(), "wake", "SER9");

        Assert.Equal(0, devices.Exit);
        Assert.Contains("SER9", devices.Out);
        Assert.Equal("", devices.Err);
        Assert.Equal(0, wake.Exit);
        Assert.Equal("Woke SER9." + Environment.NewLine, wake.Out);
        Assert.Equal("", wake.Err);
        Assert.Equal([WakeArgv], other.ShellCalls);
    }

    [Theory]
    [InlineData("drop", "devices")]
    [InlineData("drop", "status")]
    [InlineData("drop", "wake tv")]
    [InlineData("timeout", "devices")]
    [InlineData("timeout", "status")]
    [InlineData("timeout", "wake tv")]
    public async Task ADaemonThatAcceptedTheConnectionAndThenFailedIsExit2AndNeverALocalRun(string failure, string command)
    {
        var tv = _adb.AddDevice("SER1");
        using var server = new StubServer((_, _, _) => failure == "drop"
            ? new StubServer.Reply(200, Drop: true)
            : new StubServer.Reply(200, "[]", Delay: TimeSpan.FromSeconds(10)));
        using var daemon = new SocketLucrehulkClient(server.Path, requestTimeout: TimeSpan.FromMilliseconds(300));

        var r = await Run(daemon, command.Split(' '));

        Assert.Equal(2, r.Exit);
        // HttpClient itself retries a GET on a dropped connection (a read, harmless); the action is never resent.
        if (command.StartsWith("wake")) Assert.Single(server.Requests);
        else Assert.NotEmpty(server.Requests);
        Assert.Equal(0, _localCreated);
        Assert.Empty(tv.ShellCalls);
        Assert.DoesNotContain("directly", r.Err);
    }

    [Theory]
    [InlineData("devices")]
    [InlineData("status")]
    public async Task ADaemonThatVanishesAfterReceivingAReadIsExit2AndNeverALocalRun(string command)
    {
        // HttpClient resends the read on a new connection, which fails: the first one still reached the daemon.
        _adb.AddDevice("SER1");
        StubServer? server = null;
        server = new StubServer((_, _, _) =>
        {
            server!.Dispose();
            return new StubServer.Reply(200, Drop: true);
        });
        using var daemon = new SocketLucrehulkClient(server.Path);

        var r = await Run(daemon, command);

        Assert.Equal(2, r.Exit);
        Assert.Contains("may or may not have run", r.Err);
        Assert.Single(server.Requests);
        Assert.Equal(0, _localCreated);
    }

    [Theory]
    [InlineData("unavailable", 2)]
    [InlineData(ErrorCodes.DaemonUnavailable, 2)]
    [InlineData(ErrorCodes.DeviceInMode, 3)]
    [InlineData(ErrorCodes.DeviceUnavailable, 1)]
    [InlineData("unexpected", 1)]
    public async Task AnyOtherDaemonFailurePropagatesWithoutALocalRun(string failure, int exit)
    {
        Exception error = failure switch
        {
            "unavailable" => new DaemonUnavailableException("The daemon closed the connection."),
            "unexpected" => new InvalidOperationException("kaboom"),
            _ => new LucrehulkApiException(failure, $"the daemon says {failure}"),
        };
        var tv = _adb.AddDevice("SER1");
        var daemon = new FakeClient { Fail = () => error };

        var r = await Run(daemon, "wake", "tv");

        Assert.Equal(exit, r.Exit);
        Assert.Contains(error.Message, r.Err);
        Assert.Equal(0, _localCreated);
        Assert.Empty(tv.ShellCalls);
    }

    private static FakeClient UnknownToTheDaemon(string device) =>
        new() { Fail = () => new LucrehulkApiException(ErrorCodes.UnknownDevice, $"Unknown device '{device}'.") };

    [Fact]
    public async Task AConnectedUnconfiguredSerialTheDaemonDoesNotKnowRunsLocally()
    {
        var tv = _adb.AddDevice("SER1");
        var other = _adb.AddDevice("SER9");
        var daemon = UnknownToTheDaemon("SER9");

        var r = await Run(daemon, "wake", "SER9");

        Assert.Equal(0, r.Exit);
        Assert.Equal(["action SER9"], daemon.Calls);
        Assert.Equal([WakeArgv], other.ShellCalls);
        Assert.Empty(tv.ShellCalls);
        Assert.Equal("Woke SER9." + Environment.NewLine, r.Out);
        // The daemon is running (it answered): not a run without the daemon, so the note, which says it is not, is left out.
        Assert.False(_context!.RanWithoutDaemon);
        Assert.Equal("", r.Err);
    }

    [Theory]
    [InlineData("tv")]
    [InlineData("SER1")]
    public async Task AConfiguredDeviceTheDaemonDoesNotKnowIsTheDaemonsErrorAndNeverALocalRun(string device)
    {
        // The daemon and this CLI read different configs: the daemon's ownership rules must not be bypassed. Decided
        // from the config alone: an unreachable adb server does not replace the daemon's error.
        var tv = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        var daemon = UnknownToTheDaemon(device);

        var r = await Run(daemon, "wake", device);

        Assert.Equal(4, r.Exit);
        Assert.Equal($"Unknown device '{device}'." + Environment.NewLine, r.Err);
        Assert.Empty(tv.ShellCalls);
        Assert.False(_context!.RanWithoutDaemon);
    }

    [Theory]
    [InlineData("x;y")]
    [InlineData("SER404")]
    [InlineData("kitchen")]
    public async Task AnArgumentThatIsNeitherConfiguredNorConnectedIsUnknownWithTheExtendedMessage(string device)
    {
        var tv = _adb.AddDevice("SER1");

        var r = await Run(UnknownToTheDaemon(device), "wake", device);

        Assert.Equal(4, r.Exit);
        Assert.Equal($"Unknown device '{device}' (not a configured name or a connected serial)" + Environment.NewLine, r.Err);
        Assert.Empty(tv.ShellCalls);
        Assert.False(_context!.RanWithoutDaemon);
    }

    [Fact]
    public async Task WithWaitASerialTheDaemonDoesNotKnowIsWaitedForUntilAdbListsIt()
    {
        var daemon = UnknownToTheDaemon("SER9");
        FakeDevice? other = null;
        var adding = Task.Run(async () =>
        {
            await Task.Delay(400, Ct);
            other = _adb.AddDevice("SER9");
        }, Ct);

        var r = await Run(daemon, "wake", "SER9", "--wait", "10s");
        await adding;

        Assert.Equal(0, r.Exit);
        Assert.NotNull(other);
        Assert.Equal([WakeArgv], other.ShellCalls);
    }

    [Fact]
    public async Task AnActionThatFallsBackForNoDaemonIsNotResolvedAgainOnUnknownDevice()
    {
        // The local client's own unknown_device is the answer: it is not taken for the daemon's.
        var r = await Run(NoSocket(), "wake", "kitchen");

        Assert.Equal(4, r.Exit);
        Assert.Equal("Unknown device 'kitchen' (not a configured name or a connected serial)" + Environment.NewLine, r.Err);
        Assert.Equal(1, _localCreated);
        Assert.False(_context!.RanWithoutDaemon);
    }

    [Theory]
    [InlineData("connect", "recheck tv")]
    [InlineData("connect", "mode start movie --infinite")]
    [InlineData("connect", "mode stop movie")]
    [InlineData("connect", "mode action movie dim")]
    [InlineData("runtime-dir", "recheck tv")]
    [InlineData("runtime-dir", "mode start movie --infinite")]
    [InlineData("runtime-dir", "mode stop movie")]
    [InlineData("runtime-dir", "mode action movie dim")]
    public async Task ModeCommandsAndRecheckNeverRunLocally(string kind, string command)
    {
        _adb.AddDevice("SER1");

        var r = await Run(NoDaemon(kind), command.Split(' '));

        Assert.Equal(2, r.Exit);
        Assert.Contains(kind == "connect" ? "not running" : "XDG_RUNTIME_DIR", r.Err);
        Assert.Equal(0, _localCreated);
    }

    [Theory]
    [InlineData("recheck tv")]
    [InlineData("mode stop movie")]
    public async Task WaitStillWaitsForTheDaemonSocketForModeCommandsAndRecheck(string command)
    {
        var path = StubServer.TempPath();
        var daemon = new LazyClient(() => new SocketLucrehulkClient(path));
        StubServer? server = null;
        var starter = Task.Run(async () =>
        {
            await Task.Delay(600, Ct);
            server = new StubServer((_, _, _) => new StubServer.Reply(204), path);
        }, Ct);
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var r = await Run(daemon, [.. command.Split(' '), "--wait", "10s"]);
        await starter;
        server!.Dispose();
        daemon.Dispose();

        Assert.Equal(0, r.Exit);
        Assert.InRange(sw.Elapsed, TimeSpan.FromMilliseconds(500), TimeSpan.FromSeconds(8));
        Assert.Single(server.Requests);
        Assert.Equal(0, _localCreated);
    }

    [Fact]
    public async Task WaitOnWakeWithNoDaemonRunsLocallyAtOnce()
    {
        var tv = _adb.AddDevice("SER1");
        var daemon = new FakeClient { Fail = () => new DaemonConnectException("no socket") };
        var sw = System.Diagnostics.Stopwatch.StartNew();

        var r = await Run(daemon, "wake", "tv", "--wait", "10s");

        Assert.Equal(0, r.Exit);
        Assert.Single(daemon.Calls);
        Assert.Equal([WakeArgv], tv.ShellCalls);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(5), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task ABrokenConfigInALocalRunIsExit1WithTheKeyPathLines()
    {
        var broken = BrokenConfigDir();

        var r = await Run(NoSocket(), ctx => LocalClientFactory.Create(ctx, ConfigLoader.LoadValidated(broken)), "wake", "tv");

        Assert.Equal(1, r.Exit);
        Assert.Equal(BrokenConfigMessage + Environment.NewLine, r.Err);
        Assert.Equal(1, _localCreated);
    }

    [Fact]
    public async Task ABrokenConfigIsAlsoReportedWhenTheDaemonDoesNotKnowTheDevice()
    {
        var broken = BrokenConfigDir();

        var r = await Run(UnknownToTheDaemon("SER9"), ctx => LocalClientFactory.Create(ctx, ConfigLoader.LoadValidated(broken)),
            "wake", "SER9");

        Assert.Equal(1, r.Exit);
        Assert.Equal(BrokenConfigMessage + Environment.NewLine, r.Err);
    }
}

/// <summary>
/// The production composition reads the user's config from the XDG location; a broken one fails before any adb client
/// exists. These tests point the XDG variables at temporary places, so they run alone.
/// </summary>
[Collection(ConfigHomeCollection.Name)]
public sealed class LocalClientFactoryTests : IDisposable
{
    private readonly string _root = Directory.CreateTempSubdirectory("lh-factory").FullName;
    private readonly string? _savedConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    private readonly string? _savedRuntimeDir = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _savedConfigHome);
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", _savedRuntimeDir);
        Directory.Delete(_root, recursive: true);
    }

    /// <summary>Points XDG_CONFIG_HOME at a temporary config holding <paramref name="toml"/>.</summary>
    private void UseConfig(string toml)
    {
        var dir = Path.Combine(_root, "lucrehulk");
        Directory.CreateDirectory(dir);
        File.WriteAllText(Path.Combine(dir, "config.toml"), toml);
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _root);
        Assert.Equal(dir, new LucrehulkPaths().ConfigDir);
    }

    [Fact]
    public void ABrokenConfigIsAConfigExceptionWithTheKeyPathLines()
    {
        UseConfig("[devices.a]\ntags = [\"x\"]\n");

        var ex = Assert.Throws<ConfigException>(() => LocalClientFactory.Create(new RunContext(new CliOutput(
            Spectre.Console.AnsiConsole.Create(new Spectre.Console.AnsiConsoleSettings()), new StringWriter()))));

        Assert.Equal("Invalid configuration (1 error): devices:a:serial: serial is required", ex.Message);
    }

    [Fact]
    public async Task TheProductionCompositionWithNoDaemonReportsABrokenConfigAndNeverReachesAdb()
    {
        // No client given: the CLI's own routing. The unset runtime dir means no daemon; the broken config fails the
        // local client's creation, before any adb client is built.
        UseConfig("[devices.a]\ntags = [\"x\"]\n[devices.b]\ntags = [\"y\"]\n");
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "");

        var r = await Cli.RunAsync((ILucrehulkClient)null!, "devices");

        Assert.Equal(1, r.Exit);
        Assert.Equal(
            "Invalid configuration (2 errors):\n  devices:a:serial: serial is required\n  devices:b:serial: serial is required"
            + Environment.NewLine, r.Err);
        Assert.Equal("", r.Out);
    }
}

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class ConfigHomeCollection
{
    public const string Name = "XDG_CONFIG_HOME";
}
