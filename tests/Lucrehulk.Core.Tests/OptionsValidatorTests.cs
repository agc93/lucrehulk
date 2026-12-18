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
}
