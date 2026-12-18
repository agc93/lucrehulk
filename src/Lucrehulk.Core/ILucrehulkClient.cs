using Lucrehulk.Core.Contracts;

namespace Lucrehulk.Core;

public interface ILucrehulkClient
{
    Task<IReadOnlyList<DeviceInfo>> GetDevicesAsync(CancellationToken ct);

    Task RunActionAsync(string device, AdHocActionRequest request, CancellationToken ct);

    Task<ModeStatus> StartModeAsync(string mode, StartModeRequest request, CancellationToken ct);

    Task StopModeAsync(string mode, CancellationToken ct);

    Task RunModeActionAsync(string mode, string action, CancellationToken ct);

    Task<StatusResponse> GetStatusAsync(CancellationToken ct);

    /// <summary>A hint: run the check-and-apply for this device now.</summary>
    Task RecheckAsync(string device, CancellationToken ct);
}

/// <summary>The daemon answered with an error. <see cref="Code"/> is one of <see cref="ErrorCodes"/>.</summary>
public sealed class LucrehulkApiException(string code, string message) : Exception(message)
{
    public string Code { get; } = code;
}

/// <summary>The daemon could not be reached.</summary>
public sealed class DaemonUnavailableException(string message) : Exception(message);
