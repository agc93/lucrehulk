using Microsoft.Extensions.Configuration;
using NetEscapades.Configuration.Yaml;
using Tomlyn.Extensions.Configuration;

namespace Lucrehulk.Core.Config;

public static class ConfigLoader
{
    private const string EnvPrefix = "LUCREHULK_";

    /// <summary>
    /// Loads options from <c>*.toml</c>, <c>*.json</c>, <c>*.yaml</c> and <c>*.yml</c> files in the config directory
    /// (name order, later files win), then <c>LUCREHULK_</c> environment variables, then explicit overrides.
    /// </summary>
    public static LucrehulkOptions Load(LucrehulkPaths paths, IEnumerable<KeyValuePair<string, string?>>? overrides = null) =>
        Load(paths.ConfigDir, overrides);

    /// <summary>As <see cref="Load(LucrehulkPaths, IEnumerable{KeyValuePair{string, string}})"/>, from an explicit config directory.</summary>
    /// <exception cref="InvalidDataException">A configuration file could not be parsed; the message names the file.</exception>
    /// <exception cref="InvalidOperationException">A value could not be converted; the message names the key path.</exception>
    public static LucrehulkOptions Load(string dir, IEnumerable<KeyValuePair<string, string?>>? overrides = null)
    {
        ArgumentException.ThrowIfNullOrEmpty(dir);
        var builder = new ConfigurationBuilder();
        if (Directory.Exists(dir))
        {
            var files = Directory.EnumerateFiles(dir)
                .Where(f => Path.GetExtension(f).ToLowerInvariant() is ".toml" or ".json" or ".yaml" or ".yml")
                .OrderBy(Path.GetFileName, StringComparer.Ordinal);
            foreach (var file in files)
            {
                switch (Path.GetExtension(file).ToLowerInvariant())
                {
                    case ".toml": builder.AddTomlFile(file, optional: false, reloadOnChange: false); break;
                    case ".json": builder.AddJsonFile(file, optional: false, reloadOnChange: false); break;
                    default: builder.AddYamlFile(file, optional: false, reloadOnChange: false); break;
                }
            }
        }

        builder.AddEnvironmentVariables(EnvPrefix);
        if (overrides is not null)
        {
            builder.AddInMemoryCollection(overrides);
        }

        return builder.Build().Get<LucrehulkOptions>(o => o.ErrorOnUnknownConfiguration = false) ?? new LucrehulkOptions();
    }
}
