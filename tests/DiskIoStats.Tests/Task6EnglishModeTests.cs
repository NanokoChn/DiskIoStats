using System.Globalization;
using System.Text;
using System.Text.RegularExpressions;
using DiskIoStats.Anomaly;
using DiskIoStats.Export;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;
using DiskIoStats.Stats;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// i18n(Task 6)英文模式回归:历史页筛选/贡献榜/物理盘报表/回放状态在 en-US 下
/// 不含 CJK 并符合统一术语;各 CSV 导出在 zh-CN 保持原中文表头,在 en-US 输出英文表头,
/// 数值与时间保持 InvariantCulture。每个用例都必须在 finally 中 ResetForTesting。
/// </summary>
[TestClass]
public sealed class Task6EnglishModeTests
{
    private static readonly Regex CjkRegex = new("[\u4e00-\u9fff]", RegexOptions.Compiled);

    private string _tempDir = string.Empty;
    private HistoryStore _store = null!;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Task6_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
        _store = new HistoryStore(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        L.ResetForTesting();
        _store.Dispose();
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    [TestMethod]
    public void HistoryFilterKeys_EnglishAndChinese_LabelsFollowLanguage_WithAsciiSentinels()
    {
        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual("全部应用", HistoryFilterKeys.AllAppsLabel);
            Assert.AreEqual("全部磁盘", HistoryFilterKeys.AllDisksLabel);
            Assert.AreEqual("全部应用", HistoryFilterKeys.DisplayAppName(null));
            Assert.AreEqual("全部磁盘", HistoryFilterKeys.DisplayDiskName(HistoryFilterKeys.AllDisks));

            L.SetLanguageForTesting(L.EnUs);
            Assert.AreEqual("All Apps", HistoryFilterKeys.AllAppsLabel);
            Assert.AreEqual("All Disks", HistoryFilterKeys.AllDisksLabel);
            Assert.AreEqual("All Apps", HistoryFilterKeys.DisplayAppName(null));
            Assert.AreEqual("All Apps", HistoryFilterKeys.DisplayAppName(HistoryFilterKeys.AllApps));
            Assert.AreEqual("All Disks", HistoryFilterKeys.DisplayDiskName(HistoryFilterKeys.AllDisks));
            Assert.AreEqual("chrome", HistoryFilterKeys.DisplayAppName("chrome"));
            Assert.AreEqual("C:", HistoryFilterKeys.DisplayDiskName("C:"));
            Assert.IsFalse(CjkRegex.IsMatch(HistoryFilterKeys.AllAppsLabel + HistoryFilterKeys.AllDisksLabel));

            // 逻辑哨兵/Tab 键必须保持 ASCII 稳定值。
            Assert.AreEqual("__ALL_APPS__", HistoryFilterKeys.AllApps);
            Assert.AreEqual("__ALL_DISKS__", HistoryFilterKeys.AllDisks);
            Assert.AreEqual("Replay", HistoryTabKeys.Replay);
            Assert.AreEqual("Trend", HistoryTabKeys.Trend);
            Assert.AreEqual("Anomalies", HistoryTabKeys.Anomalies);
            Assert.AreEqual("Reports", HistoryTabKeys.Reports);
            Assert.AreEqual("Smart", HistoryTabKeys.Smart);
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public async Task Contributions_English_HeadersAndCoverageText_UseGlossaryAndNoCjk()
    {
        var t = new DateTime(2026, 11, 21, 12, 0, 0);
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t,
            ReadBytes = 100,
            WriteBytes = 200,
            PeakReadBps = 100,
            PeakWriteBps = 200,
            AvgReadBps = 100,
            AvgWriteBps = 200,
            SampleCount = 1
        });

        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            using (var zhVm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false })
            {
                Assert.AreEqual("应用", zhVm.TrendContributionApplicationHeader);
                Assert.AreEqual("总读写 ↓", zhVm.TrendContributionTotalHeader);
                Assert.AreEqual("总读", zhVm.TrendContributionReadHeader);
                Assert.AreEqual("总写", zhVm.TrendContributionWriteHeader);
                Assert.AreEqual("占比", zhVm.TrendContributionShareHeader);
            }

