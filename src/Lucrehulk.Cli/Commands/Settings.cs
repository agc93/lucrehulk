using System.ComponentModel;
using Spectre.Console;
using Spectre.Console.Cli;

namespace Lucrehulk.Cli.Commands;

public class CommonSettings : CommandSettings
{
    [CommandOption("--wait <DURATION>")]
    [Description("Wait up to this long (e.g. 10s): for the daemon socket (mode, recheck), or without the daemon for the adb server and the device to be online (wake, sleep, home, close, key, launch); no effect on devices and status.")]
    public string? Wait { get; init; }

    [CommandOption("--quiet")]
    [Description("Hide the 'ran without the daemon' note and adb start progress.")]
    public bool Quiet { get; init; }

    public TimeSpan? WaitDuration => Durations.TryParse(Wait, out var d) ? d : null;

    public override ValidationResult Validate() =>
        Wait is not null && !Durations.TryParse(Wait, out _)
            ? ValidationResult.Error($"Invalid --wait duration '{Wait}'; use a positive duration such as 10s, 2m or 500ms.")
            : ValidationResult.Success();
}

public class DeviceSettings : CommonSettings
{
    [CommandArgument(0, "<device>")]
    [Description("A configured device name or serial; without the daemon also a serial adb lists.")]
    public string Device { get; init; } = "";
}

public class ActionSettings : DeviceSettings
{
    [CommandOption("--force")]
    [Description("Run the action even if the device belongs to an active mode.")]
    public bool Force { get; init; }
}

public sealed class CloseSettings : ActionSettings
{
    [CommandArgument(1, "[package]")]
    [Description("The package to close; the app in front if omitted.")]
    public string? Package { get; init; }

    [CommandOption("--now")]
    [Description("Force-stop the app at once instead of closing it gracefully.")]
    public bool Now { get; init; }
}

public sealed class KeySettings : ActionSettings
{
    [CommandArgument(1, "<keycode>")]
    [Description("An Android key code, e.g. KEYCODE_HOME.")]
    public string KeyCode { get; init; } = "";
}

public sealed class LaunchSettings : ActionSettings
{
    [CommandOption("--component <COMPONENT>")]
    public string? Component { get; init; }

    [CommandOption("--action <ACTION>")]
    public string? IntentAction { get; init; }

    [CommandOption("--data <URI>")]
    public string? Data { get; init; }

    [CommandOption("--extra <KEY=VALUE>")]
    [Description("A string extra; repeatable. Split on the first '='.")]
    public string[] Extra { get; init; } = [];

    [CommandOption("--force-stop")]
    [Description("Force-stop the app before launching.")]
    public bool ForceStop { get; init; }

    public override ValidationResult Validate()
    {
        var baseResult = base.Validate();
        if (!baseResult.Successful) return baseResult;
        return Extras.TryParse(Extra, out _, out var error) ? ValidationResult.Success() : ValidationResult.Error(error);
    }
}

public class ModeSettings : CommonSettings
{
    [CommandArgument(0, "<mode>")]
    [Description("The configured mode name.")]
    public string Mode { get; init; } = "";
}

public sealed class ModeStartSettings : ModeSettings
{
    [CommandOption("--lease <DURATION>")]
    [Description("Keep the mode active for this long, e.g. 30s, 5m or 1h.")]
    public string? Lease { get; init; }

    [CommandOption("--infinite")]
    [Description("Keep the mode active until it is stopped.")]
    public bool Infinite { get; init; }

    public override ValidationResult Validate()
    {
        var baseResult = base.Validate();
        if (!baseResult.Successful) return baseResult;
        if (Infinite && Lease is not null) return ValidationResult.Error("Use either --lease <duration> or --infinite, not both.");
        if (!Infinite && Lease is null) return ValidationResult.Error("mode start needs either --lease <duration> or --infinite.");
        return ValidationResult.Success();
    }
}

public sealed class ModeActionSettings : ModeSettings
{
    [CommandArgument(1, "<action>")]
    [Description("The mode's named action.")]
    public string Action { get; init; } = "";
}

public static class Extras
{
    /// <summary>Parses <c>key=value</c> pairs, splitting on the first '=' only.</summary>
    public static bool TryParse(IEnumerable<string> pairs, out Dictionary<string, string>? extras, out string error)
    {
        error = "";
        extras = null;
        var result = new Dictionary<string, string>();
        foreach (var pair in pairs)
        {
            var i = pair.IndexOf('=');
            if (i <= 0)
            {
                error = $"Invalid --extra '{pair}'; expected KEY=VALUE.";
                return false;
            }
            result[pair[..i]] = pair[(i + 1)..];
        }
        extras = result.Count == 0 ? null : result;
        return true;
    }
}
