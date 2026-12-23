using Lucrehulk.Adb;
using Lucrehulk.Cli.Local;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Ops;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;
using Spectre.Console;

namespace Lucrehulk.Cli.Tests;

public sealed class LocalClientTests
{
    private static CancellationToken Ct => TestContext.Current.CancellationToken;

    private readonly FakeAdbServer _adb = new();
    private readonly RecordingServer _server;
    private readonly FakeTimeProvider _time = new();
    private readonly FakeRunner _runner = new();
    private readonly StringWriter _err = new();
    private readonly RunContext _context;

    public LocalClientTests()
    {
        _server = new RecordingServer(_adb);
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(new StringWriter()),
            Interactive = InteractionSupport.No,
        });
        _context = new RunContext(new CliOutput(console, _err));
    }

    /// <summary>Records what reaches the adb server: device lists and the devices commands are sent to.</summary>
    private sealed class RecordingServer(FakeAdbServer inner) : IAdbServer
    {
        public int Probes { get; private set; }
        public int Lists { get; private set; }
        public List<string> Devices { get; } = [];

        public Task<bool> IsReachableAsync(CancellationToken ct)
        {
            Probes++;
            return inner.IsReachableAsync(ct);
        }

        /// <summary>Lists that failed because the server did not answer.</summary>
        public int FailedLists { get; private set; }

        public async Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct)
        {
            Lists++;
            try
            {
                return await inner.ListDevicesAsync(ct);
            }
            catch (System.Net.Sockets.SocketException)
            {
                FailedLists++;
                throw;
            }
        }

        public IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct) =>
            inner.TrackDevicesAsync(ct);

        public IAdbDevice GetDevice(string serial)
        {
            Devices.Add(serial);
            return inner.GetDevice(serial);
        }
    }

    private sealed class FakeRunner : IProcessRunner
    {
        public Func<IReadOnlyList<string>, int> OnRun { get; set; } = _ => 0;
        public List<IReadOnlyList<string>> Runs { get; } = [];

        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
        {
            Runs.Add(argv);
            return Task.FromResult(OnRun(argv));
        }
    }

    private static LucrehulkOptions Configured(string[]? startCommand = null) => new()
    {
        Adb = new AdbOptions { StartCommand = startCommand },
        Devices = new()
        {
            ["tablet"] = new DeviceOptions { Serial = "SER1" },
            ["phone"] = new DeviceOptions { Serial = "SER2" },
        },
        Modes = new()
        {
            ["night"] = new ModeOptions { Devices = ["tablet"] },
            ["day"] = new ModeOptions { Devices = ["phone"] },
        },
    };

    private LocalLucrehulkClient Client(LucrehulkOptions? options = null)
    {
        options ??= Configured();
        var connector = new AdbServerConnector(_server, options.Adb, _runner, _time, _context.Progress);
        return new LocalLucrehulkClient(options, _server, connector, new DeviceOps(), _context, _time);
    }

    private static AdHocActionRequest Wake(bool force = false) => new("wake", null, null, force);

    private static string[] Argv(params string[] a) => a;

    private static readonly string[] WakeArgv = ["input", "keyevent", "KEYCODE_WAKEUP"];

    /// <summary>Advances the fake clock in poll steps until <paramref name="task"/> ends.</summary>
    private async Task Drive(Task task, Action? onTick = null)
    {
        for (var i = 0; i < 400 && !task.IsCompleted; i++)
        {
            _time.Advance(TimeSpan.FromMilliseconds(250));
            onTick?.Invoke();
            await Task.WhenAny(task, Task.Delay(10, Ct));
        }
        await task;
    }

    private IEnumerable<IReadOnlyList<string>> AllShellCalls(params FakeDevice[] devices) =>
        devices.SelectMany(d => d.ShellCalls);

    [Fact]
    public async Task ANameWakesTheDeviceWithItsSerial()
    {
        var tablet = _adb.AddDevice("SER1");
        var phone = _adb.AddDevice("SER2");

        await Client().RunActionAsync("tablet", Wake(), Ct);

        Assert.Equal([WakeArgv], tablet.ShellCalls);
        Assert.Empty(phone.ShellCalls);
        Assert.Equal(["SER1"], _server.Devices);
    }

    [Fact]
    public async Task AConfiguredSerialResolvesAndRuns()
    {
        var tablet = _adb.AddDevice("SER1");

        await Client().RunActionAsync("SER1", Wake(), Ct);

        Assert.Equal([WakeArgv], tablet.ShellCalls);
    }

    [Fact]
    public async Task AConnectedUnconfiguredSerialResolvesAndRuns()
    {
        var other = _adb.AddDevice("SER9");

        await Client().RunActionAsync("SER9", new AdHocActionRequest("key", "KEYCODE_HOME", null, false), Ct);

        Assert.Equal([Argv("input", "keyevent", "KEYCODE_HOME")], other.ShellCalls);
    }

    [Fact]
    public async Task ForceIsAcceptedAndIgnored()
    {
        var tablet = _adb.AddDevice("SER1");

        await Client().RunActionAsync("tablet", Wake(force: true), Ct);

        Assert.Equal([WakeArgv], tablet.ShellCalls);
    }

    [Theory]
    [InlineData("x;y")]
    [InlineData("SER404")]
    [InlineData("kitchen")]
    public async Task AnArgumentThatIsNeitherConfiguredNorListedIsUnknownAndNeverSentToAdb(string argument)
    {
        var tablet = _adb.AddDevice("SER1");
        var other = _adb.AddDevice("SER9");

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().RunActionAsync(argument, Wake(), Ct));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal($"Unknown device '{argument}' (not a configured name or a connected serial)", ex.Message);
        Assert.Empty(AllShellCalls(tablet, other));
        Assert.Empty(_server.Devices);
        Assert.False(_context.ConfigDefined);
    }

    [Theory]
    [InlineData("tablet", DeviceConnection.Offline)]
    [InlineData("tablet", DeviceConnection.Unauthorized)]
    [InlineData("SER1", DeviceConnection.Unauthorized)]
    public async Task ADeviceThatIsNotOnlineIsUnavailableAndGetsNoCommand(string argument, DeviceConnection connection)
    {
        var tablet = _adb.AddDevice("SER1", connection);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().RunActionAsync(argument, Wake(), Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal($"Device '{argument}' is not online.", ex.Message);
        Assert.Empty(tablet.ShellCalls);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task AConnectedUnconfiguredDeviceThatIsNotOnlineIsUnavailable()
    {
        var other = _adb.AddDevice("SER9", DeviceConnection.Unauthorized);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().RunActionAsync("SER9", Wake(), Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Empty(other.ShellCalls);
    }

    [Fact]
    public async Task AConfiguredDeviceAdbDoesNotListIsUnavailable()
    {
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().RunActionAsync("tablet", Wake(), Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task WithoutWaitTheDeviceIsLookedAtOnce()
    {
        _adb.AddDevice("SER1", DeviceConnection.Offline);

        // Ends without the fake clock moving: no wait means no polling.
        var task = Client().RunActionAsync("tablet", Wake(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        Assert.Equal(ErrorCodes.DeviceUnavailable, (await Assert.ThrowsAsync<LucrehulkApiException>(() => task)).Code);
        Assert.Equal(1, _server.Lists);
    }

    [Fact]
    public async Task WithWaitTheCommandRunsOnceTheDeviceComesOnline()
    {
        var tablet = _adb.AddDevice("SER1", DeviceConnection.Offline);
        _context.Wait = TimeSpan.FromSeconds(10);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("tablet", Wake(), Ct);
        await Drive(task, () =>
        {
            if (_time.GetUtcNow() - start >= TimeSpan.FromSeconds(1))
                _adb.SetConnection("SER1", DeviceConnection.Online);
        });

        Assert.Equal([WakeArgv], tablet.ShellCalls);
        Assert.True(_time.GetUtcNow() - start < TimeSpan.FromSeconds(10));
        Assert.True(_server.Lists > 1);
    }

    [Fact]
    public async Task WithWaitADeviceThatNeverComesOnlineIsUnavailableAfterTheWait()
    {
        var tablet = _adb.AddDevice("SER1", DeviceConnection.Unauthorized);
        _context.Wait = TimeSpan.FromSeconds(2);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("tablet", Wake(), Ct);
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Drive(task));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        var elapsed = _time.GetUtcNow() - start;
        Assert.True(elapsed >= TimeSpan.FromSeconds(2), $"gave up after {elapsed}");
        Assert.True(elapsed < TimeSpan.FromSeconds(2) + 2 * TimeSpan.FromMilliseconds(250), $"gave up after {elapsed}");
        Assert.Empty(tablet.ShellCalls);
    }

    [Fact]
    public async Task CancellingDuringTheWaitStopsItAndSendsNothing()
    {
        var tablet = _adb.AddDevice("SER1", DeviceConnection.Offline);
        _context.Wait = TimeSpan.FromSeconds(10);
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(Ct);

        var task = Client().RunActionAsync("tablet", Wake(), cts.Token);
        _time.Advance(TimeSpan.FromMilliseconds(250)); // into the wait
        await cts.CancelAsync();

        // The fake clock does not move again: only the token can end the wait.
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => task.WaitAsync(TimeSpan.FromSeconds(10), Ct));
        _adb.SetConnection("SER1", DeviceConnection.Online);
        Assert.Empty(tablet.ShellCalls);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task WithWaitASerialAdbListsOnlyLaterIsWaitedForAndThenRuns()
    {
        _context.Wait = TimeSpan.FromSeconds(10);
        var start = _time.GetUtcNow();
        FakeDevice? other = null;

        var task = Client(new LucrehulkOptions()).RunActionAsync("SER9", Wake(), Ct);
        await Drive(task, () =>
        {
            if (other is null && _time.GetUtcNow() - start >= TimeSpan.FromSeconds(1)) other = _adb.AddDevice("SER9");
        });

        Assert.NotNull(other);
        Assert.Equal([WakeArgv], other.ShellCalls);
        Assert.Equal(["SER9"], _server.Devices);
    }

    [Fact]
    public async Task WithoutWaitASerialAdbDoesNotListYetIsUnknownAtOnce()
    {
        var task = Client(new LucrehulkOptions()).RunActionAsync("SER9", Wake(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => task);

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal(1, _server.Lists);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task WithWaitAnArgumentThatNeverResolvesIsUnknownAfterTheWaitAndNeverSentToAdb()
    {
        var tablet = _adb.AddDevice("SER1");
        _context.Wait = TimeSpan.FromSeconds(2);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("x;y", Wake(), Ct);
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Drive(task));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.True(_time.GetUtcNow() - start >= TimeSpan.FromSeconds(2));
        Assert.True(_server.Lists > 1);
        Assert.Empty(tablet.ShellCalls);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task AnUnreachableAdbServerWithoutAStartCommandIsAnErrorNamingTheReason()
    {
        _adb.AddDevice("SER1");
        _adb.Reachable = false;

        // Without --wait it fails at once: the fake clock never moves.
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client().RunActionAsync("tablet", Wake(), Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal("The adb server cannot be reached: nothing answers at 127.0.0.1:5037 and no adb.start_command is configured",
            ex.Message);
        Assert.Empty(_runner.Runs);
        Assert.Equal(0, _server.Lists);
    }

    [Fact]
    public async Task WithWaitAnAdbServerThatIsNotUpYetIsWaitedForAndThenTheCommandRuns()
    {
        // A login script racing the unit that runs adb: no start command, the server answers a second later.
        var tablet = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _context.Wait = TimeSpan.FromSeconds(5);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("tablet", Wake(), Ct);
        await Drive(task, () =>
        {
            if (_time.GetUtcNow() - start >= TimeSpan.FromSeconds(1)) _adb.Reachable = true;
        });

        Assert.Equal([WakeArgv], tablet.ShellCalls);
        Assert.Equal(["SER1"], _server.Devices);
        Assert.True(_server.FailedLists > 0);
        Assert.Empty(_runner.Runs);
        Assert.True(_time.GetUtcNow() - start < TimeSpan.FromSeconds(5));
    }

    [Fact]
    public async Task WithWaitAnAdbServerThatNeverAnswersIsUnreachableAfterTheWait()
    {
        var tablet = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _context.Wait = TimeSpan.FromSeconds(2);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("tablet", Wake(), Ct);
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Drive(task));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal("The adb server cannot be reached: nothing answers at 127.0.0.1:5037 and no adb.start_command is configured",
            ex.Message);
        var elapsed = _time.GetUtcNow() - start;
        Assert.True(elapsed >= TimeSpan.FromSeconds(2), $"gave up after {elapsed}");
        Assert.True(elapsed < TimeSpan.FromSeconds(2) + 2 * TimeSpan.FromMilliseconds(250), $"gave up after {elapsed}");
        Assert.True(_server.FailedLists > 1);
        Assert.Empty(_server.Devices);
        Assert.Empty(tablet.ShellCalls);
        Assert.False(_context.ConfigDefined);
    }

    [Fact]
    public async Task WithWaitAnAdbRestartDuringTheWaitDoesNotEndIt()
    {
        var tablet = _adb.AddDevice("SER1", DeviceConnection.Offline);
        _context.Wait = TimeSpan.FromSeconds(5);
        var start = _time.GetUtcNow();

        var task = Client().RunActionAsync("tablet", Wake(), Ct);
        await Drive(task, () =>
        {
            var elapsed = _time.GetUtcNow() - start;
            if (elapsed >= TimeSpan.FromMilliseconds(500) && elapsed < TimeSpan.FromMilliseconds(1500)) _adb.Reachable = false;
            else if (elapsed >= TimeSpan.FromMilliseconds(1500))
            {
                _adb.Reachable = true;
                _adb.SetConnection("SER1", DeviceConnection.Online);
            }
        });

        Assert.Equal([WakeArgv], tablet.ShellCalls);
        Assert.True(_server.FailedLists > 0);
        Assert.Empty(_runner.Runs);
    }

    [Fact]
    public async Task WithWaitAFailingStartCommandRunsOnceAndTheWaitGoesOn()
    {
        var tablet = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _runner.OnRun = _ => 1;
        _context.Wait = TimeSpan.FromSeconds(5);
        var start = _time.GetUtcNow();

        var task = Client(Configured(["adb", "start-server"])).RunActionAsync("tablet", Wake(), Ct);
        await Drive(task, () =>
        {
            if (_time.GetUtcNow() - start >= TimeSpan.FromSeconds(1)) _adb.Reachable = true;
        });

        Assert.Single(_runner.Runs);
        Assert.Equal([WakeArgv], tablet.ShellCalls);
    }

    [Fact]
    public async Task WithWaitAStartCommandFailureIsTheReasonGivenAfterTheWait()
    {
        _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _runner.OnRun = _ => 1;
        _context.Wait = TimeSpan.FromSeconds(2);
        var start = _time.GetUtcNow();

        var task = Client(Configured(["adb", "start-server"])).RunActionAsync("tablet", Wake(), Ct);
        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() => Drive(task));

        Assert.Equal("The adb server cannot be reached: start_command failed (exit code 1)", ex.Message);
        Assert.True(_time.GetUtcNow() - start >= TimeSpan.FromSeconds(2));
        Assert.Single(_runner.Runs);
        Assert.Empty(_server.Devices);
    }

    [Fact]
    public async Task TheListingsDoNotWaitForTheAdbServer()
    {
        _adb.Reachable = false;
        _context.Wait = TimeSpan.FromSeconds(5);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client().GetDevicesAsync(Ct).WaitAsync(TimeSpan.FromSeconds(10), Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, ex.Code);
        Assert.Equal(0, _server.Lists);
    }

    [Fact]
    public async Task AnUnreachableAdbServerAlsoFailsTheListings()
    {
        _adb.Reachable = false;

        var devices = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().GetDevicesAsync(Ct));
        var status = await Assert.ThrowsAsync<LucrehulkApiException>(() => Client().GetStatusAsync(Ct));

        Assert.Equal(ErrorCodes.DeviceUnavailable, devices.Code);
        Assert.Equal(ErrorCodes.DeviceUnavailable, status.Code);
        Assert.False(_context.ConfigDefined);
    }

    [Fact]
    public async Task AStartCommandStartsTheServerWithProgressAndTheRunProceeds()
    {
        var tablet = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _runner.OnRun = _ =>
        {
            _adb.Reachable = true;
            return 0;
        };

        var task = Client(Configured(["adb", "start-server"])).RunActionAsync("tablet", Wake(), Ct);
        await Drive(task);

        Assert.Equal(
            "* adb server not running; starting it: adb start-server" + Environment.NewLine + "* adb server started" + Environment.NewLine,
            _err.ToString());
        Assert.Single(_runner.Runs);
        Assert.Equal([WakeArgv], tablet.ShellCalls);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task AStartCommandThatKeepsRunningIsAWarningThatQuietDoesNotHide(bool quiet)
    {
        var tablet = _adb.AddDevice("SER1");
        _adb.Reachable = false;
        _runner.OnRun = _ =>
        {
            _adb.Reachable = true;
            return ProcessRunner.StillRunning;
        };
        _context.Quiet = quiet;
        const string warning = "warning: start_command did not exit within 30s; it must start the server in the background "
            + "(e.g. `adb start-server`), not run it";

        var task = Client(Configured(["adb", "nodaemon", "server"])).RunActionAsync("tablet", Wake(), Ct);
        await Drive(task);

        var progress = quiet
            ? ""
            : "* adb server not running; starting it: adb nodaemon server" + Environment.NewLine
              + "* adb server started" + Environment.NewLine;
        Assert.Equal(progress + warning + Environment.NewLine, _err.ToString());
        Assert.Equal([WakeArgv], tablet.ShellCalls);
    }

    [Fact]
    public async Task AServerThatIsAlreadyUpGivesNoWarning()
    {
        _adb.AddDevice("SER1");

        await Client(Configured(["adb", "start-server"])).RunActionAsync("tablet", Wake(), Ct);

        Assert.Equal("", _err.ToString());
    }

    [Theory]
    [InlineData("key", "KEYCODE_X; id", null, null)]
    [InlineData("launch", null, "-S", null)]
    [InlineData("reboot", null, null, null)]
    [InlineData("close", null, null, "a;id")]
    [InlineData("close", null, null, "com.android.systemui")]
    public async Task AnInvalidRequestIsABadRequestAndNothingIsSent(string action, string? key, string? component, string? package)
    {
        var tablet = _adb.AddDevice("SER1");
        var launch = component is null ? null : new LaunchRequest(component, null, null, null, false);

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client().RunActionAsync("tablet", new AdHocActionRequest(action, key, launch, false, package), Ct));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Empty(tablet.ShellCalls);
        Assert.Empty(_server.Devices);
        Assert.Equal(0, _server.Lists);
    }

    [Fact]
    public async Task AnInvalidRequestIsRejectedBeforeAdbIsStarted()
    {
        _adb.Reachable = false;

        var ex = await Assert.ThrowsAsync<LucrehulkApiException>(() =>
            Client(Configured(["adb", "start-server"]))
                .RunActionAsync("tablet", new AdHocActionRequest("key", "-x", null, false), Ct));

        Assert.Equal(ErrorCodes.BadRequest, ex.Code);
        Assert.Empty(_runner.Runs);
        Assert.Equal("", _err.ToString());
    }

    [Fact]
    public async Task DevicesListsTheConfiguredDevicesThenTheConnectedUnconfiguredOnes()
    {
        _adb.AddDevice("SER9", DeviceConnection.Unauthorized);
        _adb.AddDevice("SER1");
        _adb.AddDevice("SER8");

        var devices = await Client().GetDevicesAsync(Ct);

        Assert.Equal(
        [
            new DeviceInfo("phone", "SER2", DeviceConnection.Offline, null),
            new DeviceInfo("tablet", "SER1", DeviceConnection.Online, null),
            new DeviceInfo("-", "SER8", DeviceConnection.Online, null),
            new DeviceInfo("-", "SER9", DeviceConnection.Unauthorized, null),
        ], devices);
    }

    [Fact]
    public async Task StatusListsTheDevicesAndEveryConfiguredModeAsInactive()
    {
        _adb.AddDevice("SER1");
        _adb.AddDevice("SER9");

        var status = await Client().GetStatusAsync(Ct);

        Assert.Equal(
        [
            new DeviceInfo("phone", "SER2", DeviceConnection.Offline, null),
            new DeviceInfo("tablet", "SER1", DeviceConnection.Online, null),
            new DeviceInfo("-", "SER9", DeviceConnection.Online, null),
        ], status.Devices);
        Assert.Equal(["day", "night"], status.Modes.Select(m => m.Mode));
        Assert.All(status.Modes, m =>
        {
            Assert.False(m.Active);
            Assert.Null(m.LeaseExpiresAt);
            Assert.Empty(m.Devices);
        });
    }

    [Fact]
    public async Task WithoutAConfigOnlyConnectedDevicesAreListed()
    {
        _adb.AddDevice("SER9");

        var status = await Client(new LucrehulkOptions()).GetStatusAsync(Ct);

        Assert.Equal([new DeviceInfo("-", "SER9", DeviceConnection.Online, null)], status.Devices);
        Assert.Empty(status.Modes);
    }

    [Fact]
    public async Task TheModeCommandsAndRecheckNeedTheDaemon()
    {
        var client = Client();
        const string message = "Modes need the lucrehulk daemon, which is not running. " + ExitCodes.StartHint;

        var errors = new[]
        {
            await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.StartModeAsync("night", new StartModeRequest("1h"), Ct)),
            await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.StopModeAsync("night", Ct)),
            await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.RunModeActionAsync("night", "dim", Ct)),
            await Assert.ThrowsAsync<DaemonUnavailableException>(() => client.RecheckAsync("tablet", Ct)),
        };

        Assert.All(errors, e => Assert.Equal(message, e.Message));
        Assert.Equal(0, _server.Lists);
        Assert.False(_context.ConfigDefined);
    }

    public static TheoryData<string> Calls => ["devices", "status", "action"];

    private static Task Call(LocalLucrehulkClient client, string call) => call switch
    {
        "devices" => client.GetDevicesAsync(Ct),
        "status" => client.GetStatusAsync(Ct),
        _ => client.RunActionAsync("SER1", Wake(), Ct),
    };

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task ASuccessfulCallNotesWhetherAConfigIsDefined(string call)
    {
        _adb.AddDevice("SER1");

        await Call(Client(), call);

        Assert.True(_context.ConfigDefined);
        // Only the router knows whether a local run was one without the daemon.
        Assert.False(_context.RanWithoutDaemon);
    }

    [Theory]
    [MemberData(nameof(Calls))]
    public async Task WithEmptyOptionsNoConfigIsDefined(string call)
    {
        _adb.AddDevice("SER1");
        _context.ConfigDefined = true; // overwritten by the successful run

        await Call(Client(new LucrehulkOptions()), call);

        Assert.False(_context.ConfigDefined);
    }

    [Fact]
    public async Task AModeAloneDefinesAConfig()
    {
        await Client(new LucrehulkOptions { Modes = new() { ["night"] = new ModeOptions() } }).GetDevicesAsync(Ct);

        Assert.True(_context.ConfigDefined);
    }

    [Theory]
    [InlineData("tablet", "SER1")]
    [InlineData("SER1", "SER1")]
    [InlineData("phone", "SER2")]
    [InlineData("SER9", "SER9")]
    public async Task AnArgumentResolvesToANameThenAConfiguredSerialThenAListedSerial(string argument, string serial)
    {
        var devices = new[] { _adb.AddDevice("SER1"), _adb.AddDevice("SER2"), _adb.AddDevice("SER9") };

        await Client().RunActionAsync(argument, Wake(), Ct);

        Assert.Equal([serial], _server.Devices);
        foreach (var d in devices)
        {
            if (d.Serial == serial) Assert.Equal([WakeArgv], d.ShellCalls);
            else Assert.Empty(d.ShellCalls);
        }
    }

    [Theory]
    [InlineData("tablet", true)]
    [InlineData("SER1", true)]
    [InlineData("SER9", false)]
    [InlineData("x;y", false)]
    public void IsConfiguredLooksOnlyAtTheConfig(string argument, bool configured)
    {
        _adb.AddDevice("SER9");
        _adb.Reachable = false;

        Assert.Equal(configured, Client(Configured(["adb", "start-server"])).IsConfigured(argument));

        // No adb traffic at all: no probe, no start command, no list.
        Assert.Equal(0, _server.Probes);
        Assert.Empty(_runner.Runs);
        Assert.Equal(0, _server.Lists);
        Assert.Equal("", _err.ToString());
    }
}
