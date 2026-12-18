using System.Runtime.Versioning;
using Lucrehulk.Daemon.Api;
using Microsoft.Extensions.Logging.Abstractions;

namespace Lucrehulk.Daemon.Tests;

/// <summary>
/// The API must never listen on anything but its Unix socket, whatever the environment or an appsettings file says:
/// ASP.NET Core would otherwise add TCP listeners from <c>ASPNETCORE_URLS</c>, <c>ASPNETCORE_HTTP_PORTS</c> or a
/// <c>Kestrel:Endpoints</c> section.
/// </summary>
[UnsupportedOSPlatform("windows")]
[Collection(EnvironmentCollection.Name)] // changes the process environment
public sealed class KestrelConfigurationTests : IDisposable
{
    private static readonly string[] Variables =
    [
        "ASPNETCORE_URLS", "ASPNETCORE_HTTP_PORTS", "DOTNET_URLS", "URLS", "HTTP_PORTS",
        "Kestrel__Endpoints__Tcp__Url", "ASPNETCORE_Kestrel__Endpoints__Other__Url",
    ];

    private readonly Dictionary<string, string?> _saved = Variables.ToDictionary(v => v, Environment.GetEnvironmentVariable);
    private readonly TestStack _s = new();
    private readonly string _root = Path.Combine(Path.GetTempPath(), "lucrehulk-kestrel-" + Guid.NewGuid().ToString("N")[..8]);
    private readonly string _appSettings = Path.Combine(AppContext.BaseDirectory, "appsettings.json");

    public void Dispose()
    {
        foreach (var (name, value) in _saved) Environment.SetEnvironmentVariable(name, value);
        if (File.Exists(_appSettings)) File.Delete(_appSettings);
        _s.Dispose();
        if (Directory.Exists(_root)) Directory.Delete(_root, true);
    }

    [Fact]
    public async Task ListensOnlyOnTheUnixSocket()
    {
        Environment.SetEnvironmentVariable("ASPNETCORE_URLS", "http://127.0.0.1:0");
        Environment.SetEnvironmentVariable("ASPNETCORE_HTTP_PORTS", "0");
        Environment.SetEnvironmentVariable("DOTNET_URLS", "http://127.0.0.1:0");
        Environment.SetEnvironmentVariable("URLS", "http://127.0.0.1:0");
        Environment.SetEnvironmentVariable("HTTP_PORTS", "0");
        Environment.SetEnvironmentVariable("Kestrel__Endpoints__Tcp__Url", "http://127.0.0.1:0");
        Environment.SetEnvironmentVariable("ASPNETCORE_Kestrel__Endpoints__Other__Url", "http://127.0.0.1:0");
        File.WriteAllText(_appSettings, """
            { "Kestrel": { "Endpoints": { "File": { "Url": "http://127.0.0.1:0" } } }, "urls": "http://127.0.0.1:0" }
            """);
        var socket = Path.Combine(_root, "run", "lucrehulk.sock");

        await using var api = await UnixSocketApi.StartAsync(_s.Dispatcher, socket, NullLoggerFactory.Instance,
            TestContext.Current.CancellationToken);

        var address = Assert.Single(api.Addresses);
        Assert.StartsWith("http://unix:", address);
        Assert.Contains(socket, address);
    }
}
