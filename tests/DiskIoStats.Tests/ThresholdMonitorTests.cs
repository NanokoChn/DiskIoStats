using DiskIoStats.Stats;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ThresholdMonitorTests
{
    [TestMethod]
    public void Update_AlertsOnlyAfterConsecutiveThresholdBreaches()
    {
        var monitor = new ThresholdMonitor(readThreshold: 100, writeThreshold: 100, consecutiveCountRequired: 3);

        Assert.AreEqual(0, monitor.Update("C:", 101, 0).Count);
        Assert.AreEqual(0, monitor.Update("C:", 101, 0).Count);

        var alerts = monitor.Update("C:", 101, 0);

        Assert.AreEqual(1, alerts.Count);
        Assert.AreEqual(ThresholdDirection.Read, alerts[0].Direction);
    }

    [TestMethod]
    public void Update_ClearsCountWhenValueDropsBelowThreshold()
    {
        var monitor = new ThresholdMonitor(readThreshold: 100, writeThreshold: 100, consecutiveCountRequired: 2);

        Assert.AreEqual(0, monitor.Update("C:", 101, 0).Count);
        Assert.AreEqual(0, monitor.Update("C:", 99, 0).Count);
        Assert.AreEqual(0, monitor.Update("C:", 101, 0).Count);

        var alerts = monitor.Update("C:", 101, 0);

        Assert.AreEqual(1, alerts.Count);
    }
}
