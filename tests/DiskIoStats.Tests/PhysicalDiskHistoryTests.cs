using DiskIoStats.Collector;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class PhysicalDiskHistoryTests
{
    private static readonly DateTime Start = new(2026, 11, 21, 4, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void QueryPhysicalDiskHistory_SeparatesDeviceRowsFromVolumeRows()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            var volumeMinute = Start.ToLocalTime();
            Assert.IsTrue(store.UpsertDiskMinuteStats(new[]
            {
                new DiskMinuteStat
                {
                    SessionId = 1, DiskId = "C:", MinuteStart = volumeMinute,
                    ReadBytes = 500, WriteBytes = 700, SampleCount = 1
                }
            }));
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "测试 SSD", Start, 80, 90, 40, 45, 1),
                new PhysicalDiskMinuteStat(1, "b", "测试 HDD", Start, 20, 30, 10, 15, 1),
                new PhysicalDiskMinuteStat(2, "a", "测试 SSD", Start, 900, 900, 450, 450, 1)
            }));

            var result = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(SessionId: 1));
            var point = result.Trend.Single();
            Assert.AreEqual(100L, point.ReadBytes);
            Assert.AreEqual(120L, point.WriteBytes);
            Assert.AreEqual(40L, point.PeakReadBps);
            Assert.AreEqual(45L, point.PeakWriteBps);
            Assert.AreEqual(2, result.Disks.Count);
            var volume = store.QueryDiskMinuteTrend(volumeMinute, volumeMinute).Single();
            Assert.AreEqual(500L, volume.ReadBytes);
            Assert.AreEqual(700L, volume.WriteBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void UpsertPhysicalDiskMinutes_ReplacesFullBucketInsteadOfAccumulating()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "SSD", Start, 100, 120, 10, 12, 1)
            }));
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "SSD 新标签", Start, 250, 260, 20, 22, 3)
            }));

            var range = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(SessionId: 1));
            var point = range.Trend.Single();
            Assert.AreEqual(250L, point.ReadBytes, "同一分钟重试必须是完整桶覆盖,不能重复累加");
            Assert.AreEqual(260L, point.WriteBytes);
            var disk = range.Disks.Single();
            Assert.AreEqual("SSD 新标签", disk.Label);
            Assert.AreEqual(1, disk.ObservedMinutes, "行数仍是一分钟;样本数由 sample_count 表达");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void QueryPhysicalDiskHistory_KeepsValidZeroDistinctFromMissingMinute()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "SSD", Start, 0, 0, 0, 0, 1)
            }));

            var range = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                FromUtc: Start, ToUtcExclusive: Start.AddMinutes(3)));

            Assert.AreEqual(1, range.Trend.Count, "无记录分钟不补 0");
            Assert.AreEqual(0L, range.Trend[0].ReadBytes, "实测空闲的 0 B 必须保留");
            Assert.AreEqual(0L, range.Trend[0].WriteBytes);
            Assert.AreEqual(Start, range.Trend[0].Timestamp);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void QueryPhysicalDiskHistory_RangeIsHalfOpenAndEndMinuteExcluded()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "SSD", Start, 100, 100, 1, 1, 1),
                new PhysicalDiskMinuteStat(1, "a", "SSD", Start.AddMinutes(1), 200, 200, 2, 2, 1)
            }));

            var range = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                FromUtc: Start, ToUtcExclusive: Start.AddMinutes(1)));

            Assert.AreEqual(1, range.Trend.Count);
            Assert.AreEqual(100L, range.Trend[0].ReadBytes);
            Assert.AreEqual(1, range.Disks.Count);
            Assert.AreEqual(100L, range.Disks[0].ReadBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void QueryPhysicalDiskHistory_DedupesSameMinuteAcrossSessions_AndPrefersHigherSessionLabel()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            // M-14:同分钟跨会话重启会落两行(主键含 session_id),观测分钟数必须按不同分钟去重为 1;
            // 同一分钟多会话时标签固定取 session_id 较大的那条,结果不随查询计划漂移。
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "uid:3:abc", "旧标签", Start, 10, 10, 1, 1, 1),
                new PhysicalDiskMinuteStat(2, "uid:3:abc", "新标签", Start, 20, 20, 2, 2, 1)
            }));

            var range = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                FromUtc: Start, ToUtcExclusive: Start.AddMinutes(1)));

            var disk = range.Disks.Single();
            Assert.AreEqual(1, disk.ObservedMinutes, "同分钟跨会话只计 1 分钟,与日报口径一致");
            Assert.AreEqual("新标签", disk.Label, "同分钟多会话时标签取 session_id 较大的那条");
            Assert.AreEqual(30L, disk.ReadBytes);
            Assert.AreEqual(30L, disk.WriteBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void QueryPhysicalDiskHistory_UsesLatestLabelButGroupsByStableKey()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "uid:3:abc", "旧型号", Start, 10, 10, 1, 1, 1),
                new PhysicalDiskMinuteStat(1, "uid:3:abc", "新型号", Start.AddMinutes(1), 20, 20, 2, 2, 1)
            }));

            var range = store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                FromUtc: Start, ToUtcExclusive: Start.AddMinutes(2)));

            Assert.AreEqual(1, range.Disks.Count, "同一稳定键只出一行");
            Assert.AreEqual("新型号", range.Disks[0].Label, "标签取范围内最近一条");
            Assert.AreEqual(30L, range.Disks[0].ReadBytes);
            Assert.AreEqual(2, range.Disks[0].ObservedMinutes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void QueryPhysicalDiskHistory_RequiresRangeOrPositiveSession()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            Assert.AreEqual(0, store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter()).Trend.Count);
            Assert.AreEqual(0, store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(SessionId: 0)).Trend.Count);
            Assert.AreEqual(0, store.QueryPhysicalDiskHistory(new PhysicalDiskHistoryFilter(
                FromUtc: Start, ToUtcExclusive: Start)).Trend.Count);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void PurgeOldData_RemovesOnlyExpiredPhysicalMinutes()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            var old = DateTime.UtcNow.AddDays(-100);
            var recent = DateTime.UtcNow.AddDays(-1);
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "a", "SSD", old, 1, 1, 1, 1, 1),
                new PhysicalDiskMinuteStat(1, "a", "SSD", recent, 2, 2, 2, 2, 1)
            }));

            store.PurgeOldData(retentionDays: 90);

            var rows = store.QueryPhysicalDiskMinutes(new PhysicalDiskHistoryFilter(
                FromUtc: old.AddMinutes(-1), ToUtcExclusive: recent.AddMinutes(1)));
            Assert.AreEqual(1, rows.Count);
            Assert.AreEqual(2L, rows[0].ReadBytes);
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void BeginSession_UsesLatestPhysicalMinuteForCrashTail()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-test-");
        try
        {
            using var store = new HistoryStore(directory.FullName);
            var firstSession = store.BeginSession();
            // 物理盘最后一条记录必须晚于会话起点,才能验证它参与崩溃尾端时间选择。
            var latestMinute = PhysicalDiskMinuteAccumulator.FloorToMinuteUtc(
                DateTime.UtcNow.AddMinutes(2));
            Assert.IsTrue(store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(firstSession, "a", "SSD", latestMinute, 1, 1, 1, 1, 1)
            }));

            _ = store.BeginSession();

            var closed = store.GetSessionById(firstSession);
            Assert.IsNotNull(closed);
            Assert.AreEqual(latestMinute.ToLocalTime(), closed.EndedAt,
                "崩溃会话尾端必须考虑物理盘表最新时间");
        }
        finally
        {
            directory.Delete(recursive: true);
        }
    }

    [TestMethod]
    public void Accumulator_MergesSameMinuteAndKeepsIndependentPeaks()
    {
        var accumulator = new PhysicalDiskMinuteAccumulator();
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(10), 100, 120, 40, 45));
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(40), 50, 30, 60, 50));
        accumulator.Add(Sample("b", "HDD", Start.AddSeconds(41), 20, 30, 10, 25));

        var snapshot = accumulator.SnapshotClosed(Start.AddMinutes(1));

        Assert.AreEqual(2, snapshot.Count);
        var ssd = snapshot.Single(b => b.Stat.DeviceKey == "a").Stat;
        Assert.AreEqual(150L, ssd.ReadBytes);
        Assert.AreEqual(150L, ssd.WriteBytes);
        Assert.AreEqual(60L, ssd.PeakReadBps);
        Assert.AreEqual(50L, ssd.PeakWriteBps);
        Assert.AreEqual(2, ssd.SampleCount);
    }

    [TestMethod]
    public void Accumulator_DoesNotDrainCurrentMinute()
    {
        var accumulator = new PhysicalDiskMinuteAccumulator();
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(59), 100, 100, 1, 1));

        Assert.AreEqual(0, accumulator.SnapshotClosed(Start).Count, "当前分钟不能提前提交");
        Assert.AreEqual(1, accumulator.SnapshotClosed(Start.AddMinutes(1)).Count);
    }

    [TestMethod]
    public void Accumulator_AcknowledgeOnlyRemovesUnchangedVersionSoRetryKeepsNewBytes()
    {
        var accumulator = new PhysicalDiskMinuteAccumulator();
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(10), 100, 100, 1, 1));
        var snapshot = accumulator.SnapshotClosed(Start.AddMinutes(1));
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(20), 50, 50, 1, 1));

        accumulator.Acknowledge(snapshot, Start.AddMinutes(1), removeCurrentMinute: false);

        var retry = accumulator.SnapshotClosed(Start.AddMinutes(1));
        Assert.AreEqual(1, retry.Count, "版本已变化的桶不能被旧快照确认掉");
        Assert.AreEqual(150L, retry[0].Stat.ReadBytes);
        Assert.AreEqual(2, retry[0].Stat.SampleCount);
    }

    [TestMethod]
    public void Accumulator_PauseKeepsCurrentMinuteForSameMinuteResume()
    {
        var accumulator = new PhysicalDiskMinuteAccumulator();
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(10), 100, 100, 1, 1));
        var pauseSnapshot = accumulator.SnapshotAll();

        accumulator.Acknowledge(pauseSnapshot, Start, removeCurrentMinute: false);
        accumulator.Add(Sample("a", "SSD", Start.AddSeconds(20), 40, 40, 1, 1));

        var resumed = accumulator.SnapshotAll();
        Assert.AreEqual(1, resumed.Count);
        Assert.AreEqual(140L, resumed[0].Stat.ReadBytes, "恢复同一分钟应合并后覆盖完整桶");
    }

    [TestMethod]
    public async Task ViewModel_PhysicalBatchLandsInCommitAndHistory()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-vm-test-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            var now = DateTime.Today.AddHours(10);
            var collector = new SequencePhysicalCollector(
                Batch(now, ("uid:3:ssd", "测试 SSD", 100, 120, 50, 60)),
                Batch(now.AddSeconds(30), ("uid:3:ssd", "测试 SSD", 50, 30, 70, 40)));
            vm.AttachPhysicalDiskCollector(collector);

            await vm.RefreshPhysicalDisksAsync();
            await vm.RefreshPhysicalDisksAsync();
            vm.FlushPendingMinuteStatsOnPause();

            var range = vm.HistoryStore.QueryPhysicalDiskHistory(
                new PhysicalDiskHistoryFilter(SessionId: vm.CurrentSessionIdForTesting));
            Assert.AreEqual(1, range.Trend.Count);
            Assert.AreEqual(150L, range.Trend[0].ReadBytes);
            Assert.AreEqual(150L, range.Trend[0].WriteBytes);
            Assert.AreEqual(70L, range.Trend[0].PeakReadBps);
            Assert.AreEqual(1, range.Disks.Count);
            Assert.AreEqual(150L, vm.GetPhysicalSinceStartTotals().ReadBytes);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task ViewModel_PausedPhysicalCollectionIsIgnored()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-vm-test-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            var collector = new SequencePhysicalCollector(
                Batch(DateTime.Now, ("uid:3:ssd", "SSD", 100, 100, 1, 1)));
            vm.AttachPhysicalDiskCollector(collector);
            vm.Pause();

            await vm.RefreshPhysicalDisksAsync();
            vm.FlushPendingMinuteStatsOnPause();

            var range = vm.HistoryStore.QueryPhysicalDiskHistory(
                new PhysicalDiskHistoryFilter(SessionId: vm.CurrentSessionIdForTesting));
            Assert.AreEqual(0, range.Trend.Count, "暂停后在途结果不得回填");
            Assert.AreEqual(0, vm.GetPhysicalSinceStartTotals().ReadBytes);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task ViewModel_LateSampleMergesIntoClosedMinuteInsteadOfOverwriting()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-vm-test-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            var start = DateTime.Today.AddHours(10);
            var collector = new SequencePhysicalCollector(
                Batch(start.AddSeconds(10), ("uid:3:ssd", "测试 SSD", 100, 200, 50, 60)),
                Batch(start.AddSeconds(59), ("uid:3:ssd", "测试 SSD", 30, 40, 10, 20)),
                Batch(start.AddSeconds(65), ("uid:3:ssd", "测试 SSD", 10, 10, 5, 5)));
            vm.AttachPhysicalDiskCollector(collector);

            await vm.RefreshPhysicalDisksAsync();
            vm.RecordMinuteSnapshot(force: true, now: start.AddMinutes(1));
            await vm.RefreshPhysicalDisksAsync();
            await vm.RefreshPhysicalDisksAsync();
            vm.RecordMinuteSnapshot(force: true, now: start.AddMinutes(2));
            vm.FlushPendingMinuteStatsOnPause();

            var rows = vm.HistoryStore.QueryPhysicalDiskMinutes(new PhysicalDiskHistoryFilter(
                SessionId: vm.CurrentSessionIdForTesting));
            var minute = rows.Single(r => r.MinuteStartUtc == start.ToUniversalTime());
            Assert.AreEqual(130L, minute.ReadBytes,
                "迟到样本必须并回已闭合分钟,不能以部分值覆盖已落库累计");
            Assert.AreEqual(240L, minute.WriteBytes);
            Assert.AreEqual(2, minute.SampleCount);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public async Task ViewModel_PauseFlushWaitsForQueuedPhysicalWriteBeforeReplacingIt()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-vm-test-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            var start = DateTime.Today.AddHours(10);
            var collector = new SequencePhysicalCollector(
                Batch(start.AddSeconds(10), ("uid:3:ssd", "测试 SSD", 100, 200, 50, 60)),
                Batch(start.AddSeconds(61), ("uid:3:ssd", "测试 SSD", 10, 10, 5, 5)),
                Batch(start.AddSeconds(59), ("uid:3:ssd", "测试 SSD", 30, 40, 5, 5)));
            vm.AttachPhysicalDiskCollector(collector);

            await vm.RefreshPhysicalDisksAsync();
            await vm.RefreshPhysicalDisksAsync();

            using var writeEntered = new ManualResetEventSlim(false);
            using var releaseWrite = new ManualResetEventSlim(false);
            var firstWrite = 0;
            vm.BeforePhysicalMinutePersistForTesting = () =>
            {
                if (Interlocked.Exchange(ref firstWrite, 1) == 0)
                {
                    writeEntered.Set();
                    releaseWrite.Wait(TimeSpan.FromSeconds(10));
                }
            };

            vm.RecordMinuteSnapshot(force: true, now: start.AddMinutes(2));
            Assert.IsTrue(writeEntered.Wait(TimeSpan.FromSeconds(5)), "旧分钟快照应已排队执行");

            await vm.RefreshPhysicalDisksAsync();

            var pauseTask = Task.Run(() => vm.FlushPendingMinuteStatsOnPause());
            Assert.IsFalse(pauseTask.Wait(TimeSpan.FromMilliseconds(300)),
                "暂停同步写必须先等待旧快照,不能插队后被旧写入覆盖");

            releaseWrite.Set();
            Assert.IsTrue(pauseTask.Wait(TimeSpan.FromSeconds(10)), "释放旧写入后暂停落盘应完成");

            var rows = vm.HistoryStore.QueryPhysicalDiskMinutes(new PhysicalDiskHistoryFilter(
                SessionId: vm.CurrentSessionIdForTesting));
            var minute = rows.Single(r => r.MinuteStartUtc == start.ToUniversalTime());
            Assert.AreEqual(130L, minute.ReadBytes, "最终落库必须是最新的完整桶");
            Assert.AreEqual(240L, minute.WriteBytes);
            Assert.AreEqual(2, minute.SampleCount);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    private static PhysicalDiskMinuteSample Sample(
        string key, string label, DateTime timestamp, long read, long write, long peakRead, long peakWrite) =>
        new(1, key, label, timestamp, read, write, peakRead, peakWrite);

    private static PhysicalDiskBatch Batch(
        DateTime timestamp, params (string Key, string Label, long Read, long Write, long PeakRead, long PeakWrite)[] devices)
    {
        var readings = devices.Select(d =>
        {
            var device = new PhysicalDiskDevice(d.Key, d.Label, 0, new[] { "C:" });
            var sample = new DiskSample(d.Key, d.PeakRead, d.PeakWrite, timestamp)
            {
                IntervalReadBytes = d.Read,
                IntervalWriteBytes = d.Write
            };
            return new PhysicalDiskReading(device, sample);
        }).ToList();
        return new PhysicalDiskBatch(readings, TopologyKnown: true, StatusText: null);
    }

    private sealed class SequencePhysicalCollector : IPhysicalDiskIoCollector
    {
        private readonly Queue<PhysicalDiskBatch> _batches;

        public SequencePhysicalCollector(params PhysicalDiskBatch[] batches)
        {
            _batches = new Queue<PhysicalDiskBatch>(batches);
        }

        public PhysicalDiskBatch Collect() => _batches.Count > 0
            ? _batches.Dequeue()
            : new PhysicalDiskBatch(Array.Empty<PhysicalDiskReading>(), false, null);

        public void DiscardIntervalBaseline()
        {
        }

        public void Dispose()
        {
        }
    }
}
