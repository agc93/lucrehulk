using Lucrehulk.Core.Modes;
using Microsoft.Extensions.Time.Testing;

namespace Lucrehulk.Core.Tests;

public sealed class LeaseTests
{
    private readonly FakeTimeProvider _time = new(new DateTimeOffset(2026, 12, 19, 10, 0, 0, TimeSpan.Zero));

    [Theory]
    [InlineData(0)]
    [InlineData(-1)]
    public void ForRejectsNonPositiveDuration(int seconds) =>
        Assert.Throws<ArgumentOutOfRangeException>(() => Lease.For(TimeSpan.FromSeconds(seconds), _time));

    [Fact]
    public void InfiniteNeverExpires()
    {
        Assert.True(Lease.Infinite.IsInfinite);
        _time.Advance(TimeSpan.FromDays(100000));
        Assert.False(Lease.Infinite.IsExpired(_time));
    }

    [Fact]
    public void FiniteExpiresExactlyAtExpiresAt()
    {
        var lease = Lease.For(TimeSpan.FromMinutes(5), _time);
        Assert.False(lease.IsInfinite);
        Assert.Equal(_time.GetUtcNow() + TimeSpan.FromMinutes(5), lease.ExpiresAt);

        _time.Advance(TimeSpan.FromMinutes(5) - TimeSpan.FromTicks(1));
        Assert.False(lease.IsExpired(_time));
        _time.Advance(TimeSpan.FromTicks(1));
        Assert.True(lease.IsExpired(_time));
    }
}
