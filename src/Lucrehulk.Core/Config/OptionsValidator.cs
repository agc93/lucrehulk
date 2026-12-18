namespace Lucrehulk.Core.Config;

public static class OptionsValidator
{
    private static readonly HashSet<string> StateKinds =
        ["awake", "asleep", "reverse", "forward", "foreground", "setting"];

    private static readonly HashSet<string> ReturnPolicies = ["none", "run_end_actions"];

    /// <summary>Returns one message per problem, each containing the configuration key path (colon-separated).</summary>
    public static IReadOnlyList<string> Validate(LucrehulkOptions o)
    {
        var errors = new List<string>();

        CheckDuration(errors, "daemon:check_interval", o.Daemon.CheckInterval);

        var serials = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var (name, device) in o.Devices)
        {
            CheckName(errors, $"devices:{name}", name);
            if (string.IsNullOrWhiteSpace(device.Serial))
            {
                errors.Add($"devices:{name}:serial: serial is required");
            }
            else if (serials.TryGetValue(device.Serial, out var first))
            {
                errors.Add($"devices:{name}:serial: duplicate serial '{device.Serial}' (also used by devices:{first})");
            }
            else
            {
                serials[device.Serial] = name;
            }
        }

        foreach (var (name, mode) in o.Modes)
        {
            var path = $"modes:{name}";
            CheckName(errors, path, name);

            if (mode.Devices.Length == 0)
            {
                errors.Add($"{path}:devices: at least one device is required");
            }

            for (var i = 0; i < mode.Devices.Length; i++)
            {
                if (!o.Devices.ContainsKey(mode.Devices[i]))
                {
                    errors.Add($"{path}:devices:{i}: unknown device '{mode.Devices[i]}'");
                }
            }

            if (mode.CheckInterval is not null)
            {
                CheckDuration(errors, $"{path}:check_interval", mode.CheckInterval);
            }

            CheckDuration(errors, $"{path}:return_window", mode.ReturnWindow);

            if (!ReturnPolicies.Contains(mode.OnReturnAfterEnd))
            {
                errors.Add($"{path}:on_return_after_end: unknown value '{mode.OnReturnAfterEnd}' (expected none or run_end_actions)");
            }

            if (mode.Keep.Count == 0)
            {
                errors.Add($"{path}:keep: at least one state is required");
            }

            for (var i = 0; i < mode.Keep.Count; i++)
            {
                if (!StateKinds.Contains(mode.Keep[i].State))
                {
                    errors.Add($"{path}:keep:{i}:state: unknown state '{mode.Keep[i].State}' (expected one of {string.Join(", ", StateKinds.Order())})");
                }
                else if (EntryRules.CheckState(mode.Keep[i]) is { } problem)
                {
                    errors.Add($"{path}:keep:{i}:{problem.Field}: {problem.Message}");
                }
            }

            for (var i = 0; i < mode.End.Count; i++)
            {
                if (EntryRules.CheckAction(mode.End[i]) is { } problem)
                {
                    errors.Add($"{path}:end:{i}:{problem.Field}: {problem.Message}");
                }
            }

            foreach (var (actionName, action) in mode.Actions)
            {
                CheckName(errors, $"{path}:actions:{actionName}", actionName);
                if (EntryRules.CheckAction(action) is { } problem)
                {
                    errors.Add($"{path}:actions:{actionName}:{problem.Field}: {problem.Message}");
                }
            }
        }

        return errors;
    }

    private static void CheckName(List<string> errors, string path, string name)
    {
        if (name.Contains(':'))
        {
            errors.Add($"{path}: name '{name}' must not contain ':'");
        }
    }

    private static void CheckDuration(List<string> errors, string path, string value)
    {
        if (!DurationParser.TryParse(value, out _))
        {
            errors.Add($"{path}: invalid duration '{value}' (expected for example 10s, 5m or 1h)");
        }
    }
}