            L.SetLanguageForTesting(L.EnUs);
            using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
            Assert.AreEqual("App", vm.TrendContributionApplicationHeader);
            Assert.AreEqual("Total R/W ↓", vm.TrendContributionTotalHeader);
            Assert.AreEqual("Total Read", vm.TrendContributionReadHeader);
            Assert.AreEqual("Total Write", vm.TrendContributionWriteHeader);
            Assert.AreEqual("Share", vm.TrendContributionShareHeader);

            await vm.QueryTrendAsync(null, null, t, t);

            Assert.AreEqual(
                "Showing 1 / 1 apps · ranked / all apps · read 100 B / 100 B (100.0%) · write 200 B / 200 B (100.0%)",
                vm.TrendContributionCoverageText);
            var allText = string.Join(" | ", new[]
            {
                vm.TrendContributionApplicationHeader, vm.TrendContributionTotalHeader,
                vm.TrendContributionReadHeader, vm.TrendContributionWriteHeader,
                vm.TrendContributionShareHeader, vm.TrendContributionCoverageText
            });
            Assert.IsFalse(CjkRegex.IsMatch(allText), $"贡献榜英文文案不应含 CJK:{allText}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void PhysicalDiskReports_English_StatusComparisonAndWeeklyStates_UseGlossary()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            var empty = new PhysicalReportViewData(
                Array.Empty<PhysicalDiskDailyTotal>(),
                Array.Empty<HeatmapRow>(),
                Array.Empty<WeeklySummaryRow>(),
                0, 0, 0, 0,
                DateTime.MinValue, DateTime.MinValue, 0, 0,
                PhysicalComparisonState.NoComparableBase);
            Assert.AreEqual("No physical disk minute records in this range",
                HistoryViewModel.BuildPhysicalReportStatus(empty, 0));
            Assert.AreEqual("No physical disk minute records in this range · 1 app reference row",
                HistoryViewModel.BuildPhysicalReportStatus(empty, 1));
            Assert.AreEqual("No physical disk minute records in this range · 2 app reference rows",
                HistoryViewModel.BuildPhysicalReportStatus(empty, 2));

            var data = new PhysicalReportViewData(
                new[] { new PhysicalDiskDailyTotal(new DateTime(2026, 11, 10), 100, 120, 60) },
                Array.Empty<HeatmapRow>(),
                Array.Empty<WeeklySummaryRow>(),
                100, 120, 1, 60,
                DateTime.MinValue, DateTime.MinValue, 0, 0,
                PhysicalComparisonState.Comparable);
            Assert.AreEqual("Physical disks: 1 day · 60 observed minutes · 1 app reference row",
                HistoryViewModel.BuildPhysicalReportStatus(data, 1));

            Assert.AreEqual("+100.0%",
                HistoryViewModel.FormatPhysicalComparison(PhysicalComparisonState.Comparable, 200, 100));
            Assert.AreEqual("Insufficient Coverage",
                HistoryViewModel.FormatPhysicalComparison(PhysicalComparisonState.CoverageInsufficient, 200, 100));
            Assert.AreEqual("—", HistoryViewModel.FormatPhysicalDelta(150, 0));
            Assert.AreEqual("—",
                HistoryViewModel.FormatPhysicalComparison(PhysicalComparisonState.NoComparableBase, 150, 0));

