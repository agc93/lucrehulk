using System.Net;
using System.Net.Http.Json;
using System.Net.Sockets;
using System.Text.Json;
using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Cli;

/// <summary>Talks to the daemon over its Unix socket.</summary>
public sealed class SocketLucrehulkClient : ILucrehulkClient, IDisposable
{
    private static readonly Uri BaseAddress = new("http://lucrehulk/");

    private readonly string _socketPath;
    private readonly HttpClient _http;

    public SocketLucrehulkClient(string socketPath, TimeSpan? connectTimeout = null, TimeSpan? requestTimeout = null)
    {
        _socketPath = socketPath;
        var connect = connectTimeout ?? TimeSpan.FromSeconds(2);
        var handler = new SocketsHttpHandler
        {
            ConnectCallback = (_, ct) => ConnectAsync(connect, ct),
            PooledConnectionLifetime = TimeSpan.FromMinutes(1),
        };
        _http = new HttpClient(handler, disposeHandler: true)
        {
            BaseAddress = BaseAddress,
            Timeout = requestTimeout ?? TimeSpan.FromSeconds(60),
        };
    }

    private async ValueTask<Stream> ConnectAsync(TimeSpan timeout, CancellationToken ct)
    {
        var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
        try
        {
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(timeout);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(_socketPath), cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"Timed out connecting to {_socketPath}.");
            }
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch (Exception e) when (e is not OperationCanceledException || !ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new DaemonConnectException($"Could not connect to the lucrehulk daemon at {_socketPath}: {e.Message}");
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    public async Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) =>
        await SendAsync<List<DeviceInfo>>(HttpMethod.Get, "v1/devices", null, ct).ConfigureAwait(false) ?? [];

    public Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"v1/devices/{Uri.EscapeDataString(device)}/actions", request, ct);

    public async Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) =>
        await SendAsync<ModeStatus>(HttpMethod.Post, $"v1/modes/{Uri.EscapeDataString(mode)}/start", request, ct)
            .ConfigureAwait(false) ?? throw EmptyBody();

    public Task StopModeAsync(string mode, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"v1/modes/{Uri.EscapeDataString(mode)}/stop", null, ct);

    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) =>
        SendAsync(HttpMethod.Post,
            $"v1/modes/{Uri.EscapeDataString(mode)}/actions/{Uri.EscapeDataString(action)}", null, ct);

    public async Task<StatusResponse> GetStatusAsync(CancellationToken ct) =>
        await SendAsync<StatusResponse>(HttpMethod.Get, "v1/status", null, ct).ConfigureAwait(false)
        ?? throw EmptyBody();

    public Task RecheckAsync(string device, CancellationToken ct) =>
        SendAsync(HttpMethod.Post, $"v1/devices/{Uri.EscapeDataString(device)}/recheck", null, ct);

    public void Dispose() => _http.Dispose();

    private static LucrehulkApiException EmptyBody() =>
        new(ErrorCodes.Internal, "The daemon sent an empty response.");

    private async Task SendAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendCoreAsync(method, path, body, ct).ConfigureAwait(false);
    }

    private async Task<T?> SendAsync<T>(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var response = await SendCoreAsync(method, path, body, ct).ConfigureAwait(false);
        try
        {
            return await response.Content.ReadFromJsonAsync<T>(LucrehulkJson.LenientOptions, ct).ConfigureAwait(false);
        }
        catch (JsonException)
        {
            throw new LucrehulkApiException(ErrorCodes.Internal, "The daemon sent a response that could not be understood.");
        }
        catch (HttpRequestException e)
        {
            throw Unavailable(e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TimedOut();
        }
    }

    private async Task<HttpResponseMessage> SendCoreAsync(HttpMethod method, string path, object? body, CancellationToken ct)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null)
        {
            // Buffered, so the request carries a Content-Length rather than being chunked.
            request.Content = new StringContent(JsonSerializer.Serialize(body, body.GetType(), LucrehulkJson.Options),
                System.Text.Encoding.UTF8, "application/json");
        }

        HttpResponseMessage response;
        try
        {
            response = await _http.SendAsync(request, ct).ConfigureAwait(false);
        }
        catch (HttpRequestException e)
        {
            throw Unavailable(e);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw TimedOut();
        }

        if (response.IsSuccessStatusCode)
        {
            return response;
        }

        using (response)
        {
            throw await ReadErrorAsync(response, ct).ConfigureAwait(false);
        }
    }

    private static async Task<LucrehulkApiException> ReadErrorAsync(HttpResponseMessage response, CancellationToken ct)
    {
        ErrorResponse? error = null;
        try
        {
            error = await response.Content.ReadFromJsonAsync<ErrorResponse>(LucrehulkJson.LenientOptions, ct)
                .ConfigureAwait(false);
        }
        catch (JsonException)
        {
        }
        catch (NotSupportedException)
        {
        }
        catch (HttpRequestException)
        {
        }

        if (error is { Code: { Length: > 0 } code })
        {
            return new LucrehulkApiException(code, string.IsNullOrEmpty(error.Message) ? $"The daemon refused the request ({code})." : error.Message);
        }

        var status = (int)response.StatusCode;
        var fallback = response.StatusCode switch
        {
            HttpStatusCode.BadRequest or HttpStatusCode.RequestEntityTooLarge => ErrorCodes.BadRequest,
            HttpStatusCode.NotFound => ErrorCodes.NotFound,
            HttpStatusCode.ServiceUnavailable => ErrorCodes.DaemonUnavailable,
            _ => ErrorCodes.Internal,
        };
        return new LucrehulkApiException(fallback, $"The daemon answered HTTP {status} {response.ReasonPhrase}".TrimEnd());
    }

    // Only a failure to connect is a DaemonConnectException (safe to retry); anything after the request may
    // have been sent is a plain DaemonUnavailableException.
    private static DaemonUnavailableException Unavailable(HttpRequestException e)
    {
        for (Exception? x = e; x is not null; x = x.InnerException)
        {
            if (x is DaemonConnectException c) return new DaemonConnectException(c.Message);
        }
        return new DaemonUnavailableException(
            $"The lucrehulk daemon did not respond (connection lost or timed out); the command may or may not have run. ({(e.InnerException ?? e).Message})");
    }

    private static DaemonUnavailableException TimedOut() =>
        new("The lucrehulk daemon did not respond (connection lost or timed out); the command may or may not have run.");
}
