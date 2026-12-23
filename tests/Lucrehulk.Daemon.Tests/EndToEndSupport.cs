using System.Net.Sockets;
using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;
using Microsoft.Extensions.Logging;

namespace Lucrehulk.Daemon.Tests;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class EnvironmentCollection
{
    public const string Name = "Environment variables";
}

/// <summary>An <see cref="HttpClient"/> that talks HTTP over a Unix domain socket.</summary>
internal static class UnixHttp
{
    public static HttpClient Client(string socketPath) => new(new SocketsHttpHandler
    {
        ConnectCallback = async (_, ct) =>
        {
            var socket = new Socket(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
            try
            {
                await socket.ConnectAsync(new UnixDomainSocketEndPoint(socketPath), ct);
                return new NetworkStream(socket, ownsSocket: true);
            }
            catch
            {
                socket.Dispose();
                throw;
            }
        },
    })
    { BaseAddress = new Uri("http://lucrehulk/"), Timeout = TimeSpan.FromSeconds(15) };
}

/// <summary>Collects log entries in memory, so tests can assert on them and print nothing.</summary>
internal sealed class ListLoggerProvider : ILoggerProvider
{
    private readonly List<(string Category, LogLevel Level, string Message)> _entries = [];

    public IReadOnlyList<(string Category, LogLevel Level, string Message)> Entries
    {
        get { lock (_entries) return [.. _entries]; }
    }

    public ILogger CreateLogger(string categoryName) => new Logger(this, categoryName);

    public void Dispose()
    {
    }

    private sealed class Logger(ListLoggerProvider owner, string category) : ILogger
    {
        public IDisposable? BeginScope<TState>(TState state) where TState : notnull => null;

        public bool IsEnabled(LogLevel logLevel) => logLevel >= LogLevel.Debug;

        public void Log<TState>(LogLevel logLevel, EventId eventId, TState state, Exception? exception,
            Func<TState, Exception?, string> formatter)
        {
            var message = formatter(state, exception) + (exception is null ? "" : " | " + exception);
            lock (owner._entries) owner._entries.Add((category, logLevel, message));
        }
    }
}

/// <summary>
/// Wraps the fake adb server: records every device call (including rule calls, which the fake device does not log)
/// and lets a test hold a call, or the first device list, until it chooses.
/// </summary>
internal sealed class RecordingServer(FakeAdbServer inner) : IAdbServer
{
    private readonly List<(string Serial, string Call)> _calls = [];
    private Func<string, string, CancellationToken, Task>? _gate;
    private TaskCompletionSource? _firstList;

    public IReadOnlyList<string> Calls(string serial)
    {
        lock (_calls) return [.. _calls.Where(c => c.Serial == serial).Select(c => c.Call)];
    }

    /// <summary>Calls that change a device, in order (reads such as dumpsys and list are left out).</summary>
    public IReadOnlyList<string> Mutations(string serial) =>
        [.. Calls(serial).Where(c => c.StartsWith("reverse-add", StringComparison.Ordinal)
            || c.StartsWith("forward-add", StringComparison.Ordinal)
            || c.StartsWith("shell input", StringComparison.Ordinal)
            || c.StartsWith("shell am", StringComparison.Ordinal)
            || c.StartsWith("shell settings put", StringComparison.Ordinal))];

    public void Clear()
    {
        lock (_calls) _calls.Clear();
    }

    /// <summary>
    /// Holds the next call on <paramref name="serial"/> containing <paramref name="fragment"/> until its token is
    /// cancelled, as a device that stopped answering would. The task completes when the call is being held.
    /// </summary>
    public Task HoldNext(string serial, string fragment)
    {
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var armed = 1;
        _gate = async (s, call, ct) =>
        {
            if (s != serial || !call.Contains(fragment, StringComparison.Ordinal) || Interlocked.Exchange(ref armed, 0) == 0)
                return;
            entered.TrySetResult();
            await Task.Delay(Timeout.Infinite, ct);
        };
        return entered.Task;
    }

    /// <summary>The next subscription delivers nothing until the returned source is completed.</summary>
    public TaskCompletionSource HoldFirstDeviceList()
    {
        var hold = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        _firstList = hold;
        return hold;
    }

    private Task Record(string serial, string call, CancellationToken ct)
    {
        lock (_calls) _calls.Add((serial, call));
        return _gate?.Invoke(serial, call, ct) ?? Task.CompletedTask;
    }

    public Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct) => inner.ListDevicesAsync(ct);

    public Task<bool> IsReachableAsync(CancellationToken ct) => inner.IsReachableAsync(ct);

    public async IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(
        [System.Runtime.CompilerServices.EnumeratorCancellation] CancellationToken ct)
    {
        if (Interlocked.Exchange(ref _firstList, null) is { } hold) await hold.Task.WaitAsync(ct);
        await foreach (var list in inner.TrackDevicesAsync(ct)) yield return list;
    }

    public IAdbDevice GetDevice(string serial) => new Device(this, inner.GetDevice(serial));

    private sealed class Device(RecordingServer owner, IAdbDevice d) : IAdbDevice
    {
        public string Serial => d.Serial;

        public async Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct)
        {
            await owner.Record(Serial, "shell " + string.Join(' ', argv), ct);
            return await d.ShellAsync(argv, ct);
        }

        public async Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct)
        {
            await owner.Record(Serial, "reverse-list", ct);
            return await d.ListReversesAsync(ct);
        }

        public async Task AddReverseAsync(PortRule rule, CancellationToken ct)
        {
            await owner.Record(Serial, $"reverse-add {rule.Device} {rule.Host}", ct);
            await d.AddReverseAsync(rule, ct);
        }

        public async Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct)
        {
            await owner.Record(Serial, "forward-list", ct);
            return await d.ListForwardsAsync(ct);
        }

        public async Task AddForwardAsync(PortRule rule, CancellationToken ct)
        {
            await owner.Record(Serial, $"forward-add {rule.Device} {rule.Host}", ct);
            await d.AddForwardAsync(rule, ct);
        }
    }
}
