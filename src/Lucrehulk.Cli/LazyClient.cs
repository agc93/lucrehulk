using Lucrehulk.Core;
using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Cli;

/// <summary>
/// Creates the real client on first use, so help and usage errors work without one and a failure to create it
/// (e.g. a missing XDG_RUNTIME_DIR) surfaces as a command failure.
/// </summary>
public sealed class LazyClient(Func<ILucrehulkClient> create) : ILucrehulkClient, IDisposable
{
    private readonly Lazy<ILucrehulkClient> _inner = new(create);

    public Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct) => Run(c => c.GetDevicesAsync(ct));
    public Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct) => Run(c => c.RunActionAsync(device, request, ct));
    public Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct) => Run(c => c.StartModeAsync(mode, request, ct));
    public Task StopModeAsync(string mode, CancellationToken ct) => Run(c => c.StopModeAsync(mode, ct));
    public Task RunModeActionAsync(string mode, string action, CancellationToken ct) => Run(c => c.RunModeActionAsync(mode, action, ct));
    public Task<StatusResponse> GetStatusAsync(CancellationToken ct) => Run(c => c.GetStatusAsync(ct));
    public Task RecheckAsync(string device, CancellationToken ct) => Run(c => c.RecheckAsync(device, ct));

    // Resolve inside the task so a throwing factory is a faulted task, not a synchronous throw.
    private Task<T> Run<T>(Func<ILucrehulkClient, Task<T>> call) => Task.Run(() => call(_inner.Value));
    private Task Run(Func<ILucrehulkClient, Task> call) => Task.Run(() => call(_inner.Value));

    public void Dispose()
    {
        if (_inner is { IsValueCreated: true, Value: IDisposable d }) d.Dispose();
    }
}
