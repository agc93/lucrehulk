using System.Diagnostics;
using System.Runtime.Versioning;

namespace Lucrehulk.Daemon.Tests;

/// <summary>
/// Startup failures meant for a person: <see cref="DaemonHostBuilder.Build"/> in process, and the real
/// <c>lucrehulkd</c> binary for its exit code and stderr. None of these gets as far as contacting an adb server.
/// </summary>
[UnsupportedOSPlatform("windows")]
[Collection(EnvironmentCollection.Name)] // the in-process XDG test changes the process environment
public sealed class StartupErrorTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-start-" + Guid.NewGuid().ToString("N")[..8]);

    private string ConfigDir => Path.Combine(_root, "config", "lucrehulk");

    public StartupErrorTests() => Directory.CreateDirectory(ConfigDir);

    public void Dispose()
    {
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    private DaemonPaths Paths => new(ConfigDir, Path.Combine(_root, "state"), Path.Combine(_root, "run", "lucrehulk.sock"));

    private void WriteConfig(string name, string content) => File.WriteAllText(Path.Combine(ConfigDir, name), content);

    private DaemonStartupException BuildFails(DaemonHostBuilder? builder = null) =>
        Assert.Throws<DaemonStartupException>(() => (builder ?? new DaemonHostBuilder { Paths = Paths }).Build());

    // ---- in process ---------------------------------------------------------------------------------------------

    [Fact]
    public void AnUnsetRuntimeDirectoryIsAnEnvironmentError()
    {
        var saved = Environment.GetEnvironmentVariable("XDG_RUNTIME_DIR");
        try
        {
            foreach (var value in new[] { null, "", "relative/run" })
            {
                Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", value);

                var ex = BuildFails(new DaemonHostBuilder());

                Assert.Equal(DaemonExitCodes.Environment, ex.ExitCode);
                Assert.Contains("XDG_RUNTIME_DIR", ex.Message);
            }
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", saved);
        }
    }

    [Theory]
    [InlineData("bad.toml", "[devices.ddu\nserial = 1")]
    [InlineData("bad.json", "{ \"devices\": { ")]
    [InlineData("bad.yaml", "devices: [\n  - :")]
    public void AMalformedFileIsAConfigurationErrorNamingTheFile(string name, string content)
    {
        WriteConfig(name, content);

        var ex = BuildFails();

        Assert.Equal(DaemonExitCodes.Configuration, ex.ExitCode);
        Assert.Contains(Path.Combine(ConfigDir, name), ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
    }

    [Fact]
    public async Task CommandLineArgumentsOverrideTheConfiguration()
    {
        WriteConfig("config.toml", "[adb]\nport = 5039\n[daemon]\ncheck_interval = \"20s\"\n");
        var builder = new DaemonHostBuilder(["--adb:port=5038", "--daemon:check_interval", "30s"])
        {
            Paths = Paths,
            ConfigOverrides = [new("daemon:check_interval", "40s")], // explicit overrides still win
        };

        await using var host = builder.Build();

        var options = (Lucrehulk.Core.Config.LucrehulkOptions)host.Services.GetService(typeof(Lucrehulk.Core.Config.LucrehulkOptions))!;
        Assert.Equal(5038, options.Adb.Port);
        Assert.Equal("40s", options.Daemon.CheckInterval);
    }

    [Fact]
    public void AnInvalidCommandLineValueIsAConfigurationError()
    {
        var ex = BuildFails(new DaemonHostBuilder(["--daemon:check_interval=0.01s"]) { Paths = Paths });

        Assert.Equal(DaemonExitCodes.Configuration, ex.ExitCode);
        Assert.Contains("daemon:check_interval", ex.Message);
    }

    [Fact]
    public void AValueOfTheWrongTypeIsAConfigurationErrorNamingTheKey()
    {
        WriteConfig("config.toml", "[adb]\nport = \"abc\"\n");

        var ex = BuildFails();

        Assert.Equal(DaemonExitCodes.Configuration, ex.ExitCode);
        Assert.Contains("Adb:Port", ex.Message);
    }

    [Fact]
    public void InvalidOptionsListEveryKeyPathError()
    {
        WriteConfig("config.toml", EndToEndTests.Config
            .Replace("devices = [\"ddu\"]", "devices = [\"ddu\", \"ghost\"]", StringComparison.Ordinal)
            .Replace("check_interval = \"10s\"", "check_interval = \"9999999999999999999999h\"", StringComparison.Ordinal));

        var ex = BuildFails();

        Assert.Equal(DaemonExitCodes.Configuration, ex.ExitCode);
        Assert.Contains("modes:ddu:devices:1: unknown device 'ghost'", ex.Message);
        Assert.Contains("daemon:check_interval:", ex.Message);
    }

    [Fact]
    public void ConfigOverridesAreValidatedToo()
    {
        WriteConfig("config.toml", EndToEndTests.Config);

        var ex = BuildFails(new DaemonHostBuilder { Paths = Paths, ConfigOverrides = [new("modes:ddu:keep:0:state", "levitating")] });

        Assert.Contains("modes:ddu:keep:0:state", ex.Message);
    }

    // ---- the lucrehulkd binary ----------------------------------------------------------------------------------

    [Fact]
    public async Task TheBinaryExitsWithCode2AndOneLineWhenTheRuntimeDirectoryIsUnset()
    {
        WriteConfig("config.toml", EndToEndTests.Config);

        var (exit, stdout, stderr) = await RunDaemonAsync(runtimeDir: null);

        Assert.Equal(2, exit);
        Assert.Equal("lucrehulkd: XDG_RUNTIME_DIR must be set to an absolute path; the lucrehulk daemon socket needs a runtime directory.",
            stderr.TrimEnd('\n'));
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task TheBinaryExitsWithCode1AndNamesAMalformedFile()
    {
        WriteConfig("config.toml", "[devices.ddu\nserial = 1");

        var (exit, stdout, stderr) = await RunDaemonAsync(runtimeDir: Path.Combine(_root, "run"));

        Assert.Equal(1, exit);
        Assert.StartsWith("lucrehulkd: ", stderr);
        Assert.Contains(Path.Combine(ConfigDir, "config.toml"), stderr);
        Assert.Single(stderr.TrimEnd('\n').Split('\n'));
        AssertNoStackTrace(stderr);
        Assert.Equal("", stdout);
    }

    [Fact]
    public async Task TheBinaryExitsWithCode1AndListsInvalidKeys()
    {
        WriteConfig("config.toml", EndToEndTests.Config.Replace("devices = [\"ddu\"]", "devices = [\"ghost\"]",
            StringComparison.Ordinal));

        var (exit, _, stderr) = await RunDaemonAsync(runtimeDir: Path.Combine(_root, "run"));

        Assert.Equal(1, exit);
        Assert.Contains("modes:ddu:devices:0: unknown device 'ghost'", stderr);
        AssertNoStackTrace(stderr);
    }

    [Fact]
    public async Task TheBinaryExitsWithCode1AndNamesAStateWithoutItsRequiredField()
    {
        WriteConfig("config.toml", EndToEndTests.Config.Replace("state = \"awake\"", "state = \"reverse\"", StringComparison.Ordinal));

        var (exit, stdout, stderr) = await RunDaemonAsync(runtimeDir: Path.Combine(_root, "run"));

        Assert.Equal(1, exit);
        Assert.StartsWith("lucrehulkd: ", stderr);
        Assert.Contains("modes:ddu:keep:0:ports: State 'reverse' requires Ports.", stderr);
        Assert.Single(stderr.TrimEnd('\n').Split('\n'));
        AssertNoStackTrace(stderr);
        Assert.Equal("", stdout);
    }

    [Fact]
    public void AnArgumentErrorWhileBuildingTheModesIsAConfigurationError()
    {
        WriteConfig("config.toml", EndToEndTests.Config);

        var ex = BuildFails(new DaemonHostBuilder
        {
            Paths = Paths,
            AdbServerFactory = _ => throw new ArgumentException("State 'x' is odd."),
        });

        Assert.Equal(DaemonExitCodes.Configuration, ex.ExitCode);
        Assert.StartsWith("Invalid configuration: State 'x' is odd.", ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
    }

    private static void AssertNoStackTrace(string text)
    {
        Assert.DoesNotContain("   at ", text);
        Assert.DoesNotContain("Exception", text);
    }

    private async Task<(int Exit, string StdOut, string StdErr)> RunDaemonAsync(string? runtimeDir)
    {
        var psi = new ProcessStartInfo(Path.Combine(AppContext.BaseDirectory, "lucrehulkd"))
        {
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            RedirectStandardInput = true,
            UseShellExecute = false,
        };
        foreach (var key in psi.Environment.Keys.Where(k => k.StartsWith("LUCREHULK_", StringComparison.Ordinal)).ToList())
            psi.Environment.Remove(key);
        psi.Environment["XDG_CONFIG_HOME"] = Path.Combine(_root, "config");
        psi.Environment["XDG_STATE_HOME"] = Path.Combine(_root, "state");
        psi.Environment["XDG_CACHE_HOME"] = Path.Combine(_root, "cache");
        psi.Environment.Remove("XDG_RUNTIME_DIR");
        if (runtimeDir is not null) psi.Environment["XDG_RUNTIME_DIR"] = runtimeDir;
        // Never the real adb server, should the daemon ever get that far: nothing listens on port 1.
        psi.Environment["LUCREHULK_ADB__PORT"] = "1";

        using var process = Process.Start(psi)!;
        process.StandardInput.Close();
        var stdout = process.StandardOutput.ReadToEndAsync(TestContext.Current.CancellationToken);
        var stderr = process.StandardError.ReadToEndAsync(TestContext.Current.CancellationToken);
        try
        {
            await process.WaitForExitAsync(new CancellationTokenSource(TimeSpan.FromSeconds(10)).Token);
        }
        catch (OperationCanceledException)
        {
            process.Kill(entireProcessTree: true);
            throw;
        }
        return (process.ExitCode, await stdout, await stderr);
    }
}
