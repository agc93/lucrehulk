using Lucrehulk.Core.Adb;
using Lucrehulk.Testing;

namespace Lucrehulk.Adb.Tests;

public sealed class FakeAdbServerContractTests : AdbServerContractTests
{
    protected override ContractTarget Create()
    {
        var server = new FakeAdbServer();
        var device = server.AddDevice("FAKE1");
        return new ContractTarget(server, "FAKE1",
            TriggerChange: () => server.SetConnection("FAKE1", DeviceConnection.Offline),
            ScriptExit3: () => device.OnShell(a => a[0] == "sh", new ShellResult(3, "", "")));
    }
}
