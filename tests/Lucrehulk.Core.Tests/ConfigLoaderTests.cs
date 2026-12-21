using Lucrehulk.Core.Config;

namespace Lucrehulk.Core.Tests;

[Collection(EnvironmentCollection.Name)]
public sealed class ConfigLoaderTests : IDisposable
{
    private const string Toml = """
        [adb]
        host = "10.0.0.2"
        port = 5555
        start_command = ["distrobox", "enter", "adb"]

        [daemon]
        check_interval = "15s"

        [devices.ddu]
        serial = "ABC123"
        tags = ["dash"]

        [modes.ddu]
        devices = ["ddu"]
        check_interval = "5s"
        on_return_after_end = "run_end_actions"
        return_window = "10m"

        [[modes.ddu.keep]]
        state = "awake"
        [[modes.ddu.keep]]
        state = "reverse"
        ports = ["tcp:8888"]
        [[modes.ddu.keep]]
        state = "foreground"
        launch = { component = "com.simhub.client/.MainActivity", force_stop = true }
        [[modes.ddu.end]]
        action = "sleep"

        [modes.ddu.actions]
        next = { key = "KEYCODE_DPAD_RIGHT" }
        """;

    private const string Json = """
        {
          "adb": { "host": "10.0.0.2", "port": 5555, "start_command": ["distrobox", "enter", "adb"] },
          "daemon": { "check_interval": "15s" },
          "devices": { "ddu": { "serial": "ABC123", "tags": ["dash"] } },
          "modes": {
            "ddu": {
              "devices": ["ddu"],
              "check_interval": "5s",
              "on_return_after_end": "run_end_actions",
              "return_window": "10m",
              "keep": [
                { "state": "awake" },
                { "state": "reverse", "ports": ["tcp:8888"] },
                { "state": "foreground", "launch": { "component": "com.simhub.client/.MainActivity", "force_stop": true } }
              ],
              "end": [ { "action": "sleep" } ],
              "actions": { "next": { "key": "KEYCODE_DPAD_RIGHT" } }
            }
          }
        }
        """;

    private const string Yaml = """
        devices:
          ddu:
            serial: ABC123
        modes:
          ddu:
            devices: [ddu]
            keep:
              - state: awake
        """;

    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-tests-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedConfigHome = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
    private readonly string? _savedPort = Environment.GetEnvironmentVariable("LUCREHULK_ADB__PORT");

