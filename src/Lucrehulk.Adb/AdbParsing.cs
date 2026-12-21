using Lucrehulk.Core.Adb;

namespace Lucrehulk.Adb;

internal static class AdbParsing
{
    private static readonly char[] Blanks = [' ', '\t'];

    /// <summary>Parses <c>devices-l</c> text. The CLI's "List of devices attached" header is tolerated.</summary>
    public static IReadOnlyList<DeviceSnapshot> ParseDevices(string text)
    {
        var result = new List<DeviceSnapshot>();
        foreach (var line in Lines(text))
        {
            var parts = line.Split(Blanks, StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2 || line.StartsWith("List of devices", StringComparison.Ordinal)) continue;
            var state = parts[1] switch
            {
                "device" => DeviceConnection.Online,
                "unauthorized" => DeviceConnection.Unauthorized,
                _ => DeviceConnection.Offline,
            };
            result.Add(new DeviceSnapshot(parts[0], state));
        }
        return result;
    }

    /// <summary>Parses <c>reverse --list</c> lines: <c>UsbFfs tcp:device tcp:host</c>.</summary>
    public static IReadOnlyList<PortRule> ParseReverses(string text) =>
        [.. Lines(text).Select(l => l.Split(Blanks, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 3)
            .Select(p => new PortRule(Device: p[1], Host: p[2]))];

    /// <summary>Parses <c>host:list-forward</c> lines for one serial: <c>serial tcp:host tcp:device</c>.</summary>
    public static IReadOnlyList<PortRule> ParseForwards(string text, string serial) =>
        [.. Lines(text).Select(l => l.Split(Blanks, StringSplitOptions.RemoveEmptyEntries))
            .Where(p => p.Length >= 3 && p[0] == serial)
            .Select(p => new PortRule(Device: p[2], Host: p[1]))];

    private static IEnumerable<string> Lines(string text) =>
        text.Split('\n').Select(l => l.TrimEnd('\r')).Where(l => l.Trim().Length > 0);
}
