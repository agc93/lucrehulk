using System.Reflection;

namespace Lucrehulk.Core.Tests;

public sealed class CoreReferencesTests
{
    private static readonly string[] ForbiddenPrefixes =
        ["Microsoft.Extensions.Hosting", "Microsoft.AspNetCore", "systemd"];

    [Fact]
    public void Core_ReferencesNoHostingOrAspNetAssemblies()
    {
        var referenced = typeof(LucrehulkPaths).Assembly.GetReferencedAssemblies()
            .Select(a => a.Name ?? string.Empty);

        var offending = referenced
            .Where(n => ForbiddenPrefixes.Any(p => n.StartsWith(p, StringComparison.OrdinalIgnoreCase)))
            .ToList();

        Assert.Empty(offending);
    }
}
