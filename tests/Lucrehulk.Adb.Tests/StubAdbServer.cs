using System.Net;
using System.Net.Sockets;
using System.Text;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb.Tests;

/// <summary>Loopback TCP listener speaking just enough of the adb server protocol to script replies.</summary>
public sealed class StubAdbServer : IAsyncDisposable
{
    private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
    private readonly CancellationTokenSource _cts = new();
    private readonly List<Task> _tasks = [];
    private readonly List<string> _requests = [];

    public StubAdbServer(Func<StubConnection, Task> handler)
    {
        _listener.Start();
        _tasks.Add(Task.Run(async () =>
        {
            try
            {
                while (true)
                {
                    var tcp = await _listener.AcceptTcpClientAsync(_cts.Token);
                    lock (_tasks)
                        _tasks.Add(Task.Run(async () =>
                        {
                            using var conn = new StubConnection(tcp, this, _cts.Token);
                            try { await handler(conn); }
                            catch (Exception e) when (e is IOException or OperationCanceledException or ObjectDisposedException) { }
                        }));
                }
            }
            catch (Exception e) when (e is OperationCanceledException or ObjectDisposedException or SocketException or InvalidOperationException) { }
        }));
    }

    public int Port => ((IPEndPoint)_listener.LocalEndpoint).Port;

    public AdbOptions Options => new() { Host = "127.0.0.1", Port = Port };

    /// <summary>Every request payload received, in order across connections.</summary>
    public IReadOnlyList<string> Requests
    {
        get { lock (_requests) return [.. _requests]; }
    }

    internal void Record(string request)
    {
        lock (_requests) _requests.Add(request);
    }

    public async ValueTask DisposeAsync()
    {
                await _cts.CancelAsync();
        _listener.Stop();
        Task[] all;
        lock (_tasks) all = [.. _tasks];
        await Task.WhenAll(all);
        _cts.Dispose();
    }
}

public sealed class StubConnection(TcpClient tcp, StubAdbServer owner, CancellationToken stopped) : IDisposable
{
    private readonly NetworkStream _stream = tcp.GetStream();

    /// <summary>Reads one length-prefixed request; null when the client closed.</summary>
    public async Task<string?> ReadRequestAsync()
    {
        var head = new byte[4];
        if (!await FillAsync(head)) return null;
        var len = Convert.ToInt32(Encoding.ASCII.GetString(head), 16);
        var body = new byte[len];
        if (!await FillAsync(body)) return null;
        var request = Encoding.UTF8.GetString(body);
        owner.Record(request);
        return request;
    }

    public Task WriteAsync(string text) => WriteAsync(Encoding.UTF8.GetBytes(text));

    public async Task WriteAsync(byte[] data)
    {
        await _stream.WriteAsync(data);
        await _stream.FlushAsync();
    }

    /// <summary>Writes OKAY plus a 4-hex length-prefixed payload.</summary>
    public Task OkayWithPayloadAsync(string payload) =>
        WriteAsync("OKAY" + Encoding.UTF8.GetByteCount(payload).ToString("x4") + payload);

    public Task FailAsync(string message) =>
        WriteAsync("FAIL" + Encoding.UTF8.GetByteCount(message).ToString("x4") + message);

    public static byte[] ShellPacket(byte id, byte[] data) =>
        [id, .. BitConverter.GetBytes(data.Length), .. data];

    public static byte[] ShellPacket(byte id, string text) => ShellPacket(id, Encoding.UTF8.GetBytes(text));

    /// <summary>Keeps the connection open until the stub is disposed.</summary>
    public Task HoldAsync() => Task.Delay(Timeout.Infinite, stopped);

    public void Close() => tcp.Close();

    public void Dispose() => tcp.Dispose();

    private async Task<bool> FillAsync(byte[] buffer)
    {
        var read = 0;
        while (read < buffer.Length)
        {
            var n = await _stream.ReadAsync(buffer.AsMemory(read));
            if (n == 0) return false;
            read += n;
        }
        return true;
    }
}
