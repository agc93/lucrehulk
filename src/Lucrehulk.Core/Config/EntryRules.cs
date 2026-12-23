using System.Globalization;
using System.Text.RegularExpressions;
using Lucrehulk.Core.Actions;
using Lucrehulk.Core.Ops;

namespace Lucrehulk.Core.Config;

/// <summary>
/// The single source of truth for what a configured state, action or launch may contain. The runtime (state
/// constructors, <see cref="StateFactory"/>-style creation, device operations and mode actions) throws the messages
/// built here as <see cref="ArgumentException"/>s; <see cref="OptionsValidator"/> reports the same messages with a key
/// path at startup, so a bad configuration is refused before anything runs.
/// </summary>
public static partial class EntryRules
{
    [GeneratedRegex(@"^tcp:[0-9]{1,5}\z")]
    private static partial Regex PortPattern();

    [GeneratedRegex(@"^KEYCODE_[A-Z0-9_]+\z")]
    private static partial Regex KeycodePattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.$]+(/[A-Za-z0-9_.$]+)?\z")]
    private static partial Regex ComponentPattern();

    [GeneratedRegex(@"^[A-Za-z0-9_.]+\z")]
    private static partial Regex NamePattern();

    [GeneratedRegex(@"^[A-Za-z][A-Za-z0-9_]*(\.[A-Za-z0-9_]+)+\z")]
    private static partial Regex PackagePattern();

    /// <summary>A problem with one field of an entry; <see cref="Field"/> is the configuration key it belongs to.</summary>
    public readonly record struct Problem(string Field, string Message);

    /// <summary><c>tcp:&lt;port&gt;</c> with ASCII digits only and a port from 1 to 65535.</summary>
    public static bool IsPort(string? port) =>
        port is not null && PortPattern().IsMatch(port) && int.Parse(port.AsSpan(4), CultureInfo.InvariantCulture) is >= 1 and <= 65535;

    public static string InvalidPort(string? port) =>
        $"Invalid Ports entry '{port}' (expected tcp:<port> with a port from 1 to 65535).";

    public static bool IsKeycode(string keycode) => KeycodePattern().IsMatch(keycode);

    public static string InvalidKeycode(string keycode) => $"Invalid keycode '{keycode}'.";

    /// <summary>An Android package name: at least one dot, letters/digits/underscore, starting with a letter, at most 255 characters.</summary>
    public static bool IsPackageName(string? package) =>
        package is { Length: > 0 and <= 255 } && PackagePattern().IsMatch(package);

    public static string InvalidPackage(string? package) => $"Invalid package '{package}'.";

    /// <summary>
    /// The packages <c>close</c> never ends on any device: the Android system process (<c>android</c>) and System UI. An
    /// ordinal match on the exact names. (The home app is never closed either, but which app that is depends on the device.)
    /// </summary>
    public static bool IsNeverClosed(string? package) => package is "android" or "com.android.systemui";

    public static string NeverClosed(string package) => $"{package} is part of the system and is never closed";

    public static bool IsSettingNamespace(string? ns) => ns is "system" or "secure" or "global";

    public static string InvalidSettingNamespace(string? ns) =>
        $"Invalid setting namespace '{ns}' (expected system, secure or global).";

    public static bool IsSettingKey(string key) => NamePattern().IsMatch(key);

    public static string InvalidSettingKey(string key) => $"Invalid setting key '{key}'.";

    public static string StateRequires(string kind, string what) => $"State '{kind}' requires {what}.";

    public const string ForegroundNeedsLaunch = "State 'foreground' requires a Launch.";
    public const string LaunchActionNeedsLaunch = "Action 'launch' requires a Launch.";
    public const string KeyActionNeedsKey = "Action 'key' requires a Key.";
    public const string EmptyAction = "Action entry has no action, key or launch.";
    public static string UnknownAction(string? action) => $"Unknown action '{action}'.";

    /// <summary>The problem of a foreground <c>focus</c> value, or null. Unset is fine.</summary>
    public static string? FocusError(string? focus) =>
        focus is null || (focus.Length > 0 && focus[0] != '-' && ComponentPattern().IsMatch(focus))
            ? null
            : $"Invalid focus '{focus}'.";

    public const string LaunchNeedsTarget = "A launch spec needs a Component or an Action.";

    /// <summary>The first problem of a launch, or null. Used when launching and when validating configuration.</summary>
    public static string? LaunchError(LaunchSpec spec)
    {
        if (string.IsNullOrEmpty(spec.Component) && string.IsNullOrEmpty(spec.Action))
            return LaunchNeedsTarget;
        if (!string.IsNullOrEmpty(spec.Component) && (spec.Component[0] == '-' || !ComponentPattern().IsMatch(spec.Component)))
            return $"Invalid component '{spec.Component}'.";
        if (string.IsNullOrEmpty(spec.Component) && (spec.Action![0] == '-' || !NamePattern().IsMatch(spec.Action)))
            return $"Invalid action '{spec.Action}'.";
        if (spec.Extras is not null)
            foreach (var (key, _) in spec.Extras)
                if (key.Length == 0 || key[0] == '-' || !NamePattern().IsMatch(key))
                    return $"Invalid extra key '{key}'.";
        return null;
    }

    public static LaunchSpec ToSpec(LaunchOptions l) =>
        new(l.Component, l.Action, l.Data, l.Extras is { Count: > 0 } ? new Dictionary<string, string>(l.Extras) : null, l.ForceStop);

    /// <summary>The first problem of a <c>keep</c> entry with a known kind, or null. Unknown kinds are not judged here.</summary>
    public static Problem? CheckState(StateEntry e)
    {
        var kind = e.State?.Trim().ToLowerInvariant() ?? "";
        switch (kind)
        {
            case "reverse":
            case "forward":
                if (e.Ports is not { Length: > 0 }) return new("ports", StateRequires(kind, "Ports"));
                foreach (var p in e.Ports)
                    if (!IsPort(p)) return new("ports", InvalidPort(p));
                return null;
            case "foreground":
                if (e.Launch is null) return new("launch", ForegroundNeedsLaunch);
                if (LaunchError(ToSpec(e.Launch)) is { } launch) return new("launch", launch);
                return FocusError(e.Focus) is { } focus ? new("focus", focus) : null;
            case "setting":
                if (e.Namespace is null) return new("namespace", StateRequires("setting", "namespace"));
                if (e.Key is null) return new("key", StateRequires("setting", "key"));
                if (e.Value is null) return new("value", StateRequires("setting", "value"));
                if (!IsSettingNamespace(e.Namespace)) return new("namespace", InvalidSettingNamespace(e.Namespace));
                if (!IsSettingKey(e.Key)) return new("key", InvalidSettingKey(e.Key));
                return null;
            default:
                return null;
        }
    }

    /// <summary>The first problem of an <c>end</c> entry or named action, or null.</summary>
    public static Problem? CheckAction(ActionEntry a)
    {
        var name = ActionCatalog.InferName(a);
        if (name is null) return new("action", EmptyAction);
        return ActionCatalog.TryGet(name) is { } action
            ? action.Check(ActionCatalog.ToArgs(a))
            : new("action", UnknownAction(a.Action));
    }
}
