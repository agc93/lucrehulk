using Lucrehulk.Core.Config;

namespace Lucrehulk.Core.Tests;

public sealed class DurationParserTests
{
    [Theory]
    [InlineData("10s", 10)]
    [InlineData("5m", 300)]
    [InlineData("1h", 3600)]
    [InlineData("30m", 1800)]
    public void Parse_AcceptsValidDurations(string input, int seconds)
    {
        Assert.True(DurationParser.TryParse(input, out var d));
        Assert.Equal(TimeSpan.FromSeconds(seconds), d);
        Assert.Equal(d, DurationParser.Parse(input));
    }

    [Theory]
    [InlineData("0s")]
    [InlineData("-1s")]
    [InlineData("abc")]
    [InlineData("")]
    [InlineData("10")]
    [InlineData("s")]
    public void TryParse_RejectsInvalidDurations(string input)
    {
        Assert.False(DurationParser.TryParse(input, out _));
        Assert.Throws<FormatException>(() => DurationParser.Parse(input));
    }
}
