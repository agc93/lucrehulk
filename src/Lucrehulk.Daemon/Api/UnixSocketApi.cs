using System.Net.Sockets;
using System.Runtime.Versioning;
using System.Text.Json;
using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Hosting;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Server.Kestrel.Core;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Api;

/// <summary>
/// The daemon's HTTP API: Kestrel listening on one Unix domain socket and nothing else (no TCP, no CORS, no auth: the
/// socket's file permissions are the access control).
/// </summary>
/// <remarks>
/// Socket permissions. The socket's directory is created, or tightened if it already exists, to mode 0700 before the
/// socket is bound, so no other user can reach the socket while it briefly has its umask-derived mode between bind and
/// the explicit chmod to 0600 (done before <see cref="StartAsync"/> returns). The directory is therefore the real gate;
/// 0600 on the socket is defence in depth.
/// <para>
/// Stale sockets. A socket file left by a crashed daemon is removed only when connecting to it is refused. If something
/// answers, startup fails and the other daemon's socket is left untouched.
/// </para>
/// <para>
/// Request handling. Bodies are limited to <see cref="MaxBodyBytes"/> and parsed strictly (unknown members are errors).
/// Expected failures become <see cref="ErrorResponse"/>s; anything else is logged and answered with a generic 500 so no
/// stack trace, path or device output leaks. Request bodies are never logged.
/// </para>
/// </remarks>
[UnsupportedOSPlatform("windows")]
public sealed class UnixSocketApi : IAsyncDisposable
{
    public const int MaxBodyBytes = 64 * 1024;

    private const UnixFileMode DirectoryMode = UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute;
    private const UnixFileMode SocketMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;

    /// <summary>How long a stop waits for in-flight requests before aborting their connections.</summary>
    internal static readonly TimeSpan StopGrace = TimeSpan.FromSeconds(2);

    private static readonly JsonSerializerOptions Json = LucrehulkJson.Options;

    private readonly WebApplication _app;
    private bool _disposed;

    private UnixSocketApi(WebApplication app, string socketPath)
    {
        _app = app;
        SocketPath = socketPath;
    }

    public string SocketPath { get; }

    /// <summary>The addresses the server listens on; only <c>http://unix:...</c> entries.</summary>
    public IReadOnlyCollection<string> Addresses => [.. _app.Urls];

    /// <exception cref="InvalidOperationException">Another daemon is already listening on <paramref name="socketPath"/>.</exception>
    public static Task<UnixSocketApi> StartAsync(Dispatcher dispatcher, string socketPath,
        ILoggerFactory? loggerFactory, CancellationToken ct) =>
        StartAsync(dispatcher, socketPath, loggerFactory, ready: null, ct);

