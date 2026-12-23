using Lucrehulk.Core.Config;

namespace Lucrehulk.Core.Tests;

public sealed class OptionsValidatorTests
{
    private static LucrehulkOptions Valid() => new()
    {
        Devices = { ["ddu"] = new DeviceOptions { Serial = "ABC123" } },
        Modes =
        {
            ["ddu"] = new ModeOptions
            {
                Devices = ["ddu"],
                Keep = [new StateEntry { State = "awake" }],
            },
        },
    };

    [Fact]
    public void Validate_ValidOptions_ReturnsNoErrors() => Assert.Empty(OptionsValidator.Validate(Valid()));

    [Fact]
    public void Validate_UnknownDevice_NamesKeyPath()
    {
        var o = Valid();
        o.Modes["ddu"].Devices = ["ddu", "ghost"];

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains("modes:ddu:devices:1") && e.Contains("ghost"));
    }

    [Fact]
    public void Validate_ColonInDeviceName_NamesKeyPath()
    {
        var o = Valid();
        o.Devices["bad:name"] = new DeviceOptions { Serial = "XYZ" };

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains("devices:bad:name") && e.Contains("':'"));
    }

    [Fact]
    public void Validate_EmptyKeep_NamesKeyPath()
    {
        var o = Valid();
        o.Modes["ddu"].Keep = [];

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains("modes:ddu:keep"));
    }

    [Fact]
    public void Validate_DuplicateSerial_NamesKeyPath()
    {
        var o = Valid();
        o.Devices["tablet"] = new DeviceOptions { Serial = "ABC123" };

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains("devices:tablet:serial") && e.Contains("duplicate"));
    }

    [Fact]
    public void Validate_UnknownStateKind_NamesKeyPath()
    {
        var o = Valid();
        o.Modes["ddu"].Keep.Add(new StateEntry { State = "levitating" });

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains("modes:ddu:keep:1:state") && e.Contains("levitating"));
    }

    [Theory]
    [InlineData("daemon:check_interval")]
    [InlineData("modes:ddu:check_interval")]
    [InlineData("modes:ddu:return_window")]
    public void Validate_UnparseableDuration_NamesKeyPath(string path)
    {
        var o = Valid();
        switch (path)
        {
            case "daemon:check_interval": o.Daemon.CheckInterval = "soon"; break;
            case "modes:ddu:check_interval": o.Modes["ddu"].CheckInterval = "0s"; break;
            default: o.Modes["ddu"].ReturnWindow = "abc"; break;
        }

        Assert.Contains(OptionsValidator.Validate(o), e => e.Contains(path));
    }

    [Fact]
    public void Validate_DurationTooLargeForATimeSpan_IsAnErrorNotACrash()
    {
        var o = Valid();
        o.Daemon.CheckInterval = "9999999999999999999999h";
        o.Modes["ddu"].ReturnWindow = "9999999999999999999999s";

        var errors = OptionsValidator.Validate(o);

        Assert.Contains(errors, e => e.StartsWith("daemon:check_interval:", StringComparison.Ordinal));
        Assert.Contains(errors, e => e.StartsWith("modes:ddu:return_window:", StringComparison.Ordinal));
    }

    [Theory]
    [InlineData("1s", true)]
    [InlineData("24h", true)]
    [InlineData("1440m", true)]
    [InlineData("0.5s", false)]
    [InlineData("0.01s", false)]
    [InlineData("24.01h", false)]
    [InlineData("100000000h", false)]
    public void Validate_CheckIntervalMustBeBetweenOneSecondAndOneDay(string value, bool valid)
    {
        var global = Valid();
        global.Daemon.CheckInterval = value;
        var mode = Valid();
        mode.Modes["ddu"].CheckInterval = value;

        var globalErrors = OptionsValidator.Validate(global);
        var modeErrors = OptionsValidator.Validate(mode);

        if (valid)
        {
            Assert.Empty(globalErrors);
            Assert.Empty(modeErrors);
        }
        else
        {
            Assert.Contains(globalErrors, e => e.StartsWith("daemon:check_interval:", StringComparison.Ordinal) && e.Contains("1s") && e.Contains("24h"));
            Assert.Contains(modeErrors, e => e.StartsWith("modes:ddu:check_interval:", StringComparison.Ordinal) && e.Contains(value));
        }
    }

    [Theory]
    [InlineData("87600h", true)] // 3650 days
    [InlineData("1s", true)]
    [InlineData("87601h", false)]
    [InlineData("100000000h", false)]
    public void Validate_ReturnWindowIsAtMostTenYears(string value, bool valid)
    {
        var o = Valid();
        o.Modes["ddu"].ReturnWindow = value;

        var errors = OptionsValidator.Validate(o);

        if (valid) Assert.Empty(errors);
        else Assert.Contains(errors, e => e.StartsWith("modes:ddu:return_window:", StringComparison.Ordinal) && e.Contains("3650 days"));
    }

    private static IReadOnlyList<string> ValidateKeep(params StateEntry[] keep)
    {
        var o = Valid();
        o.Modes["ddu"].Keep = [.. keep];
        return OptionsValidator.Validate(o);
    }

    [Theory]
    [InlineData("reverse", "modes:ddu:keep:0:ports: State 'reverse' requires Ports.")]
    [InlineData("forward", "modes:ddu:keep:0:ports: State 'forward' requires Ports.")]
    [InlineData("foreground", "modes:ddu:keep:0:launch: State 'foreground' requires a Launch.")]
    [InlineData("setting", "modes:ddu:keep:0:namespace: State 'setting' requires namespace.")]
    public void Validate_StateMissingRequiredField_NamesKeyPath(string state, string expected) =>
        Assert.Equal([expected], ValidateKeep(new StateEntry { State = state }));

    [Fact]
    public void Validate_SettingMissingKeyAndValue_NamesEach()
    {
        Assert.Equal(["modes:ddu:keep:0:key: State 'setting' requires key."],
            ValidateKeep(new StateEntry { State = "setting", Namespace = "system" }));
        Assert.Equal(["modes:ddu:keep:0:value: State 'setting' requires value."],
            ValidateKeep(new StateEntry { State = "setting", Namespace = "system", Key = "k" }));
    }

    [Theory]
    [InlineData("tcp:0")]
    [InlineData("tcp:65536")]
    [InlineData("tcp:99999")]
    public void Validate_PortOutOfRange_NamesKeyPath(string port) =>
        Assert.Equal([$"modes:ddu:keep:0:ports: Invalid Ports entry '{port}' (expected tcp:<port> with a port from 1 to 65535)."],
            ValidateKeep(new StateEntry { State = "forward", Ports = ["tcp:8080", port] }));

    [Fact]
    public void Validate_BadPort_NamesKeyPath() =>
        Assert.Equal(["modes:ddu:keep:1:ports: Invalid Ports entry 'udp:1' (expected tcp:<port> with a port from 1 to 65535)."],
            ValidateKeep(new StateEntry { State = "awake" }, new StateEntry { State = "reverse", Ports = ["tcp:1", "udp:1"] }));

    [Fact]
    public void Validate_BadSettingNamespaceAndKey_NamesKeyPath()
    {
        Assert.Equal(["modes:ddu:keep:0:namespace: Invalid setting namespace 'user' (expected system, secure or global)."],
            ValidateKeep(new StateEntry { State = "setting", Namespace = "user", Key = "k", Value = "v" }));
        Assert.Equal(["modes:ddu:keep:0:key: Invalid setting key 'a b'."],
            ValidateKeep(new StateEntry { State = "setting", Namespace = "global", Key = "a b", Value = "v" }));
    }

    [Theory]
    [InlineData(null, null, "A launch spec needs a Component or an Action.")]
    [InlineData("-n", null, "Invalid component '-n'.")]
    [InlineData("a b", null, "Invalid component 'a b'.")]
    [InlineData(null, "-a", "Invalid action '-a'.")]
    public void Validate_BadLaunch_NamesKeyPath(string? component, string? action, string message) =>
        Assert.Equal([$"modes:ddu:keep:0:launch: {message}"],
            ValidateKeep(new StateEntry { State = "foreground", Launch = new LaunchOptions { Component = component, Action = action } }));

    [Fact]
    public void Validate_BadFocus_NamesKeyPath() =>
        Assert.Equal(["modes:ddu:keep:0:focus: Invalid focus 'a b'."],
            ValidateKeep(new StateEntry { State = "foreground", Launch = new LaunchOptions { Component = "a.b/.C" }, Focus = "a b" }));

    [Fact]
    public void Validate_BadExtraKey_NamesKeyPath() =>
        Assert.Equal(["modes:ddu:keep:0:launch: Invalid extra key '-x'."],
            ValidateKeep(new StateEntry
            {
                State = "foreground",
                Launch = new LaunchOptions { Component = "a.b/.C", Extras = { ["-x"] = "1" } },
            }));

    [Fact]
    public void Validate_ValidStates_ReturnNoErrors() => Assert.Empty(ValidateKeep(
        new StateEntry { State = "awake" },
        new StateEntry { State = "asleep" },
        new StateEntry { State = "reverse", Ports = ["tcp:8888"] },
        new StateEntry { State = "forward", Ports = ["tcp:9"] },
        new StateEntry { State = "foreground", Launch = new LaunchOptions { Action = "android.intent.action.VIEW", Data = "http://x" } },
        new StateEntry { State = "setting", Namespace = "secure", Key = "a.b_c", Value = "" }));

    [Theory]
    [InlineData("", null, null, "action: Action entry has no action, key or launch.")]
    [InlineData("dance", null, null, "action: Unknown action 'dance'.")]
    [InlineData("key", null, null, "key: Action 'key' requires a Key.")]
    [InlineData("key", "home", null, "key: Invalid keycode 'home'.")]
    [InlineData(null, "KEYCODE_a", null, "key: Invalid keycode 'KEYCODE_a'.")]
    [InlineData("launch", null, null, "launch: Action 'launch' requires a Launch.")]
    [InlineData("launch", null, "-n", "launch: Invalid component '-n'.")]
    public void Validate_BadEndAndNamedAction_NamesKeyPath(string? action, string? key, string? component, string message)
    {
        var entry = new ActionEntry
        {
            Action = action,
            Key = key,
            Launch = component is null ? null : new LaunchOptions { Component = component },
        };

        var o = Valid();
        o.Modes["ddu"].End = [entry];
        o.Modes["ddu"].Actions["next"] = entry;

        Assert.Equal([$"modes:ddu:end:0:{message}", $"modes:ddu:actions:next:{message}"], OptionsValidator.Validate(o));
    }

    [Fact]
    public void Validate_CloseWithAHostilePackage_NamesThePackageField()
    {
        var o = Valid();
        o.Modes["ddu"].End = [new ActionEntry { Action = "close", Package = "-x" }];

        Assert.Equal(["modes:ddu:end:0:package: Invalid package '-x'."], OptionsValidator.Validate(o));
    }

    [Theory]
    [InlineData("com.android.systemui")]
    [InlineData("android")]
    public void Validate_CloseOfANeverClosedPackage_NamesThePackageFieldAndSaysWhy(string package)
    {
        var o = Valid();
        o.Modes["ddu"].End = [new ActionEntry { Action = "close", Package = package }];

        Assert.Equal([$"modes:ddu:end:0:package: {package} is part of the system and is never closed"], OptionsValidator.Validate(o));
    }

    [Fact]
    public void Validate_HomeAndCloseEntries_ReturnNoErrors()
    {
        var o = Valid();
        o.Modes["ddu"].End =
        [
            new ActionEntry { Action = "home" },
            new ActionEntry { Action = "close" },
            new ActionEntry { Action = "close", Package = "com.example.app", Now = true },
        ];

        Assert.Empty(OptionsValidator.Validate(o));
    }

    [Fact]
    public void Validate_ValidEndAndNamedActions_ReturnNoErrors()
    {
        var o = Valid();
        o.Modes["ddu"].End =
        [
            new ActionEntry { Action = "wake" },
            new ActionEntry { Action = "sleep" },
            new ActionEntry { Key = "KEYCODE_HOME" },
            new ActionEntry { Launch = new LaunchOptions { Component = "a.b/.C" } },
        ];
        o.Modes["ddu"].Actions["k"] = new ActionEntry { Action = "key", Key = "KEYCODE_DPAD_RIGHT" };
        o.Modes["ddu"].Actions["l"] = new ActionEntry { Action = "launch", Launch = new LaunchOptions { Action = "a.b.C" } };

        Assert.Empty(OptionsValidator.Validate(o));
    }
}
