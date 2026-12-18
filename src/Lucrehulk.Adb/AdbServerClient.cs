using System.Runtime.CompilerServices;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb;

/// <summary>Thin client of the adb server's text protocol. Never starts or stops the server.</summary>
public sealed class AdbServerClient(AdbOptions options) : IAdbServer
{
    internal string Host => options.Host;
    internal int Port => options.Port;

    public async Task<bool> IsReachableAsync(CancellationToken ct)
    {
        try
        {
            using var timeout = Timeout(ct);
            using var c = await AdbConnection.ConnectAsync(Host, Port, timeout.Token);
            await c.SendAsync("host:version", timeout.Token);
            await c.ReadStatusAsync(timeout.Token);
            return true;
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is IOException or System.Net.Sockets.SocketException or AdbException or TimeoutException
                or OperationCanceledException)
        {
            return false;
        }
    }

    public async IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(
        [EnumeratorCancellation] CancellationToken ct)
    {
        AdbConnection conn;
        try
        {
            using var timeout = Timeout(ct);
            conn = await AdbConnection.ConnectAsync(Host, Port, timeout.Token);
        }
        catch (Exception e) when (!ct.IsCancellationRequested
            && e is IOException or System.Net.Sockets.SocketException or TimeoutException)
        {
            yield break;
        }

        using (conn)
        {
            try
            {
                using (var timeout = Timeout(ct))
                {
                    await conn.SendAsync("host:track-devices-l", timeout.Token);
                    await conn.ReadStatusAsync(timeout.Token);
                }
            }
            catch (Exception e) when (!ct.IsCancellationRequested && e is IOException or EndOfStreamException)
            {
                yield break;
            }

            while (true)
            {
                string? payload;
                try
                {
                    payload = await conn.TryReadLengthPrefixedAsync(ct);
                }
                catch (Exception e) when (!ct.IsCancellationRequested && e is IOException)
                {
                    yield break; // EndOfStreamException is an IOException: the server went away
                }
                if (payload is null) yield break;
                yield return AdbParsing.ParseDevices(payload);
            }
        }
    }

    public IAdbDevice GetDevice(string serial) => new AdbDevice(this, serial);

    internal Task<AdbConnection> ConnectAsync(CancellationToken ct) => AdbConnection.ConnectAsync(Host, Port, ct);

    internal static CancellationTokenSource Timeout(CancellationToken ct)
    {
        var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cts.CancelAfter(AdbConnection.RequestTimeout);
        return cts;
    }
}