    /// <summary>
    /// As <see cref="StartAsync(Dispatcher, string, ILoggerFactory, CancellationToken)"/>, but requests are accepted
    /// and then held until <paramref name="ready"/> completes. The socket is claimed at once (so a second daemon is
    /// refused) while the daemon finishes starting. If <paramref name="ready"/> fails or is cancelled, held and later
    /// requests are answered 503 <see cref="ErrorCodes.DaemonUnavailable"/>.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another daemon is already listening on <paramref name="socketPath"/>.</exception>
    public static async Task<UnixSocketApi> StartAsync(Dispatcher dispatcher, string socketPath,
        ILoggerFactory? loggerFactory, Task? ready, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(dispatcher);
        ArgumentException.ThrowIfNullOrEmpty(socketPath);
        PrepareSocketPath(socketPath);

        var builder = WebApplication.CreateSlimBuilder(new WebApplicationOptions { ContentRootPath = AppContext.BaseDirectory });
        // No configuration at all: environment variables (ASPNETCORE_URLS, *_HTTP_PORTS, Kestrel__Endpoints__...) and
        // appsettings files would otherwise add TCP listeners next to the socket. Kestrel binds its "Kestrel" section,
        // and the server its URLs, from this configuration when it starts, so emptying it here covers both.
        builder.Configuration.Sources.Clear();
        builder.Configuration.AddInMemoryCollection(new Dictionary<string, string?>
        {
            [WebHostDefaults.ServerUrlsKey] = "", // never a TCP address
            [WebHostDefaults.HttpPortsKey] = "",
            [WebHostDefaults.HttpsPortsKey] = "",
        });
        builder.WebHost.ConfigureKestrel(o =>
        {
            o.AddServerHeader = false;
            o.Limits.MaxRequestBodySize = MaxBodyBytes;
            o.ListenUnixSocket(socketPath);
        });
        builder.Logging.ClearProviders();
        if (loggerFactory is not null) builder.Services.AddSingleton(loggerFactory);
        // The owner of this object decides when it stops: no signal handling or console status messages of its own.
        builder.Services.AddSingleton<IHostLifetime, OwnedLifetime>();
        // In-flight requests get a short grace on stop, then their connections are aborted.
        builder.Services.Configure<HostOptions>(o => o.ShutdownTimeout = StopGrace);

        var app = builder.Build();
        var logger = app.Services.GetRequiredService<ILoggerFactory>().CreateLogger<UnixSocketApi>();
        app.Use((ctx, next) => ErrorMiddleware(ctx, next, logger));
        if (ready is not null) app.Use((ctx, next) => WaitUntilReady(ctx, next, ready));
        MapRoutes(app, dispatcher);

        try
        {
            await app.StartAsync(ct).ConfigureAwait(false);
            File.SetUnixFileMode(socketPath, SocketMode);
        }
        catch
        {
            await app.DisposeAsync().ConfigureAwait(false);
            throw;
        }
        return new UnixSocketApi(app, socketPath);
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed) return;
        _disposed = true;
        try
        {
            await _app.StopAsync().ConfigureAwait(false);
        }
        finally
        {
            await _app.DisposeAsync().ConfigureAwait(false);
            TryDelete(SocketPath);
        }
    }

    private static void MapRoutes(WebApplication app, Dispatcher d)
    {
        app.MapGet("/v1/devices", async (HttpContext c) =>
        {
            var devices = await d.GetDevicesAsync(c.RequestAborted);
            return Ok(devices);
        });
        app.MapGet("/v1/status", async (HttpContext c) =>
        {
            var status = await d.GetStatusAsync(c.RequestAborted);
            return Ok(status);
        });
        app.MapPost("/v1/devices/{name}/actions", async (string name, HttpContext c) =>
        {
            await d.RunActionAsync(name, await ReadBodyAsync<AdHocActionRequest>(c), c.RequestAborted);
            return Results.NoContent();
        });
        app.MapPost("/v1/devices/{name}/recheck", async (string name, HttpContext c) =>
        {
            await d.RecheckAsync(name, c.RequestAborted);
            return Results.NoContent();
        });
        app.MapPost("/v1/modes/{mode}/start", async (string mode, HttpContext c) =>
            Ok(await d.StartModeAsync(mode, await ReadBodyAsync<StartModeRequest>(c), c.RequestAborted)));
        app.MapPost("/v1/modes/{mode}/stop", async (string mode, HttpContext c) =>
        {
            await d.StopModeAsync(mode, c.RequestAborted);
            return Results.NoContent();
        });
        app.MapPost("/v1/modes/{mode}/actions/{action}", async (string mode, string action, HttpContext c) =>
        {
            await d.RunModeActionAsync(mode, action, c.RequestAborted);
            return Results.NoContent();
        });
    }

    private static async Task WaitUntilReady(HttpContext ctx, RequestDelegate next, Task ready)
    {
        if (!ready.IsCompletedSuccessfully)
        {
            try
            {
                await ready.WaitAsync(ctx.RequestAborted).ConfigureAwait(false);
            }
            catch (Exception) when (!ctx.RequestAborted.IsCancellationRequested)
            {
                throw new LucrehulkApiException(ErrorCodes.DaemonUnavailable,
                    "The daemon is stopping or did not finish starting.");
            }
        }
        await next(ctx).ConfigureAwait(false);
    }

    private static IResult Ok<T>(T value) => Results.Text(JsonSerializer.Serialize(value, Json), "application/json");

    private static async Task<T> ReadBodyAsync<T>(HttpContext c) where T : class
    {
        try
        {
            return await JsonSerializer.DeserializeAsync<T>(c.Request.Body, Json, c.RequestAborted).ConfigureAwait(false)
                ?? throw new LucrehulkApiException(ErrorCodes.BadRequest, "A request body is required.");
        }
        catch (JsonException)
        {
            // Not echoed: the parser's message can quote the payload.
            throw new LucrehulkApiException(ErrorCodes.BadRequest, "The request body is not valid JSON for this route.");
        }
    }

    private static async Task ErrorMiddleware(HttpContext ctx, RequestDelegate next, ILogger logger)
    {
        try
        {
            await next(ctx).ConfigureAwait(false);
            if (ctx.Response.StatusCode == StatusCodes.Status404NotFound && !ctx.Response.HasStarted)
                await WriteErrorAsync(ctx, 404, ErrorCodes.NotFound, "No such route.").ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ctx.RequestAborted.IsCancellationRequested)
        {
            // The client went away; nobody to answer.
        }
        catch (LucrehulkApiException ex)
        {
            await WriteErrorAsync(ctx, StatusOf(ex.Code), ex.Code, ex.Message).ConfigureAwait(false);
        }
        catch (Microsoft.AspNetCore.Http.BadHttpRequestException ex)
        {
            var tooLarge = ex.StatusCode == StatusCodes.Status413PayloadTooLarge;
            await WriteErrorAsync(ctx, tooLarge ? 413 : 400, ErrorCodes.BadRequest,
                tooLarge ? $"The request body is larger than {MaxBodyBytes} bytes." : "Malformed request.").ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "request {Method} {Path} failed unexpectedly", ctx.Request.Method, ctx.Request.Path);
            await WriteErrorAsync(ctx, 500, ErrorCodes.Internal, "Internal error.").ConfigureAwait(false);
        }
    }

    private static int StatusOf(string code) => code switch
    {
        ErrorCodes.DeviceInMode or ErrorCodes.ModeConflict or ErrorCodes.ModeNotActive => 409,
        ErrorCodes.UnknownDevice or ErrorCodes.UnknownMode or ErrorCodes.UnknownAction or ErrorCodes.NotFound => 404,
        ErrorCodes.DeviceUnavailable or ErrorCodes.DaemonUnavailable => 503,
        ErrorCodes.DeviceError => 502,
        ErrorCodes.BadRequest => 400,
        _ => 500,
    };

    private static async Task WriteErrorAsync(HttpContext ctx, int status, string code, string message)
    {
        if (ctx.Response.HasStarted) return;
        ctx.Response.Clear();
        ctx.Response.StatusCode = status;
        await ctx.Response.WriteAsJsonAsync(new ErrorResponse(code, message), Json, ctx.RequestAborted).ConfigureAwait(false);
    }

    /// <summary>
    /// Creates (or tightens) the socket's directory and removes a stale socket file. Also called by the daemon host
    /// before anything else starts, so a second daemon fails fast.
    /// </summary>
    /// <exception cref="InvalidOperationException">Another daemon is listening on <paramref name="socketPath"/>, or
    /// that cannot be determined.</exception>
    internal static void PrepareSocketPath(string socketPath)
    {
        var dir = Path.GetDirectoryName(Path.GetFullPath(socketPath))
            ?? throw new ArgumentException("The socket path has no directory.", nameof(socketPath));
        Directory.CreateDirectory(dir, DirectoryMode);
        File.SetUnixFileMode(dir, DirectoryMode); // also tightens a directory that already existed

        if (!File.Exists(socketPath)) return;
        if (IsListening(socketPath))
            throw new InvalidOperationException(
                $"Another lucrehulkd is already running: something is listening on '{socketPath}'.");
        File.Delete(socketPath); // stale: left by a daemon that did not shut down cleanly
    }

    private static bool IsListening(string socketPath)
    {
        using var probe = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified)
        {
            SendTimeout = 2000,
        };
        try
        {
            probe.Connect(new UnixDomainSocketEndPoint(socketPath));
            return true;
        }
        catch (SocketException ex) when (ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.AddressNotAvailable
            or SocketError.InvalidArgument)
        {
            return false;
        }
        catch (SocketException ex)
        {
            // Unknown state (for example permission denied): never delete what we cannot show is stale.
            throw new InvalidOperationException($"Cannot tell whether '{socketPath}' is in use: {ex.SocketErrorCode}.", ex);
        }
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private sealed class OwnedLifetime : IHostLifetime
    {
        public Task WaitForStartAsync(CancellationToken cancellationToken) => Task.CompletedTask;

        public Task StopAsync(CancellationToken cancellationToken) => Task.CompletedTask;
    }
}
