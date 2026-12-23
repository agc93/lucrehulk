using Microsoft.Extensions.Configuration;

namespace Lucrehulk.Core.Config;

public sealed class LucrehulkOptions
{
    public AdbOptions Adb { get; set; } = new();

    public DaemonOptions Daemon { get; set; } = new();

    public Dictionary<string, DeviceOptions> Devices { get; set; } = new();

    public Dictionary<string, ModeOptions> Modes { get; set; } = new();
}

public sealed class AdbOptions
{
    public string Host { get; set; } = "127.0.0.1";

    public int Port { get; set; } = 5037;

    [ConfigurationKeyName("start_command")]
    public string[]? StartCommand { get; set; }
}

public sealed class DaemonOptions
{
    [ConfigurationKeyName("check_interval")]
    public string CheckInterval { get; set; } = "10s";
}

public sealed class DeviceOptions
{
    public string Serial { get; set; } = "";

    public string[] Tags { get; set; } = [];
}

public sealed class ModeOptions
{
    public string[] Devices { get; set; } = [];

    [ConfigurationKeyName("check_interval")]
    public string? CheckInterval { get; set; }

    public List<StateEntry> Keep { get; set; } = [];

    public List<ActionEntry> End { get; set; } = [];

    public Dictionary<string, ActionEntry> Actions { get; set; } = new();

    [ConfigurationKeyName("on_return_after_end")]
    public string OnReturnAfterEnd { get; set; } = "none";

    [ConfigurationKeyName("return_window")]
    public string ReturnWindow { get; set; } = "30m";
}

public sealed class StateEntry
{
    public string State { get; set; } = "";

    public string[] Ports { get; set; } = [];

    public LaunchOptions? Launch { get; set; }

    /// <summary>
    /// For <c>foreground</c>: what must have focus, as <c>package</c> or <c>package/Activity</c>. Unset means any
    /// activity of the launch component's package.
    /// </summary>
    public string? Focus { get; set; }

    public string? Namespace { get; set; }

    public string? Key { get; set; }

    public string? Value { get; set; }
}

public sealed class ActionEntry
{
    public string? Action { get; set; }

    public string? Key { get; set; }

    public LaunchOptions? Launch { get; set; }

    /// <summary>For <c>close</c>: the package to close; none means the app in front.</summary>
    public string? Package { get; set; }

    /// <summary>For <c>close</c>: force-stop at once instead of closing gracefully.</summary>
    [ConfigurationKeyName("now")]
    public bool Now { get; set; }
}

public sealed class LaunchOptions
{
    public string? Component { get; set; }

    public string? Action { get; set; }

    public string? Data { get; set; }

    public Dictionary<string, string> Extras { get; set; } = new();

    [ConfigurationKeyName("force_stop")]
    public bool ForceStop { get; set; }
}
