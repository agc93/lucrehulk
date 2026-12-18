using System.Runtime.Versioning;
using Lucrehulk.Adb;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Modes;
using Lucrehulk.Core.Ops;
using Lucrehulk.Daemon.Modes;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon;

/// <summary>
/// Builds the <c>lucrehulkd</c> daemon: a Generic Host (systemd-aware: readiness and stop notifications, journal log
/// format) holding the adb server client, the device tracker, the mode supervisor and the dispatcher, plus the Unix
/// socket API that <see cref="DaemonHost"/> runs in front of them.
/// </summary>
/// <remarks>
/// <see cref="Build"/> does every check that needs no I/O beyond reading the configuration, and reports an expected
/// failure as a <see cref="DaemonStartupException"/> carrying one of the <see cref="DaemonExitCodes"/>: the paths
/// first (<c>XDG_RUNTIME_DIR</c>), then the configuration files, then <see cref="OptionsValidator"/>. The settable
/// properties exist so tests can run the whole daemon against a fake adb server, a fake clock and temporary
/// directories; the defaults are what <c>lucrehulkd</c> uses.
/// </remarks>
[UnsupportedOSPlatform("windows")]
public sealed class DaemonHostBuilder(string[]? args = null)
{
    /// <summary>Where configuration, state and the socket live. Default: the XDG locations (<see cref="LucrehulkPaths"/>).</summary>
    public DaemonPaths? Paths { get; set; }

    /// <summary>
    /// Configuration entries (colon-separated keys) layered over the files, the <c>LUCREHULK_</c> variables and the
    /// command-line arguments.
    /// </summary>
    public IEnumerable<KeyValuePair<string, string?>>? ConfigOverrides { get; set; }

    /// <summary>Creates the adb server client from the configured <see cref="AdbOptions"/>. Default: <see cref="AdbServerClient"/>.</summary>
    public Func<AdbOptions, IAdbServer>? AdbServerFactory { get; set; }

    /// <summary>Runs the configured adb start command. Default: <see cref="Adb.ProcessRunner"/>.</summary>
    public IProcessRunner? ProcessRunner { get; set; }

    /// <summary>The clock for leases, checks, debounce and retries. Default: <see cref="System.TimeProvider.System"/>.</summary>
    public TimeProvider? TimeProvider { get; set; }

    /// <summary>
    /// How long startup waits for the adb server's first device list before resuming persisted modes anyway, with a
    /// warning (for example when the adb server is not up yet). Default 10 seconds.
    /// </summary>
    public TimeSpan InitialDeviceListTimeout { get; set; } = TimeSpan.FromSeconds(10);

    /// <summary>Replaces the default logging (console, in journal format under systemd).</summary>
    public Action<ILoggingBuilder>? ConfigureLogging { get; set; }

    /// <summary>The longest the host waits for its services to stop.</summary>
    internal static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(5);

    /// <exception cref="DaemonStartupException">The environment or the configuration does not allow the daemon to start.</exception>
    public DaemonHost Build()
    {
        if (InitialDeviceListTimeout < TimeSpan.Zero)
            throw new InvalidOperationException($"{nameof(InitialDeviceListTimeout)} must not be negative.");
        var paths = Paths ?? ResolveXdgPaths();
        // Command-line arguments (--adb:port=5038) override the files and environment; explicit overrides win last.
        var layered = new Dictionary<string, string?>(StringComparer.OrdinalIgnoreCase); // later entries win
        foreach (var (key, value) in CommandLineEntries(args).Concat(ConfigOverrides ?? [])) layered[key] = value;
        var options = LoadOptions(paths.ConfigDir, layered);
        var time = TimeProvider ?? System.TimeProvider.System;
        var adbFactory = AdbServerFactory ?? (o => new AdbServerClient(o));
        var runner = ProcessRunner ?? new ProcessRunner(time);

        var builder = Host.CreateEmptyApplicationBuilder(new HostApplicationBuilderSettings
        {
            ApplicationName = "lucrehulkd",
            ContentRootPath = AppContext.BaseDirectory,
        });
        builder.Services.AddSystemd(); // a no-op unless started by systemd
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = ShutdownTimeout);
        if (ConfigureLogging is { } configureLogging) configureLogging(builder.Logging);
        else AddDefaultLogging(builder.Logging);

