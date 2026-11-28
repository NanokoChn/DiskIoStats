using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class DiskRawCounterTrackerTests
{
    private static readonly DateTime T0 = new(2026, 9, 20, 12, 0, 0);

    [TestMethod]
    public void Update_FirstSnapshotOnlyEstablishesBaseline()
    {
        var tracker = new DiskRawCounterTracker();

        var intervals = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1000, 2000) }, T0);

        Assert.AreEqual(0, intervals.Count, "首轮无基线,不应产出区间");
        Assert.IsFalse(tracker.WasReported("C:"), "从未产出过区间的首轮不算已上报,采集器据此保持预热语义");
    }

    [TestMethod]
    public void Update_DiffsCumulativeCountersIntoExactIntervalBytes()
    {
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1000, 2000) }, T0);

        var intervals = tracker.Update(
            new[] { new DiskRawCounterSnapshot("C:", 113_000, 211_005_440) },
            T0.AddSeconds(2));

        Assert.AreEqual(1, intervals.Count);
        var interval = intervals[0];
        Assert.AreEqual("C:", interval.DiskId);
        Assert.AreEqual(112_000, interval.ReadBytes);
        Assert.AreEqual(211_003_440, interval.WriteBytes);
        Assert.AreEqual(2.0, interval.DeltaSeconds, 1e-6);
    }

    [TestMethod]
    public void Update_CounterRollback_YieldsZeroBytesInsteadOfNegative()
    {
        // lodctr /r 重建计数器或实例失效后原始值可能变小:按 0 处理并重建基线,不得产出负数。
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 500_000, 500_000) }, T0);

        var intervals = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 10, 20) }, T0.AddSeconds(1));

        Assert.AreEqual(1, intervals.Count);
        Assert.AreEqual(0, intervals[0].ReadBytes);
        Assert.AreEqual(0, intervals[0].WriteBytes);

        var recovered = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 110, 120) }, T0.AddSeconds(2));
        Assert.AreEqual(100, recovered[0].ReadBytes, "回退后基线应已重建,下一轮从新基线起算");
    }

    [TestMethod]
    public void Update_ReadFailure_KeepsBaselineSoNextRoundCoversWholeSpan()
    {
        // 回归:某轮读数失败时不能把该区间的字节丢掉,也不能因此让磁盘被 PurgeStaleDisks 清掉。
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1_000, 1_000) }, T0);
        var first = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1_500, 1_500) }, T0.AddSeconds(1));
        Assert.AreEqual(1, first.Count, "第二轮起有基线,产出区间");

        var failed = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", null, null) }, T0.AddSeconds(2));
        Assert.AreEqual(0, failed.Count, "读数失败不产出区间");
        Assert.IsTrue(tracker.WasReported("C:"), "已上报过的盘符失败轮仍需被视为在管,采集器才会产出占位样本");

        // 基线未被失败轮推进:恢复轮一次性覆盖失败期间的整段字节
        var recovered = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 3_000, 2_000) }, T0.AddSeconds(4));
        Assert.AreEqual(1_500, recovered[0].ReadBytes, "失败期间的字节应在下一轮一次性补齐");
        Assert.AreEqual(500, recovered[0].WriteBytes);
        Assert.AreEqual(3.0, recovered[0].DeltaSeconds, 1e-6);
    }

    [TestMethod]
    public void Update_ClockRewind_StillReportsBytesWithZeroDelta()
    {
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1_000, 1_000) }, T0);

        var intervals = tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1_500, 1_200) }, T0.AddSeconds(-5));

        Assert.AreEqual(1, intervals.Count);
        Assert.AreEqual(500, intervals[0].ReadBytes, "字节差与墙钟无关,时钟回退也不应丢弃");
        Assert.AreEqual(0, intervals[0].DeltaSeconds, "Δt 非法时归零,由调用方放弃速率");
    }

    [TestMethod]
    public void Update_DropDisk_RemovesItsBaseline()
    {
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[]
        {
            new DiskRawCounterSnapshot("C:", 1_000, 1_000),
            new DiskRawCounterSnapshot("D:", 1_000, 1_000)
        }, T0);

        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 2_000, 2_000) }, T0.AddSeconds(1));

        Assert.IsFalse(tracker.WasReported("D:"), "已移除盘符的基线与已上报记录都应清理,避免盘符复用时误算");
    }

    [TestMethod]
    public void Reset_DropsIntervalButKeepsDiskReported()
    {
        // 暂停恢复/电源恢复:丢弃基线使暂停期间的 IO 不计入累计。
        // 关键回归:Reset 后该盘符必须仍"已上报",否则采集器会整盘漏报一轮,
        // MainViewModel.PurgeStaleDisks 会把它当"磁盘已移除"清掉三档累计(含无法再水化的"当天")。
        var tracker = new DiskRawCounterTracker();
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 1_000, 1_000) }, T0);
        tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 2_000, 2_000) }, T0.AddSeconds(1));
        Assert.IsTrue(tracker.WasReported("C:"));

        tracker.Reset();

        Assert.AreEqual(0,
            tracker.Update(new[] { new DiskRawCounterSnapshot("C:", 9_000_000, 9_000_000) }, T0.AddMinutes(30)).Count,
            "暂停期间的字节不应计入,恢复首轮仅重建基线");
        Assert.IsTrue(tracker.WasReported("C:"),
            "Reset 不得抹掉已上报记录,否则恢复首轮会让该盘符从 samples 中消失");
    }
}
