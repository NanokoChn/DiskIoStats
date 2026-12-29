using DiskIoStats.Collector;
using DiskIoStats.Config;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class PhysicalDiskOverviewTests
{
    [TestMethod]
    public void ApplyBatch_MapsTwoVolumesToOnePhysicalCardAndUsesPhysicalHighestWrite()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now, "uid:3:ssd", "LITEON SSD", 0, 10, 900, 20, 900, "C:", "D:"),
                Reading(now, "uid:3:hdd", "Hitachi HDD", 1, 5, 50, 1, 50, "E:")
            }, TopologyKnown: true, StatusText: null));

            Assert.AreEqual(2, vm.PhysicalDisks.Count, "一块盘的 C:/D: 两个卷只出现一张物理卡");
            Assert.AreEqual("2 块", vm.DiskSummaryOnlineText);
            Assert.AreEqual("C: / D:", vm.OverviewHighestWriteName);
            Assert.AreEqual("900 B/s", vm.OverviewHighestWriteRateText);
            Assert.AreEqual("C: / D:", vm.DiskHighestWriteName);
            Assert.AreEqual("950 B/s", vm.DiskTotalWriteSpeedText);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void ApplyBatch_OrdersByDriveLetterAndUsesDriveTitleWithModelSubtitle()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                ReadingWithModel(now, "uid:e", "Serial E", "Model E", 0, 10, 20, "E:"),
                ReadingWithModel(now, "uid:d", "Serial D", "Model D", 1, 10, 20, "D:"),
                ReadingWithModel(now, "uid:c", "Serial C", "Model C", 2, 10, 20, "C:")
            }, TopologyKnown: true, StatusText: null));

            CollectionAssert.AreEqual(
                new[] { "C:", "D:", "E:" },
                vm.PhysicalDisks.Select(d => d.DriveTitleText).ToList(),
                "展示层应按盘符升序,而不是按物理盘编号");
            Assert.AreEqual("Model C", vm.PhysicalDisks[0].ModelText);
            Assert.AreEqual("C:", vm.PhysicalDisks[0].DiskTitleText);
            Assert.AreEqual("Model C", vm.PhysicalDisks[0].DiskSubtitleText);
            Assert.IsFalse(vm.PhysicalDisks[0].DiskTitleText.Contains("Serial", StringComparison.Ordinal),
                "序列号不得进入展示标题");
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void Reset_ClearsPhysicalSinceStartCardsAndSummary()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);
            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now, "uid:3:ssd", "SSD", 0, 100, 20, 50, 10)
            }, TopologyKnown: true, StatusText: null));
            Assert.AreNotEqual("0 B", vm.PhysicalDisks[0].SinceStartReadText);
            Assert.IsTrue(vm.PhysicalDisks[0].ReadSpeedSeries.Count > 0);

            vm.Reset();

            Assert.AreEqual("0 B", vm.PhysicalDisks[0].SinceStartReadText,
                "重置后物理卡本次启动后累计必须立即清零");
            Assert.AreEqual("0 B", vm.PhysicalDisks[0].SinceStartWriteText);
            Assert.AreEqual(0, vm.PhysicalDisks[0].ReadSpeedSeries.Count, "重置后曲线应清空");
            Assert.AreEqual("0 B", vm.PhysicalTotalReadText, "概览物理合计同步清零");
            Assert.AreEqual("0 B", vm.PhysicalTotalWriteText);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void ApplyBatch_TemporaryFailureKeepsCumulativeAndMarksCurrentRateMissing()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now, "uid:3:ssd", "SSD", 0, 100, 20, 50, 10)
            }, TopologyKnown: true, StatusText: null));
            var cumulative = vm.PhysicalDisks[0].SinceStartReadText;

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                new PhysicalDiskReading(
                    new PhysicalDiskDevice("uid:3:ssd", "SSD", 0, new[] { "C:" }), null)
            }, TopologyKnown: true, StatusText: null));

            Assert.AreEqual(1, vm.PhysicalDisks.Count, "读数失败仍保留设备卡");
            Assert.AreEqual("本轮缺测", vm.PhysicalDisks[0].StatusText);
            Assert.AreEqual("缺测", vm.PhysicalDisks[0].ReadSpeedText);
            Assert.AreEqual("缺测", vm.DiskTotalReadSpeedText, "全部缺测时合计不能显示实测 0 B/s");
            Assert.AreEqual("缺测", vm.DiskTotalWriteSpeedText);
            Assert.AreEqual("暂无有效采样", vm.OverviewHighestReadName);
            Assert.AreEqual("—", vm.OverviewHighestReadRateText);
            Assert.AreEqual(cumulative, vm.PhysicalDisks[0].SinceStartReadText,
                "当前缺测不得清空已累计历史");
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void ApplyBatch_UnknownTopologyDoesNotRemoveCards()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now, "uid:3:ssd", "SSD", 0, 100, 20, 50, 10)
            }, TopologyKnown: true, StatusText: null));

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                new PhysicalDiskReading(
                    new PhysicalDiskDevice("uid:3:ssd", "SSD", 0, new[] { "C:" }), null)
            }, TopologyKnown: false, StatusText: "清单暂不可用"));

            Assert.AreEqual(1, vm.PhysicalDisks.Count, "清单未知时不得移除设备");
            Assert.IsFalse(vm.PhysicalDiskTopologyKnown);
            Assert.AreEqual("清单暂不可用", vm.PhysicalDiskStatusText);
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    /// <summary>
    /// M-Low 回归:清单已知时移除已拔出物理盘,物理聚合器不得残留该设备累积器/采样基线。
    /// </summary>
    [TestMethod]
    public void ApplyBatch_TopologyKnownRemovalPurgesPhysicalAggregator()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            var now = DateTime.Today.AddHours(10);

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now, "uid:3:ssd", "SSD", 0, 100, 20, 50, 10),
                Reading(now, "uid:3:hdd", "HDD", 1, 200, 30, 60, 15)
            }, TopologyKnown: true, StatusText: null));
            Assert.IsTrue(vm.PhysicalAggregatorForTesting!.GetAccumulators().ContainsKey("uid:3:hdd"),
                "前置条件:已接入的物理盘应有累积器");

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(now.AddSeconds(5), "uid:3:ssd", "SSD", 0, 150, 25, 50, 10)
            }, TopologyKnown: true, StatusText: null));

            Assert.AreEqual(1, vm.PhysicalDisks.Count, "已拔出的物理盘卡应移除");
            var accumulators = vm.PhysicalAggregatorForTesting!.GetAccumulators();
            Assert.IsFalse(accumulators.ContainsKey("uid:3:hdd"),
                "已拔出物理盘在聚合器中的残留累积器应清除");
            Assert.IsTrue(accumulators.ContainsKey("uid:3:ssd"), "仍在位物理盘累积器应保留");
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    /// <summary>
    /// M-24 回归:物理盘正常但逻辑卷尚未收到有效样本时,状态灯不得停留在未就绪灰态。
    /// </summary>
    [TestMethod]
    public void PhysicalDiskReadyWithoutLogicalVolumeSample_StatusLightStateIsNotUnready()
    {
        var directory = Directory.CreateTempSubdirectory("DiskIoStats-physical-overview-");
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory.FullName);
            vm.AttachPhysicalDiskCollector(new NoopPhysicalCollector());
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });
            Assert.AreEqual(MonitoringStatusLightState.Unready, vm.StatusLightState, "前置条件:未收到任何样本前为未就绪");

            vm.ApplyPhysicalBatch(new PhysicalDiskBatch(new[]
            {
                Reading(DateTime.Today.AddHours(10), "uid:3:ssd", "SSD", 0, 100, 20, 50, 10)
            }, TopologyKnown: true, StatusText: null));

            Assert.AreEqual(1, vm.PhysicalDisks.Count);
            Assert.IsFalse(vm.HasReceivedValidDiskSample, "逻辑卷路径尚无有效样本");
            Assert.AreEqual(MonitoringStatusLightState.Normal, vm.StatusLightState,
                "物理盘已就绪时状态灯不应停在未就绪灰态");
            Assert.AreNotEqual(L.Get("Status.Global.Detecting"), vm.GlobalStatusSummaryText,
                "物理盘已就绪时摘要不应仍显示正在检测");
        }
        finally
        {
            try { directory.Delete(recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void BuildPhysicalDiskBreakdown_SuffixesDuplicateLabels()
    {
        var disks = new[]
        {
            new PhysicalDiskTotals("uid:3:aaa111", "同型号盘", 100, 200, 1, 2, 10),
            new PhysicalDiskTotals("uid:3:bbb222", "同型号盘", 300, 400, 3, 4, 10)
        };

        var (read, write) = MainViewModel.BuildPhysicalDiskBreakdown(disks);

        StringAssert.Contains(read, "aaa111");
        StringAssert.Contains(read, "bbb222");
        StringAssert.Contains(write, "同型号盘");
    }

    [TestMethod]
    public void MainWindow_BindsPhysicalDiskCollectionsAndKeepsVolumeReference()
    {
        var xaml = File.ReadAllText(FindView("MainWindow.xaml"));
        var zh = L.LoadDictionaryForTesting(L.ZhCn);
        Assert.IsTrue(xaml.Contains("ItemsSource=\"{Binding PhysicalDisks}\""),
            "概览和磁盘页主区应绑定物理盘集合");
        Assert.IsTrue(xaml.Contains("ItemsSource=\"{Binding Disks}\""),
            "逻辑卷明细应保留独立入口,供卷规则与旧事件使用");
        Assert.IsTrue(xaml.Contains("Header=\"{loc:Tr Disk.LogicalVolumeDetails}\""),
            "逻辑卷明细应通过语言包键保留独立入口");
        Assert.IsTrue(zh["Disk.LogicalVolumeDetails"].Contains("逻辑卷明细"));
        Assert.IsTrue(xaml.Contains("Text=\"{loc:Tr HistoryReview.TrendTitle}\""),
            "物理盘分钟均速趋势标题应通过语言包键提供");
        Assert.IsTrue(zh["HistoryReview.TrendTitle"].Contains("物理盘分钟均速趋势"));
    }

    private static PhysicalDiskReading Reading(
        DateTime timestamp, string key, string label, uint number, long read, long write,
        long peakRead, long peakWrite, params string[] volumes)
    {
        var device = new PhysicalDiskDevice(key, label, number, volumes);
        var sample = new DiskSample(key, read, write, timestamp)
        {
            IntervalReadBytes = read,
            IntervalWriteBytes = write
        };
        return new PhysicalDiskReading(device, sample);
    }

    private static PhysicalDiskReading ReadingWithModel(
        DateTime timestamp, string key, string label, string model, uint number,
        long read, long write, params string[] volumes)
    {
        var device = new PhysicalDiskDevice(key, label, number, volumes, model);
        var sample = new DiskSample(key, read, write, timestamp)
        {
            IntervalReadBytes = read,
            IntervalWriteBytes = write
        };
        return new PhysicalDiskReading(device, sample);
    }

    private static string FindView(string fileName)
    {
        var dir = AppContext.BaseDirectory;
        while (dir is not null)
        {
            var candidate = Path.Combine(dir, "src", "DiskIoStats", "Views", fileName);
            if (File.Exists(candidate)) return candidate;
            dir = Path.GetDirectoryName(dir);
        }
        throw new FileNotFoundException($"Cannot find {fileName}");
    }

    private sealed class NoopPhysicalCollector : IPhysicalDiskIoCollector
    {
        public PhysicalDiskBatch Collect() =>
            new(Array.Empty<PhysicalDiskReading>(), TopologyKnown: false, StatusText: null);

        public void DiscardIntervalBaseline()
        {
        }

        public void Dispose()
        {
        }
    }
}
