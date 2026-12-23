using Lucrehulk.Core.Config;

namespace Lucrehulk.Core.Tests;

[Collection(EnvironmentCollection.Name)]
public sealed class ExampleConfigTests : IDisposable
{
    private readonly string _dir = Directory.CreateTempSubdirectory("lucrehulk-example-").FullName;

    public void Dispose() => Directory.Delete(_dir, recursive: true);

    [Fact]
    public void ExampleConfigLoadsAndValidates()
    {
        File.Copy(Path.Combine(RepoRoot(), "examples", "config.toml"), Path.Combine(_dir, "config.toml"));

        var options = ConfigLoader.Load(_dir);

        Assert.Empty(OptionsValidator.Validate(options));
        Assert.Equal(["phone-a", "phone-b"], options.Devices.Keys.Order());
        Assert.Equal(["ddu", "teleprompter"], options.Modes.Keys.Order());
        Assert.Equal(["awake", "reverse", "foreground"], options.Modes["ddu"].Keep.Select(k => k.State));
        Assert.Equal("com.simhub.client/.MainActivity", options.Modes["ddu"].Keep[2].Launch?.Component);
        Assert.Equal(["close", "sleep"], options.Modes["ddu"].End.Select(e => e.Action));
        Assert.Equal("com.example.simhub", options.Modes["ddu"].End[0].Package);
        Assert.Equal("KEYCODE_DPAD_RIGHT", options.Modes["teleprompter"].Actions["next"].Key);
    }

    private static string RepoRoot()
    {
        for (var dir = new DirectoryInfo(AppContext.BaseDirectory); dir is not null; dir = dir.Parent)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Lucrehulk.slnx"))) return dir.FullName;
        }
        throw new InvalidOperationException("Lucrehulk.slnx not found above " + AppContext.BaseDirectory);
    }
}
