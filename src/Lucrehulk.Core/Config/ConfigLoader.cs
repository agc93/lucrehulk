using Microsoft.Extensions.Configuration;
using NetEscapades.Configuration.Yaml;
using Tomlyn.Extensions.Configuration;

namespace Lucrehulk.Core.Config;

/// <summary>
/// The configuration cannot be used. The message is meant for a person: one line, except that several validation
/// errors are listed one per line.
/// </summary>
public sealed class ConfigException(string message, Exception? inner = null) : Exception(message, inner)
{
    /// <summary>A <see cref="ConfigException"/> with <paramref name="message"/> folded onto one line.</summary>
    public static ConfigException SingleLine(string message, Exception? inner = null) => new(OneLine(message), inner);

    internal static string OneLine(string s) =>
        string.Join(' ', s.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));
}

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

    /// <summary>
    /// As <see cref="Load(LucrehulkPaths, IEnumerable{KeyValuePair{string, string}})"/>, then checked with
    /// <see cref="OptionsValidator"/>. A missing config directory is valid: the defaults, with no devices or modes.
    /// </summary>
    /// <exception cref="ConfigException">The configuration cannot be used; the message says why.</exception>
    public static LucrehulkOptions LoadValidated(LucrehulkPaths paths, IEnumerable<KeyValuePair<string, string?>>? overrides = null) =>
        LoadValidated(paths.ConfigDir, overrides);

    /// <summary>As <see cref="LoadValidated(LucrehulkPaths, IEnumerable{KeyValuePair{string, string}})"/>, from an explicit config directory.</summary>
    /// <exception cref="ConfigException">
    /// The configuration cannot be used: a malformed file (named, with the parser's reason), a value of the wrong type
    /// (naming the key path), an unreadable directory, or options that fail validation (one error inline, several one
    /// per line, each with its key path).
    /// </exception>
    public static LucrehulkOptions LoadValidated(string configDir, IEnumerable<KeyValuePair<string, string?>>? overrides = null)
    {
        LucrehulkOptions options;
        try
        {
            options = Load(configDir, overrides);
        }
        catch (InvalidDataException ex)
        {
            // "Failed to load configuration from file '<path>'." plus the parser's own reason.
            throw ConfigException.SingleLine($"{ex.Message} {Innermost(ex).Message}", ex);
        }
        catch (InvalidOperationException ex)
        {
            throw ConfigException.SingleLine($"Invalid configuration: {ex.Message}", ex); // names the key path
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            throw ConfigException.SingleLine($"Cannot read the configuration in '{configDir}': {ex.Message}", ex);
        }

        var errors = OptionsValidator.Validate(options);
        if (errors.Count > 0)
        {
            var noun = errors.Count == 1 ? "error" : "errors";
            throw new ConfigException(
                $"Invalid configuration ({errors.Count} {noun}):"
                + string.Concat(errors.Select(e => (errors.Count == 1 ? " " : "\n  ") + ConfigException.OneLine(e))));
        }
        return options;
    }

    private static Exception Innermost(Exception ex)
    {
        while (ex.InnerException is not null) ex = ex.InnerException;
        return ex;
    }
}
