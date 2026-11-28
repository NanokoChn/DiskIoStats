using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 历史页趋势、日报与回放的物理主口径装配:物理设备表独立于旧卷、应用与文件请求。
/// </summary>
[TestClass]
public sealed class PhysicalDiskHistoryPresentationTests
{
    private string _tempDir = string.Empty;
    private HistoryStore _store = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_PhysReport_" + Guid.NewGuid().ToString("N"));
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
    public async Task QueryReportAsync_PhysicalIsMain_VolumeAndAppStayReference()
    {
        var day = new DateTime(2026, 11, 10);
        SeedPhysical(day.AddHours(10), "uid:0:SSD-A", "SSD A · C:", 100, 120);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = day.AddHours(10), ReadBytes = 500, WriteBytes = 700, SampleCount = 1 }
        });
        SeedApp("chrome", day.AddHours(10), 900, 1100);

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsTrue(vm.HasReportData);
        Assert.AreEqual("100 B", vm.ReportTotalReadText);
        Assert.AreEqual("120 B", vm.ReportTotalWriteText);
        Assert.AreEqual("1 天", vm.ReportCoveredDaysText);
        Assert.AreEqual(1, vm.DailyBars.Count);
        Assert.AreEqual("100 B", vm.DailyBars[0].TotalReadText);
        StringAssert.Contains(vm.ReportStatusText, "物理盘 1 天");
        StringAssert.Contains(vm.ReportStatusText, "应用参考 1 行");
    }

    [TestMethod]
    public async Task QueryReportAsync_LegacyOnlyRange_ShowsNoPhysicalAndKeepsAppReference()
    {
        var day = new DateTime(2026, 11, 11);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = day.AddHours(10), ReadBytes = 500, WriteBytes = 700, SampleCount = 1 }
        });
        SeedApp("chrome", day.AddHours(10), 900, 1100);

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsTrue(vm.HasReportData, "旧库范围仍可查看应用参考");
        Assert.AreEqual("-", vm.ReportTotalReadText);
        Assert.AreEqual("-", vm.ReportTotalWriteText);
        Assert.AreEqual(0, vm.DailyBars.Count);
        Assert.AreEqual(0, vm.HeatmapRows.Count);
        StringAssert.Contains(vm.ReportStatusText, "没有物理盘分钟记录");
        StringAssert.Contains(vm.ReportStatusText, "应用参考 1 行");
    }

    [TestMethod]
    public async Task QueryReportAsync_PhysicalOnly_WithoutAppData_StillHasReport()
    {
        var day = new DateTime(2026, 11, 12);
        SeedPhysical(day.AddHours(9), "uid:0:SSD-A", "SSD A · C:", 300, 400);

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsTrue(vm.HasReportData, "应用/ETW/SMART 关闭不影响物理日报");
        Assert.AreEqual("300 B", vm.ReportTotalReadText);
        Assert.AreEqual("400 B", vm.ReportTotalWriteText);
        Assert.AreEqual(1, vm.DailyBars.Count);
        Assert.AreEqual(1, vm.HeatmapRows.Count);
    }

    [TestMethod]
    public async Task QueryReportAsync_ValidZero_IsKeptSeparateFromUnsampledHour()
    {
        var day = new DateTime(2026, 11, 13);
        SeedPhysical(day.AddHours(3), "uid:0:SSD-A", "SSD A · C:", 0, 0);
        SeedPhysical(day.AddHours(5), "uid:0:SSD-A", "SSD A · C:", 50, 60);

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(day, day, 0);

        var row = vm.HeatmapRows.Single();
        var idle = row.Cells.Single(c => c.Hour == 3);
        var measured = row.Cells.Single(c => c.Hour == 5);
        var missing = row.Cells.Single(c => c.Hour == 4);
        Assert.IsTrue(idle.HasData);
        Assert.AreEqual(0, idle.TotalBytes);
        Assert.IsTrue(measured.HasData);
        Assert.AreEqual(110, measured.TotalBytes);
        Assert.IsFalse(missing.HasData);
        StringAssert.Contains(missing.Tooltip, "未采样");
    }

    [TestMethod]
    public void BuildPhysicalReportView_WeeklyComparison_RequiresComparableCoverage()
    {
        var from = new DateTime(2026, 11, 2);
        var to = new DateTime(2026, 11, 15);
        for (var i = 0; i < 14; i++)
        {
            SeedDayOfMinutes(from.AddDays(i), 60, i < 7 ? 100 : 200, i < 7 ? 120 : 240);
        }

        var comparable = BuildView(from, to);
        var currentWeek = comparable.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));
        Assert.AreEqual("+100.0%", currentWeek.PrevTotalText);
        var firstWeek = comparable.Weekly.Single(w => w.WeekRangeText.StartsWith("11-02"));
        Assert.AreEqual("无可比基数", firstWeek.PrevTotalText);
    }

    [TestMethod]
    public void BuildPhysicalReportView_PartialPreviousWeek_ReportsCoverageShortfall()
    {
        var from = new DateTime(2026, 11, 2);
        var to = new DateTime(2026, 11, 15);
        for (var i = 0; i < 14; i++)
        {
            if (i == 2) continue;
            SeedDayOfMinutes(from.AddDays(i), 60, 100, 120);
        }

        var view = BuildView(from, to);
        var currentWeek = view.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));
        Assert.AreEqual("覆盖不足", currentWeek.PrevTotalText);
    }

    [TestMethod]
    public void BuildPhysicalReportView_ZeroBaseWeek_ReportsNoComparableBase()
    {
        var from = new DateTime(2026, 11, 2);
        var to = new DateTime(2026, 11, 15);
        for (var i = 0; i < 14; i++)
        {
            SeedDayOfMinutes(from.AddDays(i), 60, i < 7 ? 0 : 100, i < 7 ? 0 : 120);
        }

        var view = BuildView(from, to);
        var currentWeek = view.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));
        Assert.AreEqual("无可比基数", currentWeek.PrevTotalText);
    }

    [TestMethod]
    public async Task QueryTrend_EndMinuteExcluded_WhilePhysicalAndLegacyStaySeparate()
    {
        var from = new DateTime(2026, 11, 14, 12, 0, 0);
        var to = from.AddMinutes(2);
        SeedPhysical(from, "uid:0:SSD-A", "SSD A · C:", 100, 120);
        SeedPhysical(to, "uid:0:SSD-A", "SSD A · C:", 900, 900);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = from, ReadBytes = 500, WriteBytes = 700, SampleCount = 1 },
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = to, ReadBytes = 900, WriteBytes = 900, SampleCount = 1 }
        });

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendFrom = from;
        vm.TrendTo = to;
        vm.QueryTrend();
        await WaitForTrendAsync(vm);

        Assert.AreEqual("100 B", vm.DiskTotalReadText);
        Assert.AreEqual("120 B", vm.DiskTotalWriteText);
        Assert.IsTrue(vm.HasLegacyDiskData);
        StringAssert.Contains(vm.LegacyDiskStatusText, FormatHelper.FormatBytes(500));
        StringAssert.Contains(vm.LegacyDiskStatusText, FormatHelper.FormatBytes(700));
    }

    [TestMethod]
    public async Task QueryReplay_PhysicalRowsMain_LegacyVolumesReference()
    {
        var minute = new DateTime(2026, 11, 14, 12, 30, 0);
        SeedPhysical(minute, "uid:0:SSD-A", "SSD A · C:", 100, 120);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = minute, ReadBytes = 500, WriteBytes = 700, SampleCount = 1 }
        });

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.ReplayDate = minute.Date;
        vm.ReplayMinuteOfDay = (int)minute.TimeOfDay.TotalMinutes;

        var timeout = DateTime.UtcNow.AddSeconds(5);
        while (!vm.ReplayStatusText.Contains("物理盘") && DateTime.UtcNow < timeout)
            await Task.Delay(20);

        Assert.IsFalse(vm.IsQueryingReplay);
        Assert.AreEqual(1, vm.ReplayDisks.Count);
        Assert.AreEqual("SSD A · C:", vm.ReplayDisks[0].DiskId);
        Assert.AreEqual("100 B", vm.ReplayDisks[0].ReadText);
        Assert.AreEqual("120 B", vm.ReplayDisks[0].WriteText);
        Assert.AreEqual(1, vm.ReplayLegacyDisks.Count);
        Assert.IsTrue(vm.HasReplayLegacyDisks);
        StringAssert.Contains(vm.ReplayStatusText, "物理盘 1 块");
        StringAssert.Contains(vm.ReplayStatusText, "旧卷参考 1 条");
    }

    [TestMethod]
    public void BuildPhysicalReportView_ObservedMinutesCountsDistinctMinutesAcrossDevices()
    {
        var day = new DateTime(2026, 11, 13);
        SeedPhysical(day.AddHours(10), "uid:0:SSD-A", "SSD A", 10, 10);
        SeedPhysical(day.AddHours(11), "uid:1:SSD-B", "SSD B", 20, 20);

        var view = BuildView(day, day);

        Assert.AreEqual(2, view.ObservedMinutes,
            "两块盘各采样 1 分钟,去重后是 2 个观测分钟,不是单盘最大值 1");
        Assert.AreEqual(2, view.Weekly.Single().ObservedMinutes);
    }

    [TestMethod]
    public void BuildPhysicalReportView_SparseVersusDenseCoverage_ReportsCoverageShortfall()
    {
        var from = new DateTime(2026, 11, 2);
        var to = new DateTime(2026, 11, 15);
        for (var i = 0; i < 14; i++)
        {
            // 两期都达到绝对覆盖下限,但当前周有效分钟数是上一周的三倍。
            SeedDayOfMinutes(from.AddDays(i), i < 7 ? 60 : 180, 100, 120);
        }

        var view = BuildView(from, to);
        var currentWeek = view.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));

        Assert.AreEqual("覆盖不足", currentWeek.PrevTotalText,
            "两期采样密度相差超过一倍时,总量变化主要来自覆盖而非用量,不得给环比");
    }

    [TestMethod]
    public void BuildPhysicalReportView_EquallySparseWeeks_ReportsCoverageShortfall()
    {
        var seedFrom = new DateTime(2026, 11, 2);
        for (var i = 0; i < 14; i++)
        {
            // 每天只有一分钟:两期密度相同,但都不足以代表整周用量。
            SeedPhysical(seedFrom.AddDays(i).AddHours(10), "uid:0:SSD-A", "SSD A · C:",
                i < 7 ? 100 : 200,
                i < 7 ? 120 : 240);
        }

        var view = BuildView(new DateTime(2026, 11, 9), new DateTime(2026, 11, 15));
        var currentWeek = view.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));

        Assert.AreEqual("覆盖不足", currentWeek.PrevTotalText,
            "两期同样稀疏时比例门槛会失效,必须由绝对有效分钟覆盖拦住环比");
        Assert.AreEqual(PhysicalComparisonState.CoverageInsufficient, view.ComparisonState);
    }

    [TestMethod]
    public void BuildPhysicalReportView_DeviceSetChange_ReportsCoverageShortfall()
    {
        var seedFrom = new DateTime(2026, 11, 2);
        for (var i = 0; i < 14; i++)
        {
            var day = seedFrom.AddDays(i);
            SeedDayOfMinutes(day, 60, 100, 120);
            if (i >= 7)
            {
                SeedDayOfMinutes(day, 60, 100, 120, "uid:1:SSD-B", "SSD B");
            }
        }

        var view = BuildView(new DateTime(2026, 11, 9), new DateTime(2026, 11, 15));
        var currentWeek = view.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09"));

        Assert.AreEqual("覆盖不足", currentWeek.PrevTotalText);
        Assert.AreEqual(PhysicalComparisonState.CoverageInsufficient, view.ComparisonState,
            "两期设备集合不同时顶部也不得给区间百分比");
    }

    [TestMethod]
    public void BuildPhysicalReportView_DenseComparableRange_AllowsRangeAndWeeklyDelta()
    {
        var seedFrom = new DateTime(2026, 11, 2);
        for (var i = 0; i < 14; i++)
        {
            SeedDayOfMinutes(seedFrom.AddDays(i), 60, i < 7 ? 100 : 200, i < 7 ? 120 : 240);
        }

        var view = BuildView(new DateTime(2026, 11, 9), new DateTime(2026, 11, 15));

        Assert.AreEqual(PhysicalComparisonState.Comparable, view.ComparisonState);
        Assert.AreEqual("+100.0%", HistoryViewModel.FormatPhysicalComparison(
            view.ComparisonState, view.TotalRead, view.PrevRead));
        Assert.AreEqual("+100.0%", HistoryViewModel.FormatPhysicalComparison(
            view.ComparisonState, view.TotalWrite, view.PrevWrite));
        Assert.AreEqual("+100.0%", view.Weekly.Single().PrevTotalText);
    }

    [TestMethod]
    public async Task QueryReportAsync_SparsePreviousRange_WithholdsTopDeltaLikeWeekly()
    {
        var from = new DateTime(2026, 11, 2);
        var to = new DateTime(2026, 11, 15);
        for (var i = 0; i < 14; i++)
        {
            var day = from.AddDays(i);
            if (i < 7)
            {
                SeedPhysical(day.AddHours(10), "uid:0:SSD-A", "SSD A · C:", 100, 120);
            }
            else
            {
                SeedDayOfMinutes(day, 60, 200, 240);
            }
        }

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(new DateTime(2026, 11, 9), new DateTime(2026, 11, 15), 0);

        var currentWeek = vm.WeeklySummaries.Single(w => w.WeekRangeText.StartsWith("11-09"));
        Assert.AreEqual("覆盖不足", currentWeek.PrevTotalText);
        Assert.AreEqual("覆盖不足", vm.ReportReadDeltaText,
            "上一范围覆盖不足时顶部读写卡必须与周报同样拒给百分比");
        Assert.AreEqual("覆盖不足", vm.ReportWriteDeltaText);
    }

    [TestMethod]
    public async Task QueryReportAsync_AppReferenceFailure_KeepsPhysicalMainStats()
    {
        var day = new DateTime(2026, 11, 12);
        SeedPhysical(day.AddHours(9), "uid:0:SSD-A", "SSD A · C:", 300, 400);
        SeedApp("chrome", day.AddHours(9), 900, 1100);
        _store.FailDailySummaryQueries = true;

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsTrue(vm.HasReportData);
        Assert.AreEqual("300 B", vm.ReportTotalReadText, "应用参考查询失败不得清空物理主区");
        Assert.AreEqual("400 B", vm.ReportTotalWriteText);
        Assert.IsFalse(vm.HasAppReferenceRows);
        StringAssert.Contains(vm.ReportStatusText, "应用参考暂不可用");
    }

    private PhysicalReportViewData BuildView(DateTime from, DateTime to)
    {
        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        return vm.BuildPhysicalReportView(from, to);
    }

    private static async Task WaitForTrendAsync(HistoryViewModel vm)
    {
        var timeout = DateTime.UtcNow.AddSeconds(5);
        while ((vm.IsQueryingTrend || !vm.HasShareStatus || !vm.HasAppDiskHeatmapStatus) && DateTime.UtcNow < timeout)
            await Task.Delay(10);
        Assert.IsFalse(vm.IsQueryingTrend);
    }

    private void SeedPhysical(DateTime local, string key, string label, long read, long write)
    {
        _store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, key, label, local.ToUniversalTime(), read, write, 10, 12, 1)
        });
    }

    private void SeedDayOfMinutes(
        DateTime day,
        int minutes,
        long read,
        long write,
        string key = "uid:0:SSD-A",
        string label = "SSD A")
    {
        var rows = Enumerable.Range(0, minutes)
            .Select(minute => new PhysicalDiskMinuteStat(
                1, key, label, day.AddHours(10).AddMinutes(minute).ToUniversalTime(),
                read, write, 10, 12, 1))
            .ToList();
        Assert.IsTrue(_store.TryUpsertPhysicalDiskMinutes(rows));
    }

    private void SeedApp(string app, DateTime local, long read, long write)
    {
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = app,
            MinuteStart = local,
            ReadBytes = read,
            WriteBytes = write,
            PeakReadBps = read,
            PeakWriteBps = write,
            AvgReadBps = read,
            AvgWriteBps = write,
            SampleCount = 1
        });
    }
}
