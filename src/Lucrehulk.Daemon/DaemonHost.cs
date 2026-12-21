using System.Runtime.Versioning;
using Lucrehulk.Daemon.Api;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon;

/// <summary>
/// A built <c>lucrehulkd</c>: the Generic Host from <see cref="DaemonHostBuilder"/> plus the Unix socket API in front
/// of it, started and stopped in a fixed order.
/// </summary>
/// <remarks>
/// Start:
/// <list type="number">
/// <item>Claim the socket: fail with <see cref="DaemonExitCodes.Environment"/> if another daemon answers on it. This
/// happens before any device is touched or any mode resumes. The state file has already been read, by
/// <see cref="DaemonHostBuilder.Build"/>: a second daemon reads it (and moves a corrupt one aside) before it learns
/// that another daemon is running, but changes nothing else.</item>
/// <item>Bind the API. Requests are accepted but wait until step 4.</item>
/// <item>Start the host: the device tracker, then the resume service, which waits (bounded) for the tracker's first
/// device list and then resumes persisted modes.</item>
/// <item>Open the API to requests. Under systemd, readiness is reported once the host has started.</item>
/// </list>
/// Stop (on SIGTERM, <see cref="IHostApplicationLifetime.StopApplication"/>, <see cref="StopAsync"/> or dispose): the
/// lifetime's stopping token fires (cancelling committed API work), then the API stops accepting requests (in-flight
/// ones get a short grace) and its socket is removed, then the supervisor is disposed (timers and in-flight device
/// work cancelled; active modes are not ended and resume on the next start), then the tracker stops.
/// <para>
/// The API is not a hosted service so that the expected failure of finding another daemon is reported before the
/// Generic Host starts; the host itself logs any failure of a hosted service with its stack trace.
/// </para>
/// </remarks>
[UnsupportedOSPlatform("windows")]
public sealed class DaemonHost : IAsyncDisposable
{
    private readonly IHost _host;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private UnixSocketApi? _api;
    private bool _started;
    private bool _hostStarted; // the Generic Host's start was attempted, so it must be stopped
    private bool _stopped;
    private int _disposed;
    private volatile bool _hostDisposed;

    internal DaemonHost(IHost host, DaemonPaths paths)
    {
        _host = host;
        Paths = paths;
    }

    public DaemonPaths Paths { get; }

    public IServiceProvider Services => _host.Services;

    /// <summary>The addresses the API listens on once started (only its Unix socket); empty before.</summary>
    public IReadOnlyCollection<string> ApiAddresses => _api?.Addresses ?? [];

    private IHostApplicationLifetime Lifetime => _host.Services.GetRequiredService<IHostApplicationLifetime>();

    /// <summary>Starts the daemon and returns once persisted modes are resumed and the API serves requests.</summary>
    /// <exception cref="DaemonStartupException">Another daemon owns the socket, or the socket cannot be created.</exception>
    /// <exception cref="InvalidOperationException">The daemon was already started.</exception>
    /// <exception cref="OperationCanceledException">A stop was requested before the start finished.</exception>
    public async Task StartAsync(CancellationToken ct = default)
    {
        await _gate.WaitAsync(ct).ConfigureAwait(false);
        // A stop (SIGTERM, StopApplication, StopAsync) cancels a start still in progress, for example one waiting for
        // the adb server's first device list.
        var stopping = Lifetime.ApplicationStopping;
        using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, stopping);
        var callerCt = ct;
        ct = linked.Token;
        try
        {
            ObjectDisposedException.ThrowIf(_stopped, this);
            if (_started) throw new InvalidOperationException("The daemon has already been started.");
            _started = true;

            var socketPath = Paths.SocketPath;
            try
            {
                // Fails fast, before the API binds and before the tracker or resume start, if another daemon answers.
                // (The state file was already read when the host was built.)
                UnixSocketApi.PrepareSocketPath(socketPath);
            }
            catch (Exception ex) when (ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw SocketError(socketPath, ex);
            }

            var dispatcher = _host.Services.GetRequiredService<Dispatcher>();
            var readiness = _host.Services.GetRequiredService<DaemonReadiness>();
            try
            {
                _api = await UnixSocketApi.StartAsync(dispatcher, socketPath,
                    _host.Services.GetRequiredService<ILoggerFactory>(), readiness.Ready, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested
                && ex is InvalidOperationException or IOException or UnauthorizedAccessException)
            {
                throw SocketError(socketPath, ex);
            }

            try
            {
                _hostStarted = true;
                await _host.StartAsync(ct).ConfigureAwait(false);
                // The resume service returns early, without throwing, on a stop. Check the sources, not the linked
                // token: this can run inline in the stop's own cancellation callbacks, before the linked token is.
                if (stopping.IsCancellationRequested)
                    throw new OperationCanceledException("The daemon was stopped before it finished starting.", stopping);
                callerCt.ThrowIfCancellationRequested();
            }
            catch
            {
                await StopCoreAsync(CancellationToken.None).ConfigureAwait(false);
                throw;
            }
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>
    /// Runs until the daemon is told to stop (SIGTERM or SIGINT, <see cref="IHostApplicationLifetime.StopApplication"/>,
    /// or <paramref name="ct"/>), then stops it.
    /// </summary>
    /// <remarks>A stop requested while the daemon is still starting is a clean stop, not an error.</remarks>
    public async Task RunAsync(CancellationToken ct = default)
    {
        var lifetime = Lifetime;
        using (ct.Register(lifetime.StopApplication))
        {
            try
            {
                await StartAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (lifetime.ApplicationStopping.IsCancellationRequested)
            {
                await StopAsync(CancellationToken.None).ConfigureAwait(false);
                return;
            }
        }
        var stopping = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        using (lifetime.ApplicationStopping.Register(() => stopping.TrySetResult()))
        using (ct.Register(lifetime.StopApplication))
            await stopping.Task.ConfigureAwait(false);
        await StopAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>Stops the daemon in order (see the remarks on <see cref="DaemonHost"/>). Safe to call more than once.</summary>
    public async Task StopAsync(CancellationToken ct = default)
    {
        if (_hostDisposed) return;
        Lifetime.StopApplication(); // first, so a start still in progress is cancelled and releases the gate
        await _gate.WaitAsync(CancellationToken.None).ConfigureAwait(false);
        try
        {
            await StopCoreAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) == 1) return;
        await StopAsync().ConfigureAwait(false);
        _hostDisposed = true;
        if (_host is IAsyncDisposable asyncDisposable) await asyncDisposable.DisposeAsync().ConfigureAwait(false);
        else _host.Dispose();
    }

    // Caller holds _gate.
    private async Task StopCoreAsync(CancellationToken ct)
    {
        if (_stopped) return;
        _stopped = true;
        if (!_started) return;

        Lifetime.StopApplication(); // committed API work is cancelled; under systemd, STOPPING=1 is reported
        _host.Services.GetRequiredService<DaemonReadiness>().Abandon();
        try
        {
            if (_api is not null) await _api.DisposeAsync().ConfigureAwait(false); // stop accepting; remove the socket
        }
        finally
        {
            // Hosted services stop in reverse order: the resume service disposes the supervisor, then the tracker.
            if (_hostStarted) await _host.StopAsync(ct).ConfigureAwait(false);
        }
    }

    private static DaemonStartupException SocketError(string socketPath, Exception ex) =>
        ex is InvalidOperationException
            ? new DaemonStartupException(ex.Message, DaemonExitCodes.Environment, ex) // e.g. another daemon is running
            : new DaemonStartupException($"Cannot listen on '{socketPath}': {ex.Message}", DaemonExitCodes.Environment, ex);
}
