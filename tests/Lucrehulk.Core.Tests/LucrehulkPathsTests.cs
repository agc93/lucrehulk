namespace Lucrehulk.Core.Tests;

[Collection(EnvironmentCollection.Name)]
public sealed class LucrehulkPathsTests : IDisposable
{
    private static readonly string[] Variables =
        ["HOME", "XDG_CONFIG_HOME", "XDG_STATE_HOME", "XDG_CACHE_HOME", "XDG_RUNTIME_DIR"];

    private readonly Dictionary<string, string?> _saved =
        Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);

    public LucrehulkPathsTests()
    {
        foreach (var variable in Variables)
        {
            Environment.SetEnvironmentVariable(variable, null);
        }
    }

    public void Dispose()
    {
        foreach (var (variable, value) in _saved)
        {
            Environment.SetEnvironmentVariable(variable, value);
        }
    }

    [Fact]
    public void ConfigDir_UsesXdgConfigHome()
    {
        Environment.SetEnvironmentVariable("XDG_CONFIG_HOME", "/tmp/xdg-config");

        Assert.Equal("/tmp/xdg-config/lucrehulk", new LucrehulkPaths().ConfigDir);
    }

    [Fact]
    public void ConfigDir_DefaultsToHomeDotConfig()
    {
        Environment.SetEnvironmentVariable("HOME", "/home/someone");

        Assert.Equal("/home/someone/.config/lucrehulk", new LucrehulkPaths().ConfigDir);
    }

    [Fact]
    public void StateAndCacheDirs_UseXdgHomes()
    {
        Environment.SetEnvironmentVariable("XDG_STATE_HOME", "/tmp/xdg-state");
        Environment.SetEnvironmentVariable("XDG_CACHE_HOME", "/tmp/xdg-cache");

        var paths = new LucrehulkPaths();

        Assert.Equal("/tmp/xdg-state/lucrehulk", paths.StateDir);
        Assert.Equal("/tmp/xdg-cache/lucrehulk", paths.CacheDir);
    }

    [Fact]
    public void RuntimeDir_Unset_Throws()
    {
        Assert.Throws<XdgRuntimeDirUnsetException>(() => new LucrehulkPaths().RuntimeDir);
    }

    [Fact]
    public void RuntimeDir_Empty_Throws()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "");

        Assert.Throws<XdgRuntimeDirUnsetException>(() => new LucrehulkPaths().RuntimeDir);
    }

    [Fact]
    public void RuntimeDir_Relative_Throws()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "run/user");

        var ex = Assert.Throws<XdgRuntimeDirUnsetException>(() => new LucrehulkPaths().RuntimeDir);
        Assert.Contains("must be set to an absolute path", ex.Message); // not "is not set": it is set, but relative
    }

    [Fact]
    public void RuntimeDir_AppendsLucrehulk()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "/run/user/1000");

        Assert.Equal("/run/user/1000/lucrehulk", new LucrehulkPaths().RuntimeDir);
    }

    [Fact]
    public void SocketPath_EndsWithLucrehulkSock()
    {
        Environment.SetEnvironmentVariable("XDG_RUNTIME_DIR", "/run/user/1000");

        Assert.Equal("/run/user/1000/lucrehulk/lucrehulk.sock", new LucrehulkPaths().SocketPath);
    }
}