            var statuses = string.Join(" | ", new[]
            {
                HistoryViewModel.BuildPhysicalReportStatus(empty, 2),
                HistoryViewModel.BuildPhysicalReportStatus(data, 1),
                HistoryViewModel.FormatPhysicalComparison(PhysicalComparisonState.CoverageInsufficient, 200, 100)
            });
            Assert.IsFalse(CjkRegex.IsMatch(statuses), $"物理盘报表英文文案不应含 CJK:{statuses}");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void PhysicalDiskReports_English_WeeklyCoverageInsufficient_AndNoBaseline()
    {
        try
        {
            L.SetLanguageForTesting(L.EnUs);

            // 两期都只有极稀疏采样:绝对覆盖不足门槛拦下环比。
            for (var i = 0; i < 14; i++)
            {
                SeedPhysical(SeedStart.AddDays(i).AddHours(10), "uid:0:SSD-A", "SSD A", i < 7 ? 100 : 200, i < 7 ? 120 : 240);
            }

            using (var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false })
            {
                var sparse = vm.BuildPhysicalReportView(new DateTime(2026, 11, 9), new DateTime(2026, 11, 15));
                var week = sparse.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09", StringComparison.Ordinal));
                Assert.AreEqual("Insufficient Coverage", week.PrevTotalText);
                Assert.AreEqual("Insufficient Coverage",
                    HistoryViewModel.FormatPhysicalComparison(sparse.ComparisonState, sparse.TotalRead, sparse.PrevRead));
                Assert.AreEqual(PhysicalComparisonState.CoverageInsufficient, sparse.ComparisonState);
                Assert.IsFalse(CjkRegex.IsMatch(week.PrevTotalText));
            }

            // 上一周无任何有效采样:给"无可比基数"而非百分比。
            Directory.CreateDirectory(Path.Combine(_tempDir, "baseline"));
            using var store2 = new HistoryStore(Path.Combine(_tempDir, "baseline"));
            for (var i = 0; i < 14; i++)
            {
                var day = SeedStart.AddDays(i);
                var rows = Enumerable.Range(0, 60)
                    .Select(minute => new PhysicalDiskMinuteStat(
                        1, "uid:0:SSD-A", "SSD A", day.AddHours(10).AddMinutes(minute).ToUniversalTime(),
                        i < 7 ? 0 : 100, i < 7 ? 0 : 120, 10, 12, 1))
                    .ToList();
                Assert.IsTrue(store2.TryUpsertPhysicalDiskMinutes(rows));
            }

            using var vm2 = new HistoryViewModel(store2, action => action()) { AutoQueryEnabled = false };
            var zeroBase = vm2.BuildPhysicalReportView(new DateTime(2026, 11, 2), new DateTime(2026, 11, 15));
            var current = zeroBase.Weekly.Single(w => w.WeekRangeText.StartsWith("11-09", StringComparison.Ordinal));
            Assert.AreEqual("No Baseline", current.PrevTotalText);
            Assert.IsFalse(CjkRegex.IsMatch(current.PrevTotalText));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    private static readonly DateTime SeedStart = new(2026, 11, 2, 0, 0, 0);

    [TestMethod]
    public async Task Replay_English_StatusTexts_UseGlossaryAndNoCjk()
    {
        var minute = new DateTime(2026, 11, 14, 12, 30, 0);
        SeedPhysical(minute, "uid:0:SSD-A", "SSD A · C:", 100, 120);
        _store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = 1, DiskId = "C:", MinuteStart = minute, ReadBytes = 500, WriteBytes = 700, SampleCount = 1 }
        });
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = minute,
            ReadBytes = 900,
            WriteBytes = 1100,
            PeakReadBps = 900,
            PeakWriteBps = 1100,
            AvgReadBps = 900,
            AvgWriteBps = 1100,
            SampleCount = 1
        });

        try
        {
            L.SetLanguageForTesting(L.EnUs);
            using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };

            Assert.AreEqual("Pick a date and drag the timeline to view the minute snapshot", vm.ReplayStatusText);
            Assert.AreEqual("Loading minute snapshot…", L.Get("History.Replay.Querying"));
            Assert.AreEqual("Query failed; try again later", L.Get("History.Replay.QueryFailed"));
            Assert.IsFalse(CjkRegex.IsMatch(vm.ReplayStatusText));

            vm.ReplayDate = minute.Date;
            vm.ReplayMinuteOfDay = (int)minute.TimeOfDay.TotalMinutes;
            await WaitUntilAsync(() => !vm.IsQueryingReplay
                && vm.ReplayStatusText == "1 physical disk · 1 legacy volume · 1 app");
            Assert.AreEqual("1 physical disk · 1 legacy volume · 1 app", vm.ReplayStatusText);
            Assert.IsFalse(CjkRegex.IsMatch(vm.ReplayStatusText));

            vm.ReplayDate = minute.Date.AddDays(-1);
            await WaitUntilAsync(() => !vm.IsQueryingReplay
                && vm.ReplayStatusText == "No details for this minute (empty database or not yet persisted)");
            Assert.AreEqual("No details for this minute (empty database or not yet persisted)", vm.ReplayStatusText);
            Assert.IsFalse(CjkRegex.IsMatch(vm.ReplayStatusText));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void HistoryCsvWriterAndCsvExporter_LanguageMessages_BomAndInvariantNumbers()
    {
        try
        {
            var enPath = Path.Combine(_tempDir, "en.csv");
            var (enOk, enError) = HistoryCsvWriter.Write(enPath, "a,b\n1,2\n");
            Assert.IsTrue(enOk);
            Assert.IsNull(enError);
            var enBytes = File.ReadAllBytes(enPath);
            Assert.IsTrue(enBytes.Length >= 3 && enBytes[0] == 0xEF && enBytes[1] == 0xBB && enBytes[2] == 0xBF,
                "历史 CSV 保持 UTF-8 BOM");

            L.SetLanguageForTesting(L.EnUs);
            var (enFail, enFailMessage) = HistoryCsvWriter.Write(
                Path.Combine(_tempDir, "missing-dir", "out.csv"), "a,b\n");
            Assert.IsFalse(enFail);
            Assert.AreEqual("Export failed: target folder does not exist; check the path", enFailMessage);
            Assert.IsFalse(CjkRegex.IsMatch(enFailMessage!), $"CSV 错误提示不应含 CJK:{enFailMessage}");

            var enSampleDir = Path.Combine(_tempDir, "csv-en");
            Directory.CreateDirectory(enSampleDir);
            var sample = new DiskSample("C:", 1234, 5678, new DateTime(2026, 7, 4, 12, 0, 0, DateTimeKind.Local));
            var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
            aggregator.AddSample(sample);
            var accumulator = aggregator.GetAccumulators()["C:"];
            using (var exporter = new CsvExporter(enSampleDir, flushInterval: 1, maxFileSizeBytes: 1024 * 1024, maxArchiveCount: 5))
            {
                exporter.Append(sample, accumulator);
            }

            var enLines = File.ReadAllLines(Path.Combine(enSampleDir, CsvLogRollingPolicy.ActiveFileName));
            Assert.AreEqual(
                "Timestamp,Disk,ReadBytesPerSec,WriteBytesPerSec,AccumulatedReadBytes,AccumulatedWriteBytes",
                enLines[0]);
            Assert.AreEqual(CsvExporter.HeaderLine, enLines[0]);
            Assert.IsFalse(CjkRegex.IsMatch(enLines[0]));
            Assert.IsTrue(Regex.IsMatch(enLines[1],
                @"^\d{4}-\d{2}-\d{2}T\d{2}:\d{2}:\d{2}\.\d{7}[+-]\d{2}:\d{2},C:,1234,5678,\d+,\d+$"),
                $"实时 CSV 时间应为 ISO 8601 且数值无千分位: {enLines[1]}");

            L.SetLanguageForTesting(L.ZhCn);
            var (zhFail, zhFailMessage) = HistoryCsvWriter.Write(
                Path.Combine(_tempDir, "missing-dir", "out.csv"), "a,b\n");
            Assert.IsFalse(zhFail);
            Assert.AreEqual("导出失败:目标目录不存在,请检查路径", zhFailMessage);
            Assert.AreEqual(CsvExporter.HeaderLine, enLines[0], "实时 CSV 表头为固定英文列名,不随语言改变");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public async Task PhysicalAndAppCsv_ChineseKeepsOriginalHeaders_EnglishUsesEnglishHeaders_WithInvariantNumbers()
    {
        var day = new DateTime(2026, 11, 12);
        SeedPhysical(day.AddHours(10), "uid:0:SSD-A", "SSD A", 100, 120);
        var from = new DateTime(2026, 11, 14, 12, 0, 0);
        var to = from.AddMinutes(2);
        SeedPhysical(from, "uid:0:SSD-A", "SSD A", 100, 120);
        _store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = from,
            ReadBytes = 1500,
            WriteBytes = 2500,
            PeakReadBps = 100,
            PeakWriteBps = 200,
            AvgReadBps = 1500,
            AvgWriteBps = 2500,
            SampleCount = 1
        });

        var trendPoint = new DiskIoMinutePoint
        {
            Timestamp = new DateTime(2026, 11, 21, 12, 0, 0, DateTimeKind.Local),
            ReadBytes = 1234567,
            WriteBytes = 7654321,
            PeakReadBps = 10,
            PeakWriteBps = 20
        };
        var etwPoints = new[]
        {
            new AppDiskTrendPoint { Timestamp = new DateTime(2026, 11, 21, 12, 0, 0), ReadBytes = 1234567, WriteBytes = 7654321 }
        };

        string zhPhysicalTrendHeader, zhPhysicalReportHeader, zhAppTrendHeader, zhEtwHeader, zhDailyHeader;
        string enPhysicalTrendHeader, enPhysicalReportHeader, enAppTrendHeader, enEtwHeader, enDailyHeader;
        string zhPhysicalTrendLine, enPhysicalTrendLine, zhAppTrendLine, enAppTrendLine;

        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            zhPhysicalTrendHeader = Lines(HistoryViewModel.BuildPhysicalTrendCsv(new[] { trendPoint }))[0];
            zhPhysicalTrendLine = Lines(HistoryViewModel.BuildPhysicalTrendCsv(new[] { trendPoint }))[1];
            Assert.AreEqual("时间,读取字节,写入字节,峰值读取速度(B/s),峰值写入速度(B/s)", zhPhysicalTrendHeader);
            Assert.IsTrue(Regex.IsMatch(zhPhysicalTrendLine,
                @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2} [+-]\d{2}:\d{2},1234567,7654321,10,20$"));
            Assert.IsFalse(zhPhysicalTrendLine.Contains("1,234,567"));

            zhPhysicalReportHeader = Lines(HistoryViewModel.BuildPhysicalReportCsv(BuildReportData(day), "Daily"))[0];
            Assert.AreEqual("起,止,观测分钟数,读取字节,写入字节", zhPhysicalReportHeader);

            zhEtwHeader = Lines(HistoryViewModel.BuildEtwTrendCsv(etwPoints))[0];
            Assert.AreEqual("时间,读取字节,写入字节", zhEtwHeader);
            Assert.AreEqual("2026-11-21 12:00:00,1234567,7654321",
                Lines(HistoryViewModel.BuildEtwTrendCsv(etwPoints))[1]);

            using (var zhVm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false })
            {
                await zhVm.QueryTrendAsync(null, null, from, to);
                var zhAppLines = Lines(zhVm.BuildTrendCsv());
                zhAppTrendHeader = zhAppLines[0];
                zhAppTrendLine = zhAppLines[1];
                Assert.AreEqual("时间,读取字节,写入字节,峰值读取速度(B/s),峰值写入速度(B/s)", zhAppTrendHeader);
                Assert.IsTrue(Regex.IsMatch(zhAppTrendLine,
                    @"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}:\d{2},1500,2500,\d+,\d+$"),
                    $"应用趋势 CSV 数值应为原始整数: {zhAppTrendLine}");
            }

            var zhRow = new DailySummaryRow(new DailySummary
            {
                Day = new DateTime(2026, 11, 10),
                AppName = "chrome",
                TotalRead = 1234,
                TotalWrite = 5678,
                AnomalyCount = 2,
                PeakHour = 9,
                PeakReadBps = 300,
                PeakWriteBps = 400
            });
            var zhDailyCsv = HistoryViewModel.BuildReportCsv(new[] { zhRow });
            zhDailyHeader = Lines(zhDailyCsv)[0];
            Assert.AreEqual("日期,应用,总读,总写,异常次数,峰值时段,峰值读速,峰值写速", zhDailyHeader);
            StringAssert.Contains(zhDailyCsv, "2026-11-10,chrome,");
            StringAssert.Contains(zhDailyCsv, ",2 次,09:00,");
            Assert.IsFalse(zhDailyCsv.Contains("1,234") || zhDailyCsv.Contains("5,678"), "日报数值不应带千分位逗号");

            L.SetLanguageForTesting(L.EnUs);
            enPhysicalTrendHeader = Lines(HistoryViewModel.BuildPhysicalTrendCsv(new[] { trendPoint }))[0];
            enPhysicalTrendLine = Lines(HistoryViewModel.BuildPhysicalTrendCsv(new[] { trendPoint }))[1];
            Assert.AreEqual("Time,Read Bytes,Write Bytes,Peak Read Speed (B/s),Peak Write Speed (B/s)", enPhysicalTrendHeader);
            Assert.AreEqual(zhPhysicalTrendLine, enPhysicalTrendLine, "CSV 数据行不应随界面语言变化");

            enPhysicalReportHeader = Lines(HistoryViewModel.BuildPhysicalReportCsv(BuildReportData(day), "Daily"))[0];
            Assert.AreEqual("Start,End,Observed Minutes,Read Bytes,Write Bytes", enPhysicalReportHeader);

            enEtwHeader = Lines(HistoryViewModel.BuildEtwTrendCsv(etwPoints))[0];
            Assert.AreEqual("Time,Read Bytes,Write Bytes", enEtwHeader);
            Assert.AreEqual("2026-11-21 12:00:00,1234567,7654321",
                Lines(HistoryViewModel.BuildEtwTrendCsv(etwPoints))[1]);

            using (var enVm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false })
            {
                await enVm.QueryTrendAsync(null, null, from, to);
                var enAppLines = Lines(enVm.BuildTrendCsv());
                enAppTrendHeader = enAppLines[0];
                enAppTrendLine = enAppLines[1];
                Assert.AreEqual("Time,Read Bytes,Write Bytes,Peak Read Speed (B/s),Peak Write Speed (B/s)", enAppTrendHeader);
                Assert.AreEqual(zhAppTrendLine, enAppTrendLine, "应用趋势 CSV 数据行不应随界面语言变化");
                Assert.IsFalse(CjkRegex.IsMatch(enVm.BuildTrendCsv()));
                Assert.IsFalse(CjkRegex.IsMatch(HistoryViewModel.BuildEtwTrendCsv(etwPoints)));
                Assert.IsFalse(CjkRegex.IsMatch(HistoryViewModel.BuildPhysicalTrendCsv(new[] { trendPoint })));
            }

            var enRow = new DailySummaryRow(new DailySummary
            {
                Day = new DateTime(2026, 11, 10),
                AppName = "chrome",
                TotalRead = 1234,
                TotalWrite = 5678,
                AnomalyCount = 2,
                PeakHour = 9,
                PeakReadBps = 300,
                PeakWriteBps = 400
            });
            var enDailyCsv = HistoryViewModel.BuildReportCsv(new[] { enRow });
            enDailyHeader = Lines(enDailyCsv)[0];
            Assert.AreEqual("Date,App,Total Read,Total Write,Anomalies,Peak Hour,Peak Read,Peak Write", enDailyHeader);
            StringAssert.Contains(enDailyCsv, "2026-11-10,chrome,");
            StringAssert.Contains(enDailyCsv, ",2 times,09:00,");
            Assert.IsFalse(CjkRegex.IsMatch(enDailyCsv));
            Assert.IsFalse(enDailyCsv.Contains("1,234") || enDailyCsv.Contains("5,678"), "英文日报数值不应带千分位逗号");

            // 默认建议文件名随语言切换(zh 保持原中文,en 为英文规范名)。
            L.SetLanguageForTesting(L.EnUs);
            using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
            vm.ReportFrom = day;
            vm.ReportTo = day;
            vm.AnomalyFrom = new DateTime(2026, 11, 14, 12, 0, 0);
            vm.AnomalyTo = new DateTime(2026, 11, 14, 13, 0, 0);
            vm.ReplayDate = new DateTime(2026, 11, 14);
            await vm.QueryReportAsync(day, day, 0);
            await vm.QueryTrendAsync(null, null, from, to);
            Assert.AreEqual("physical-disk-report_20261112_20261112.csv", vm.BuildPhysicalReportExportFileName());
            Assert.AreEqual("physical-disk-trend_20261114_1200_20261114_1202.csv", vm.BuildPhysicalTrendExportFileName());
            Assert.AreEqual("app-trend_All Apps_process-io_20261114_1200_20261114_1202.csv", vm.BuildTrendExportFileName());
            Assert.AreEqual("daily-report_20261112_20261112.csv", vm.BuildReportExportFileName());
            Assert.AreEqual("anomaly-events_20261114_1200_20261114_1300.csv", vm.BuildAnomalyExportFileName());
            Assert.AreEqual("history-20261114.json", vm.BuildHistoryJsonExportFileName());
            var enFileNames = string.Join("|", vm.BuildPhysicalReportExportFileName(), vm.BuildPhysicalTrendExportFileName(),
                vm.BuildTrendExportFileName(), vm.BuildReportExportFileName(), vm.BuildAnomalyExportFileName(),
                vm.BuildHistoryJsonExportFileName());
            Assert.IsFalse(CjkRegex.IsMatch(enFileNames), $"英文默认文件名不应含 CJK:{enFileNames}");

            L.SetLanguageForTesting(L.ZhCn);
            Assert.AreEqual("物理盘报表_20261112_20261112.csv", vm.BuildPhysicalReportExportFileName());
            Assert.AreEqual("物理盘趋势_20261114_1200_20261114_1202.csv", vm.BuildPhysicalTrendExportFileName());
            Assert.AreEqual("趋势_全部应用_进程IO_20261114_1200_20261114_1202.csv", vm.BuildTrendExportFileName());
            Assert.AreEqual("日报_20261112_20261112.csv", vm.BuildReportExportFileName());
            Assert.AreEqual("异常事件_20261114_1200_20261114_1300.csv", vm.BuildAnomalyExportFileName());
            Assert.AreEqual("历史_20261114.json", vm.BuildHistoryJsonExportFileName());
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void SmartCsv_ChineseKeepsOriginalHeaders_EnglishUsesEnglishHeaders_AndInvariantValues()
    {
        var later = new DateTime(2026, 8, 9, 10, 11, 12);
        var earlier = later.AddMinutes(-1);
        var snapshots = new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN,001",
                CapturedAt = later,
                Model = "Model \"X\"",
                Transport = "NVMe",
                WearPercent = null,
                PowerOnHours = 12,
                TotalBytesWritten = 123L * 512_000,
                LogicalDrives = "C:"
            },
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-OLD",
                CapturedAt = earlier,
                Model = "Old",
                Transport = "SATA",
                LogicalDrives = "[]"
            }
        };
        var alerts = new[]
        {
            new SmartAlertRecord
            {
                Id = "alert-1",
                PhysicalSerial = "SN,001",
                Model = "Model \"X\"",
                WearPercent = 82,
                Severity = (int)AnomalySeverity.Warning,
                Status = SmartAlertStatus.Suppressed,
                DetectedAt = later,
                SuppressedAt = later.AddMinutes(2)
            }
        };

        try
        {
            L.SetLanguageForTesting(L.ZhCn);
            var zhCsv = HistoryViewModel.BuildSmartCsv(snapshots, alerts);
            StringAssert.Contains(zhCsv, "SMART 快照");
            StringAssert.Contains(zhCsv, "采集时间,物理序列号,型号,传输类型,已用寿命%,通电小时,累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲,逻辑盘,错误");
            StringAssert.Contains(zhCsv, "寿命提醒");
            StringAssert.Contains(zhCsv, "告警ID,检测时间,物理序列号,型号,已用寿命%,等级,状态,恢复时间,忽略时间,通知时间");
            StringAssert.Contains(zhCsv, "2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",NVMe,,12,62976000,,62976000,,已标定真实字节,C:,");
            StringAssert.Contains(zhCsv, "alert-1,2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",82,告警,已忽略,,2026-08-09 10:13:12,");
            StringAssert.Contains(zhCsv, "采集编码（原始计数×512 B，未标定）");

            L.SetLanguageForTesting(L.EnUs);
            var enCsv = HistoryViewModel.BuildSmartCsv(snapshots, alerts);
            Assert.AreEqual("SMART Snapshots", Lines(enCsv)[0]);
            StringAssert.Contains(enCsv, "Captured At,Physical Serial,Model,Transport,Wear %,Power-On Hours,Total Written Real Bytes,Total Read Real Bytes,Total Written Encoded Bytes,Total Read Encoded Bytes,Counter Unit,Logical Drives,Error");
            StringAssert.Contains(enCsv, "Wear Alerts");
            StringAssert.Contains(enCsv, "Alert ID,Detected At,Physical Serial,Model,Wear %,Severity,Status,Recovered At,Ignored At,Notified At");
            StringAssert.Contains(enCsv, "2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",NVMe,,12,62976000,,62976000,,Calibrated real bytes,C:,");
            StringAssert.Contains(enCsv, "alert-1,2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",82,Alert,Ignored,,2026-08-09 10:13:12,");
            StringAssert.Contains(enCsv, "Captured encoding");
            Assert.IsFalse(CjkRegex.IsMatch(enCsv), $"英文 SMART CSV 不应含 CJK:{enCsv}");

            using var vm = new HistoryViewModel(_store, action => action()) { AutoQueryEnabled = false };
            vm.SelectedSmartSerial = "SN-001";
            vm.SmartTrendRange = "30d";
            var fileName = vm.BuildSmartExportFileName();
            StringAssert.StartsWith(fileName, "SMART_SN-001_30d_");
            StringAssert.EndsWith(fileName, ".csv");
            Assert.IsFalse(CjkRegex.IsMatch(fileName));
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    private PhysicalReportViewData BuildReportData(DateTime day)
    {
        var daily = new[] { new PhysicalDiskDailyTotal(day, 100, 120, 60) };
        var weekly = new[] { new WeeklySummaryRow(new DateTime(2026, 11, 9), daily, "—", 0) };
        return new PhysicalReportViewData(
            daily,
            Array.Empty<HeatmapRow>(),
            weekly,
            100, 120, 1, 60,
            day.AddDays(-1), day, 0, 0,
            PhysicalComparisonState.NoComparableBase);
    }

    private void SeedPhysical(DateTime local, string key, string label, long read, long write)
    {
        Assert.IsTrue(_store.TryUpsertPhysicalDiskMinutes(new[]
        {
            new PhysicalDiskMinuteStat(1, key, label, local.ToUniversalTime(), read, write, 10, 12, 1)
        }));
    }

    private static async Task WaitUntilAsync(Func<bool> condition, int timeoutMs = 5000)
    {
        var timeout = DateTime.UtcNow.AddMilliseconds(timeoutMs);
        while (!condition() && DateTime.UtcNow < timeout)
        {
            await Task.Delay(20);
        }
    }

    private static string[] Lines(string text) =>
        text.Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
}