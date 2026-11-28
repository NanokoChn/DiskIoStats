using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class PhysicalDiskIoCollectorTests
{
    private static readonly DateTime T0 = new(2026, 11, 23, 10, 0, 0);

    [TestMethod]
    public void Collect_DiffsPairedCumulativeCounters()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "测试 SSD", "C:", "D:"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C: D:", 1000, 2000) };
        var warmup = collector.Collect();
        Assert.IsTrue(warmup.TopologyKnown);
        Assert.AreEqual(1, warmup.Readings.Count);
        Assert.IsNull(warmup.Readings[0].Interval, "首轮只建立基线");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C: D:", 1100, 2180) };
        clock.Advance(TimeSpan.FromSeconds(2));

        var batch = collector.Collect();
        var reading = batch.Readings.Single();
        Assert.IsNotNull(reading.Interval);
        Assert.AreEqual(100, reading.Interval.IntervalReadBytes);
        Assert.AreEqual(180, reading.Interval.IntervalWriteBytes);
        Assert.AreEqual(50, reading.Interval.ReadBytesPerSec);
        Assert.AreEqual(90, reading.Interval.WriteBytesPerSec);
        CollectionAssert.AreEquivalent(new[] { "C:", "D:" }, reading.Device.VolumeIds.ToArray());
    }

    [TestMethod]
    public void Collect_ExcludesTotalAndCountsEachPhysicalDiskOnce()
    {
        var counters = new FakeCounterSource
        {
            Frames = new[]
            {
                new PhysicalDiskCounterFrame("_Total", 900_000, 900_000),
                new PhysicalDiskCounterFrame("0 C:", 1000, 2000),
                new PhysicalDiskCounterFrame("1", 3000, 4000)
            }
        };
        var topology = new FakeTopologyProvider(
            Device(0, "uuid", "ssd-a", "固态盘", "C:"),
            Device(1, "uuid", "hdd-b", "机械盘"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        var batch = collector.Collect();

        Assert.AreEqual(2, batch.Readings.Count, "_Total 不参与,每块物理盘只出现一次");
        CollectionAssert.AreEquivalent(new[] { 0u, 1u }, batch.Readings.Select(r => r.Device.Number).ToArray());
        Assert.AreEqual(0, batch.Readings.Single(r => r.Device.Number == 1).Device.VolumeIds.Count,
            "无盘符物理盘仍应展示");
    }

    [TestMethod]
    public void Collect_EqualCountersProduceRealZeroInterval()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 5000, 6000) };
        collector.Collect();
        clock.Advance(TimeSpan.FromSeconds(2));

        var idle = collector.Collect().Readings.Single().Interval;

        Assert.IsNotNull(idle, "有效空闲区间必须产出 0/0,不能与缺测混淆");
        Assert.AreEqual(0, idle.IntervalReadBytes);
        Assert.AreEqual(0, idle.IntervalWriteBytes);
        Assert.AreEqual(0, idle.ReadBytesPerSec);
        Assert.AreEqual(0, idle.WriteBytesPerSec);
    }

    [TestMethod]
    public void Collect_CounterFailureDropsPairAndReprimes()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2180) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNotNull(collector.Collect().Readings.Single().Interval, "正常两帧应产出区间");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", null, 2200) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var failed = collector.Collect();
        Assert.AreEqual(1, failed.Readings.Count, "读数失败仍保留设备卡");
        Assert.IsNull(failed.Readings.Single().Interval, "任一方向失效丢弃整轮配对");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 5000, 6000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(collector.Collect().Readings.Single().Interval,
            "失败后下一轮只重建基线,不得把缺口字节灌入区间");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 5100, 6100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var recovered = collector.Collect().Readings.Single().Interval;
        Assert.IsNotNull(recovered);
        Assert.AreEqual(100, recovered.IntervalReadBytes);
        Assert.AreEqual(100, recovered.IntervalWriteBytes);
    }

    [TestMethod]
    public void Collect_AbsentCounterDropsPairAndWaitsForTopologyReconfirmation()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNotNull(collector.Collect().Readings.Single().Interval);

        counters.Frames = Array.Empty<PhysicalDiskCounterFrame>();
        clock.Advance(TimeSpan.FromSeconds(2));
        var absent = collector.Collect();
        Assert.IsNull(absent.Readings.Single().Interval, "实例缺席不得跨缺口差分");
        Assert.AreEqual(1, topology.RefreshRequests, "实例缺席必须请求刷新清单");
        StringAssert.Contains(absent.StatusText, "身份");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 9000, 9000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(collector.Collect().Readings.Single().Interval, "重新出现先预热");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 9100, 9100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var stillUnconfirmed = collector.Collect().Readings.Single();
        Assert.IsNull(stillUnconfirmed.Interval,
            "新清单到达前,同名重现后的增量不得记入旧身份");
        Assert.AreEqual(2, topology.RefreshRequests, "重现后应再次请求刷新清单");

        topology.Snapshot = Known(Device(0, "uuid", "ssd-a", "SSD"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 9200, 9200) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var confirmed = collector.Collect().Readings.Single();
        Assert.AreEqual(100, confirmed.Interval?.IntervalReadBytes,
            "新清单确认同一设备后从确认前基线恢复差分");
    }

    [TestMethod]
    public void Collect_CounterRollbackFreezesAccountingUntilIdentityReconfirmed()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 900, 1900) };
        clock.Advance(TimeSpan.FromSeconds(1));
        var rollback = collector.Collect();
        Assert.IsNull(rollback.Readings.Single().Interval, "计数回退视为设备变化,当轮不得记增量");
        StringAssert.Contains(rollback.StatusText, "身份");
        Assert.AreEqual(1, topology.RefreshRequests, "计数回退必须请求刷新清单");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        clock.Advance(TimeSpan.FromSeconds(1));
        Assert.IsNull(collector.Collect().Readings.Single().Interval,
            "清单未更新前不得恢复记账");

        topology.Snapshot = Known(Device(0, "uuid", "ssd-a", "SSD"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(1));
        var confirmed = collector.Collect().Readings.Single();
        Assert.AreEqual("uid:uuid:ssd-a", confirmed.Device.Key, "清单确认同一设备后身份不变");
        Assert.AreEqual(100, confirmed.Interval?.IntervalReadBytes, "确认后从回退值重新差分");
        Assert.AreEqual(100, confirmed.Interval?.IntervalWriteBytes);
    }

    [TestMethod]
    public void Collect_ReusedDiskNumberWithNewIdentityNeverCrossDiffs()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "旧盘", "C:"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(100, collector.Collect().Readings.Single().Interval?.IntervalReadBytes);

        // 同盘号换成另一块盘,计数更高因此没有回退信号,只能靠清单确认身份变化。
        topology.Snapshot = Known(Device(0, "uuid", "ssd-b", "新盘", "C:"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 50_000, 60_000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var swapped = collector.Collect().Readings.Single();
        Assert.AreEqual("uid:uuid:ssd-b", swapped.Device.Key, "身份必须切换到新盘");
        Assert.IsNull(swapped.Interval, "身份变化后的首轮只建立新基线");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 50_100, 60_100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var after = collector.Collect().Readings.Single().Interval;
        Assert.IsNotNull(after);
        Assert.AreEqual("uid:uuid:ssd-b", after.DiskId);
        Assert.AreEqual(100, after.IntervalReadBytes, "新盘不得继承旧盘基线");
    }

    [TestMethod]
    public void Collect_ReappearingSameNameInstanceNeverCrossDiffsOldIdentity()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "旧盘", "C:"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(100, collector.Collect().Readings.Single().Interval?.IntervalReadBytes);

        // 旧盘缺席:基线删除,盘号保持身份待确认。
        counters.Frames = Array.Empty<PhysicalDiskCounterFrame>();
        clock.Advance(TimeSpan.FromSeconds(2));
        var absent = collector.Collect();
        Assert.IsNull(absent.Readings.Single().Interval);
        Assert.AreEqual(1, topology.RefreshRequests);
        StringAssert.Contains(absent.StatusText, "身份");

        // 新盘以完全相同的计数实例名重现,且计数更高;仅有计数无法识别换盘。
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 30, 40) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var reappeared = collector.Collect().Readings.Single();
        Assert.IsNull(reappeared.Interval, "重现首轮只建立临时基线");
        Assert.AreEqual("uid:uuid:ssd-a", reappeared.Device.Key, "清单未更新前仍显示旧身份");
        Assert.AreEqual(2, topology.RefreshRequests, "重现时必须再次请求清单刷新");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 60, 80) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(collector.Collect().Readings.Single().Interval,
            "新清单确认前,30 B 读 / 40 B 写不得记入旧设备键");

        // 清单确认盘号下已是另一块盘:旧临时基线作废,新盘重新预热。
        topology.Snapshot = Known(Device(0, "uuid", "ssd-b", "新盘", "C:"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 90, 120) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var identified = collector.Collect().Readings.Single();
        Assert.AreEqual("uid:uuid:ssd-b", identified.Device.Key);
        Assert.IsNull(identified.Interval, "身份切换首轮不得继承旧盘基线");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 120, 160) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var after = collector.Collect().Readings.Single().Interval;
        Assert.IsNotNull(after);
        Assert.AreEqual("uid:uuid:ssd-b", after.DiskId);
        Assert.AreEqual(30, after.IntervalReadBytes);
        Assert.AreEqual(40, after.IntervalWriteBytes);
    }

    [TestMethod]
    public void Collect_InstanceNameChangeFreezesAccountingUntilTopologyConfirms()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD", "C:"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 C:", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNotNull(collector.Collect().Readings.Single().Interval);

        // 同一盘号出现不同计数实例(例如换盘后盘符布局变化):先冻结,等新清单确认。
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 D:", 5000, 6000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var changed = collector.Collect();
        Assert.IsNull(changed.Readings.Single().Interval, "计数实例变化后不得直接差分");
        Assert.AreEqual(1, topology.RefreshRequests);

        topology.Snapshot = Known(Device(0, "uuid", "ssd-a", "SSD", "D:"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0 D:", 5100, 6100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var confirmed = collector.Collect().Readings.Single();
        Assert.IsNotNull(confirmed.Interval, "清单确认同一盘后恢复记账");
        Assert.AreEqual(100, confirmed.Interval?.IntervalReadBytes);
    }

    [TestMethod]
    public void Collect_DeviceRenumberingResetsBaselineWithoutCrossEntityDiff()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var before = collector.Collect().Readings.Single();
        Assert.AreEqual(100, before.Interval?.IntervalReadBytes);
        var stableKey = before.Device.Key;

        topology.Snapshot = Known(Device(1, "uuid", "ssd-a", "SSD"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("1", 50_000, 60_000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var renumbered = collector.Collect().Readings.Single();
        Assert.AreEqual(stableKey, renumbered.Device.Key, "同一 UniqueId 换盘号后历史键不变");
        Assert.IsNull(renumbered.Interval, "换号后不得沿用旧盘号基线");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("1", 50_100, 60_100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var after = collector.Collect().Readings.Single().Interval;
        Assert.IsNotNull(after);
        Assert.AreEqual(100, after.IntervalReadBytes, "新盘号基线独立建立");
    }

    [TestMethod]
    public void Collect_ReinsertedUnknownIdentityGetsNewTemporaryKey()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, null, null, "未知盘"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        var first = collector.Collect().Readings.Single();
        var firstKey = first.Device.Key;

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(firstKey, collector.Collect().Readings.Single().Device.Key,
            "连续连接内临时身份保持稳定");

        topology.Snapshot = Known();
        counters.Frames = Array.Empty<PhysicalDiskCounterFrame>();
        clock.Advance(TimeSpan.FromSeconds(2));
        collector.Collect();

        topology.Snapshot = Known(Device(0, null, null, "未知盘"));
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 9000, 9000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        var second = collector.Collect().Readings.Single();

        Assert.AreNotEqual(firstKey, second.Device.Key, "无法确认身份的盘重新接入必须换键");
        Assert.IsNull(second.Interval, "新连接不得继承旧基线");
    }

    [TestMethod]
    public void Collect_DuplicateInstanceNumbersAreReportedAsMissing()
    {
        var counters = new FakeCounterSource
        {
            Frames = new[]
            {
                new PhysicalDiskCounterFrame("0", 1000, 2000),
                new PhysicalDiskCounterFrame("0 C:", 1000, 2000)
            }
        };
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        var first = collector.Collect();
        Assert.AreEqual(1, first.Readings.Count, "同号多实例不产生额外设备");
        Assert.IsNull(first.Readings.Single().Interval);
        Assert.IsFalse(string.IsNullOrEmpty(first.StatusText), "重复实例应给出可见说明");

        counters.Frames = new[]
        {
            new PhysicalDiskCounterFrame("0", 2000, 3000),
            new PhysicalDiskCounterFrame("0 C:", 2000, 3000)
        };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(collector.Collect().Readings.Single().Interval, "身份不可判定时不得猜测差分");
    }

    [TestMethod]
    public void Collect_UnknownTopologyKeepsDevicesButAllowsNoRemoval()
    {
        var counters = new FakeCounterSource
        {
            Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) }
        };
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        Assert.AreEqual(1, collector.Collect().Readings.Count);

        topology.Snapshot = new PhysicalDiskTopologySnapshot(
            Array.Empty<PhysicalDiskDescriptor>(), IsKnown: false, "WMI 暂不可用");
        clock.Advance(TimeSpan.FromSeconds(2));

        var batch = collector.Collect();
        Assert.IsFalse(batch.TopologyKnown);
        Assert.AreEqual(1, batch.Readings.Count, "清单未知时不得据此移除设备");
        Assert.IsNull(batch.Readings.Single().Interval, "身份映射不可信时不计增量");
        StringAssert.Contains(batch.StatusText, "WMI");
    }

    [TestMethod]
    public void Collect_DuplicateUniqueIdsAreExcludedFromSummary()
    {
        var counters = new FakeCounterSource
        {
            Frames = new[]
            {
                new PhysicalDiskCounterFrame("0", 1000, 2000),
                new PhysicalDiskCounterFrame("1", 3000, 4000)
            }
        };
        var topology = new FakeTopologyProvider(
            Device(0, "uuid", "duplicate", "A"),
            Device(1, "uuid", "duplicate", "B"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        var batch = collector.Collect();

        Assert.AreEqual(0, batch.Readings.Count, "指纹冲突的设备不能计入物理汇总");
        StringAssert.Contains(batch.StatusText, "身份");
    }

    [TestMethod]
    public void DiscardIntervalBaseline_ForcesWarmupWithoutLosingDevices()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNotNull(collector.Collect().Readings.Single().Interval);

        collector.DiscardIntervalBaseline();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 999_000, 999_000) };
        clock.Advance(TimeSpan.FromMinutes(5));
        var resumed = collector.Collect();
        Assert.AreEqual(1, resumed.Readings.Count, "暂停恢复后设备仍在清单中");
        Assert.IsNull(resumed.Readings.Single().Interval, "暂停期间的差距不得计入");

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 999_100, 999_100) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.AreEqual(100, collector.Collect().Readings.Single().Interval?.IntervalReadBytes);
    }

    [TestMethod]
    public void Collect_CounterReadExceptionKeepsDevicesAndClearsBaseline()
    {
        var counters = new FakeCounterSource
        {
            Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) }
        };
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);
        collector.Collect();

        counters.Throw = true;
        clock.Advance(TimeSpan.FromSeconds(2));
        var failed = collector.Collect();
        Assert.AreEqual(1, failed.Readings.Count);
        Assert.IsNull(failed.Readings.Single().Interval);
        StringAssert.Contains(failed.StatusText, "计数读取失败");

        counters.Throw = false;
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 9000, 9000) };
        clock.Advance(TimeSpan.FromSeconds(2));
        Assert.IsNull(collector.Collect().Readings.Single().Interval, "失败后先预热");
    }

    [TestMethod]
    public void Collect_InvalidRateDeltaDoesNotProduceSpike()
    {
        var counters = new FakeCounterSource();
        var topology = new FakeTopologyProvider(Device(0, "uuid", "ssd-a", "SSD"));
        var clock = new FakeClock(T0);
        using var collector = new PhysicalDiskIoCollector(counters, topology, clock.Now, clock.MonotonicSeconds);

        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1000, 2000) };
        collector.Collect();
        counters.Frames = new[] { new PhysicalDiskCounterFrame("0", 1100, 2100) };
        clock.Advance(TimeSpan.Zero);

        var sameInstant = collector.Collect().Readings.Single().Interval;
        Assert.IsNotNull(sameInstant);
        Assert.AreEqual(0, sameInstant.ReadBytesPerSec, "零时长不得放大成无限速率");
        Assert.AreEqual(100, sameInstant.IntervalReadBytes);
    }

    private static PhysicalDiskDescriptor Device(
        uint number, string? uniqueIdFormat, string? uniqueId, string label, params string[] volumes) =>
        new(number, uniqueIdFormat, uniqueId, label, volumes);

    private static PhysicalDiskTopologySnapshot Known(params PhysicalDiskDescriptor[] devices) =>
        new(devices, IsKnown: true, StatusText: null);

    private sealed class FakeCounterSource : IPhysicalDiskCounterSource
    {
        public IReadOnlyList<PhysicalDiskCounterFrame> Frames { get; set; } =
            Array.Empty<PhysicalDiskCounterFrame>();
        public bool Throw { get; set; }

        public IReadOnlyList<PhysicalDiskCounterFrame> Read()
        {
            if (Throw) throw new InvalidOperationException("模拟计数器不可用");
            return Frames;
        }

        public void Dispose()
        {
        }
    }

    private sealed class FakeTopologyProvider : IPhysicalDiskTopologyProvider
    {
        private PhysicalDiskTopologySnapshot _snapshot = Known();
        private long _revision;

        public FakeTopologyProvider(params PhysicalDiskDescriptor[] devices)
        {
            Snapshot = Known(devices);
        }

        /// <summary>每次赋值视为一次刷新完成,版本递增;测试可据此确认新清单已到达。</summary>
        public PhysicalDiskTopologySnapshot Snapshot
        {
            get => _snapshot;
            set => _snapshot = value with { Revision = ++_revision };
        }

        public int RefreshRequests { get; private set; }

        public PhysicalDiskTopologySnapshot GetSnapshot() => Snapshot;

        public void RequestRefresh() => RefreshRequests++;

        public void Dispose()
        {
        }
    }

    private sealed class FakeClock
    {
        private DateTime _now;
        private double _monotonic;

        public FakeClock(DateTime start)
        {
            _now = start;
        }

        public DateTime Now() => _now;

        public double MonotonicSeconds() => _monotonic;

        public void Advance(TimeSpan delta)
        {
            _now = _now.Add(delta);
            _monotonic += delta.TotalSeconds;
        }
    }
}
