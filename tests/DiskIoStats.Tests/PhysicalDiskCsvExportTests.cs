using System.Text.RegularExpressions;
using DiskIoStats.History;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 物理盘趋势/报表 CSV:只属于物理设备查询快照,旧应用导出合同保持不变。
/// </summary>
[TestClass]
public sealed class PhysicalDiskCsvExportTests
{
    private string _tempDir = string.Empty;
    private HistoryStore _store = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_PhysicalCsv_" + Guid.NewGuid().ToString("N"));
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
    public void BuildPhysicalTrendCsv_HeaderAndLocalOffset_NoZeroFill()
    {
        var csv = HistoryViewModel.BuildPhysicalTrendCsv(Array.Empty<DiskIoMinutePoint>());
        var lines = Split(csv);
        Assert.AreEqual(1, lines.Length, "空区间只写表头,不补 0");
        Assert.AreEqual("时间,读取字节,写入字节,峰值读取速度(B/s),峰值写入速度(B/s)", lines[0]);

        var local = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Local);
        var content = HistoryViewModel.BuildPhysicalTrendCsv(new[]
        {
            new DiskIoMinutePoint { Timestamp = local, ReadBytes = 1234567, WriteBytes = 7654321, PeakReadBps = 10, PeakWriteBps = 20 }
        });
        var dataLine = Split(content)[1];
        Assert.IsTrue(Regex.IsMatch(dataLine, @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2}:\d{2},\d+,\d+,\d+,\d+$"),
            $"时间应带本地偏移且字节无千分位: {dataLine}");
        StringAssert.Contains(dataLine, ",1234567,7654321,");
        Assert.IsFalse(dataLine.Contains("1,234,567"));
    }

    [TestMethod]
    public void BuildPhysicalReportCsv_DailyAndWeekly_UseRawBytes()
    {
        var data = new PhysicalReportViewData(
            new[]
            {
                new PhysicalDiskDailyTotal(new DateTime(2026, 11, 10), 100, 120, 1440),
                new PhysicalDiskDailyTotal(new DateTime(2026, 11, 11), 200, 220, 720)
            },
            Array.Empty<HeatmapRow>(),
            new[] { BuildWeekRow() },
            300,
            340,
            2,
            2160,
            new DateTime(2026, 11, 1),
            new DateTime(2026, 11, 10),
            0,
            0,
            PhysicalComparisonState.NoComparableBase);

        var dailyLines = Split(HistoryViewModel.BuildPhysicalReportCsv(data, "Daily"));
        Assert.AreEqual("起,止,观测分钟数,读取字节,写入字节", dailyLines[0]);
        Assert.AreEqual("2026-11-10,2026-11-10,1440,100,120", dailyLines[1]);
        Assert.AreEqual("2026-11-11,2026-11-11,720,200,220", dailyLines[2]);

        var weeklyLines = Split(HistoryViewModel.BuildPhysicalReportCsv(data, "Weekly"));
        Assert.AreEqual("2026-11-09,2026-11-15,2160,300,340", weeklyLines[1]);
    }

    [TestMethod]
    public async Task QueryReportAsync_PhysicalSnapshot_ExportsOnlyPhysicalBytes()
    {
        var day = new DateTime(2026, 11, 12);
        SeedPhysical(day.AddHours(10), 100, 120);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = day.AddHours(10), ReadBytes = 500, WriteBytes = 700, SampleCount = 1 }
        });
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome", MinuteStart = day.AddHours(10), ReadBytes = 900, WriteBytes = 1100,
            PeakReadBps = 900, PeakWriteBps = 1100, AvgReadBps = 900, AvgWriteBps = 1100, SampleCount = 1
        });

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.ReportFrom = day;
        vm.ReportTo = day;
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsTrue(vm.CanExportPhysicalReport);
        var data = GetLastPhysicalReport(vm);
        var csv = HistoryViewModel.BuildPhysicalReportCsv(data, "Daily");
        StringAssert.Contains(csv, "2026-11-12,2026-11-12,");
        StringAssert.Contains(csv, ",100,120");
        Assert.IsFalse(csv.Contains("500") || csv.Contains("700") || csv.Contains("900") || csv.Contains("1100"),
            "物理报表不得混入卷或应用量");

        vm.ReportFrom = day.AddDays(-1);
        Assert.IsFalse(vm.CanExportPhysicalReport, "改日期但未重查时应禁用导出");
        vm.ReportFrom = day;
        Assert.IsTrue(vm.CanExportPhysicalReport);
        StringAssert.Contains(vm.BuildPhysicalReportExportFileName(), "20261112_20261112");
    }

    [TestMethod]
    public async Task QueryReportAsync_LegacyOnly_DisablesPhysicalReportExport()
    {
        var day = new DateTime(2026, 11, 13);
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome", MinuteStart = day.AddHours(10), ReadBytes = 900, WriteBytes = 1100, SampleCount = 1
        });

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.ReportFrom = day;
        vm.ReportTo = day;
        await vm.QueryReportAsync(day, day, 0);

        Assert.IsFalse(vm.CanExportPhysicalReport);
    }

    [TestMethod]
    public async Task QueryTrend_PhysicalSnapshot_DisablesAfterDateEditUntilRequery()
    {
        var from = new DateTime(2026, 11, 14, 12, 0, 0);
        var to = from.AddMinutes(2);
        SeedPhysical(from, 100, 120);
        SeedPhysical(from.AddMinutes(1), 200, 220);

        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendFrom = from;
        vm.TrendTo = to;
        await vm.QueryTrendAsync(null, null, from, to);

        Assert.IsTrue(vm.CanExportPhysicalTrend);
        StringAssert.Contains(vm.BuildPhysicalTrendExportFileName(), "20261114_1200_20261114_1202");
        var csv = HistoryViewModel.BuildPhysicalTrendCsv(GetDiskPoints(vm));
        Assert.AreEqual(3, Split(csv).Length, "表头 + 两条物理分钟;不补缺失分钟");
        StringAssert.Contains(csv, ",100,120,");
        StringAssert.Contains(csv, ",200,220,");

        vm.TrendTo = to.AddMinutes(1);
        Assert.IsFalse(vm.CanExportPhysicalTrend, "改日期但未重查时应禁用物理趋势导出");

        // 改日期会主动清空上一次结果,恢复日期也必须重新查询才能再次导出。
        vm.TrendTo = to;
        Assert.IsFalse(vm.CanExportPhysicalTrend);
        await vm.QueryTrendAsync(null, null, from, to);
        Assert.IsTrue(vm.CanExportPhysicalTrend);
    }

    [TestMethod]
    public async Task QueryTrend_NoPhysicalData_DisablesPhysicalTrendExport()
    {
        using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
        vm.TrendFrom = new DateTime(2026, 11, 15, 12, 0, 0);
        vm.TrendTo = vm.TrendFrom.AddMinutes(1);
        await vm.QueryTrendAsync(null, null, vm.TrendFrom, vm.TrendTo);

        Assert.IsFalse(vm.CanExportPhysicalTrend);
    }

    private WeeklySummaryRow BuildWeekRow()
    {
        var daily = new[]
        {
            new PhysicalDiskDailyTotal(new DateTime(2026, 11, 9), 100, 120, 1440),
            new PhysicalDiskDailyTotal(new DateTime(2026, 11, 10), 200, 220, 720)
        };
        return new WeeklySummaryRow(new DateTime(2026, 11, 9), daily, "—", 0);
    }

    private static PhysicalReportViewData GetLastPhysicalReport(HistoryViewModel vm)
    {
        var field = typeof(HistoryViewModel).GetField("_lastPhysicalReport",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return (PhysicalReportViewData)field!.GetValue(vm)!;
    }

    private static IReadOnlyList<DiskIoMinutePoint> GetDiskPoints(HistoryViewModel vm)
    {
        var field = typeof(HistoryViewModel).GetField("_allDiskTrendPoints",
            System.Reflection.BindingFlags.Instance | System.Reflection.BindingFlags.NonPublic);
        return (IReadOnlyList<DiskIoMinutePoint>)field!.GetValue(vm)!;
    }

    private static string[] Split(string text) =>
        text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);

    private void SeedPhysical(DateTime local, long read, long write)
    {
        _store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, "uid:0:CSV", "SSD · C:", local.ToUniversalTime(), read, write, 10, 12, 1)
        });
    }
}
