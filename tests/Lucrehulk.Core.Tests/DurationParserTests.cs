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

    public static TheoryData<string> TooLarge =>
    [
        "9999999999999999999999h",
        "9999999999999999999999s",
        "300000000h", // just past TimeSpan.MaxValue (about 256 million hours)
        new string('9', 400) + "s", // parses to double infinity
    ];

    [Theory]
    [MemberData(nameof(TooLarge))]
    public void TryParse_RejectsValuesTooLargeForATimeSpan(string input)
    {
        Assert.False(DurationParser.TryParse(input, out var d));
        Assert.Equal(default, d);
        var ex = Assert.Throws<FormatException>(() => DurationParser.Parse(input));
        Assert.Contains("Invalid duration", ex.Message);
    }

    [Theory]
    [InlineData("0.00000000001s")] // positive, but rounds to zero ticks
    [InlineData("1e3s")] // exponents are not accepted
    public void TryParse_RejectsValuesThatAreNotAPositiveTickCount(string input) =>
        Assert.False(DurationParser.TryParse(input, out _));

    [Fact]
    public void TryParse_AcceptsFractionsAndTheLargestRepresentableHours()
    {
        Assert.True(DurationParser.TryParse("0.5s", out var half));
        Assert.Equal(TimeSpan.FromMilliseconds(500), half);
        Assert.True(DurationParser.TryParse("2000000h", out var big));
        Assert.Equal(TimeSpan.FromHours(2_000_000), big);
    }
}
