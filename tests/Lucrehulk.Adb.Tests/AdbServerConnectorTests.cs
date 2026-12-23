using Lucrehulk.Core.Config;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class AdbServerConnectorTests
{
    private sealed class FakeRunner(Func<IReadOnlyList<string>, int> onRun, TimeSpan? waitLimit = null) : IProcessRunner
    {
        public TimeSpan WaitLimit => waitLimit ?? ProcessRunner.DefaultWaitLimit;

        public List<IReadOnlyList<string>> Runs { get; } = [];

        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
        {
            Runs.Add(argv);
            return Task.FromResult(onRun(argv));
        }
    }

    private static async Task<T> Drive<T>(Task<T> task, FakeTimeProvider time)
    {
        while (!task.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }
        return await task;
    }

    [Fact]
    public async Task FakeServer_ReachableFlag_ControlsProbe()
    {
        var server = new FakeAdbServer { Reachable = false };
        Assert.False(await server.IsReachableAsync(CancellationToken.None));
        server.Reachable = true;
        Assert.True(await server.IsReachableAsync(CancellationToken.None));
    }

    [Fact]
    public async Task Reachable_ReturnsTrue_RunsNothing()
    {
        var runner = new FakeRunner(_ => 0);
        var c = new AdbServerConnector(new FakeAdbServer(), new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, new FakeTimeProvider());
        Assert.True(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Empty(runner.Runs);
    }

    [Fact]
    public async Task Unreachable_NoStartCommand_ReturnsFalse_RunsNothing()
    {
        var runner = new FakeRunner(_ => 0);
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions(), runner, new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Empty(runner.Runs);
    }

    [Fact]
    public async Task Unreachable_WithCommand_RunsArgvOnce_ThenReturnsTrueWhenReachable()
    {
        var server = new FakeAdbServer { Reachable = false };
        string[] argv = ["adb", "-a", "start-server"];
        var runner = new FakeRunner(_ => 0);
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = argv }, runner, time);

        var task = c.TryEnsureReachableAsync(CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        server.Reachable = true; // comes up after the command ran
        Assert.True(await Drive(task, time));
        Assert.Single(runner.Runs);
        Assert.Equal(argv, runner.Runs[0]);
    }

    [Fact]
    public async Task Unreachable_WithCommand_NeverComesUp_GivesUpAfterTenSeconds()
    {
        var runner = new FakeRunner(_ => 0);
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, time);
        var start = time.GetUtcNow();

        Assert.False(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));
        Assert.Single(runner.Runs);
        var elapsed = time.GetUtcNow() - start;
        Assert.InRange(elapsed, TimeSpan.FromSeconds(10), TimeSpan.FromSeconds(11));
    }

    [Fact]
    public async Task StartCommandFails_ReturnsFalse_WithoutWaiting()
    {
        var runner = new FakeRunner(_ => 1);
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Single(runner.Runs);
        Assert.Contains("exit", c.LastFailure);
    }

    [Fact]
    public async Task StartCommandFails_ButAnotherStarterWonTheRace_IsReachable_NotReportedAsStarted()
    {
        var server = new FakeAdbServer { Reachable = false };
        var runner = new FakeRunner(_ => { server.Reachable = true; return 1; });
        var lines = new List<string>();
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, new FakeTimeProvider(), lines.Add);
        Assert.True(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Null(c.LastFailure);
        Assert.Equal(["adb server not running; starting it: adb start-server"], lines);
    }

    [Fact]
    public async Task StartCommandFails_AndStillDown_KeepsTheExitCodeFailure()
    {
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => 7), new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Equal("start_command failed (exit code 7)", c.LastFailure);
    }

    [Fact]
    public async Task Progress_StartThenStarted_InOrder()
    {
        var server = new FakeAdbServer { Reachable = false };
        var lines = new List<string>();
        var time = new FakeTimeProvider();
        var runner = new FakeRunner(_ => { lines.Add("<ran>"); server.Reachable = true; return 0; });
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "-a", "start-server"] }, runner, time, lines.Add);
        Assert.True(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));
        Assert.Equal(["adb server not running; starting it: adb -a start-server", "<ran>", "adb server started"], lines);
    }

    [Fact]
    public async Task Progress_OnFailure_OnlyTheFirstLine()
    {
        var lines = new List<string>();
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => 0), time, lines.Add);
        Assert.False(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));
        Assert.Equal(["adb server not running; starting it: adb start-server"], lines);
    }

    [Fact]
    public async Task Progress_NotCalledWhenReachableAtOnce_OrWhenRefused()
    {
        var lines = new List<string>();
        var c = new AdbServerConnector(new FakeAdbServer(), new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => 0), new FakeTimeProvider(), lines.Add);
        Assert.True(await c.TryEnsureReachableAsync(CancellationToken.None));
        var refused = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "kill-server"] }, new FakeRunner(_ => 0), new FakeTimeProvider(), lines.Add);
        Assert.False(await refused.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Empty(lines);
    }

    [Fact]
    public async Task NullProgress_Works()
    {
        var server = new FakeAdbServer { Reachable = false };
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => { server.Reachable = true; return 0; }), time, null);
        Assert.True(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));
    }

    [Fact]
    public async Task RunnerThrows_ReturnsFalse_DoesNotCrash()
    {
        var runner = new FakeRunner(_ => throw new System.ComponentModel.Win32Exception("nope"));
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["missing"] }, runner, new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.NotNull(c.LastFailure);
    }

    [Theory]
    [InlineData("adb", "kill-server")]
    [InlineData("sh", "-c", "adb kill-server")]
    [InlineData("bash", "-lc", "adb kill-server && adb start-server")]
    [InlineData("adb", "KILL-SERVER")]
    public async Task ConfiguredKillServer_IsRejected_NeverRun(params string[] argv)
    {
        var runner = new FakeRunner(_ => 0);
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = argv }, runner, new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Empty(runner.Runs);
        Assert.Contains("kill-server", c.LastFailure);
    }

    [Fact]
    public async Task OrdinaryStartServerArgs_AreNotRejected()
    {
        var runner = new FakeRunner(_ => 0);
        var server = new FakeAdbServer { Reachable = false };
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, time);
        var task = c.TryEnsureReachableAsync(CancellationToken.None);
        await Task.Delay(50, TestContext.Current.CancellationToken);
        server.Reachable = true;
        Assert.True(await Drive(task, time));
        Assert.Single(runner.Runs);
        Assert.Null(c.LastFailure);
    }

    [Fact]
    public async Task NeverConstructsOwnKillCommand()
    {
        var server = new FakeAdbServer { Reachable = false };
        var runner = new FakeRunner(_ => 0);
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "start-server"] }, runner, time);
        await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time);
        Assert.DoesNotContain(runner.Runs, r => r.Any(a => a.Contains("kill")));
    }

    [Fact]
    public async Task Unreachable_NoStartCommand_SaysWhy()
    {
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { Port = 5038 }, new FakeRunner(_ => 0), new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Contains("127.0.0.1:5038", c.LastFailure);
        Assert.Contains("start_command", c.LastFailure);
    }

    [Fact]
    public async Task StartCommandCannotBeStarted_SaysSo()
    {
        var runner = new FakeRunner(_ => ProcessRunner.StartFailed);
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["no-such-adb", "start-server"] }, runner, new FakeTimeProvider());
        Assert.False(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Contains("could not be started", c.LastFailure);
        Assert.Contains("no-such-adb", c.LastFailure);
    }

    [Fact]
    public async Task StartCommandRan_ServerNeverAnswers_SaysSo()
    {
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => 0), time);
        Assert.False(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));
        Assert.Contains("did not answer within 10s", c.LastFailure);
    }

    [Fact]
    public async Task StartCommandStillRunning_ServerUp_IsReachable_WithAWarning()
    {
        var server = new FakeAdbServer { Reachable = false };
        var time = new FakeTimeProvider();
        var runner = new FakeRunner(_ => { server.Reachable = true; return ProcessRunner.StillRunning; });
        var c = new AdbServerConnector(server, new AdbOptions { StartCommand = ["adb", "nodaemon", "server"] }, runner, time);

        Assert.True(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));

        Assert.Null(c.LastFailure);
        Assert.Contains("did not exit within 30s", c.LastWarning);
        Assert.Contains("adb start-server", c.LastWarning);

        // The next call finds the server up at once: no start command, so no warning.
        Assert.True(await c.TryEnsureReachableAsync(CancellationToken.None));
        Assert.Null(c.LastWarning);
    }

    [Fact]
    public async Task StartCommandStillRunning_NamesTheRunnersActualLimit()
    {
        var time = new FakeTimeProvider();
        var connector = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "nodaemon", "server"] },
            new FakeRunner(_ => ProcessRunner.StillRunning, TimeSpan.FromSeconds(45)), time);

        Assert.False(await Drive(connector.TryEnsureReachableAsync(CancellationToken.None), time));

        Assert.Contains("did not exit within 45s", connector.LastFailure);
    }

    [Fact]
    public async Task StartCommandStillRunning_ServerNotUp_FailsWithTheReason()
    {
        var time = new FakeTimeProvider();
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "nodaemon", "server"] },
            new FakeRunner(_ => ProcessRunner.StillRunning), time);

        Assert.False(await Drive(c.TryEnsureReachableAsync(CancellationToken.None), time));

        Assert.Contains("did not exit within 30s", c.LastFailure);
        Assert.Contains("in the background", c.LastFailure);
    }

    [Fact]
    public async Task Cancellation_Propagates()
    {
        var c = new AdbServerConnector(new FakeAdbServer { Reachable = false }, new AdbOptions { StartCommand = ["adb", "start-server"] }, new FakeRunner(_ => 0), new FakeTimeProvider());
        using var cts = new CancellationTokenSource();
        await cts.CancelAsync();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => c.TryEnsureReachableAsync(cts.Token));
    }
}

