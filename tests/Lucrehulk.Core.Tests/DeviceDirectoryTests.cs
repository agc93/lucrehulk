using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;
using Lucrehulk.Core.Contracts;
using Lucrehulk.Core.Devices;

namespace Lucrehulk.Core.Tests;

public sealed class DeviceDirectoryTests
{
    // "phone" is also the serial of "tablet": a name always wins over a serial.
    private static readonly LucrehulkOptions Options = new()
    {
        Devices =
        {
            ["phone"] = new DeviceOptions { Serial = "PHONE1" },
            ["dash"] = new DeviceOptions { Serial = "DASH1" },
            ["tablet"] = new DeviceOptions { Serial = "phone" },
        },
    };

    private readonly DeviceDirectory _directory = new(Options);

    private sealed class Connections(Dictionary<string, DeviceConnection> known) : IDeviceConnections
    {
        public DeviceConnection GetConnection(string serial) => known.GetValueOrDefault(serial, DeviceConnection.Offline);
    }

    /// <summary>A device list that also names its serials, as the CLI's adb snapshot does.</summary>
    private sealed class Listed(Dictionary<string, DeviceConnection> known) : IDeviceConnections
    {
        public DeviceConnection GetConnection(string serial) => known.GetValueOrDefault(serial, DeviceConnection.Offline);

        public IEnumerable<string> ListedSerials => known.Keys;
    }

    [Fact]
    public void ANameResolvesToItsSerial()
    {
        Assert.Equal(("dash", "DASH1"), _directory.Resolve("dash"));
        Assert.True(_directory.TryResolve("dash", null, out var name, out var serial));
        Assert.Equal(("dash", "DASH1"), (name, serial));
    }

    [Fact]
    public void AConfiguredSerialResolvesToItsNameAndSerial()
    {
        Assert.Equal(("dash", "DASH1"), _directory.Resolve("DASH1"));
        Assert.True(_directory.TryResolve("PHONE1", null, out var name, out var serial));
        Assert.Equal(("phone", "PHONE1"), (name, serial));
    }

    [Fact]
    public void ANameBeatsASerial()
    {
        Assert.Equal(("phone", "PHONE1"), _directory.Resolve("phone"));
    }

    [Theory]
    [InlineData("nope")]
    [InlineData("dash1")] // names and serials match exactly
    [InlineData("DASH")]
    [InlineData("")]
    [InlineData("x;y")]
    public void AnythingElseIsAnUnknownDevice(string argument)
    {
        Assert.False(_directory.TryResolve(argument, null, out _, out _));

        var ex = Assert.Throws<LucrehulkApiException>(() => _directory.Resolve(argument));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal($"Unknown device '{argument}'.", ex.Message);
    }

    [Fact]
    public void ANullArgumentIsAnUnknownDevice()
    {
        Assert.False(_directory.TryResolve(null!, null, out _, out _));
        Assert.Equal("Unknown device ''.", Assert.Throws<LucrehulkApiException>(() => _directory.Resolve(null!)).Message);
    }

    [Fact]
    public void ListIsOrderedByNameWithConnectionAndOwner()
    {
        var connections = new Connections(new()
        {
            ["DASH1"] = DeviceConnection.Online,
            ["phone"] = DeviceConnection.Unauthorized,
        });

        var list = _directory.List(connections, serial => serial == "DASH1" ? "drive" : null);

        Assert.Equal(
        [
            new DeviceInfo("dash", "DASH1", DeviceConnection.Online, "drive"),
            new DeviceInfo("phone", "PHONE1", DeviceConnection.Offline, null),
            new DeviceInfo("tablet", "phone", DeviceConnection.Unauthorized, null),
        ], list);
    }

    [Fact]
    public void ListOfNoDevicesIsEmpty()
    {
        Assert.Empty(new DeviceDirectory(new LucrehulkOptions()).List(new Connections([]), _ => null));
    }

    // ---- a device list: serials adb lists without a config entry

    private static readonly Listed AdbList = new(new()
    {
        ["SER9"] = DeviceConnection.Unauthorized,
        ["DASH1"] = DeviceConnection.Online,
        ["SER8"] = DeviceConnection.Online,
        ["dash"] = DeviceConnection.Online, // a serial equal to a configured name: the name wins
    });

    [Theory]
    [InlineData("dash", "dash", "DASH1")]
    [InlineData("DASH1", "dash", "DASH1")]
    [InlineData("phone", "phone", "PHONE1")]
    [InlineData("SER9", null, "SER9")] // listed in any connection state
    [InlineData("SER8", null, "SER8")]
    public void WithADeviceListANameThenAConfiguredSerialThenAListedSerialResolves(string argument, string? name, string serial)
    {
        Assert.True(_directory.TryResolve(argument, AdbList, out var n, out var s));
        Assert.Equal((name, serial), (n, s));
        Assert.Equal((name, serial), _directory.Resolve(argument, AdbList));
    }

    [Theory]
    [InlineData("SER404")]
    [InlineData("ser9")]
    [InlineData("x;y")]
    [InlineData("")]
    public void WithADeviceListAnythingElseIsUnknownWithTheExtendedMessage(string argument)
    {
        Assert.False(_directory.TryResolve(argument, AdbList, out _, out _));

        var ex = Assert.Throws<LucrehulkApiException>(() => _directory.Resolve(argument, AdbList));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal($"Unknown device '{argument}' (not a configured name or a connected serial)", ex.Message);
    }

    [Fact]
    public void WithoutADeviceListAListedSerialIsUnknown()
    {
        Assert.False(_directory.TryResolve("SER9", null, out _, out _));
        Assert.Equal("Unknown device 'SER9'.", Assert.Throws<LucrehulkApiException>(() => _directory.Resolve("SER9")).Message);
    }

    [Fact]
    public void ASourceThatListsNothingResolvesConfiguredDevicesOnly()
    {
        var tracker = new Connections(new() { ["SER9"] = DeviceConnection.Online });

        Assert.False(_directory.TryResolve("SER9", tracker, out _, out _));
        Assert.True(_directory.TryResolve("DASH1", tracker, out _, out _));
    }

    [Theory]
    [InlineData("dash", true)]
    [InlineData("DASH1", true)]
    [InlineData("SER9", false)]
    [InlineData("x;y", false)]
    public void IsConfiguredLooksOnlyAtTheConfig(string argument, bool configured)
    {
        Assert.Equal(configured, _directory.IsConfigured(argument));
    }

    [Fact]
    public void ListCanAddTheListedDevicesWithoutAConfigEntryBySerial()
    {
        var list = _directory.List(AdbList, includeUnconfigured: true);

        Assert.Equal(
        [
            new DeviceInfo("dash", "DASH1", DeviceConnection.Online, null),
            new DeviceInfo("phone", "PHONE1", DeviceConnection.Offline, null),
            new DeviceInfo("tablet", "phone", DeviceConnection.Offline, null),
            new DeviceInfo(DeviceDirectory.UnconfiguredName, "SER8", DeviceConnection.Online, null),
            new DeviceInfo(DeviceDirectory.UnconfiguredName, "SER9", DeviceConnection.Unauthorized, null),
            new DeviceInfo(DeviceDirectory.UnconfiguredName, "dash", DeviceConnection.Online, null),
        ], list);
        Assert.Equal("-", DeviceDirectory.UnconfiguredName);
    }

    [Fact]
    public void ListLeavesOutTheUnconfiguredDevicesUnlessAsked()
    {
        Assert.Equal(["dash", "phone", "tablet"], _directory.List(AdbList).Select(d => d.Name));
    }
}
