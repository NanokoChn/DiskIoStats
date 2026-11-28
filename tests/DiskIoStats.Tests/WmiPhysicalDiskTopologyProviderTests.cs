using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class WmiPhysicalDiskTopologyProviderTests
{
    [TestMethod]
    public void Refresh_FailureStopsPresentingStaleTopologyAndRecoveryAdvancesRevision()
    {
        var fail = false;
        var known = new PhysicalDiskTopologySnapshot(
            new[]
            {
                new PhysicalDiskDescriptor(3, "uuid", "disk-a", "测试 SSD", new[] { "C:" })
            },
            IsKnown: true,
            StatusText: null);
        using var provider = new WmiPhysicalDiskTopologyProvider(() =>
            fail ? throw new InvalidOperationException("模拟 WMI 不可用") : known);

        provider.RefreshSynchronouslyForTesting();
        var first = provider.GetSnapshot();
        Assert.IsTrue(first.IsKnown);
        Assert.AreEqual(1, first.Revision);

        fail = true;
        provider.RefreshSynchronouslyForTesting();
        var failed = provider.GetSnapshot();
        Assert.IsFalse(failed.IsKnown, "刷新失败不得把旧清单继续当作已确认身份");
        Assert.AreEqual(0, failed.Devices.Count);
        StringAssert.Contains(failed.StatusText, "WMI");

        fail = false;
        provider.RefreshSynchronouslyForTesting();
        var recovered = provider.GetSnapshot();
        Assert.IsTrue(recovered.IsKnown);
        Assert.AreEqual(2, recovered.Revision, "成功刷新必须递增版本以解除身份待确认");
        Assert.AreEqual(1, recovered.Devices.Count);
    }
}