public sealed class ProcessRunnerTests
{
    [Fact]
    public async Task RunsRealCommand_ReturnsExitCode()
    {
        var runner = new ProcessRunner();
        Assert.Equal(0, await runner.RunAsync(["true"], CancellationToken.None));
        Assert.Equal(1, await runner.RunAsync(["false"], CancellationToken.None));
    }

    [Fact]
    public async Task ArgsPassedAsList_NotShellInterpreted()
    {
        // If a shell were involved, "; exit 3" would run; as a plain arg to test it is just text.
        Assert.Equal(0, await new ProcessRunner().RunAsync(["test", "a b; exit 3", "=", "a b; exit 3"], CancellationToken.None));
    }

    [Fact]
    public async Task NonexistentBinary_ReturnsMinusOne()
    {
        Assert.Equal(-1, await new ProcessRunner().RunAsync(["/nonexistent/lucrehulk-no-such-binary"], CancellationToken.None));
    }

    [Fact]
    public async Task ChildOutlivingParent_DoesNotBlockRunner()
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        var exit = await new ProcessRunner().RunAsync(["sh", "-c", "sleep 3 & exit 0"], CancellationToken.None);
        Assert.Equal(0, exit);
        Assert.True(sw.Elapsed < TimeSpan.FromSeconds(2), $"took {sw.Elapsed}");
    }

    [Fact]
    public async Task NeverExitingCommand_StopsWaitingAtTheLimit_WithoutKillingIt()
    {
        var dir = Directory.CreateTempSubdirectory("lucrehulk-runner-");
        var pidFile = Path.Combine(dir.FullName, "pid");
        var time = new FakeTimeProvider();
        var runner = new ProcessRunner(time, TimeSpan.FromSeconds(30));
        var ct = TestContext.Current.CancellationToken;
        System.Diagnostics.Process? child = null;
        try
        {
            var run = runner.RunAsync(["sh", "-c", $"echo $$ > '{pidFile}'; exec sleep 60"], ct);
            var sw = System.Diagnostics.Stopwatch.StartNew();
            while (!(File.Exists(pidFile) && File.ReadAllText(pidFile).Trim().Length > 0) && sw.Elapsed < TimeSpan.FromSeconds(10))
                await Task.Delay(10, ct);
            child = System.Diagnostics.Process.GetProcessById(int.Parse(File.ReadAllText(pidFile).Trim()));
            time.Advance(TimeSpan.FromSeconds(29));
            await Task.Delay(50, ct);
            Assert.False(run.IsCompleted);

            time.Advance(TimeSpan.FromSeconds(1));

            Assert.Equal(ProcessRunner.StillRunning, await run.WaitAsync(TimeSpan.FromSeconds(10), ct));
            await Task.Delay(200, ct);
            child.Refresh();
            Assert.False(child.HasExited); // left running: it may be the adb server itself
        }
        finally
        {
            if (child is { HasExited: false }) child.Kill();
            child?.Dispose();
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ACommandLeftRunning_IsNotStartedAgainWhileItLives()
    {
        var dir = Directory.CreateTempSubdirectory("lucrehulk-runner-");
        var pids = Path.Combine(dir.FullName, "pids");
        var time = new FakeTimeProvider();
        var runner = new ProcessRunner(time, TimeSpan.FromSeconds(30));
        var ct = TestContext.Current.CancellationToken;
        string[] argv = ["sh", "-c", $"echo $$ >> '{pids}'; exec sleep 60"];
        try
        {
            var first = runner.RunAsync(argv, ct);
            await WaitUntil(() => File.Exists(pids) && File.ReadAllLines(pids).Length == 1, ct);
            time.Advance(TimeSpan.FromSeconds(30));
            Assert.Equal(ProcessRunner.StillRunning, await first.WaitAsync(TimeSpan.FromSeconds(10), ct));

            // The same command again (the tracker's next retry): reported as still running, not spawned.
            Assert.Equal(ProcessRunner.StillRunning, await runner.RunAsync(argv, ct).WaitAsync(TimeSpan.FromSeconds(10), ct));
            Assert.Single(File.ReadAllLines(pids));
        }
        finally
        {
            if (File.Exists(pids))
                foreach (var pid in File.ReadAllLines(pids))
                    try { using var p = System.Diagnostics.Process.GetProcessById(int.Parse(pid)); p.Kill(); } catch (ArgumentException) { }
            dir.Delete(recursive: true);
        }
    }

    [Fact]
    public async Task ACommandThatHasExited_IsStartedAgain()
    {
        var dir = Directory.CreateTempSubdirectory("lucrehulk-runner-");
        var log = Path.Combine(dir.FullName, "starts");
        var runner = new ProcessRunner();
        var ct = TestContext.Current.CancellationToken;
        string[] argv = ["sh", "-c", $"echo started >> '{log}'"];
        try
        {
            Assert.Equal(0, await runner.RunAsync(argv, ct));
            Assert.Equal(0, await runner.RunAsync(argv, ct));
            Assert.Equal(2, File.ReadAllLines(log).Length);
        }
        finally { dir.Delete(recursive: true); }
    }

    private static async Task WaitUntil(Func<bool> condition, CancellationToken ct)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (!condition() && sw.Elapsed < TimeSpan.FromSeconds(10)) await Task.Delay(10, ct);
        Assert.True(condition());
    }

    [Fact]
    public async Task Cancellation_KillsProcess()
    {
        using var cts = new CancellationTokenSource(TimeSpan.FromMilliseconds(200));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => new ProcessRunner().RunAsync(["sleep", "30"], cts.Token));
    }
}
