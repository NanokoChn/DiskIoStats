using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 历史页双口径(逻辑盘设备 / 进程 I/O / ETW 按盘归因)查询与 ViewModel 装配测试。
/// </summary>
[TestClass]
public sealed class HistoryIoCaliberTests
{
    private string _tempDir = string.Empty;
    private HistoryStore _store = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_IoCaliber_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    [TestMethod]
    public void QueryDiskMinuteTrend_AggregatesDisksAndSessions()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = t, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 1, DiskId = "D:", MinuteStart = t, ReadBytes = 50, WriteBytes = 60, PeakReadBps = 5, PeakWriteBps = 6, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 2, DiskId = "C:", MinuteStart = t, ReadBytes = 7, WriteBytes = 8, PeakReadBps = 1, PeakWriteBps = 2, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = t.AddMinutes(1), ReadBytes = 300, WriteBytes = 400, PeakReadBps = 30, PeakWriteBps = 40, SampleCount = 1 }
        });

        var points = _store.QueryDiskMinuteTrend(t, t.AddMinutes(1));

        Assert.AreEqual(2, points.Count);
        Assert.AreEqual(157, points[0].ReadBytes);
        Assert.AreEqual(268, points[0].WriteBytes);
        Assert.AreEqual(10, points[0].PeakReadBps);
        Assert.AreEqual(20, points[0].PeakWriteBps);
        Assert.AreEqual(300, points[1].ReadBytes);
    }

    [TestMethod]
    public void QueryDiskBreakdown_MergesNormalizedDriveIdsAndTakesMaxPeak()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = t, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 1, DiskId = @"C:\", MinuteStart = t.AddMinutes(1), ReadBytes = 50, WriteBytes = 60, PeakReadBps = 25, PeakWriteBps = 5, SampleCount = 1 }
        });

        var rows = _store.QueryDiskBreakdown(t, t.AddMinutes(1));

        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual("C:", rows[0].DiskId);
        Assert.AreEqual(150, rows[0].ReadBytes);
        Assert.AreEqual(260, rows[0].WriteBytes);
        Assert.AreEqual(25, rows[0].PeakReadBps);
        Assert.AreEqual(20, rows[0].PeakWriteBps);
    }

    [TestMethod]
    public void QueryAppDiskTrend_ExcludesUnknownTargetDrive()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = t, ReadBytes = 100, WriteBytes = 200, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = t, ReadBytes = 900, WriteBytes = 800, SampleCount = 1 }
        });

        var points = _store.QueryAppDiskTrend(t, t);
        var unknown = _store.QueryAppDiskUnknownTotals(t, t);
        var shares = _store.QueryAppDiskShares(t, t, diskId: null, excludeUnknownDisk: true);

        Assert.AreEqual(1, points.Count);
        Assert.AreEqual(100, points[0].ReadBytes);
        Assert.AreEqual(200, points[0].WriteBytes);
        Assert.AreEqual(900, unknown.ReadBytes);
        Assert.AreEqual(800, unknown.WriteBytes);
        Assert.AreEqual(1, shares.Count);
        Assert.AreEqual(100, shares[0].ReadBytes);
    }

    [TestMethod]
    public async Task QueryTrend_DefaultProcessCaliber_AndSwitchToEtw()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync(null, null, t, t);

        Assert.IsTrue(vm.HasDiskTrendData, "有 disk_minute 数据时应显示逻辑盘区");
        Assert.AreEqual(FormatHelper.FormatBytes(100), vm.DiskTotalReadText);
        Assert.AreEqual(FormatHelper.FormatBytes(120), vm.DiskTotalWriteText);
        Assert.AreEqual(1, vm.DiskBreakdownRows.Count);
        Assert.IsTrue(vm.HasLegacyDiskData);
        StringAssert.Contains(vm.LegacyDiskStatusText, FormatHelper.FormatBytes(350));
        Assert.AreEqual(TrendIoCaliber.ProcessIo, vm.TrendCaliber, "默认口径必须是进程 I/O");
        Assert.AreEqual(FormatHelper.FormatBytes(1000), vm.TrendTotalReadText);
        Assert.IsFalse(vm.HasEtwTrendData, "进程口径查询不预查 ETW");
        Assert.IsTrue(vm.TrendCaliberStatusText.Contains("进程 I/O"));
        Assert.IsTrue(vm.IsSeriesMode);

        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await WaitForEtwTrendAsync(vm, expectEtwData: true);
        vm.ShowAppOverlay = true;

        Assert.AreEqual(FormatHelper.FormatBytes(400), vm.TrendTotalReadText,
            "按盘归因口径应排除 <unknown> 目标盘");
        Assert.AreEqual(FormatHelper.FormatBytes(500), vm.TrendTotalWriteText);
        Assert.IsTrue(vm.TrendCaliberStatusText.Contains("按盘归因"));
        Assert.IsTrue(vm.TrendUnknownTargetText.Contains(FormatHelper.FormatBytes(60)));
        Assert.IsFalse(vm.ShowEtwEnableCtaForTrend);
        Assert.IsTrue(vm.TrendSeries.Any(s => s.Label?.Contains("按盘归因") == true));

        vm.TrendCaliber = TrendIoCaliber.ProcessIo;
        Assert.AreEqual(FormatHelper.FormatBytes(1000), vm.TrendTotalReadText);
        Assert.AreEqual(FormatHelper.FormatBytes(100), vm.DiskTotalReadText);
        Assert.AreEqual(FormatHelper.FormatBytes(120), vm.DiskTotalWriteText);
    }

    [TestMethod]
    public async Task QueryAppShares_SameRange_ReusesAggregateComputedByTrendLoad()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await vm.QueryTrendAsync(null, null, t, t);

        Assert.IsTrue(vm.HasEtwTrendData, "按盘归因口径的趋势查询应已加载 ETW 数据");

        // 趋势阶段已算出同区间"全部磁盘"占比;关闭数据源后再查占比,
        // 若实现重新聚合会失败,借此锁定"复用已算结果"的约定。
        _store.Dispose();
        await vm.QueryAppSharesAsync(t, t, diskId: null);

        Assert.IsTrue(vm.HasShareData);
        Assert.AreEqual(1, vm.ShareSegments.Count);
        Assert.AreEqual("chrome", vm.ShareSegments[0].Name);
        Assert.AreEqual(900L, vm.ShareSegments[0].Bytes);
    }

    [TestMethod]
    public async Task ContributionSort_UsesAllKnownTargetAppsBeforeTakingTen()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertAppDiskMinuteStats(Enumerable.Range(0, 10).Select(i => new AppDiskMinuteStat
        {
            SessionId = 1, AppName = $"reader{i:00}", DiskId = "C:", MinuteStart = t,
            ReadBytes = 1000 + i, WriteBytes = 1, SampleCount = 1
        }).Concat(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "writer", DiskId = "D:", MinuteStart = t, WriteBytes = 950, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "unknown", DiskId = "<unknown>", MinuteStart = t, WriteBytes = 4000, SampleCount = 1 }
        }).ToArray());

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryTrendAsync(null, null, t, t.AddMinutes(1));
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await WaitForEtwTrendAsync(vm, expectEtwData: true);

        Assert.AreEqual(10, vm.TrendContributions.Count);
        Assert.AreEqual("reader09", vm.TrendContributions[0].AppName);
        Assert.AreEqual(FormatHelper.FormatBytes(960), vm.TrendTotalWriteText);

        StringAssert.Contains(vm.TrendContributionCoverageText, "显示 10 / 11 个应用");
        StringAssert.Contains(vm.TrendContributionCoverageText, $"写 {FormatHelper.FormatBytes(10)} / {FormatHelper.FormatBytes(960)}");

        vm.SortTrendContributions(TrendContributionSortColumn.Write);
        Assert.AreEqual("writer", vm.TrendContributions[0].AppName);
        Assert.AreEqual(FormatHelper.FormatBytes(960), vm.TrendTotalWriteText);
        StringAssert.Contains(vm.TrendContributionCoverageText, $"写 {FormatHelper.FormatBytes(959)} / {FormatHelper.FormatBytes(960)}");

        vm.SortTrendContributions(TrendContributionSortColumn.Write);
        Assert.IsFalse(vm.TrendContributions.Any(row => row.AppName == "writer"));
        StringAssert.Contains(vm.TrendContributionCoverageText, $"写 {FormatHelper.FormatBytes(10)} / {FormatHelper.FormatBytes(960)}");

        await vm.QueryTrendAsync("writer", null, t, t.AddMinutes(1));
        Assert.AreEqual(FormatHelper.FormatBytes(950), vm.TrendTotalWriteText);
        Assert.IsFalse(vm.TrendContributions.Any(row => row.AppName == "writer"), "切换应用保留排序，排行仍覆盖全部应用");
        StringAssert.Contains(vm.TrendContributionCoverageText, $"写 {FormatHelper.FormatBytes(10)} / {FormatHelper.FormatBytes(960)}");

        await vm.QueryTrendAsync(null, null, t.AddMinutes(1), t.AddMinutes(2));
        Assert.IsFalse(vm.HasContributions);
        Assert.AreEqual(string.Empty, vm.TrendContributionCoverageText);
    }

    [TestMethod]
    public async Task QueryTrend_NoEtwData_SwitchShowsEmptyStateAndCta()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t,
            ReadBytes = 1000,
            WriteBytes = 2000,
            PeakReadBps = 100,
            PeakWriteBps = 200,
            AvgReadBps = 100,
            AvgWriteBps = 200,
            SampleCount = 1
        });
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = t, ReadBytes = 300, WriteBytes = 400, PeakReadBps = 30, PeakWriteBps = 40, SampleCount = 1 }
        });
        _store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, "uid:2:PHYS-NO-ETW", "物理盘 2 · C:", t.ToUniversalTime(), 100, 120, 10, 12, 1)
        });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync(null, null, t, t);

        Assert.IsFalse(vm.HasEtwTrendData);
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await WaitForEtwTrendAsync(vm, expectEtwData: false);

        Assert.AreEqual("—", vm.TrendTotalReadText);
        Assert.IsTrue(vm.ShowEtwEnableCtaForTrend);
        Assert.IsTrue(vm.TrendStatusText.Contains("按盘归因"));
        Assert.AreEqual(1, vm.TrendSeries.Count, "无 ETW 应用数据时只保留物理盘线");
        StringAssert.Contains(vm.TrendSeries[0].Label, "物理盘设备");

        // 功能已开启但区间无样本时,不应再提示“去开启”。
        vm.IsAdvancedAttributionEnabled = true;
        Assert.IsFalse(vm.ShowEtwEnableCtaForTrend);
    }

    [TestMethod]
    public async Task QueryTrend_AlignsSparseAppAndDiskSeriesByTimestamp()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, "uid:2:PHYS-SPARSE", "物理盘 2 · C:", t.ToUniversalTime(), 60, 120, 1, 2, 1),
            new PhysicalDiskMinuteStat(1, "uid:2:PHYS-SPARSE", "物理盘 2 · C:", t.AddMinutes(2).ToUniversalTime(), 120, 240, 2, 4, 1)
        });
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t.AddMinutes(1),
            ReadBytes = 300,
            WriteBytes = 600,
            PeakReadBps = 5,
            PeakWriteBps = 10,
            AvgReadBps = 5,
            AvgWriteBps = 10,
            SampleCount = 1
        });
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t.AddMinutes(2),
            ReadBytes = 300,
            WriteBytes = 600,
            PeakReadBps = 5,
            PeakWriteBps = 10,
            AvgReadBps = 5,
            AvgWriteBps = 10,
            SampleCount = 1
        });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        vm.ShowAppOverlay = true;
        await vm.QueryTrendAsync(null, null, t, t.AddMinutes(2));

        Assert.AreEqual(2, vm.TrendSeries.Count, "应有逻辑盘与应用两条序列");
        var disk = vm.TrendSeries[0];
        var app = vm.TrendSeries[1];
        var diskRead = disk.ReadValues!.ToList();
        var appRead = app.ReadValues!.ToList();

        Assert.AreEqual(3, diskRead.Count, "序列应按 12:00/12:01/12:02 时间并集对齐");
        Assert.AreEqual(3, appRead.Count);
        Assert.AreEqual(1.0, diskRead[0], 0.001, "12:00 只有磁盘点");
        Assert.IsTrue(double.IsNaN(diskRead[1]), "12:01 磁盘缺失应断线而不是错位");
        Assert.AreEqual(2.0, diskRead[2], 0.001);
        Assert.IsTrue(double.IsNaN(appRead[0]), "12:00 应用缺失应断线");
        Assert.AreEqual(5.0, appRead[1], 0.001, "应用点必须落在 12:01 的时间位置");
        Assert.AreEqual(5.0, appRead[2], 0.001);
    }

    [TestMethod]
    public void QueryAppDiskHeatmap_ExcludesUnknownTargetDrive()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = t, ReadBytes = 100, WriteBytes = 200, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = t, ReadBytes = 900, WriteBytes = 800, SampleCount = 1 }
        });

        var rows = _store.QueryAppDiskHeatmap(t, t);

        Assert.AreEqual(1, rows.Count, "按盘热力图不应出现 <unknown> 列");
        Assert.AreEqual("C:", rows[0].DiskId);
        Assert.AreEqual(100, rows[0].ReadBytes);
        Assert.AreEqual(200, rows[0].WriteBytes);
    }

    [DataTestMethod]
    [DataRow(true)]
    [DataRow(false)]
    public async Task QueryTrend_MinuteMissingFromEverySource_BreaksDisplayedLines(bool hasDisk)
    {
        var start = new DateTime(2026, 11, 21, 12, 0, 0);
        var end = start.AddHours(1);
        _store.UpsertMinuteStats(new[]
        {
            new AppMinuteStat { AppName = "chrome", MinuteStart = start, ReadBytes = 60 },
            new AppMinuteStat { AppName = "chrome", MinuteStart = end, ReadBytes = 120 }
        });
        if (hasDisk)
        {
            _store.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "uid:2:PHYS-GAP", "物理盘 2 · C:", start.ToUniversalTime(), 180, 360, 3, 6, 1),
                new PhysicalDiskMinuteStat(1, "uid:2:PHYS-GAP", "物理盘 2 · C:", end.ToUniversalTime(), 240, 480, 4, 8, 1)
            });
        }

        using var vm = new HistoryViewModel(_store, action => action());
        vm.ShowAppOverlay = hasDisk;
        await vm.QueryTrendAsync(null, null, start, end);

        var timeline = new[] { start, start.AddMinutes(1), end };
        if (hasDisk)
        {
            Assert.AreEqual(2, vm.TrendSeries.Count);
            foreach (var series in vm.TrendSeries)
            {
                CollectionAssert.AreEqual(
                    timeline,
                    series.Timestamps!.Select(t => t.ToLocalTime()).ToArray(),
                    "对齐键保留 UTC,显示层再转本地");
                Assert.IsTrue(series.Timestamps!.All(t => t.Kind == DateTimeKind.Utc),
                    "UTC 键贯穿对齐,回拨小时的同名本地分钟不会互相覆盖");
                Assert.IsTrue(double.IsNaN(series.ReadValues!.ElementAt(1)));
                Assert.IsTrue(double.IsNaN(series.WriteValues!.ElementAt(1)));
            }
        }
        else
        {
            CollectionAssert.AreEqual(timeline, vm.TrendTimestamps.Select(t => t.ToLocalTime()).ToArray());
            Assert.IsTrue(double.IsNaN(vm.TrendReadSeries[1]));
            Assert.IsTrue(double.IsNaN(vm.TrendWriteSeries[1]));
        }
        Assert.AreEqual(3, vm.BuildTrendCsv().Split('\n', StringSplitOptions.RemoveEmptyEntries).Length,
            "断点只用于绘图，CSV 仍只有表头和两条实际记录");
    }

    [TestMethod]
    public async Task SetTrendRange_Yesterday_ShowsLastMinuteAndQueriesItsData()
    {
        var today = DateTime.Today;
        var lastMinute = today.AddMinutes(-1);
        _store.UpsertMinuteStat(new AppMinuteStat { AppName = "chrome", MinuteStart = lastMinute.AddSeconds(59), ReadBytes = 60 });
        _store.UpsertMinuteStat(new AppMinuteStat { AppName = "chrome", MinuteStart = today, ReadBytes = 120 });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.SetTrendRange("yesterday");

        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.IsQueryingTrend || !vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus) && DateTime.UtcNow < timeout)
            await Task.Delay(10);

        Assert.IsFalse(vm.IsQueryingTrend);
        Assert.AreEqual(today.AddDays(-1), vm.TrendFrom);
        Assert.AreEqual(lastMinute, vm.TrendTo.Date.AddHours(vm.TrendTo.Hour).AddMinutes(vm.TrendTo.Minute),
            "表单应显示实际查询的最后一分钟");
        Assert.AreEqual("60 B", vm.TrendTotalReadText);
    }

    [TestMethod]
    public async Task QueryTrend_OnlyUnknownEtwData_HasEtwDataButNoEnableCta()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = t, ReadBytes = 900, WriteBytes = 800, SampleCount = 1 }
        });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        Assert.IsFalse(vm.ShowEtwEnableCtaForTrend, "未查询前不应显示开启 CTA");

        await vm.QueryTrendAsync(null, null, t, t);

        Assert.IsTrue(vm.HasEtwTrendData, "只有 <unknown> 行也说明 ETW 已产生数据");
        Assert.IsFalse(vm.ShowEtwEnableCtaForTrend, "不应误提示去开启高级精准定位");
        Assert.IsTrue(vm.TrendUnknownTargetText.Contains(FormatHelper.FormatBytes(900)));
        Assert.AreEqual("—", vm.TrendTotalReadText);
    }

    [TestMethod]
    public async Task QueryTrend_InvalidRange_ClearsPreviousResults_AndCaliberSwitchDoesNotRestore()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync(null, null, t, t);
        Assert.IsTrue(vm.HasQueriedTrend);
        Assert.IsTrue(vm.CanExportActiveTrend);
        Assert.IsTrue(vm.HasDiskTrendData);

        // 把开始时间改到结束时间之后再查询:旧结果必须全部失效。
        vm.TrendFrom = t.AddHours(1);
        vm.TrendTo = t;
        vm.QueryTrend();

        Assert.IsFalse(vm.HasQueriedTrend, "非法范围不应保留“已查询”状态");
        Assert.IsFalse(vm.HasTrendData);
        Assert.IsFalse(vm.CanExportActiveTrend, "旧结果不得继续导出");
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.AreEqual("—", vm.TrendTotalReadText);
        Assert.IsFalse(vm.HasDiskTrendData, "磁盘区旧结果同样应清空");
        Assert.IsTrue(vm.TrendStatusText.Contains("开始时间不能晚于结束时间"));

        // 切换口径不得把已清空的旧曲线重新装配回来。
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.AreEqual("—", vm.TrendTotalReadText);
        Assert.IsFalse(vm.CanExportActiveTrend);
        Assert.AreEqual("开始时间不能晚于结束时间", vm.TrendStatusText);

        vm.ExportTrendCsv();
        StringAssert.Contains(vm.TrendStatusText, "没有可导出");
    }

    [TestMethod]
    public async Task ExportFileName_UsesQueriedSnapshot_NotEditedFormDates()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync("chrome", null, t, t.AddMinutes(1));
        Assert.IsTrue(vm.CanExportActiveTrend);

        // 只改表单、不重新查询:导出仍应描述并导出上一次查询的快照。
        vm.TrendFrom = t.AddDays(3);
        vm.TrendTo = t.AddDays(3).AddHours(2);

        var fileName = vm.BuildTrendExportFileName();
        StringAssert.Contains(fileName, "chrome");
        StringAssert.Contains(fileName, "20261121_1200");
        StringAssert.Contains(fileName, "20261121_1201");
        Assert.IsFalse(fileName.Contains("20261124"), "文件名不得使用未查询的表单日期");
    }

    [TestMethod]
    public async Task SelectAllApps_AfterContributionDrilldown_RestoresRangeTotals()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "notepad", DiskId = "C:", MinuteStart = t, ReadBytes = 100, WriteBytes = 200 }
        });

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        vm.TrendFrom = t;
        vm.TrendTo = t.AddMinutes(1);
        vm.SelectApp("chrome");
        await WaitForTrendQueryAsync(vm);
        Assert.AreEqual("400 B", vm.TrendTotalReadText);
        vm.SelectedCompareApp = "notepad";

        vm.SelectApp(HistoryFilterKeys.AllApps);
        await WaitForTrendQueryAsync(vm);

        Assert.AreEqual(HistoryFilterKeys.AllApps, vm.SelectedApp);
        Assert.IsNull(vm.SelectedCompareApp);
        Assert.AreEqual("500 B", vm.TrendTotalReadText);
        Assert.AreEqual("700 B", vm.TrendTotalWriteText);
        Assert.AreEqual("100 B", vm.DiskTotalReadText);
        Assert.AreEqual("120 B", vm.DiskTotalWriteText);
    }

    [TestMethod]
    public async Task SwitchingCaliber_AfterRangeEdit_QueriesTheEditedRange()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);
        var editedStart = t.AddHours(1);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = editedStart, ReadBytes = 70, WriteBytes = 80 }
        });
        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendFrom = t;
        vm.TrendTo = t.AddMinutes(1);
        vm.QueryTrend();
        await WaitForTrendOnlyAsync(vm);
        Assert.AreEqual("1000 B", vm.TrendTotalReadText);

        vm.TrendFrom = editedStart;
        vm.TrendTo = editedStart.AddMinutes(1);
        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await WaitForEtwCaliberAsync(vm, expectEtwData: true);

        Assert.AreEqual("70 B", vm.TrendTotalReadText);
        Assert.AreEqual("80 B", vm.TrendTotalWriteText);
        Assert.IsFalse(vm.HasDiskTrendData);
        StringAssert.Contains(vm.BuildTrendExportFileName(), "20261121_1301");
    }

    [TestMethod]
    public async Task QueryTrend_MidnightEnd_IncludesPreviousDayOnly()
    {
        var midnight = new DateTime(2026, 11, 22);
        SeedAllSources(midnight.AddSeconds(-1));
        SeedAllSources(midnight);
        SeedAllSources(midnight.AddHours(12));

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendFrom = midnight.AddDays(-1);
        vm.TrendTo = midnight;
        vm.QueryTrend();
        await WaitForTrendOnlyAsync(vm);

        Assert.AreEqual("1000 B", vm.TrendTotalReadText);
        Assert.AreEqual("100 B", vm.DiskTotalReadText);
        Assert.AreEqual("120 B", vm.DiskTotalWriteText);

        vm.TrendCaliber = TrendIoCaliber.DiskAttribution;
        await WaitForEtwCaliberAsync(vm, expectEtwData: true);
        Assert.AreEqual("400 B", vm.TrendTotalReadText);
        Assert.AreEqual("500 B", vm.TrendTotalWriteText);
        Assert.AreEqual(900L, vm.ShareSegments.Single().Bytes);
        Assert.AreEqual(900L, vm.AppDiskHeatmapRows.Single().Cells.Sum(c => c.TotalBytes));
        StringAssert.Contains(vm.BuildTrendExportFileName(), "20261122_0000");
    }

    private static async Task WaitForTrendQueryAsync(HistoryViewModel vm)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.IsQueryingTrend || !vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus) && DateTime.UtcNow < timeout)
            await Task.Delay(10);

        Assert.IsFalse(vm.IsQueryingTrend);
        Assert.IsTrue(vm.HasShareStatus);
        Assert.IsTrue(vm.HasAppDiskHeatmapStatus);
    }

    /// <summary>进程口径只等待趋势查询结束,占比/热力图为 ETW 专属,不会在默认口径下查询。</summary>
    private static async Task WaitForTrendOnlyAsync(HistoryViewModel vm)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (vm.IsQueryingTrend && DateTime.UtcNow < timeout)
            await Task.Delay(10);

        Assert.IsFalse(vm.IsQueryingTrend);
    }

    /// <summary>等待 ETW 按需加载完成;不要求占比/热力图(单分钟等窄区间可能不发起)。</summary>
    private static async Task WaitForEtwTrendAsync(HistoryViewModel vm, bool expectEtwData)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.IsQueryingTrend || (expectEtwData && !vm.HasEtwTrendData)) && DateTime.UtcNow < timeout)
            await Task.Delay(10);

        Assert.IsFalse(vm.IsQueryingTrend);
        if (expectEtwData) Assert.IsTrue(vm.HasEtwTrendData);
    }

    /// <summary>等待切换 ETW 口径后的按需加载与次级聚合全部完成。</summary>
    private static async Task WaitForEtwCaliberAsync(HistoryViewModel vm, bool expectEtwData)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.IsQueryingTrend || !vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus
                || (expectEtwData && !vm.HasEtwTrendData))
               && DateTime.UtcNow < timeout)
        {
            await Task.Delay(10);
        }

        Assert.IsFalse(vm.IsQueryingTrend);
        Assert.IsTrue(vm.HasShareStatus);
        Assert.IsTrue(vm.HasAppDiskHeatmapStatus);
        if (expectEtwData) Assert.IsTrue(vm.HasEtwTrendData);
    }

    [TestMethod]
    public async Task TrendCsv_FirstLineIsHeader_NeitherCaliberUsesCommentRow()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        SeedAllSources(t);

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync(null, null, t, t);

        var processLines = vm.BuildTrendCsv()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.IsFalse(processLines[0].StartsWith("#", StringComparison.Ordinal),
            "首行必须是表头,否则 DictReader 会把注释当成列名");
        Assert.AreEqual("时间,读取字节,写入字节,峰值读取速度(B/s),峰值写入速度(B/s)", processLines[0]);

        var etwLines = HistoryViewModel.BuildEtwTrendCsv(new[]
        {
            new AppDiskTrendPoint { Timestamp = t, ReadBytes = 1, WriteBytes = 2 }
        }).Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.IsFalse(etwLines[0].StartsWith("#", StringComparison.Ordinal));
        Assert.AreEqual("时间,读取字节,写入字节", etwLines[0]);
        Assert.AreEqual(2, etwLines.Length, "表头 + 一条数据");
    }

    [TestMethod]
    public async Task ShareAndHeatmap_UnknownOnlyData_DoNotShowEnableCta()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = t, ReadBytes = 900, WriteBytes = 800, SampleCount = 1 }
        });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        vm.IsAdvancedAttributionEnabled = true;
        vm.TrendFrom = t;
        vm.TrendTo = t;

        await vm.QueryAppSharesAsync(t, t, diskId: null);
        Assert.IsFalse(vm.HasShareData);
        StringAssert.Contains(vm.ShareStatusText, "无法识别");
        Assert.IsFalse(vm.ShowEtwEnableCtaForShare, "已有 ETW 数据(仅 unknown)时不应提示去开启");

        await vm.QueryAppDiskHeatmapAsync(t, t, topN: 10);
        Assert.IsFalse(vm.HasAppDiskHeatmap);
        StringAssert.Contains(vm.AppDiskHeatmapStatusText, "无法识别");
        Assert.IsFalse(vm.ShowEtwEnableCtaForHeatmap);
    }

    [TestMethod]
    public async Task ShareAndHeatmap_EnabledButNoSamples_DoNotShowEnableCta()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        vm.IsAdvancedAttributionEnabled = true;
        vm.TrendFrom = t;
        vm.TrendTo = t;

        await vm.QueryAppSharesAsync(t, t, diskId: null);
        Assert.IsFalse(vm.HasShareData);
        StringAssert.Contains(vm.ShareStatusText, "没有 ETW 文件请求样本");
        Assert.IsFalse(vm.ShowEtwEnableCtaForShare);

        await vm.QueryAppDiskHeatmapAsync(t, t, topN: 10);
        Assert.IsFalse(vm.HasAppDiskHeatmap);
        StringAssert.Contains(vm.AppDiskHeatmapStatusText, "没有 ETW 文件请求样本");
        Assert.IsFalse(vm.ShowEtwEnableCtaForHeatmap);
    }

    [TestMethod]
    public async Task AttributionSettingChange_UpdatesBothEmptyStatesWithoutRequery()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        using var vm = new HistoryViewModel(_store, action => action());
        await vm.QueryAppSharesAsync(t, t, diskId: null);
        await vm.QueryAppDiskHeatmapAsync(t, t, topN: 10);
        Assert.IsTrue(vm.ShowEtwEnableCtaForShare);
        Assert.IsTrue(vm.ShowEtwEnableCtaForHeatmap);

        vm.IsAdvancedAttributionEnabled = true;

        Assert.IsFalse(vm.ShowEtwEnableCtaForShare);
        Assert.IsFalse(vm.ShowEtwEnableCtaForHeatmap);
        StringAssert.Contains(vm.ShareStatusText, "没有 ETW 文件请求样本");
        StringAssert.Contains(vm.AppDiskHeatmapStatusText, "没有 ETW 文件请求样本");

        vm.IsAdvancedAttributionEnabled = false;

        Assert.IsTrue(vm.ShowEtwEnableCtaForShare);
        Assert.IsTrue(vm.ShowEtwEnableCtaForHeatmap);
    }

    [TestMethod]
    public async Task QueryTrend_NoDiskData_MarksApplicationOnlyAndHidesOverlayState()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t,
            ReadBytes = 600,
            WriteBytes = 1200,
            PeakReadBps = 10,
            PeakWriteBps = 20,
            AvgReadBps = 10,
            AvgWriteBps = 20,
            SampleCount = 1
        });

        using var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        await vm.QueryTrendAsync(null, null, t, t);

        Assert.IsFalse(vm.HasDiskTrendData);
        StringAssert.Contains(vm.TrendStatusText, "仅应用曲线");
        Assert.IsFalse(vm.IsSeriesMode, "无逻辑盘数据时回退经典单序列");
        Assert.AreEqual(1, vm.TrendReadSeries.Count);
    }

    private void SeedAllSources(DateTime t)
    {
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t,
            ReadBytes = 1000,
            WriteBytes = 2000,
            PeakReadBps = 100,
            PeakWriteBps = 200,
            AvgReadBps = 100,
            AvgWriteBps = 200,
            SampleCount = 1
        });
        _store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "C:", MinuteStart = t, ReadBytes = 400, WriteBytes = 500, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "chrome", DiskId = "<unknown>", MinuteStart = t, ReadBytes = 60, WriteBytes = 70, SampleCount = 1 }
        });
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = t, ReadBytes = 300, WriteBytes = 400, PeakReadBps = 30, PeakWriteBps = 40, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 1, DiskId = "D:", MinuteStart = t, ReadBytes = 50, WriteBytes = 60, PeakReadBps = 5, PeakWriteBps = 6, SampleCount = 1 }
        });
        _store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, "uid:2:PHYS-SEED", "物理盘 2 · C:", t.ToUniversalTime(), 100, 120, 10, 12, 1)
        });
    }
}