        var services = builder.Services;
        services.AddSingleton(paths);
        services.AddSingleton(options);
        services.AddSingleton(time);
        services.AddSingleton(new DaemonStartupOptions(InitialDeviceListTimeout));
        services.AddSingleton(_ => adbFactory(options.Adb));
        services.AddSingleton(runner);
        services.AddSingleton(sp => new AdbServerConnector(sp.GetRequiredService<IAdbServer>(), options.Adb, runner, time));
        services.AddSingleton(sp => new DeviceTracker(sp.GetRequiredService<IAdbServer>(),
            sp.GetRequiredService<AdbServerConnector>(), time, logger: sp.GetRequiredService<ILogger<DeviceTracker>>()));
        services.AddSingleton<IDeviceTracker>(sp => sp.GetRequiredService<DeviceTracker>());
        services.AddSingleton<DeviceQueue>();
        services.AddSingleton<DeviceOps>();
        services.AddSingleton(new StateStore(paths.StateDir));
        services.AddSingleton(sp => LoadState(sp.GetRequiredService<StateStore>(), paths.StateDir,
            sp.GetRequiredService<ILogger<DaemonStartup>>()));
        services.AddSingleton(sp => new ModeSupervisor(options, sp.GetRequiredService<IAdbServer>(),
            sp.GetRequiredService<IDeviceTracker>(), sp.GetRequiredService<DeviceOps>(), sp.GetRequiredService<DeviceQueue>(),
            sp.GetRequiredService<StateStore>(), sp.GetRequiredService<PersistedState>(), time,
            sp.GetRequiredService<ILogger<ModeSupervisor>>()));
        // State-changing API work runs under the daemon's lifetime: it is cancelled when the daemon starts stopping.
        services.AddSingleton(sp => new Dispatcher(options, sp.GetRequiredService<ModeSupervisor>(),
            sp.GetRequiredService<IDeviceTracker>(), sp.GetRequiredService<IAdbServer>(), sp.GetRequiredService<DeviceOps>(),
            sp.GetRequiredService<DeviceQueue>(), time,
            sp.GetRequiredService<IHostApplicationLifetime>().ApplicationStopping));
        services.AddSingleton<DaemonReadiness>();

        // Started in this order and stopped in reverse: the tracker, then the resume of persisted modes. The API is
        // not a hosted service: DaemonHost binds it before these start and stops it before they stop.
        services.AddHostedService(sp => sp.GetRequiredService<DeviceTracker>());
        services.AddHostedService<DaemonStartup>();

        var host = builder.Build();
        try
        {
            // Builds the states from the configuration now, not in the middle of starting. OptionsValidator rejects
            // every configuration this refuses, so this is a safety net: it never shows a stack trace.
            _ = host.Services.GetRequiredService<ModeSupervisor>();
        }
        catch (ArgumentException ex)
        {
            (host as IDisposable)?.Dispose();
            throw ConfigurationError($"Invalid configuration: {ex.Message}", ex);
        }
        return new DaemonHost(host, paths);
    }

    /// <summary>
    /// The command-line arguments as configuration entries (<c>--key=value</c>, <c>--key value</c> or <c>/key value</c>,
    /// colon-separated keys). They configure only the lucrehulk options: the API's web server reads no configuration,
    /// so arguments such as <c>--urls</c> or <c>--Kestrel:Endpoints:...</c> never add a listener.
    /// </summary>
    private static IEnumerable<KeyValuePair<string, string?>> CommandLineEntries(string[]? args)
    {
        if (args is not { Length: > 0 }) return [];
        try
        {
            return [.. new ConfigurationBuilder().AddCommandLine(args).Build().AsEnumerable().Where(e => e.Value is not null)];
        }
        catch (FormatException ex)
        {
            throw ConfigurationError($"Invalid command-line arguments: {ex.Message}", ex);
        }
    }

    private static DaemonPaths ResolveXdgPaths()
    {
        try
        {
            return DaemonPaths.FromXdg(new LucrehulkPaths());
        }
        catch (XdgRuntimeDirUnsetException ex)
        {
            throw new DaemonStartupException(ex.Message, DaemonExitCodes.Environment, ex);
        }
    }

    private static LucrehulkOptions LoadOptions(string configDir, IEnumerable<KeyValuePair<string, string?>>? overrides)
    {
        LucrehulkOptions options;
        try
        {
            options = ConfigLoader.Load(configDir, overrides);
        }
        catch (InvalidDataException ex)
        {
            // "Failed to load configuration from file '<path>'." plus the parser's own reason.
            throw ConfigurationError($"{ex.Message} {Innermost(ex).Message}", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw ConfigurationError($"Invalid configuration: {ex.Message}", ex); // names the key path
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ConfigurationError($"Cannot read the configuration in '{configDir}': {ex.Message}", ex);
        }

        var errors = OptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            var noun = errors.Count == 1 ? "error" : "errors";
            throw new DaemonStartupException(
                $"Invalid configuration ({errors.Count} {noun}):" + string.Concat(errors.Select(e => (errors.Count == 1 ? " " : "\n  ") + OneLine(e))),
                DaemonExitCodes.Configuration);
        }
        return options;
    }

    private static DaemonStartupException ConfigurationError(string message, Exception inner) =>
        new(OneLine(message), DaemonExitCodes.Configuration, inner);

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex;
    }

    private static string OneLine(string s) =>
        string.Join(' ', s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

    /// <summary>A state file that cannot be read is not fatal: the daemon starts with no persisted modes.</summary>
    private static PersistedState LoadState(StateStore store, string stateDir, ILogger logger)
    {
        try
        {
            // Unparseable or invalid content is moved aside by the store itself; say so, naming the aside file.
            return store.Load(problem => logger.LogWarning("{Problem} Starting with no active modes.", problem));
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning("Cannot read the daemon state in '{StateDir}' ({Reason}); starting with no active modes, "
                + "and the next change of state will replace the file.", stateDir, ex.Message);
            return new PersistedState();
        }
    }

    private static void AddDefaultLogging(ILoggingBuilder logging)
    {
        // Under systemd, AddSystemd switches the console format to one the journal understands (priority prefixes).
        logging.AddConsole();
        logging.SetMinimumLevel(LogLevel.Information);
        logging.AddFilter("Microsoft", LogLevel.Warning);
        logging.AddFilter("Microsoft.Hosting.Lifetime", LogLevel.Information);
    }
}
