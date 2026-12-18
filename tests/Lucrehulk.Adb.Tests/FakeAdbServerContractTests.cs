using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class FakeAdbServerContractTests : AdbServerContractTests
{
    protected override ContractTarget Create()
    {
        var server = new FakeAdbServer();
        var device = server.AddDevice("FAKE1");
        server.AddDevice("OFF1", DeviceConnection.Offline);
        return new ContractTarget(server, "FAKE1", "OFF1",
            r => device.RemoveReverseAsync(r, CancellationToken.None),
            r => device.RemoveForwardAsync(r, CancellationToken.None),
            TriggerChange: () => server.SetConnection("FAKE1", DeviceConnection.Offline),
            ScriptExit3: () => device.OnShell(a => a[0] == "sh", new ShellResult(3, "", "")));
    }
}
