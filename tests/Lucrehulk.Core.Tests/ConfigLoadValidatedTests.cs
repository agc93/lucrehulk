using Lucrehulk.Core.Config;

namespace Lucrehulk.Core.Tests;

/// <summary>
/// <see cref="ConfigLoader.LoadValidated(string, IEnumerable{KeyValuePair{string, string}})"/> reports every failure
/// with the text <c>lucrehulkd</c> has always printed for it.
/// </summary>
[Collection(EnvironmentCollection.Name)]
public sealed class ConfigLoadValidatedTests : IDisposable
{
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-lv-" + Guid.NewGuid().ToString("N"));
    private readonly string? _savedPort = Environment.GetEnvironmentVariable("LUCREHULK_ADB__PORT");

    private string ConfigDir => Path.Combine(_root, "lucrehulk");

    public ConfigLoadValidatedTests()
    {
        Directory.CreateDirectory(ConfigDir);
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", null);
    }

    public void Dispose()
    {
        Environment.SetEnvironmentVariable("LUCREHULK_ADB__PORT", _savedPort);
        Directory.Delete(_root, recursive: true);
    }

    private string Write(string name, string content)
    {
        var path = Path.Combine(ConfigDir, name);
        File.WriteAllText(path, content);
        return path;
    }

    private ConfigException Fails() => Assert.Throws<ConfigException>(() => ConfigLoader.LoadValidated(ConfigDir));

    private static string Folded(string s) =>
        string.Join(' ', s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    [Fact]
    public void AMissingDirectoryIsAnEmptyConfiguration()
    {
        var o = ConfigLoader.LoadValidated(Path.Combine(_root, "absent"));

        Assert.Empty(o.Devices);
        Assert.Empty(o.Modes);
        Assert.Equal(5037, o.Adb.Port);
    }

    [Fact]
    public void AValidConfigurationLoads()
    {
        Write("config.toml", "[devices.dash]\nserial = \"DASH1\"\n[modes.dash]\ndevices = [\"dash\"]\n[[modes.dash.keep]]\nstate = \"awake\"\n");

        var o = ConfigLoader.LoadValidated(ConfigDir);

        Assert.Equal("DASH1", o.Devices["dash"].Serial);
        Assert.Equal(["dash"], o.Modes["dash"].Devices);
    }

    [Fact]
    public void OverridesAreAppliedAndValidated()
    {
        Write("config.toml", "[devices.dash]\nserial = \"DASH1\"\n");

        Assert.Equal(5038, ConfigLoader.LoadValidated(ConfigDir, [new("adb:port", "5038")]).Adb.Port);
        var ex = Assert.Throws<ConfigException>(
            () => ConfigLoader.LoadValidated(ConfigDir, [new("daemon:check_interval", "0.01s")]));
        Assert.StartsWith("Invalid configuration (1 error): daemon:check_interval:", ex.Message);
    }

    [Fact]
    public void ThePathsOverloadReadsTheXdgConfigDirectory()
    {
        var saved = Environment.GetEnvironmentVariable("XDG_CONFIG_HOME");
        try
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", _root);
            Write("config.toml", "[devices.dash]\nserial = \"DASH1\"\n");

            Assert.Equal("DASH1", ConfigLoader.LoadValidated(new LucrehulkPaths()).Devices["dash"].Serial);
        }
        finally
        {
            Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", saved);
        }
    }

    [Theory]
    [InlineData("bad.toml", "[devices.ddu\nserial = 1")]
    [InlineData("bad.json", "{ \"devices\": { ")]
    [InlineData("bad.yaml", "devices: [\n  - :")]
    public void AMalformedFileIsNamedWithTheParsersReasonOnOneLine(string name, string content)
    {
        var path = Write(name, content);
        var parse = Assert.Throws<InvalidDataException>(() => ConfigLoader.Load(ConfigDir));
        var innermost = parse.GetBaseException();

        var ex = Fails();

        Assert.Equal(Folded($"{parse.Message} {innermost.Message}"), ex.Message);
        Assert.StartsWith($"Failed to load configuration from file '{path}'.", ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
        Assert.Equal(parse.Message, Assert.IsType<InvalidDataException>(ex.InnerException).Message);
    }

    [Fact]
    public void AValueOfTheWrongTypeNamesTheKeyPath()
    {
        Write("config.toml", "[adb]\nport = \"abc\"\n");
        var bind = Assert.Throws<InvalidOperationException>(() => ConfigLoader.Load(ConfigDir));

        var ex = Fails();

        Assert.Equal(Folded($"Invalid configuration: {bind.Message}"), ex.Message);
        Assert.Contains("Adb:Port", ex.Message);
        Assert.Equal(bind.Message, Assert.IsType<InvalidOperationException>(ex.InnerException).Message);
    }

    [Fact]
    public void OneValidationErrorIsInline()
    {
        Write("config.toml", "[devices.a]\ntags = [\"x\"]\n");

        Assert.Equal("Invalid configuration (1 error): devices:a:serial: serial is required", Fails().Message);
    }

    [Fact]
    public void SeveralValidationErrorsAreOnePerLine()
    {
        Write("config.toml", "[devices.a]\ntags = [\"x\"]\n[devices.b]\ntags = [\"y\"]\n");

        Assert.Equal(
            "Invalid configuration (2 errors):\n  devices:a:serial: serial is required\n  devices:b:serial: serial is required",
            Fails().Message);
    }

    [Fact]
    public void AnUnreadableFileNamesTheDirectory()
    {
        // A dangling link is listed like a file but cannot be read, even by root.
        File.CreateSymbolicLink(Path.Combine(ConfigDir, "gone.toml"), Path.Combine(_root, "nowhere.toml"));

        var ex = Fails();

        Assert.StartsWith($"Cannot read the configuration in '{ConfigDir}': ", ex.Message);
        Assert.DoesNotContain('\n', ex.Message);
        Assert.IsAssignableFrom<IOException>(ex.InnerException);
    }
}
