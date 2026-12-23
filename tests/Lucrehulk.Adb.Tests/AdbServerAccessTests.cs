using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Testing;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class AdbServerAccessTests
{
    private sealed class FakeRunner(Func<IReadOnlyList<string>, int> onRun) : IProcessRunner
    {
        public List<IReadOnlyList<string>> Runs { get; } = [];

        public Task<int> RunAsync(IReadOnlyList<string> argv, CancellationToken ct)
        {
            Runs.Add(argv);
            return Task.FromResult(onRun(argv));
        }
    }

    [Fact]
    public void TheDefaultsAreTheRealClientAndProcessRunner()
    {
        // Built only: nothing here talks to an adb server.
        var access = AdbServerAccess.Create(new AdbOptions(), new FakeTimeProvider());

        Assert.IsType<AdbServerClient>(access.Server);
        Assert.IsType<ProcessRunner>(access.Runner);
        Assert.NotNull(access.Connector);
    }

    [Fact]
    public async Task TheConnectorUsesTheGivenServerRunnerOptionsAndProgress()
    {
        var options = new AdbOptions { StartCommand = ["adb", "start-server"] };
        var server = new FakeAdbServer { Reachable = false };
        var runner = new FakeRunner(_ =>
        {
            server.Reachable = true;
            return 0;
        });
        var lines = new List<string>();
        var time = new FakeTimeProvider();
        AdbOptions? seen = null;

        var access = AdbServerAccess.Create(options, time, lines.Add, o =>
        {
            seen = o;
            return server;
        }, runner);

        Assert.Same(options, seen);
        Assert.Same(server, access.Server);
        Assert.Same(runner, access.Runner);
        // The connector waits on the given clock between probes: move it until the call ends.
        var reachable = access.Connector.TryEnsureReachableAsync(TestContext.Current.CancellationToken);
        while (!reachable.IsCompleted)
        {
            time.Advance(TimeSpan.FromMilliseconds(250));
            await Task.Yield();
        }
        Assert.True(await reachable);
        Assert.Equal([options.StartCommand], runner.Runs);
        Assert.Equal(["adb server not running; starting it: adb start-server", "adb server started"], lines);
    }
}
