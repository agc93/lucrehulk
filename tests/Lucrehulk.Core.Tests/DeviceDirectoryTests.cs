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

    [Fact]
    public void ANameResolvesToItsSerial()
    {
        Assert.Equal(("dash", "DASH1"), _directory.Resolve("dash"));
        Assert.True(_directory.TryResolve("dash", out var name, out var serial));
        Assert.Equal(("dash", "DASH1"), (name, serial));
    }

    [Fact]
    public void AConfiguredSerialResolvesToItsNameAndSerial()
    {
        Assert.Equal(("dash", "DASH1"), _directory.Resolve("DASH1"));
        Assert.True(_directory.TryResolve("PHONE1", out var name, out var serial));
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
        Assert.False(_directory.TryResolve(argument, out _, out _));

        var ex = Assert.Throws<LucrehulkApiException>(() => _directory.Resolve(argument));

        Assert.Equal(ErrorCodes.UnknownDevice, ex.Code);
        Assert.Equal($"Unknown device '{argument}'.", ex.Message);
    }

    [Fact]
    public void ANullArgumentIsAnUnknownDevice()
    {
        Assert.False(_directory.TryResolve(null!, out _, out _));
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
}
