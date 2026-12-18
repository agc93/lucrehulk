using System.Globalization;

namespace Lucrehulk.Core.Config;

/// <summary>
/// Parses short durations such as <c>10s</c>, <c>5m</c> and <c>1h</c>. Rejects zero and negative values, values that
/// round to zero ticks, and values too large for a <see cref="TimeSpan"/>; never throws <see cref="OverflowException"/>.
/// </summary>
public static class DurationParser
{
    public static TimeSpan Parse(string s) =>
        TryParse(s, out var d) ? d : throw new FormatException($"Invalid duration '{s}'. Use a positive number with a unit of s, m or h (for example 10s).");

    public static bool TryParse(string s, out TimeSpan d)
    {
        d = default;
        if (string.IsNullOrWhiteSpace(s) || s.Length < 2)
        {
            return false;
        }

        var unit = s[^1] switch
        {
            's' => TimeSpan.FromSeconds(1),
            'm' => TimeSpan.FromMinutes(1),
            'h' => TimeSpan.FromHours(1),
            _ => TimeSpan.Zero,
        };
        if (unit == TimeSpan.Zero
            || !double.TryParse(s.AsSpan(0, s.Length - 1), NumberStyles.AllowDecimalPoint, CultureInfo.InvariantCulture, out var n)
            || n <= 0)
        {
            return false;
        }

        // A huge number parses to a large (or infinite) double; check the range before TimeSpan would throw.
        var ticks = Math.Round(n * unit.Ticks);
        if (!double.IsFinite(ticks) || ticks < 1 || ticks >= TimeSpan.MaxValue.Ticks)
        {
            return false;
        }

        d = TimeSpan.FromTicks((long)ticks);
        return true;
    }
}
