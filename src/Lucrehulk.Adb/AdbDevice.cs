using System.Text;
using Lucrehulk.Core.Adb;

namespace Lucrehulk.Adb;

/// <summary>A device addressed by USB serial through an <see cref="AdbServerClient"/>.</summary>
public sealed class AdbDevice : IAdbDevice
{
    private readonly AdbServerClient _server;

    internal AdbDevice(AdbServerClient server, string serial)
    {
        _server = server;
        Serial = serial;
    }

    public string Serial { get; }

    /// <exception cref="TimeoutException">The command did not finish within the client's shell timeout, or the adb
    /// server did not answer the request in time.</exception>
    public async Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct)
    {
        // An overall deadline on top of the caller's token: a command that never exits (or a device that stops
        // answering mid-stream) must not hold its caller, and with it the device's queue, for ever.
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_server.ShellTimeout);
        try
        {
            return await ShellCoreAsync(argv, deadline.Token);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException(deadline.IsCancellationRequested
                ? $"adb shell command did not finish within {_server.ShellTimeout.TotalSeconds:0.###}s"
                : "the adb server did not answer the shell request in time");
        }
    }

    private async Task<ShellResult> ShellCoreAsync(IReadOnlyList<string> argv, CancellationToken ct)
    {
        using var conn = await OpenTransportAsync(ct);
        using (var timeout = AdbServerClient.Timeout(ct))
        {
            await conn.SendAsync("shell,v2,raw:" + ShellQuote.Join(argv), timeout.Token);
            await conn.ReadStatusAsync(timeout.Token);
        }

        var stdout = new MemoryStream();
        var stderr = new MemoryStream();
        var header = new byte[5];
        // The command itself may run long, so only the overall shell deadline bounds the packet loop.
        while (await conn.TryReadExactAsync(header, ct))
        {
            var length = BitConverter.ToInt32(header, 1);
            var data = new byte[length];
            await conn.ReadExactAsync(data, ct);
            switch (header[0])
            {
                case 1: stdout.Write(data); break;
                case 2: stderr.Write(data); break;
                case 3:
                    if (data.Length < 1) throw new AdbException("empty shell exit packet");
                    return new ShellResult(data[0], Encoding.UTF8.GetString(stdout.ToArray()),
                        Encoding.UTF8.GetString(stderr.ToArray()));
            }
        }
        throw new AdbException("shell stream ended without an exit code");
    }

    public async Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct)
    {
        using var conn = await OpenTransportAsync(ct);
        using var timeout = AdbServerClient.Timeout(ct);
        await conn.SendAsync("reverse:list-forward", timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        return AdbParsing.ParseReverses(await conn.ReadLengthPrefixedAsync(timeout.Token));
    }

    public async Task AddReverseAsync(PortRule rule, CancellationToken ct) =>
        await ReverseCommandAsync($"reverse:forward:{rule.Device};{rule.Host}", ct);

    public Task RemoveReverseAsync(PortRule rule, CancellationToken ct) =>
        IgnoreAbsentRuleAsync(ReverseCommandAsync($"reverse:killforward:{rule.Device}", ct));

    public async Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct)
    {
        await EnsureOnlineAsync(ct);
        using var conn = await _server.ConnectAsync(ct);
        using var timeout = AdbServerClient.Timeout(ct);
        await conn.SendAsync("host:list-forward", timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        return AdbParsing.ParseForwards(await conn.ReadLengthPrefixedAsync(timeout.Token), Serial);
    }

    public Task AddForwardAsync(PortRule rule, CancellationToken ct) =>
        HostSerialCommandAsync($"forward:{rule.Host};{rule.Device}", ct);

    public Task RemoveForwardAsync(PortRule rule, CancellationToken ct) =>
        IgnoreAbsentRuleAsync(HostSerialCommandAsync($"killforward:{rule.Host}", ct));

    /// <summary>Removing a rule that does not exist is an idempotent success.</summary>
    private static async Task IgnoreAbsentRuleAsync(Task command)
    {
        try
        {
            await command;
        }
        catch (AdbException e) when (e.Message.StartsWith("listener ", StringComparison.Ordinal))
        {
        }
    }

    /// <summary>host:list-forward covers all devices, so probe this one first; unknown or non-online devices throw.</summary>
    private async Task EnsureOnlineAsync(CancellationToken ct)
    {
        using var conn = await _server.ConnectAsync(ct);
        using var timeout = AdbServerClient.Timeout(ct);
        await conn.SendAsync($"host-serial:{Serial}:get-state", timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        var state = await conn.ReadLengthPrefixedAsync(timeout.Token);
        if (state != "device") throw new AdbDeviceUnavailableException($"device '{Serial}' is {state}");
    }

    private async Task<AdbConnection> OpenTransportAsync(CancellationToken ct)
    {
        var conn = await _server.ConnectAsync(ct);
        try
        {
            using var timeout = AdbServerClient.Timeout(ct);
            await conn.SendAsync("host:transport:" + Serial, timeout.Token);
            await conn.ReadStatusAsync(timeout.Token);
            return conn;
        }
        catch
        {
            conn.Dispose();
            throw;
        }
    }

    /// <summary>Device-side service: replies OKAY (accepted), OKAY (done), then possibly a port echo, then closes.</summary>
    private async Task ReverseCommandAsync(string service, CancellationToken ct)
    {
        using var conn = await OpenTransportAsync(ct);
        using var timeout = AdbServerClient.Timeout(ct);
        await conn.SendAsync(service, timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        await conn.DrainAsync(timeout.Token);
    }

    private async Task HostSerialCommandAsync(string service, CancellationToken ct)
    {
        using var conn = await _server.ConnectAsync(ct);
        using var timeout = AdbServerClient.Timeout(ct);
        await conn.SendAsync($"host-serial:{Serial}:{service}", timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        await conn.ReadStatusAsync(timeout.Token);
        await conn.DrainAsync(timeout.Token);
    }
}
