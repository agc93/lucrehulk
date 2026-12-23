using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Daemon.Tests;

/// <summary>
/// An adb server whose devices fail every call with the exception <c>failure</c> returns for their serial, as the real
/// client does when the adb server goes away, a request times out or a device drops (the fake device only ever throws
/// <see cref="InvalidOperationException"/>). A serial for which <c>failure</c> returns null behaves as the inner fake.
/// </summary>
internal sealed class ThrowingAdbServer(FakeAdbServer inner, Func<string, Exception?> failure) : IAdbServer
{
    public Task<IReadOnlyList<DeviceSnapshot>> ListDevicesAsync(CancellationToken ct) => inner.ListDevicesAsync(ct);

    public Task<bool> IsReachableAsync(CancellationToken ct) => inner.IsReachableAsync(ct);

    public IAsyncEnumerable<IReadOnlyList<DeviceSnapshot>> TrackDevicesAsync(CancellationToken ct) => inner.TrackDevicesAsync(ct);

    public IAdbDevice GetDevice(string serial) => new Device(inner.GetDevice(serial), () => failure(serial));

    private sealed class Device(IAdbDevice d, Func<Exception?> failure) : IAdbDevice
    {
        public string Serial => d.Serial;

        public Task<ShellResult> ShellAsync(IReadOnlyList<string> argv, CancellationToken ct) =>
            failure() is { } e ? Task.FromException<ShellResult>(e) : d.ShellAsync(argv, ct);

        public Task<IReadOnlyList<PortRule>> ListReversesAsync(CancellationToken ct) =>
            failure() is { } e ? Task.FromException<IReadOnlyList<PortRule>>(e) : d.ListReversesAsync(ct);

        public Task AddReverseAsync(PortRule rule, CancellationToken ct) =>
            failure() is { } e ? Task.FromException(e) : d.AddReverseAsync(rule, ct);

        public Task<IReadOnlyList<PortRule>> ListForwardsAsync(CancellationToken ct) =>
            failure() is { } e ? Task.FromException<IReadOnlyList<PortRule>>(e) : d.ListForwardsAsync(ct);

        public Task AddForwardAsync(PortRule rule, CancellationToken ct) =>
            failure() is { } e ? Task.FromException(e) : d.AddForwardAsync(rule, ct);
    }
}