    public ConfigLoaderTests()
    {
        Directory.CreateDirectory(Path.Combine(_root, "lucrehulk"));
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _root);
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _savedConfigHome);
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", _savedPort);
        Directory.Delete(_root, recursive: true);
    }

    private void Write(string name, string content) =>
        File.WriteAllText(Path.Combine(_root, "lucrehulk", name), content);

    [Fact]
    public void Load_NoFiles_ReturnsDefaults()
    {
        var o = ConfigLoader.Load(new LucrehulkPaths());

        Assert.Equal("127.0.0.1", o.Adb.Host);
        Assert.Equal(5037, o.Adb.Port);
        Assert.Equal("10s", o.Daemon.CheckInterval);
        Assert.Empty(o.Modes);
    }

    [Fact]
    public void Load_TomlAndJson_BindToEqualOptions()
    {
        Write("a.toml", Toml);
        var fromToml = ConfigLoader.Load(new LucrehulkPaths());
        File.Delete(Path.Combine(_root, "lucrehulk", "a.toml"));
        Write("a.json", Json);
        var fromJson = ConfigLoader.Load(new LucrehulkPaths());

        Assert.Equal(System.Text.Json.JsonSerializer.Serialize(fromToml), System.Text.Json.JsonSerializer.Serialize(fromJson));
        Assert.Equal(5555, fromToml.Adb.Port);
        Assert.Equal(["distrobox", "enter", "adb"], fromToml.Adb.StartCommand!);
        Assert.Equal("15s", fromToml.Daemon.CheckInterval);
        Assert.Equal("ABC123", fromToml.Devices["ddu"].Serial);
        Assert.Equal("5s", fromToml.Modes["ddu"].CheckInterval);
        Assert.Equal("run_end_actions", fromToml.Modes["ddu"].OnReturnAfterEnd);
        Assert.True(fromToml.Modes["ddu"].Keep[2].Launch!.ForceStop);
        Assert.Equal("KEYCODE_DPAD_RIGHT", fromToml.Modes["ddu"].Actions["next"].Key);
    }

    [Fact]
    public void Load_PreservesKeepOrder()
    {
        Write("a.toml", Toml);

        var keep = ConfigLoader.Load(new LucrehulkPaths()).Modes["ddu"].Keep;

        Assert.Equal(["awake", "reverse", "foreground"], keep.Select(k => k.State));
        Assert.Equal(["tcp:8888"], keep[1].Ports);
    }

    [Fact]
    public void Load_Yaml_Loads()
    {
        Write("a.yaml", Yaml);

        var o = ConfigLoader.Load(new LucrehulkPaths());

        Assert.Equal("ABC123", o.Devices["ddu"].Serial);
        Assert.Equal("awake", o.Modes["ddu"].Keep[0].State);
    }

    [Fact]
    public void Load_LayeredFiles_BothModesLoad()
    {
        Write("10-first.toml", "[modes.one]\ndevices = [\"x\"]\n[[modes.one.keep]]\nstate = \"awake\"\n");
        Write("20-second.toml", "[modes.two]\ndevices = [\"y\"]\n[[modes.two.keep]]\nstate = \"asleep\"\n");

        var o = ConfigLoader.Load(new LucrehulkPaths());

        Assert.Equal(["one", "two"], o.Modes.Keys.Order());
    }

    [Fact]
    public void Load_LaterFileOverridesEarlier()
    {
        Write("10-first.toml", "[adb]\nport = 1111\n");
        Write("20-second.toml", "[adb]\nport = 2222\n");

        Assert.Equal(2222, ConfigLoader.Load(new LucrehulkPaths()).Adb.Port);
    }

    [Fact]
    public void Load_EnvironmentOverrideWins()
    {
        Write("a.toml", "[adb]\nport = 1111\n");
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", "6000");

        Assert.Equal(6000, ConfigLoader.Load(new LucrehulkPaths()).Adb.Port);
    }

    [Fact]
    public void Load_ExplicitOverridesWinOverEnvironment()
    {
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", "6000");

        var o = ConfigLoader.Load(new LucrehulkPaths(), [new("adb:port", "7000")]);

        Assert.Equal(7000, o.Adb.Port);
    }

    [Fact]
    public void Load_FromAnExplicitDirectory_IgnoresXdgConfigHome()
    {
        Write("a.toml", "[adb]\nport = 1111\n");
        var other = Path.Combine(_root, "elsewhere");
        Directory.CreateDirectory(other);
        File.WriteAllText(Path.Combine(other, "a.toml"), "[adb]\nport = 2222\n");

        Assert.Equal(2222, ConfigLoader.Load(other).Adb.Port);
        Assert.Equal(5037, ConfigLoader.Load(Path.Combine(_root, "missing")).Adb.Port);
    }

    [Theory]
    [InlineData("bad.toml", "[devices.ddu\nserial = 1")]
    [InlineData("bad.json", "{ \"devices\": { ")]
    [InlineData("bad.yaml", "devices: [\n  - :")]
    public void Load_MalformedFile_ThrowsInvalidDataNamingTheFile(string name, string content)
    {
        Write(name, content);

        var ex = Assert.Throws<InvalidDataException>(() => ConfigLoader.Load(new LucrehulkPaths()));

        Assert.Contains(Path.Combine(_root, "lucrehulk", name), ex.Message);
    }
}
