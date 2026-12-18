using System.Net.Sockets;
using System.Text;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Adb;

/// <summary>One TCP connection to the adb server speaking the length-prefixed text protocol.</summary>
internal sealed class AdbConnection : IDisposable
{
    internal static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(5);
    internal static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(30);

    private readonly TcpClient _tcp;
    private readonly NetworkStream _stream;

    private AdbConnection(TcpClient tcp)
    {
        _tcp = tcp;
        _stream = tcp.GetStream();
    }

    public static async Task<AdbConnection> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var tcp = new TcpClient { NoDelay = true };
        try
        {
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeout);
            try
            {
                await tcp.ConnectAsync(host, port, timeout.Token);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                throw new TimeoutException($"timed out connecting to adb server at {host}:{port}");
            }
            return new AdbConnection(tcp);
        }
        catch
        {
            tcp.Dispose();
            throw;
        }
    }

    public async Task SendAsync(string payload, CancellationToken ct)
    {
        var body = Encoding.UTF8.GetBytes(payload);
        if (body.Length > 0xFFFF) throw new ArgumentException("adb request too long", nameof(payload));
        var frame = new byte[4 + body.Length];
        Encoding.ASCII.GetBytes(body.Length.ToString("x4"), frame);
        body.CopyTo(frame, 4);
        await _stream.WriteAsync(frame, ct);
    }

    /// <summary>Reads OKAY, or throws for FAIL (with its message) or a malformed or truncated reply.</summary>
    public async Task ReadStatusAsync(CancellationToken ct)
    {
        var status = new byte[4];
        await ReadExactAsync(status, ct);
        switch (Encoding.ASCII.GetString(status))
        {
            case "OKAY":
                return;
            case "FAIL":
                throw ClassifyFailure(await ReadLengthPrefixedAsync(ct));
            default:
                throw new AdbException("unexpected reply from adb server: " + Encoding.ASCII.GetString(status));
        }
    }

    /// <summary>Reads a 4-hex length and that many bytes as UTF-8.</summary>
    public async Task<string> ReadLengthPrefixedAsync(CancellationToken ct)
    {
        var head = new byte[4];
        await ReadExactAsync(head, ct);
        if (!int.TryParse(Encoding.ASCII.GetString(head), System.Globalization.NumberStyles.AllowHexSpecifier,
                null, out var length))
            throw new AdbException("malformed length prefix from adb server");
        var body = new byte[length];
        await ReadExactAsync(body, ct);
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>Like <see cref="ReadLengthPrefixedAsync"/> but returns null when the peer closed before a new frame.</summary>
    public async Task<string?> TryReadLengthPrefixedAsync(CancellationToken ct)
    {
        var head = new byte[4];
        var n = await _stream.ReadAsync(head, ct);
        if (n == 0) return null;
        if (n < 4) await ReadExactAsync(head.AsMemory(n), ct);
        if (!int.TryParse(Encoding.ASCII.GetString(head), System.Globalization.NumberStyles.AllowHexSpecifier,
                null, out var length))
            throw new AdbException("malformed length prefix from adb server");
        var body = new byte[length];
        await ReadExactAsync(body, ct);
        return Encoding.UTF8.GetString(body);
    }

    /// <summary>Reads until the server closes the connection, discarding the data.</summary>
    public async Task DrainAsync(CancellationToken ct)
    {
        var buffer = new byte[256];
        while (await _stream.ReadAsync(buffer, ct) > 0) { }
    }

    public Task ReadExactAsync(Memory<byte> buffer, CancellationToken ct) => ReadExactCoreAsync(buffer, ct);

    /// <summary>Reads exactly <paramref name="buffer"/>.Length bytes, or returns false on a clean close before the first byte.</summary>
    public async Task<bool> TryReadExactAsync(Memory<byte> buffer, CancellationToken ct)
    {
        var n = await _stream.ReadAsync(buffer, ct);
        if (n == 0) return false;
        if (n < buffer.Length) await ReadExactCoreAsync(buffer[n..], ct);
        return true;
    }

    private async Task ReadExactCoreAsync(Memory<byte> buffer, CancellationToken ct)
    {
        while (buffer.Length > 0)
        {
            var n = await _stream.ReadAsync(buffer, ct);
            if (n == 0) throw new EndOfStreamException("adb server closed the connection mid-reply");
            buffer = buffer[n..];
        }
    }

    internal static Exception ClassifyFailure(string message)
    {
        var m = message.ToLowerInvariant();
        // A host-serial request for an unknown device is answered with an empty FAIL message.
        // Narrow on purpose: "listener 'tcp:N' not found" (removing an absent rule) is not a device problem.
        if (m.Length == 0 || (m.Contains("device '") && m.Contains("not found")) || m.Contains("device offline")
            || m.Contains("device unauthorized") || m.Contains("no devices/emulators")
            || m.Contains("device still connecting") || m.Contains("closed"))
            return new AdbDeviceUnavailableException(message.Length == 0 ? "device unavailable" : message);
        return new AdbException(message);
    }

    public void Dispose() => _tcp.Dispose();
}
