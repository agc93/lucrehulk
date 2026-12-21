namespace Lucrehulk.Core.Adb;

public static class ShellQuote
{
    /// <summary>Quotes each argument in single quotes (embedded <c>'</c> becomes <c>'\''</c>) and joins with spaces.</summary>
    public static string Join(IReadOnlyList<string> argv) =>
        string.Join(' ', argv.Select(a => "'" + a.Replace("'", "'\\''") + "'"));
}
