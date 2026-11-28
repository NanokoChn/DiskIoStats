using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ProcessTrendChartTests
{
    [TestMethod]
    public void Update_UsesRealSixtySecondWindowAndBreaksOnSampleGap()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);

        Advance(vm, t0.AddSeconds(5), 200, 100);
        Advance(vm, t0.AddSeconds(10), 300, 150);
        Advance(vm, t0.AddSeconds(25), 400, 200);

        Assert.AreEqual(
            vm.SpeedTimestamps[^1] - TimeSpan.FromSeconds(60),
            vm.SpeedTimestamps[0],
            "图序列应以最新采样时刻向前裁出完整 60 秒窗口");
        Assert.AreEqual(t0.AddSeconds(25), vm.SpeedTimestamps[^1]);
        Assert.AreEqual(vm.SpeedTimestamps.Count, vm.ReadSpeedSeries.Count);
        Assert.AreEqual(vm.SpeedTimestamps.Count, vm.WriteSpeedSeries.Count);
        Assert.IsTrue(vm.ReadSpeedSeries.Count(v => double.IsNaN(v)) >= 2,
            "窗口起点与 15 秒采样缺口都应产生断点");
        Assert.AreEqual(400d, vm.ReadSpeedSeries[^1]);
        Assert.AreEqual(200d, vm.WriteSpeedSeries[^1]);

        Advance(vm, t0.AddSeconds(70), 500, 250);

        Assert.IsTrue(vm.SpeedTimestamps.All(t => t >= t0.AddSeconds(10)),
            "超过 60 秒的旧采样应被裁掉");
        Assert.AreEqual(t0.AddSeconds(70), vm.SpeedTimestamps[^1]);
        Assert.IsTrue(double.IsNaN(vm.ReadSpeedSeries[0]),
            "窗口起点必须保留断点哨兵,避免把第一条采样连到窗口边缘");
        Assert.AreEqual(500d, vm.ReadSpeedSeries[^1]);
    }

    [TestMethod]
    public void TenSecondCadence_AllowsSmallJitterWithoutBreak()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(10);

        Advance(vm, t0.AddSeconds(10), 200, 100);
        Advance(vm, t0.AddSeconds(22), 300, 150); // 晚到 2 秒的抖动
        Advance(vm, t0.AddSeconds(32), 400, 200);

        Assert.AreEqual(1, vm.ReadSpeedSeries.Count(v => double.IsNaN(v)),
            "10 秒档的小幅抖动不应产生缺样断点(只保留窗口起点哨兵)");
        Assert.AreEqual(400d, vm.ReadSpeedSeries[^1]);
    }

    [TestMethod]
    public void ThirtySecondCadence_ConsecutiveSamplesStayConnected()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(30);

        Advance(vm, t0.AddSeconds(30), 200, 100);
        Advance(vm, t0.AddSeconds(60), 300, 150);

        Assert.AreEqual(1, vm.ReadSpeedSeries.Count(v => double.IsNaN(v)),
            "30 秒档连续采样不应被固定 10 秒阈值判成缺口");
        Assert.AreEqual(300d, vm.ReadSpeedSeries[^1]);
    }

    [TestMethod]
    public void SixtySecondCadence_ConsecutiveSamplesStayConnected()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(60);

        Advance(vm, t0.AddSeconds(60), 200, 100);

        Assert.AreEqual(1, vm.ReadSpeedSeries.Count(v => double.IsNaN(v)),
            "60 秒档正常采样间隔不应产生缺口");
        Assert.AreEqual(2, vm.ReadSpeedSeries.Count(v => !double.IsNaN(v)),
            "60 秒窗口内应保留两个真实采样点");
    }

    [TestMethod]
    public void SixtySecondCadence_SlightlyLateSample_KeepsPreWindowEntryForVisibleSegment()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(60);

        Advance(vm, t0.AddSeconds(60.2), 200, 100);

        Assert.AreEqual(t0.AddSeconds(0.2), vm.SpeedTimestamps[0],
            "窗口起点仍应是最新采样向前 60 秒");
        Assert.AreEqual(t0, vm.SpeedTimestamps[1],
            "略超窗口的连续样本应保留真实时间作为线段入口");
        Assert.AreEqual(2, vm.ReadSpeedSeries.Count(v => !double.IsNaN(v)),
            "60.2 秒连续采样应画出两点线段,不能退化成孤立单点");
        Assert.AreEqual(1, vm.ReadSpeedSeries.Count(v => double.IsNaN(v)),
            "连续采样只保留窗口起点哨兵,不插入缺口断点");
        Assert.AreEqual(t0.AddSeconds(60.2), vm.SpeedTimestamps[^1]);
        Assert.AreEqual(200d, vm.ReadSpeedSeries[^1]);
        Assert.AreEqual(100d, vm.WriteSpeedSeries[^1]);
    }

    [TestMethod]
    public void SixtySecondCadence_RealInterruption_DoesNotConnectPreWindowEntry()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(60);

        Advance(vm, t0.AddSeconds(300), 200, 100);

        Assert.AreEqual(1, vm.ReadSpeedSeries.Count(v => !double.IsNaN(v)),
            "真实中断(超过采样周期+抖动)时不得把边界前样本连成线段");
        Assert.AreEqual(t0.AddSeconds(300), vm.SpeedTimestamps[^1]);
        Assert.AreEqual(200d, vm.ReadSpeedSeries[^1]);
    }

    [TestMethod]
    public void ExplicitPauseBreak_InsertsGapEvenWithinThreshold()
    {
        var t0 = new DateTime(2026, 11, 23, 10, 0, 0, DateTimeKind.Local);
        var vm = Create(t0, 100, 50);
        vm.SetSampleIntervalSeconds(5);

        Advance(vm, t0.AddSeconds(5), 200, 100);
        vm.MarkSpeedBreak();
        Advance(vm, t0.AddSeconds(10), 300, 150);

        Assert.IsTrue(vm.ReadSpeedSeries.Count(v => double.IsNaN(v)) >= 2,
            "暂停/恢复等明确中断即使在阈值内也必须断开曲线");
    }

    private static ProcessItemViewModel Create(DateTime timestamp, long read, long write) =>
        new("test", 1, "1", "r", "w", "t",
            "0 B", "0 B", "0 B", "0 B", "0 B", "0 B",
            null, "N/A", "N/A", 0, "N/A", 0, "路径未知", "路径未知",
            timestamp, read, write, 0, 0, 0, 0, 0, 0);

    private static void Advance(ProcessItemViewModel vm, DateTime timestamp, long read, long write) =>
        vm.Update(read, write, "r", "w", "t",
            "0 B", "0 B", "0 B", "0 B", "0 B", "0 B",
            0, 0, 0, 0, 0, 0, sampleTimestamp: timestamp);
}
