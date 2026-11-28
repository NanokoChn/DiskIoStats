using System.IO;
using DiskIoStats.History;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class HistoryStoreMonitoringGapTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_MonitoringGap_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    [TestMethod]
    public void QueryOsWindowSample_OverlappingMonitoringGap_IsMarkedAsGap()
    {
        using var store = new HistoryStore(_tempDir);
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0);
        var id = store.BeginMonitoringGap(t0.AddMinutes(10));

        Assert.IsTrue(store.CloseMonitoringGap(id, t0.AddMinutes(20)));

        var sample = store.QueryOsWindowSample(new[] { "C:" }, t0, t0.AddHours(1));

        Assert.IsTrue(sample.HasMonitoringGap);
    }

    [TestMethod]
    public void QueryOsWindowSample_MonitoringGapUsesStrictHalfOpenOverlap()
    {
        using var store = new HistoryStore(_tempDir);
        var t0 = new DateTime(2026, 9, 21, 10, 0, 0);
        var id = store.BeginMonitoringGap(t0.AddMinutes(10));
        Assert.IsTrue(store.CloseMonitoringGap(id, t0.AddMinutes(20)));

        Assert.IsFalse(store.QueryOsWindowSample(new[] { "C:" }, t0, t0.AddMinutes(10)).HasMonitoringGap,
            "窗口右端与 gap 起点相接时不应视为重叠");
        Assert.IsTrue(store.QueryOsWindowSample(new[] { "C:" }, t0.AddMinutes(10), t0.AddMinutes(11)).HasMonitoringGap);
        Assert.IsFalse(store.QueryOsWindowSample(new[] { "C:" }, t0.AddMinutes(20), t0.AddMinutes(30)).HasMonitoringGap,
            "窗口起点与 gap 终点相接时不应视为重叠");
    }

    [TestMethod]
    public void HistoryStoreInitialization_ClosesOpenMonitoringGaps()
    {
        var startedAt = DateTime.Now.AddHours(-2);
        using (var first = new HistoryStore(_tempDir))
        {
            Assert.IsTrue(first.BeginMonitoringGap(startedAt) > 0);
        }

        using var second = new HistoryStore(_tempDir);
        var from = DateTime.Now.AddMinutes(1);
        Assert.IsFalse(second.HasMonitoringGap(from, from.AddMinutes(1)),
            "启动时应把上次异常退出遗留的开放 gap 关闭");
    }

    [TestMethod]
    public void PurgeSmartData_RemovesCompletedMonitoringGapsWithSmartRetention()
    {
        using var store = new HistoryStore(_tempDir);
        var oldStart = DateTime.Now.AddDays(-400);
        var recentStart = DateTime.Now.AddDays(-1);
        var oldId = store.BeginMonitoringGap(oldStart);
        var recentId = store.BeginMonitoringGap(recentStart);
        Assert.IsTrue(store.CloseMonitoringGap(oldId, oldStart.AddMinutes(10)));
        Assert.IsTrue(store.CloseMonitoringGap(recentId, recentStart.AddMinutes(10)));

        Assert.AreEqual(1, store.PurgeSmartData(365));
        Assert.IsFalse(store.HasMonitoringGap(oldStart, oldStart.AddHours(1)));
        Assert.IsTrue(store.HasMonitoringGap(recentStart, recentStart.AddHours(1)));
    }
}
