using System.Net;
using System.Net.Sockets;
using System.Text;
using Lucrehulk.Cli;
using Lucrehulk.Core;
using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Contracts;
using Spectre.Console;

namespace Lucrehulk.Cli.Tests;

public sealed class FakeClient : ILucrehulkClient
{
    public List<string> Calls { get; } = [];
    public List<AdHocActionRequest> Requests { get; } = [];
    public List<StartModeRequest> StartRequests { get; } = [];
    public Func<Exception?> Fail { get; set; } = () => null;
    public IReadOnlyList<DeviceInfo> Devices { get; set; } = [];
    public StatusResponse Status { get; set; } = new([], []);
    /// <summary>Runs on every call, e.g. to flip the flags of a <see cref="RunContext"/> as a local client would.</summary>
    public Action? OnCall { get; set; }

    private void Record(string call)
    {
        Calls.Add(call);
        OnCall?.Invoke();
        if (Fail() is { } e) throw e;
    }

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) { Record("devices"); return Task.FromResult(Devices); }
    public Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct) { Requests.Add(request); Record($"action {device}"); return Task.CompletedTask; }
    public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct)
    {
        StartRequests.Add(request);
        Record($"start {mode}");
        return Task.FromResult(new ModeStatus(mode, true, null, new Dictionary<string, DeviceModeStatus>()));
    }
    public Task StopModeAsync(string mode, CancellationToken ct) { Record($"stop {mode}"); return Task.CompletedTask; }
    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) { Record($"modeaction {mode} {action}"); return Task.CompletedTask; }
    public Task<StatusResponse> GetStatusAsync(CancellationToken ct) { Record("status"); return Task.FromResult(Status); }
    public Task RecheckAsync(string device, CancellationToken ct) { Record($"recheck {device}"); return Task.CompletedTask; }
}

public sealed record RunResult(int Exit, string Out, string Err);

public static class Cli
{
    public static Task<RunResult> RunAsync(ILucrehulkClient client, params string[] args) =>
        RunAsync(_ => client, args);

    /// <summary>Runs with a <see cref="RunContext"/> that the client factory can hold on to and flip the flags of.</summary>
    public static async Task<RunResult> RunAsync(Func<RunContext, ILucrehulkClient> createClient, params string[] args)
    {
        var outWriter = new StringWriter();
        var err = new StringWriter();
        var console = AnsiConsole.Create(new AnsiConsoleSettings
        {
            Ansi = AnsiSupport.No,
            ColorSystem = ColorSystemSupport.NoColors,
            Out = new AnsiConsoleOutput(outWriter),
            Interactive = InteractionSupport.No,
        });
        console.Profile.Width = 200;
        var output = new CliOutput(console, err);
        var context = new RunContext(output);
        var exit = await CliApp.RunAsync(args, output, createClient(context), context);
        return new RunResult(exit, outWriter.ToString(), err.ToString());
    }
}

/// <summary>A tiny HTTP/1.1 server on a Unix socket.</summary>
public sealed class StubServer : IDisposable
{
    public sealed record Reply(int Status, string? Body = null, string ContentType = "application/json", TimeSpan? Delay = null, bool Drop = false);

    private readonly Socket _listener = new(AddressFamily.Unix, SocketType.Stream, ProtocolType.Unspecified);
    private readonly CancellationTokenSource _cts = new();
    private readonly Func<string, string, string, Reply> _handler;
    public string Path { get; }
    public List<string> Requests { get; } = [];
    /// <summary>The request line and headers of every request, as received.</summary>
    public List<string> Heads { get; } = [];
    private int _connections;
    /// <summary>The connections accepted so far.</summary>
    public int Connections => Volatile.Read(ref _connections);

    public StubServer(Func<string, string, string, Reply> handler, string? path = null, bool listen = true)
    {
        _handler = handler;
        Path = path ?? TempPath();
        _listener.Bind(new UnixDomainSocketEndPoint(Path));
        if (listen) Start();
    }

    public static string TempPath() => System.IO.Path.Combine(Directory.CreateTempSubdirectory("lh").FullName, "s.sock");

    public void Start()
    {
        _listener.Listen();
        _ = Task.Run(AcceptLoop);
    }

    private async Task AcceptLoop()
    {
        try
        {
            while (!_cts.IsCancellationRequested)
            {
                var s = await _listener.AcceptAsync(_cts.Token);
                Interlocked.Increment(ref _connections);
                _ = Task.Run(() => Serve(s));
            }
        }
        catch (Exception) when (_cts.IsCancellationRequested) { }
    }

    private async Task Serve(Socket socket)
    {
        using var stream = new NetworkStream(socket, ownsSocket: true);
        try
        {
            while (true)
            {
                var head = new StringBuilder();
                var one = new byte[1];
                while (!head.ToString().EndsWith("\r\n\r\n"))
                {
                    if (await stream.ReadAsync(one, _cts.Token) == 0) return;
                    head.Append((char)one[0]);
                }
                var lines = head.ToString().Split("\r\n");
                var parts = lines[0].Split(' ');
                var len = lines.Where(l => l.StartsWith("Content-Length:", StringComparison.OrdinalIgnoreCase))
                    .Select(l => int.Parse(l[15..].Trim())).FirstOrDefault();
                var body = new byte[len];
                for (var read = 0; read < len;) read += await stream.ReadAsync(body.AsMemory(read), _cts.Token);
                var text = Encoding.UTF8.GetString(body);
                lock (Requests)
                {
                    Requests.Add($"{parts[0]} {parts[1]} {text}");
                    Heads.Add(head.ToString());
                }
                var reply = _handler(parts[0], parts[1], text);
                if (reply.Drop) return;
                if (reply.Delay is { } d) await Task.Delay(d, _cts.Token);
                var payload = Encoding.UTF8.GetBytes(reply.Body ?? "");
                var header = $"HTTP/1.1 {reply.Status} X\r\nContent-Type: {reply.ContentType}\r\nContent-Length: {payload.Length}\r\n\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes(header), _cts.Token);
                await stream.WriteAsync(payload, _cts.Token);
                await stream.FlushAsync(_cts.Token);
            }
        }
        catch (Exception) { }
    }

    public void Dispose()
    {
        _cts.Cancel();
        _listener.Dispose();
    }
}
