using Lucrehulk.Core.Adb;
using Lucrehulk.Core.Config;

namespace Lucrehulk.Adb.Tests;

/// <summary>Runs the contract against a real adb server. Opt in with LUCREHULK_TEST_ADB=1 and LUCREHULK_TEST_SERIAL.</summary>
public sealed class RealAdbServerContractTests : AdbServerContractTests
{
    protected override ContractTarget Create()
    {
        Assert.SkipUnless(Environment.GetEnvironmentVariable("LUCREHULK_TEST_ADB") == "1",
            "real adb contract tests are opt-in: set LUCREHULK_TEST_ADB=1 and LUCREHULK_TEST_SERIAL=<serial>");
        var serial = Environment.GetEnvironmentVariable("LUCREHULK_TEST_SERIAL");
        Assert.SkipWhen(string.IsNullOrWhiteSpace(serial), "LUCREHULK_TEST_SERIAL is not set");
        var client = new AdbServerClient(new AdbOptions());
        var device = (AdbDevice)client.GetDevice(serial!);
        return new ContractTarget(client, serial!, "LUCREHULK-NO-SUCH-DEVICE",
            r => device.RemoveReverseAsync(r, CancellationToken.None),
            r => device.RemoveForwardAsync(r, CancellationToken.None),
            IsReal: true);
    }
}
