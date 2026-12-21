using System.Text.Json.Serialization;

namespace Lucrehulk.Core.Modes;

/// <summary>How long a mode stays active. A null <see cref="ExpiresAt"/> means it never expires.</summary>
public sealed record Lease(DateTimeOffset? ExpiresAt)
{
    [JsonIgnore]
    public bool IsInfinite => ExpiresAt is null;

    public static Lease Infinite { get; } = new((DateTimeOffset?)null);

    public static Lease For(TimeSpan duration, TimeProvider time)
    {
        ArgumentOutOfRangeException.ThrowIfLessThanOrEqual(duration, TimeSpan.Zero);
        return new Lease(time.GetUtcNow() + duration);
    }

    public bool IsExpired(TimeProvider time) => ExpiresAt is { } at && time.GetUtcNow() >= at;
}
