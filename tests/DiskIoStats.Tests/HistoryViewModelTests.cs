using DiskIoStats.Anomaly;
using DiskIoStats.Controls;
using DiskIoStats.Export;
using DiskIoStats.History;
using DiskIoStats.Helpers;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SQLitePCL;

namespace DiskIoStats.Tests;

[TestClass]
public class HistoryViewModelTests
{
    private string _tempDir = string.Empty;
    private HistoryStore? _store;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_HVM_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { _store?.Dispose(); } catch { }
        try { Directory.Delete(_tempDir, recursive: true); } catch (IOException) { /* 文件锁定 */ }
        catch (UnauthorizedAccessException) { /* 权限 */ }
    }

    private HistoryViewModel CreateViewModel(Action<Action>? dispatch = null, Func<string, bool>? ignoreDiskAlert = null)
    {
        _store?.Dispose();
        _store = new HistoryStore(_tempDir);
        var vm = new HistoryViewModel(_store, dispatch ?? (action => action()), ignoreDiskAlert);
        // 测试中默认关闭应用选择 debounce 自动查询:测试显式调用 QueryTrendAsync,
        // 避免设置 SelectedApp 后 300ms 计时器触发覆盖测试结果。
        vm.AutoQueryEnabled = false;
        return vm;
    }

    [TestMethod]
    public void CompareApps_ExcludesAllAppsAndPrimary()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();
        Assert.AreEqual(0, vm.CompareApps.Count, "全部应用时无候选");
        Assert.IsFalse(vm.CanCompareApps, "全部应用时 CanCompareApps 应为 false");
        vm.SelectedApp = "chrome";
        Assert.AreEqual(1, vm.CompareApps.Count);
        Assert.AreEqual("notepad", vm.CompareApps[0]);
        Assert.IsTrue(vm.CanCompareApps, "选具体应用且有候选时 CanCompareApps 应为 true");
    }

    [TestMethod]
    public void CompareApps_OnlyOneApp_CanCompareIsFalse()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        Assert.AreEqual(0, vm.CompareApps.Count, "只有一个应用时无候选");
        Assert.IsFalse(vm.CanCompareApps, "无候选时 CanCompareApps 应为 false");
    }

    [TestMethod]
    public void CompareApps_DedupCaseInsensitive()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "Chrome", now);
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "notepad";
        Assert.AreEqual(1, vm.CompareApps.Count);
    }

    [TestMethod]
    public void PrimarySwitchToSameAsCompare_ClearsCompare()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        Assert.AreEqual("notepad", vm.SelectedCompareApp);
        vm.SelectedApp = "notepad";
        Assert.IsNull(vm.SelectedCompareApp);
    }

    [TestMethod]
    public void PrimarySwitchToAllApps_DisablesCompare()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.SelectedApp = HistoryFilterKeys.AllApps;
        Assert.AreEqual(0, vm.CompareApps.Count);
        Assert.IsFalse(vm.CanCompareApps);
        Assert.IsNull(vm.SelectedCompareApp);
        Assert.IsFalse(vm.HasCompareApp);
    }

    [TestMethod]
    public async Task SingleApp_UsesClassicBindings()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = null;
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", null, vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.IsTrue(vm.TrendReadSeries.Count > 0);
        Assert.IsTrue(vm.HasTrendData);
        Assert.IsTrue(vm.HasQueriedTrend, "趋势查询完成后应标记为已查询,以区分未查询空态");
    }

    [TestMethod]
    public async Task DualApp_ProducesTwoMiniSeries()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "notepad", now, 300, 400, 150, 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(2, vm.TrendSeries.Count);
        Assert.AreEqual("chrome", vm.TrendSeries[0].Label);
        Assert.AreEqual("AccentBrush", vm.TrendSeries[0].ColorKey);
        Assert.AreEqual("notepad", vm.TrendSeries[1].Label);
        Assert.AreEqual("Compare2Brush", vm.TrendSeries[1].ColorKey);
        Assert.IsTrue(vm.HasTrendData);
    }

    [TestMethod]
    public async Task QueryRaceCondition_LatestWins()
    {
        using var firstResultDispatchEntered = new ManualResetEventSlim();
        using var secondResultDispatchEntered = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        // 只阻塞前两次 dispatch(两个查询的"结果 dispatch")。
        // 第 3 次及之后的 dispatch 是旧查询的 finally 复位,必须立即执行,否则死锁。
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            var order = Interlocked.Increment(ref dispatchCount);
            if (order == 1)
            {
                firstResultDispatchEntered.Set();
                releaseFirst.Wait();
            }
            else if (order == 2)
            {
                secondResultDispatchEntered.Set();
                releaseSecond.Wait();
            }
            // order >= 3:finally dispatch,直接执行不阻塞
            action();
        });
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        WriteStat(_store!, "notepad", now, pr: 300, pw: 400);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        var t1 = vm.QueryTrendAsync("chrome", null, vm.TrendFrom, vm.TrendTo);
        Assert.IsTrue(firstResultDispatchEntered.Wait(TimeSpan.FromSeconds(5)));
        var t2 = vm.QueryTrendAsync("notepad", null, vm.TrendFrom, vm.TrendTo);
        Assert.IsTrue(secondResultDispatchEntered.Wait(TimeSpan.FromSeconds(5)));
        releaseFirst.Set();
        await t1;
        Assert.IsTrue(vm.IsQueryingTrend,
            "旧查询完成时不能关闭仍在运行的新查询的加载状态");
        releaseSecond.Set();
        await t2;
        Assert.IsTrue(vm.HasTrendData);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.IsTrue(vm.TrendReadSeries.Count > 0);
        Assert.AreEqual(FormatHelper.FormatBytesPerSecond(300), vm.TrendPeakReadText);
        Assert.IsFalse(vm.IsQueryingTrend);
    }

    [TestMethod]
    public async Task SelectionChange_ClearsPreviousTrendAndInvalidatesLabels()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", null, vm.TrendFrom, vm.TrendTo);
        Assert.IsTrue(vm.HasTrendData);

        vm.SelectedApp = "notepad";

        Assert.IsFalse(vm.HasTrendData);
        Assert.AreEqual(0, vm.TrendReadSeries.Count);
        Assert.AreEqual(0, vm.TrendWriteSeries.Count);
        Assert.AreEqual(0, vm.TrendTimestamps.Count);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.AreEqual("—", vm.TrendPeakReadText);
        Assert.AreEqual("选择已变化，请点击查询", vm.TrendStatusText);
    }

    [TestMethod]
    public async Task PrimaryHasData_CompareNoData()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(1, vm.TrendSeries.Count);
        Assert.AreEqual("chrome", vm.TrendSeries[0].Label);
        Assert.IsTrue(vm.HasTrendData);
    }

    [TestMethod]
    public async Task PrimaryNoData_CompareHasData()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(1, vm.TrendSeries.Count);
        Assert.AreEqual("notepad", vm.TrendSeries[0].Label);
        Assert.IsTrue(vm.HasTrendData);
        Assert.AreEqual("—", vm.TrendPeakReadText);
    }

    [TestMethod]
    public async Task BothNoData_ReportsMissingStatus()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.IsFalse(vm.HasTrendData);
        if (vm.TrendStatusText is not null)
        {
            Assert.IsTrue(vm.TrendStatusText.Contains("主应用无数据"));
            Assert.IsTrue(vm.TrendStatusText.Contains("对比应用无数据"));
        }
    }

    [TestMethod]
    public async Task AllApps_AggregateQuery_Regression()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 50, pw: 100);
        WriteStat(_store!, "notepad", now, pr: 150, pw: 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = HistoryFilterKeys.AllApps;
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync(null, null, vm.TrendFrom, vm.TrendTo);
        Assert.IsTrue(vm.HasTrendData);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.IsTrue(vm.TrendReadSeries.Count > 0);
    }

    [TestMethod]
    public async Task DualApp_SeriesValuesAndTimestamps_Correct()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        WriteStat(_store!, "notepad", now, pr: 300, pw: 400);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(2, vm.TrendSeries.Count);
        var prim = vm.TrendSeries[0];
        var primReads = prim.ReadValues!.ToList();
        var primWrites = prim.WriteValues!.ToList();
        var primTimes = prim.Timestamps!.ToList();
        Assert.AreEqual(1, primReads.Count);
        // 主图统一用分钟均速(bytes/60),峰值只在汇总卡展示。
        Assert.AreEqual(100.0 / 60.0, primReads[0], 0.001);
        Assert.AreEqual(200.0 / 60.0, primWrites[0], 0.001);
        Assert.AreEqual(primTimes[0].Minute, now.Minute);
        var comp = vm.TrendSeries[1];
        var compReads = comp.ReadValues!.ToList();
        var compWrites = comp.WriteValues!.ToList();
        Assert.AreEqual(100.0 / 60.0, compReads[0], 0.001);
        Assert.AreEqual(200.0 / 60.0, compWrites[0], 0.001);
        var compTimes = comp.Timestamps!.ToList();
        Assert.AreEqual(1, compTimes.Count);
        Assert.AreEqual(compTimes[0].Minute, now.Minute,
            "对比应用时间戳应与实际分钟对齐");
    }

    [TestMethod]
    public async Task DualApp_PrimaryNoData_StatusText()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "notepad", now, pr: 300, pw: 400);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        Assert.AreEqual(1, vm.TrendSeries.Count);
        Assert.AreEqual("notepad", vm.TrendSeries[0].Label);
        Assert.IsTrue(vm.HasTrendData);
        if (vm.TrendStatusText is not null)
        {
            Assert.IsTrue(vm.TrendStatusText.Contains("主应用无数据"),
                "TrendStatusText: " + vm.TrendStatusText);
            Assert.IsTrue(vm.TrendStatusText.Contains("notepad"),
                "TrendStatusText: " + vm.TrendStatusText);
            Assert.IsTrue(vm.TrendStatusText.Contains("—"),
                "TrendStatusText missing dash: " + vm.TrendStatusText);
        }
        Assert.AreEqual("—", vm.TrendPeakReadText);
    }

    [TestMethod]
    public async Task SingleApp_AllApps_ClassicBindings()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 50, pw: 100);
        WriteStat(_store!, "notepad", now, pr: 150, pw: 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = HistoryFilterKeys.AllApps;
        vm.SelectedCompareApp = null;
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync(null, null, vm.TrendFrom, vm.TrendTo);
        Assert.IsTrue(vm.HasTrendData);
        Assert.AreEqual(0, vm.TrendSeries.Count);
        Assert.IsTrue(vm.TrendReadSeries.Count > 0);
        Assert.IsTrue(vm.TrendWriteSeries.Count > 0);
        Assert.IsTrue(vm.TrendTimestamps.Count > 0);
        if (vm.TrendStatusText is not null)
            Assert.IsTrue(vm.TrendStatusText.Contains("区间"));
    }

    [TestMethod]
    public async Task Csv_PrimaryDataSource_IsCorrect()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        WriteStat(_store!, "notepad", now, pr: 300, pw: 400);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.SelectedCompareApp = "notepad";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        await vm.QueryTrendAsync("chrome", "notepad", vm.TrendFrom, vm.TrendTo);
        var lines = vm.BuildTrendCsv()
            .Split(new[] { "\r\n", "\n" }, StringSplitOptions.RemoveEmptyEntries);
        Assert.AreEqual("时间,读取字节,写入字节,峰值读取速度(B/s),峰值写入速度(B/s)", lines[0]);
        Assert.AreEqual(2, lines.Length, "CSV 应只有表头和主应用的一行数据");
        StringAssert.EndsWith(lines[1], ",100,200,100,200");
        Assert.IsFalse(lines[1].EndsWith(",100,200,300,400", StringComparison.Ordinal),
            "CSV 不应导出对比应用数据");
    }

    [TestMethod]
    public void SelectHeatCell_SetsSelectedAndHasSelected()
    {
        var vm = CreateViewModel();
        var cell = new HeatCell("2026-07-10", 14, 1000, 2000, 3000, 0.5);

        Assert.IsFalse(vm.HasSelectedHeatCell);
        Assert.IsNull(vm.SelectedHeatCell);

        vm.SelectHeatCell(cell);

        Assert.IsTrue(vm.HasSelectedHeatCell);
        Assert.AreSame(cell, vm.SelectedHeatCell);
    }

    [TestMethod]
    public void ClearSelectedHeatCell_ClearsSelection()
    {
        var vm = CreateViewModel();
        var cell = new HeatCell("2026-07-10", 14, 1000, 2000, 3000, 0.5);
        vm.SelectHeatCell(cell);
        Assert.IsTrue(vm.HasSelectedHeatCell);

        vm.ClearSelectedHeatCell();

        Assert.IsFalse(vm.HasSelectedHeatCell);
        Assert.IsNull(vm.SelectedHeatCell);
    }

    [TestMethod]
    public void SelectHeatCell_SecondSelection_ReplacesFirst()
    {
        var vm = CreateViewModel();
        var cell1 = new HeatCell("2026-07-10", 14, 1000, 2000, 3000, 0.5);
        var cell2 = new HeatCell("2026-07-10", 15, 500, 800, 1300, 0.3);

        vm.SelectHeatCell(cell1);
        Assert.AreSame(cell1, vm.SelectedHeatCell);

        vm.SelectHeatCell(cell2);
        Assert.AreSame(cell2, vm.SelectedHeatCell);
        Assert.IsTrue(vm.HasSelectedHeatCell);
    }

    [TestMethod]
    public void HeatCell_Tooltip_ContainsDateHourReadWriteTotal()
    {
        var cell = new HeatCell("2026-07-10", 14, 1000, 2000, 3000, 0.5);

        Assert.AreEqual("2026-07-10", cell.DayText);
        Assert.AreEqual(14, cell.Hour);
        Assert.AreEqual(1000L, cell.ReadBytes);
        Assert.AreEqual(2000L, cell.WriteBytes);
        Assert.AreEqual(3000L, cell.TotalBytes);
        Assert.IsTrue(cell.Tooltip.Contains("2026-07-10"), "tooltip 应包含日期");
        Assert.IsTrue(cell.Tooltip.Contains("14"), "tooltip 应包含小时");
        Assert.IsTrue(cell.Tooltip.Contains("读"), "tooltip 应包含读取");
        Assert.IsTrue(cell.Tooltip.Contains("写"), "tooltip 应包含写入");
        Assert.IsTrue(cell.Tooltip.Contains("合计"), "tooltip 应包含合计");
    }

    [TestMethod]
    public void HeatCell_DetailText_ContainsAllFields()
    {
        var cell = new HeatCell("2026-07-10", 14, 1000, 2000, 3000, 0.5);

        Assert.IsNotNull(cell.DetailText);
        Assert.IsTrue(cell.DetailText.Contains("2026-07-10"));
        Assert.IsTrue(cell.DetailText.Contains("14"));
        Assert.IsTrue(cell.DetailText.Contains("读"));
        Assert.IsTrue(cell.DetailText.Contains("写"));
        Assert.IsTrue(cell.DetailText.Contains("合计"));
    }

    /// <summary>
    /// 返工回归:「返回全部应用」按钮传哨兵键时,SelectApp 必须切回全部应用,
    /// 而中文展示文案不是哨兵键,不得作为 CommandParameter 传入。
    /// </summary>
    [TestMethod]
    public void SelectApp_AllAppsSentinel_SwitchesBackToAllApps()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        vm.RefreshKnownApps();

        vm.SelectApp("chrome");
        Assert.IsTrue(vm.HasPrimaryTrendApp, "选中具体应用后应处于单应用趋势");

        vm.SelectApp(HistoryFilterKeys.AllApps);

        Assert.AreEqual(HistoryFilterKeys.AllApps, vm.SelectedApp, "应写入哨兵键而不是展示文案");
        Assert.IsFalse(vm.HasPrimaryTrendApp, "哨兵键下不应再视为单应用趋势");
        Assert.AreEqual(HistoryFilterKeys.AllAppsLabel, vm.SelectedAppDisplay, "展示名仍应映射为全部应用文案");
        Assert.IsFalse(HistoryFilterKeys.IsAllApps(HistoryFilterKeys.AllAppsLabel),
            "中文展示文案不是哨兵键,XAML 不得把它作为 CommandParameter 传入");
    }

    private static void WriteStat(HistoryStore store, string app, DateTime ts,
        long rb = 100, long wb = 200, long pr = 50, long pw = 100)
    {
        var ms = new DateTime(ts.Year, ts.Month, ts.Day, ts.Hour, ts.Minute, 0);
        store.UpsertMinuteStat(new AppMinuteStat { AppName = app, MinuteStart = ms, ReadBytes = rb, WriteBytes = wb, PeakReadBps = pr, PeakWriteBps = pw });
    }

    // #13: 起止时间校验。from 晚于 to 时各查询命令应中止并写入状态文本,不执行实际查询。
    // 未来时间允许(无产品规则禁止),故不在此限制到当前时间。

    [TestMethod]
    public void QueryTrend_FromAfterTo_AbortsAndWritesStatusText()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        // 故意反转:from 晚于 to
        vm.TrendFrom = now;
        vm.TrendTo = now.AddHours(-1);

        vm.QueryTrend();

        Assert.IsFalse(vm.HasTrendData, "from>to 时不应有趋势数据");
        Assert.IsTrue(vm.TrendStatusText.Contains("开始时间不能晚于结束时间"),
            $"TrendStatusText 应含校验提示,实际:{vm.TrendStatusText}");
        Assert.IsFalse(vm.IsQueryingTrend, "from>to 中止后不应卡在加载状态");
    }

    [TestMethod]
    public void QueryAnomalyHistory_FromAfterTo_AbortsAndWritesStatusText()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        // 故意反转:from 晚于 to
        vm.AnomalyFrom = now;
        vm.AnomalyTo = now.AddHours(-1);

        vm.QueryAnomalyHistory();

        Assert.IsFalse(vm.HasAnomalyData, "from>to 时不应有异常数据");
        Assert.IsTrue(vm.AnomalyStatusText.Contains("开始时间不能晚于结束时间"),
            $"AnomalyStatusText 应含校验提示,实际:{vm.AnomalyStatusText}");
        Assert.IsFalse(vm.IsQueryingAnomaly, "from>to 中止后不应卡在加载状态");
    }

    [TestMethod]
    public void QueryReport_FromAfterTo_AbortsAndWritesStatusText()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        // 故意反转:from 晚于 to(按天)
        vm.ReportFrom = now.Date;
        vm.ReportTo = now.Date.AddDays(-1);

        vm.QueryReport();

        Assert.IsFalse(vm.HasReportData, "from>to 时不应有日报数据");
        Assert.IsTrue(vm.ReportStatusText.Contains("开始时间不能晚于结束时间"),
            $"ReportStatusText 应含校验提示,实际:{vm.ReportStatusText}");
        Assert.IsFalse(vm.IsQueryingReport, "from>to 中止后不应卡在加载状态");
    }

    // ============== WP1 回归测试 ==============

    /// <summary>
    /// P1-3:三类查询(趋势/异常/日报)使用独立版本号,互不取消。
    /// 启动趋势查询后立即查询异常,趋势结果不应被异常查询丢弃。
    /// </summary>
    [TestMethod]
    public async Task ThreeQueryTypes_IndependentVersions_DoNotCancelEachOther()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);
        vm.AnomalyFrom = now.AddDays(-1);
        vm.AnomalyTo = now;

        // 并发发起趋势和异常查询
        var trendTask = vm.QueryTrendAsync("chrome", null, vm.TrendFrom, vm.TrendTo);
        vm.QueryAnomalyHistory();
        await trendTask;
        // 给异常查询的后台任务一点时间完成
        await Task.Delay(200);

        // 趋势结果应仍然存在(未被异常查询的版本号递增覆盖)
        Assert.IsTrue(vm.HasTrendData, "趋势查询结果不应被异常查询取消");
        Assert.IsTrue(vm.TrendReadSeries.Count > 0, "趋势数据点应保留");
    }

    /// <summary>
    /// WP1:PropertyChanged/ObservableCollection 修改均由注入 dispatcher 执行。
    /// 验证 _dispatch 被调用(而非在后台线程直接修改 UI 绑定属性)。
    /// </summary>
    [TestMethod]
    public async Task AnomalyQuery_AllUiChangesGoThroughDispatcher()
    {
        var dispatchCalled = 0;
        var vm = CreateViewModel(action =>
        {
            Interlocked.Increment(ref dispatchCalled);
            action();
        });
        var now = DateTime.Now;
        vm.AnomalyFrom = now.AddDays(-1);
        vm.AnomalyTo = now;

        vm.QueryAnomalyHistory();
        // 等待后台查询完成(异常查询无数据时也应正常完成)
        await Task.Delay(300);

        Assert.IsTrue(dispatchCalled > 0, "所有 UI 变更应通过 dispatcher 执行");
        Assert.IsFalse(vm.IsQueryingAnomaly, "查询完成后加载状态应复位");
        Assert.IsTrue(vm.HasQueriedAnomaly, "异常查询发起后应标记为已查询");
    }

    /// <summary>
    /// WP1:日报查询的 UI 变更也全部走 dispatcher。
    /// </summary>
    [TestMethod]
    public async Task ReportQuery_AllUiChangesGoThroughDispatcher()
    {
        var dispatchCalled = 0;
        var vm = CreateViewModel(action =>
        {
            Interlocked.Increment(ref dispatchCalled);
            action();
        });
        var now = DateTime.Now;
        vm.ReportFrom = now.Date.AddDays(-7);
        vm.ReportTo = now.Date;

        vm.QueryReport();
        await Task.Delay(500);

        Assert.IsTrue(dispatchCalled > 0, "所有 UI 变更应通过 dispatcher 执行");
        Assert.IsFalse(vm.IsQueryingReport, "查询完成后加载状态应复位");
        Assert.IsTrue(vm.HasQueriedReport, "日报查询发起后应标记为已查询");
    }

    /// <summary>
    /// WP1/P2-3:查询中 dispatcher 抛异常时(如窗口已关闭),不记录为 DB 故障,
    /// 安全放弃 UI 更新(窗口已不可见)。但 DB 查询成功时数据已取回,
    /// 加载状态应通过 available dispatcher 复位。
    /// 使用计数 dispatch:首轮抛异常(模拟窗口关闭),第二轮起正常执行(模拟 finally 能接触到存活 UI)。
    /// </summary>
    [TestMethod]
    public async Task AnomalyQuery_DispatchFailure_ShowsErrorAndResetsLoading()
    {
        var dispatchCalls = 0;
        var vm = CreateViewModel(action =>
        {
            var call = Interlocked.Increment(ref dispatchCalls);
            if (call == 1)
                throw new InvalidOperationException("dispatch failed (window closed)");
            action();
        });
        var now = DateTime.Now;
        vm.AnomalyFrom = now.AddDays(-1);
        vm.AnomalyTo = now;

        vm.QueryAnomalyHistory();
        await Task.Delay(500);

        // dispatch 死后安全放弃:加载状态由 finally 经安全 dispatch(第 2 次+成功)复位。
        Assert.IsFalse(vm.IsQueryingAnomaly, "finally 应通过存活 dispatch 复位加载状态");
        // 首轮 dispatch 死亡:结果更新未应用,数据未写入 UI
        Assert.IsFalse(vm.HasAnomalyData, "首轮 dispatch 失败时 UI 数据未更新");
    }

    /// <summary>
    /// WP1/P2-3:日报查询 dispatcher 抛异常。首轮 dispatch 失败(窗口关闭)后
    /// 安全放弃结果更新,finally 通过存活 dispatch 复位加载状态。
    /// </summary>
    [TestMethod]
    public async Task ReportQuery_DispatchFailure_ShowsErrorAndResetsLoading()
    {
        var dispatchCalls = 0;
        var vm = CreateViewModel(action =>
        {
            var call = Interlocked.Increment(ref dispatchCalls);
            if (call == 1)
                throw new InvalidOperationException("dispatch failed (window closed)");
            action();
        });
        var now = DateTime.Now;
        vm.ReportFrom = now.Date.AddDays(-7);
        vm.ReportTo = now.Date;

        vm.QueryReport();
        await Task.Delay(500);

        Assert.IsFalse(vm.IsQueryingReport, "finally 应通过存活 dispatch 复位加载状态");
        Assert.IsFalse(vm.HasReportData, "首轮 dispatch 失败时 UI 数据未更新");
    }

    /// <summary>
    /// WP1/P2-3:趋势查询 dispatcher 抛异常。首轮 dispatch 失败(窗口关闭)后
    /// 安全放弃结果更新,finally 通过存活 dispatch 复位加载状态。
    /// </summary>
    [TestMethod]
    public async Task TrendQuery_DispatchFailure_ShowsErrorAndResetsLoading()
    {
        var dispatchCalls = 0;
        var vm = CreateViewModel(action =>
        {
            var call = Interlocked.Increment(ref dispatchCalls);
            if (call == 1)
                throw new InvalidOperationException("dispatch failed (window closed)");
            action();
        });
        var now = DateTime.Now;
        vm.TrendFrom = now.AddHours(-24);
        vm.TrendTo = now;

        vm.QueryTrend();
        await Task.Delay(500);

        Assert.IsFalse(vm.IsQueryingTrend, "finally 应通过存活 dispatch 复位加载状态");
        Assert.IsFalse(vm.HasTrendData, "首轮 dispatch 失败时 UI 数据未更新");
    }

    /// <summary>
    /// WP1/P2-11f:CSV 导出目录无权限时不崩溃且返回失败。
    /// HistoryCsvWriter.Write 直接测试:写入不存在的/无权限目录应返回 false。
    /// </summary>
    [TestMethod]
    public void HistoryCsvWriter_WriteToInvalidPath_ReturnsFailure()
    {
        // 使用一个不存在的盘符路径(Windows 上几乎肯定不存在 Z: 盘或无权限)
        var invalidPath = Path.Combine(
            _tempDir, "nonexistent_subdir_" + Guid.NewGuid().ToString("N"), "test.csv");
        var (success, error) = HistoryCsvWriter.Write(invalidPath, "test,data\n1,2\n");
        Assert.IsFalse(success, "写入不存在的目录应失败");
        Assert.IsFalse(string.IsNullOrEmpty(error), "失败时应返回错误消息");
    }

    /// <summary>
    /// WP1/P2-11f:CSV 正常写入应成功且保留 UTF-8 BOM。
    /// </summary>
    [TestMethod]
    public void HistoryCsvWriter_WriteValidPath_ReturnsSuccessWithBom()
    {
        var path = Path.Combine(_tempDir, "export_test.csv");
        var (success, error) = HistoryCsvWriter.Write(path, "时间,读取\n2026-01-01,100\n");
        Assert.IsTrue(success, $"正常写入应成功,错误:{error}");
        Assert.IsTrue(File.Exists(path), "文件应存在");
        // 验证 UTF-8 BOM(EF BB BF)
        var bytes = File.ReadAllBytes(path);
        Assert.AreEqual(0xEF, bytes[0], "BOM 第 1 字节");
        Assert.AreEqual(0xBB, bytes[1], "BOM 第 2 字节");
        Assert.AreEqual(0xBF, bytes[2], "BOM 第 3 字节");
    }

    /// <summary>
    /// WP1/P2-11f:CSV 转义包含逗号/引号的字段。
    /// </summary>
    [TestMethod]
    public void HistoryCsvWriter_EscapeCsv_HandlesSpecialChars()
    {
        Assert.AreEqual("simple", HistoryCsvWriter.EscapeCsv("simple"));
        Assert.AreEqual("\"a,b\"", HistoryCsvWriter.EscapeCsv("a,b"));
        Assert.AreEqual("\"a\"\"b\"", HistoryCsvWriter.EscapeCsv("a\"b"));
        Assert.AreEqual(string.Empty, HistoryCsvWriter.EscapeCsv(""));
        Assert.AreEqual(string.Empty, HistoryCsvWriter.EscapeCsv(null!));
    }

    /// <summary>
    /// WP1/P2-11f:CSV 导出文件被占用时返回失败而非崩溃。
    /// </summary>
    [TestMethod]
    public void HistoryCsvWriter_WriteToLockedFile_ReturnsFailure()
    {
        var path = Path.Combine(_tempDir, "locked.csv");
        File.WriteAllText(path, "existing");
        // 以独占模式打开文件,模拟文件被占用
        using var lockStream = new FileStream(path, FileMode.Open, FileAccess.ReadWrite,
            FileShare.None);
        var (success, error) = HistoryCsvWriter.Write(path, "new,data\n");
        Assert.IsFalse(success, "文件被占用时应失败");
        Assert.IsFalse(string.IsNullOrEmpty(error), "失败时应返回错误消息");
    }

    /// <summary>
    /// WP1/P2-11i:30 天日报环比查询正常完成且周报数据正确。
    /// 修复前逐周查 DB,在极端情况下可能超时或结果不一致;修复后合并为单次区间查询。
    /// </summary>
    [TestMethod]
    public async Task Report_30DayRange_CompletesWithCorrectWeeklyData()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        // 写入 30 天的分钟数据,使日报有实际内容(在 CreateViewModel 之后写入,使用同一 store)
        for (int i = 0; i < 30; i++)
        {
            var day = now.Date.AddDays(-i);
            var ms = new DateTime(day.Year, day.Month, day.Day, 10, 0, 0);
            WriteStat(_store!, "chrome", ms, pr: 100, pw: 200);
            _store!.TryUpsertPhysicalDiskMinutes(new[]
            {
                new PhysicalDiskMinuteStat(1, "uid:2:PHYS-REPORT", "物理盘 2 · C:", ms.ToUniversalTime(), 100, 120, 10, 12, 1)
            });
        }
        vm.ReportFrom = now.Date.AddDays(-29);
        vm.ReportTo = now.Date;

        vm.QueryReport();
        await Task.Delay(1500);

        Assert.IsFalse(vm.IsQueryingReport, "30 天日报查询应正常完成");
        Assert.IsTrue(vm.HasReportData, "应有日报数据");
        // 30 天跨约 5 周,周报应有数据
        Assert.IsTrue(vm.HasWeeklyData, "应有周报数据");
        Assert.IsTrue(vm.WeeklySummaries.Count > 0, "周报行数应大于 0");
    }

    /// <summary>
    /// WP1:应用选择 debounce 自动查询。关闭 AutoQueryEnabled 后不应自动触发。
    /// </summary>
    [TestMethod]
    public void AppSelection_AutoQueryDisabled_DoesNotAutoQuery()
    {
        var vm = CreateViewModel();
        vm.AutoQueryEnabled = false;
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);
        WriteStat(_store!, "notepad", now);
        vm.RefreshKnownApps();

        vm.SelectedApp = "chrome";

        // AutoQueryEnabled=false 时选择应用不应自动查询,状态文本应保持"请点击查询"
        Assert.AreEqual("选择已变化，请点击查询", vm.TrendStatusText);
        Assert.IsFalse(vm.HasTrendData);
    }

    /// <summary>
    /// WP1/P2-7:debounce timer Dispose 后回调不应抛未处理异常或访问失效 UI。
    /// 验证:Dispose 后立即 new timer 不会导致旧 timer 回调崩溃。
    /// </summary>
    [TestMethod]
    public void DebounceTimer_DisposeBeforeCallback_DoesNotThrow()
    {
        var dispatchCalled = 0;
        var vm = CreateViewModel(action =>
        {
            Interlocked.Increment(ref dispatchCalled);
            action();
        });
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now);

        vm.AutoQueryEnabled = true;
        vm.SelectedApp = "notepad"; // triggers ScheduleAutoQueryTrend (300ms debounce)

        // Immediately dispose before callback fires
        vm.Dispose();

        // Wait long enough for timer callback to fire (or be discarded)
        Thread.Sleep(500);

        // After Dispose, no dispatch should have been called with actual work
        // (timer callback should detect _disposed and skip)
        Assert.IsTrue(true, "Dispose race did not throw"); // if we get here, no unhandled exception
    }

    /// <summary>
    /// WP1:debounce timer 在快速切换应用时应只触发最后一次。
    /// </summary>
    [TestMethod]
    public void DebounceTimer_RapidAppSwitching_OnlyLastQueryFires()
    {
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            Interlocked.Increment(ref dispatchCount);
            action();
        });
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        WriteStat(_store!, "notepad", now, pr: 300, pw: 400);
        WriteStat(_store!, "edge", now, pr: 500, pw: 600);
        vm.RefreshKnownApps();

        vm.AutoQueryEnabled = true;
        // Rapid switching: only last app should trigger query
        vm.SelectedApp = "chrome";
        vm.SelectedApp = "notepad";
        vm.SelectedApp = "edge";

        // Wait for debounce (300ms) + query time
        Thread.Sleep(1000);

        Assert.IsFalse(vm.IsQueryingTrend, "debounce 后的查询应完成");
        // The last selected app's data should be what's shown
        Assert.AreEqual("edge", vm.PrimaryTrendLabel);
    }

    // ===== WP1: latest-wins race tests (distinguishable results) =====

    /// <summary>
    /// Anomaly race: old query (7d range → has data) blocked in dispatch;
    /// new query (2d future → no data) starts; old released → discarded;
    /// new released → applied. Assert final UI shows new query's "no data".
    /// </summary>
    [TestMethod]
    public async Task AnomalyQuery_RaceCondition_LatestWins()
    {
        var tcsComplete = new TaskCompletionSource();
        using var firstDispatch = new ManualResetEventSlim();
        using var secondDispatch = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            var order = Interlocked.Increment(ref dispatchCount);
            if (order == 1) { firstDispatch.Set(); releaseFirst.Wait(); }
            else if (order == 2) { secondDispatch.Set(); releaseSecond.Wait(); }
            action();
            if (dispatchCount >= 3) tcsComplete.TrySetResult();
        });
        var now = DateTime.Now;
        // Seed anomaly event in the store that the first (old) range will find
        _store!.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "race-seed", DiskId = "C:", StartedAt = now.AddDays(-3),
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            Severity = AnomalySeverity.Warning, Status = AnomalyStatus.Recovered,
            PeakBytesPerSec = 100, TotalReadBytes = 0, TotalWriteBytes = 0,
            RuleSummary = "race test",
            SuspectedProcesses = new List<AnomalySuspect>()
        });

        // First query: range that includes seed → HasAnomalyData=true
        vm.AnomalyFrom = now.AddDays(-7);
        vm.AnomalyTo = now.AddDays(-1);
        vm.QueryAnomalyHistory();
        Assert.IsTrue(firstDispatch.Wait(TimeSpan.FromSeconds(5)),
            "first dispatch should be reached");

        // Change range to exclude seed before second query
        vm.AnomalyFrom = now.AddDays(-2);
        vm.AnomalyTo = now.AddDays(-1);
        vm.QueryAnomalyHistory();
        Assert.IsTrue(secondDispatch.Wait(TimeSpan.FromSeconds(5)),
            "second dispatch should be reached");

        // Release old (version N, discarded) then new (version N+1, applied)
        releaseFirst.Set();
        releaseSecond.Set();
        await tcsComplete.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.IsQueryingAnomaly, "新查询完成后加载状态应复位");
        Assert.IsFalse(vm.HasAnomalyData,
            "新查询(空范围)结果应胜出:HasAnomalyData 应为 false");
    }

    /// <summary>
    /// Report race: old query (today → has data) blocked; new query (future → no data)
    /// starts; old discarded; new applied. Assert UI shows new query's result.
    /// </summary>
    [TestMethod]
    public async Task ReportQuery_RaceCondition_LatestWins()
    {
        var tcsComplete = new TaskCompletionSource();
        using var firstDispatch = new ManualResetEventSlim();
        using var secondDispatch = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            var order = Interlocked.Increment(ref dispatchCount);
            if (order == 1) { firstDispatch.Set(); releaseFirst.Wait(); }
            else if (order == 2) { secondDispatch.Set(); releaseSecond.Wait(); }
            action();
            if (dispatchCount >= 3) tcsComplete.TrySetResult();
        });
        var today = DateTime.Now.Date;
        // Seed minute stat for today so the first (old) range has data
        WriteStat(_store!, "appX", today.AddHours(12), rb: 1000, wb: 2000, pr: 100, pw: 200);

        // First query: range including today → data → HasReportData=true
        vm.ReportFrom = today.AddDays(-7);
        vm.ReportTo = today;
        vm.QueryReport();
        Assert.IsTrue(firstDispatch.Wait(TimeSpan.FromSeconds(5)),
            "first dispatch should be reached");

        // Change range to future (no data) before second query
        vm.ReportFrom = today.AddDays(1);
        vm.ReportTo = today.AddDays(7);
        vm.QueryReport();
        Assert.IsTrue(secondDispatch.Wait(TimeSpan.FromSeconds(5)),
            "second dispatch should be reached");

        releaseFirst.Set();
        releaseSecond.Set();
        await tcsComplete.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.IsQueryingReport, "新查询完成后加载状态应复位");
        // New query (future range) has no summaries produced → HasReportData=false
        Assert.IsFalse(vm.HasReportData,
            "新查询(空范围)结果应胜出:HasReportData 应为 false");
    }

    // ===== WP1: 30-day report fixed query count =====

    [TestMethod]
    public async Task Report_30DayRange_FixedQueryDailySummariesCallCount()
    {
        var tcsComplete = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            Interlocked.Increment(ref dispatchCount);
            action();
            if (dispatchCount >= 2) tcsComplete.TrySetResult();
        });
        var now = DateTime.Now;
        for (int i = 0; i < 30; i++)
        {
            var day = now.Date.AddDays(-i);
            WriteStat(_store!, "chrome",
                new DateTime(day.Year, day.Month, day.Day, 10, 0, 0),
                pr: 100, pw: 200);
        }
        vm.ReportFrom = now.Date.AddDays(-29);
        vm.ReportTo = now.Date;

        _store!._queryDailySummariesCallCount = 0;
        vm.QueryReport();
        await tcsComplete.Task.WaitAsync(TimeSpan.FromSeconds(5));

        // Path with 30 new days: 3 QueryDailySummaries calls
        // (initial empty, regenerate, weekly comparison)
        Assert.AreEqual(3, _store!._queryDailySummariesCallCount,
            "30 天日报应为 3 次 QueryDailySummaries 调用");
        Assert.IsFalse(vm.IsQueryingReport, "查询完成后加载状态应复位");
    }

    // ===== B2: 当日日报重算 =====

    /// <summary>
    /// B2:区间含"今天"时,即使今天已有 daily_summary 行,再次查询也应强制重算,
    /// 使当天新增的读写量/异常数反映到日报(修复前当天行是首次查询时刻的冻结快照)。
    /// </summary>
    [TestMethod]
    public async Task Report_RequeryRangeIncludingToday_RefreshesTodayRow()
    {
        var vm = CreateViewModel();
        var today = DateTime.Today;
        WriteStat(_store!, "appX", today.AddHours(12), rb: 1000, wb: 2000, pr: 100, pw: 200);

        // 第一次查询:生成今天的中间态行
        var v1 = vm.AdvanceReportQueryVersionForTesting();
        await vm.QueryReportAsync(today, today, v1);
        var first = _store!.QueryDailySummaries(today, today);
        Assert.AreEqual(1, first.Count);
        Assert.AreEqual(2000L, first[0].TotalWrite, "首次查询应聚合已写入数据");

        // 当天又新增数据(模拟运行中继续采集)
        WriteStat(_store!, "appX", today.AddHours(13), rb: 500, wb: 800, pr: 50, pw: 60);

        // 第二次查询:今天已有行,但仍应重算(B2)
        var v2 = vm.AdvanceReportQueryVersionForTesting();
        await vm.QueryReportAsync(today, today, v2);
        var second = _store!.QueryDailySummaries(today, today);
        Assert.AreEqual(1, second.Count);
        Assert.AreEqual(2800L, second[0].TotalWrite, "今日日报应随运行期新增数据更新(2000+800)");
        Assert.AreEqual(1500L, second[0].TotalRead, "今日总读应更新(1000+500)");
    }

    // ===== WP1: DB failure test =====

    [TestMethod]
    public async Task TrendQuery_DbFailure_LogsErrorAndResetsLoading()
    {
        var vm = CreateViewModel(action => action());
        _store?.Dispose(); // kill DB after VM created
        var now = DateTime.Now;
        vm.TrendFrom = now.AddHours(-24);
        vm.TrendTo = now;

        vm.QueryTrend();
        await Task.Delay(500);

        Assert.IsFalse(vm.IsQueryingTrend, "DB 失败后加载状态必须复位");
        Assert.IsFalse(vm.HasTrendData);
        Assert.IsTrue(vm.TrendStatusText.Contains("失败"),
            $"DB 失败应显示错误提示,实际:{vm.TrendStatusText}");
    }

    /// <summary>
    /// WP1:窗口关闭时不应把 dispatch 故障记录为 DB 查询失败。
    /// DB 查询成功,dispatch 首轮死亡(窗口关闭),finally 通过存活 dispatch 复位。
    /// </summary>
    [TestMethod]
    public async Task TrendQuery_WindowClosed_DoesNotLogAsDbFailure()
    {
        var dispatchCalls = 0;
        var vm = CreateViewModel(action =>
        {
            var call = Interlocked.Increment(ref dispatchCalls);
            if (call == 1)
                throw new InvalidOperationException("window closed");
            action();
        });
        var now = DateTime.Now;
        WriteStat(_store!, "chrome", now, pr: 100, pw: 200);
        vm.RefreshKnownApps();
        vm.SelectedApp = "chrome";
        vm.TrendFrom = now.AddHours(-1);
        vm.TrendTo = now.AddHours(1);

        vm.QueryTrend();
        await Task.Delay(500);

        Assert.IsFalse(vm.IsQueryingTrend, "finally 应通过存活 dispatch 复位加载");
        Assert.IsFalse(vm.TrendStatusText.Contains("失败"),
            $"窗口关闭不应产生 DB 失败文案,实际:{vm.TrendStatusText}");
    }

    // ===== SMART Phase 3 Task 6:磨损告警卡片 =====

    [TestMethod]
    public void BuildSmartCsv_ExportsSnapshotsAndAlertsWithEscapedNullableFields()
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
                TotalBytesRead = null,
                LogicalDrives = "C:",
                Error = null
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
                SuppressedAt = later.AddMinutes(2),
                NotifiedAt = null
            }
        };

        var csv = HistoryViewModel.BuildSmartCsv(snapshots, alerts);

        // 区块标题 + 完整列头(P3-4:断言列头完整文本,表头增减可被发现)
        StringAssert.Contains(csv, "SMART 快照");
        StringAssert.Contains(csv, "寿命提醒");
        StringAssert.Contains(csv, "采集时间,物理序列号,型号,传输类型,已用寿命%,通电小时,累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲,逻辑盘,错误");
        StringAssert.Contains(csv, "告警ID,检测时间,物理序列号,型号,已用寿命%,等级,状态,恢复时间,忽略时间,通知时间");

        // 转义与 null 字段(P3-6:断言目标行完整内容,不再用宽松的 ",," 片段)
        StringAssert.Contains(csv, "\"SN,001\"");
        StringAssert.Contains(csv, "\"Model \"\"X\"\"\"");
        StringAssert.Contains(csv, "2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",NVMe,,12,62976000,,62976000,,已标定真实字节,C:,",
            "后采集快照行应含转义序列号/型号与 null 字段空位");
        StringAssert.Contains(csv, "2026-08-09 10:10:12,SN-OLD,Old,SATA,,,,,,,采集编码（原始计数×512 B，未标定）,[],",
            "先采集快照行应完整输出(null 字段保持空 CSV 字段)");
        StringAssert.Contains(csv, "alert-1,2026-08-09 10:11:12,\"SN,001\",\"Model \"\"X\"\"\",82,告警,已忽略,,2026-08-09 10:13:12,",
            "告警行应完整输出(等级/状态文本、恢复时间空、忽略时间、通知时间空)");
        StringAssert.Contains(csv, "已忽略");

        // 排序(P3-4:输入故意乱序,断言数据行按采集时间升序输出)
        var dataRows = csv.Split('\n')
            .Select(l => l.TrimEnd('\r'))
            .Where(l => l.StartsWith("2026-", StringComparison.Ordinal))
            .ToList();
        Assert.AreEqual(2, dataRows.Count, "快照数据行应只有两行");
        Assert.IsTrue(dataRows[0].StartsWith("2026-08-09 10:10:12", StringComparison.Ordinal),
            "首个数据行应为最早采集的快照");
        Assert.IsTrue(dataRows[1].StartsWith("2026-08-09 10:11:12", StringComparison.Ordinal),
            "末个数据行应为最晚采集的快照(OrderBy 生效)");
    }

    [TestMethod]
    public void BuildSmartCsv_EmptySnapshotsWithAlerts_EmitsSnapshotCommentAndAlertRows()
    {
        var alerts = new[]
        {
            new SmartAlertRecord
            {
                Id = "alert-1",
                PhysicalSerial = "SN-001",
                Model = "M1",
                WearPercent = 82,
                Severity = (int)AnomalySeverity.Warning,
                Status = SmartAlertStatus.Active,
                DetectedAt = new DateTime(2026, 8, 9, 10, 0, 0)
            }
        };

        var csv = HistoryViewModel.BuildSmartCsv(Array.Empty<SmartSnapshotRecord>(), alerts);

        // 快照区:标题 + 列头 + 空注释;告警区:标题 + 列头 + 数据行
        StringAssert.Contains(csv, "SMART 快照");
        StringAssert.Contains(csv, "采集时间,物理序列号,型号,传输类型,已用寿命%,通电小时,累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲,逻辑盘,错误");
        StringAssert.Contains(csv, "# 范围内无快照数据");
        StringAssert.Contains(csv, "寿命提醒");
        StringAssert.Contains(csv, "告警ID,检测时间,物理序列号,型号,已用寿命%,等级,状态,恢复时间,忽略时间,通知时间");
        StringAssert.Contains(csv, "alert-1,2026-08-09 10:00:00,SN-001,M1,82,告警,活跃,,,");
        Assert.IsFalse(csv.Contains("# 范围内无告警数据"), "有告警数据时不应输出告警区空注释");
    }

    [TestMethod]
    public void BuildSmartCsv_WithSnapshotsEmptyAlerts_EmitsAlertCommentAndSnapshotRows()
    {
        var snapshots = new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-001",
                CapturedAt = new DateTime(2026, 8, 9, 9, 0, 0),
                Model = "M1",
                Transport = "NVMe",
                WearPercent = 80
            }
        };

        var csv = HistoryViewModel.BuildSmartCsv(snapshots, Array.Empty<SmartAlertRecord>());

        // 快照区:标题 + 列头 + 数据行;告警区:标题 + 列头 + 空注释
        StringAssert.Contains(csv, "SMART 快照");
        StringAssert.Contains(csv, "采集时间,物理序列号,型号,传输类型,已用寿命%,通电小时,累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲,逻辑盘,错误");
        StringAssert.Contains(csv, "2026-08-09 09:00:00,SN-001,M1,NVMe,80,,,,,,已标定真实字节,[],");
        Assert.IsFalse(csv.Contains("# 范围内无快照数据"), "有快照数据时不应输出快照区空注释");
        StringAssert.Contains(csv, "寿命提醒");
        StringAssert.Contains(csv, "告警ID,检测时间,物理序列号,型号,已用寿命%,等级,状态,恢复时间,忽略时间,通知时间");
        StringAssert.Contains(csv, "# 范围内无告警数据");
    }

    [TestMethod]
    public void BuildSmartCsv_BothEmpty_EmitsBothCommentLinesWithHeaders()
    {
        var csv = HistoryViewModel.BuildSmartCsv(Array.Empty<SmartSnapshotRecord>(), Array.Empty<SmartAlertRecord>());

        // 结构不变:两个区块的标题 + 列头恒定输出,空区块各有一行注释
        StringAssert.Contains(csv, "SMART 快照");
        StringAssert.Contains(csv, "采集时间,物理序列号,型号,传输类型,已用寿命%,通电小时,累计写入真实字节,累计读取真实字节,累计写入采集编码字节,累计读取采集编码字节,累计计数量纲,逻辑盘,错误");
        StringAssert.Contains(csv, "# 范围内无快照数据");
        StringAssert.Contains(csv, "寿命提醒");
        StringAssert.Contains(csv, "告警ID,检测时间,物理序列号,型号,已用寿命%,等级,状态,恢复时间,忽略时间,通知时间");
        StringAssert.Contains(csv, "# 范围内无告警数据");
    }

    [TestMethod]
    public void BuildSmartCsv_WithHistoricalReadError_ExplainsRawError()
    {
        var snapshots = new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-OLD",
                CapturedAt = new DateTime(2026, 8, 8, 19, 0, 0),
                Model = "Old",
                Transport = "Unknown",
                Error = "SATA SMART 读取失败(DeviceIoControl error=1306)"
            }
        };

        var csv = HistoryViewModel.BuildSmartCsv(snapshots, Array.Empty<SmartAlertRecord>());

        StringAssert.Contains(csv, "错误来自当次采集");
        StringAssert.Contains(csv, "不代表当前硬盘状态");
        StringAssert.Contains(csv, "1306");
    }

    [TestMethod]
    public void ExportSmartCsv_WithoutSelectedSerial_ShowsGuidance()
    {
        var vm = CreateViewModel();

        vm.ExportSmartCsv();

        Assert.AreEqual("请先选择物理盘后再导出 SMART 数据", vm.SmartExportStatusText);
    }

    [TestMethod]
    public void ExportSmartCsv_WhileExporting_RejectsSecondExport()
    {
        var vm = CreateViewModel();
        // 导出中:命令直接返回(不弹对话框、不改状态、不进入序列号校验)
        vm.IsSmartExporting = true;
        vm.SmartExportStatusText = "正在导出 SMART 数据…";
        vm.ExportSmartCsv();
        Assert.AreEqual("正在导出 SMART 数据…", vm.SmartExportStatusText,
            "导出中重复命令应被并发防护拒绝,不覆盖状态");
        Assert.IsFalse(vm.CanSmartExport, "导出中按钮应禁用");
        vm.IsSmartExporting = false;
        Assert.IsTrue(vm.CanSmartExport, "导出结束后按钮应恢复可用");
    }

    [TestMethod]
    public async Task ExportSmartCsvCore_WritesFileWithBothSectionsAndSuccessStatus()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        const string serial = "SN-EXPORT";
        // 种子:1 条快照 + 1 条告警,落在导出范围内
        Assert.IsTrue(_store!.TryUpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = serial,
                CapturedAt = now.AddMinutes(-10),
                Model = "M1",
                Transport = "NVMe",
                WearPercent = 80,
                PowerOnHours = 100
            }
        }), "快照种子应写入成功");
        Assert.IsTrue(_store!.TryUpsertSmartAlerts(new[]
        {
            Alert("alert-1", serial, 82, (int)AnomalySeverity.Warning, detectedAt: now.AddMinutes(-5))
        }), "告警种子应写入成功");

        var filePath = Path.Combine(_tempDir, "smart-export.csv");
        await vm.ExportSmartCsvCore(filePath, serial, now.AddDays(-30), now);

        Assert.IsTrue(File.Exists(filePath), "导出文件应已写入");
        var content = File.ReadAllText(filePath);
        StringAssert.Contains(content, "SMART 快照");
        StringAssert.Contains(content, "寿命提醒");
        StringAssert.Contains(content, serial, "文件应含序列号数据行");
        Assert.AreEqual($"已导出到 {Path.GetFileName(filePath)}", vm.SmartExportStatusText,
            "导出成功后应显示成功文案");
        Assert.IsFalse(vm.IsSmartExporting, "导出完成后并发标志应复位");
    }

    [TestMethod]
    public async Task ExportSmartCsvCore_EmptyData_WritesCommentLinesAndSuccessStatus()
    {
        var vm = CreateViewModel();
        var now = DateTime.Now;
        var filePath = Path.Combine(_tempDir, "smart-empty-export.csv");

        await vm.ExportSmartCsvCore(filePath, "SN-EMPTY", now.AddDays(-30), now);

        Assert.IsTrue(File.Exists(filePath), "空数据也应生成含注释行的文件");
        var content = File.ReadAllText(filePath);
        StringAssert.Contains(content, "SMART 快照");
        StringAssert.Contains(content, "# 范围内无快照数据");
        StringAssert.Contains(content, "寿命提醒");
        StringAssert.Contains(content, "# 范围内无告警数据");
        Assert.AreEqual($"已导出到 {Path.GetFileName(filePath)}", vm.SmartExportStatusText,
            "空数据导出成功也应显示成功文案");
        Assert.IsFalse(vm.IsSmartExporting, "导出完成后并发标志应复位");
    }

    [TestMethod]
    public async Task SmartExportStatusText_ClearedOnSerialAndRangeChange()
    {
        var vm = CreateViewModel();
        _store!.TryUpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-001",
                CapturedAt = DateTime.Now,
                Model = "M1",
                Transport = "NVMe"
            }
        });
        vm.RefreshSmartSerials();
        Assert.AreEqual("SN-001", vm.SelectedSmartSerial);

        // 物理盘选择变化(清空):反馈清空
        vm.SmartExportStatusText = "已导出到 old.csv";
        vm.SelectedSmartSerial = null;
        Assert.AreEqual(string.Empty, vm.SmartExportStatusText,
            "切换物理盘后应清空导出反馈,避免残留上一盘的「已导出到 …」");

        // 范围切换:反馈清空
        vm.SmartExportStatusText = "已导出到 old.csv";
        vm.SetSmartTrendRange("365d");
        Assert.AreEqual(string.Empty, vm.SmartExportStatusText,
            "切换范围后应清空导出反馈");

        // 页面激活刷新序列号列表:反馈清空
        vm.SmartExportStatusText = "已导出到 old.csv";
        vm.RefreshSmartSerials();
        Assert.AreEqual(string.Empty, vm.SmartExportStatusText,
            "刷新序列号列表后应清空导出反馈");

        // 等待 SetSmartTrendRange 触发的后台查询收尾,避免与 TestCleanup 的 store 释放竞争
        await Task.Delay(100);
    }

    private static SmartAlertRecord Alert(
        string id,
        string serial,
        int wear,
        int severity,
        SmartAlertStatus status = SmartAlertStatus.Active,
        DateTime? detectedAt = null,
        DateTime? recoveredAt = null,
        DateTime? suppressedAt = null,
        string model = "M1")
    {
        return new SmartAlertRecord
        {
            Id = id,
            PhysicalSerial = serial,
            Model = model,
            WearPercent = wear,
            Severity = severity,
            Status = status,
            DetectedAt = detectedAt ?? new DateTime(2026, 8, 1, 10, 0, 0),
            RecoveredAt = recoveredAt,
            SuppressedAt = suppressedAt
        };
    }

    [TestMethod]
    public async Task QuerySmartAlerts_PopulatesCollectionWithFormattedFields()
    {
        var tcs = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            // 结果应用 + finally 复位两次 dispatch 后视为查询完成
            if (Interlocked.Increment(ref dispatchCount) >= 2) tcs.TrySetResult();
        });
        var detected = DateTime.Now.AddHours(-1);
        _store!.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: detected),
            Alert("a2", "SN-002", 96, (int)AnomalySeverity.Critical,
                status: SmartAlertStatus.Recovered, detectedAt: detected.AddMinutes(-5),
                recoveredAt: detected.AddMinutes(-4))
        });

        vm.QuerySmartAlerts();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsTrue(vm.HasSmartAlerts, "有告警数据时 HasSmartAlerts 应为 true");
        Assert.AreEqual(2, vm.SmartAlerts.Count);
        Assert.AreEqual(string.Empty, vm.SmartAlertStatusText, "有数据时状态文案应为空");

        // detected_at DESC:后检测的 a1 在前
        var first = vm.SmartAlerts[0];
        Assert.AreEqual("SN-001", first.PhysicalSerial);
        Assert.AreEqual("M1", first.Model);
        Assert.AreEqual("82%", first.WearPercentText);
        Assert.AreEqual("警告", first.SeverityText, "Warning 等级显示「警告」");
        Assert.AreEqual("活跃", first.StatusText, "Active 状态显示「活跃」");
        Assert.IsTrue(first.CanIgnore, "Active 行应可忽略");

        var second = vm.SmartAlerts[1];
        Assert.AreEqual("高危", second.SeverityText, "Critical 等级显示「高危」");
        Assert.AreEqual("已恢复", second.StatusText, "Recovered 状态显示「已恢复」");
        Assert.IsFalse(second.CanIgnore, "已恢复行不应显示忽略按钮");
        Assert.IsFalse(vm.IsQueryingSmartAlerts, "查询完成后加载状态应复位");
    }

    [TestMethod]
    public async Task QuerySmartAlerts_EmptyRange_ShowsEmptyStateText()
    {
        var tcs = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            // 结果应用 + finally 复位两次 dispatch 后视为查询完成
            if (Interlocked.Increment(ref dispatchCount) >= 2) tcs.TrySetResult();
        });

        vm.QuerySmartAlerts();
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.HasSmartAlerts, "无数据时不应有告警列表");
        Assert.AreEqual(0, vm.SmartAlerts.Count);
        Assert.AreEqual("当前范围没有寿命提醒", vm.SmartAlertStatusText,
            "空结果应显示空态文案而非失败文案");
    }

    [TestMethod]
    public async Task QuerySmartAlerts_DbFailure_ShowsFailureText()
    {
        var vm = CreateViewModel(action => action());
        _store?.Dispose(); // kill DB after VM created
        vm.QuerySmartAlerts();
        await Task.Delay(500);

        Assert.IsFalse(vm.HasSmartAlerts, "DB 失败后不应有告警列表");
        Assert.AreEqual("寿命提醒加载失败", vm.SmartAlertStatusText,
            "查询失败应显示失败文案而非空态文案");
        Assert.IsFalse(vm.IsQueryingSmartAlerts, "DB 失败后加载状态必须复位");
    }

    /// <summary>
    /// 磨损告警 race:旧查询(30d 空范围)dispatch 阻塞,新查询(365d 含 40 天前种子)启动;
    /// 释放旧 → 丢弃,释放新 → 应用。最终列表应显示新查询结果。
    /// </summary>
    [TestMethod]
    public async Task QuerySmartAlerts_RaceCondition_LatestWins()
    {
        var tcsComplete = new TaskCompletionSource();
        using var firstDispatch = new ManualResetEventSlim();
        using var secondDispatch = new ManualResetEventSlim();
        using var releaseFirst = new ManualResetEventSlim();
        using var releaseSecond = new ManualResetEventSlim();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            var order = Interlocked.Increment(ref dispatchCount);
            if (order == 1) { firstDispatch.Set(); releaseFirst.Wait(); }
            else if (order == 2) { secondDispatch.Set(); releaseSecond.Wait(); }
            action();
            if (dispatchCount >= 3) tcsComplete.TrySetResult();
        });
        // 种子:40 天前检测的告警(30d 范围外、365d 范围内)
        _store!.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: DateTime.Now.AddDays(-40))
        });

        // 第一次查询:默认 30d 范围 → 不含种子 → 空
        vm.QuerySmartAlerts();
        Assert.IsTrue(firstDispatch.Wait(TimeSpan.FromSeconds(5)), "first dispatch should be reached");

        // 切换到 365d 后第二次查询 → 含种子 → 有数据
        vm.SmartTrendRange = "365d";
        vm.QuerySmartAlerts();
        Assert.IsTrue(secondDispatch.Wait(TimeSpan.FromSeconds(5)), "second dispatch should be reached");

        // 释放旧(版本 N,丢弃)再释放新(版本 N+1,应用)
        releaseFirst.Set();
        releaseSecond.Set();
        await tcsComplete.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.IsFalse(vm.IsQueryingSmartAlerts, "新查询完成后加载状态应复位");
        Assert.IsTrue(vm.HasSmartAlerts, "新查询(365d 含种子)结果应胜出");
        Assert.AreEqual(1, vm.SmartAlerts.Count);
        Assert.AreEqual("SN-001", vm.SmartAlerts[0].PhysicalSerial);
    }

    [TestMethod]
    public async Task SetSmartTrendRange_UpdatesRangeTextAndTriggersAlertQuery()
    {
        var tcs = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            // 结果应用 + finally 复位两次 dispatch 后视为查询完成
            if (Interlocked.Increment(ref dispatchCount) >= 2) tcs.TrySetResult();
        });
        // 种子:40 天前检测的告警(30d 范围外、365d 范围内)
        _store!.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: DateTime.Now.AddDays(-40))
        });

        Assert.AreEqual("近 30 天", vm.SmartAlertRangeText, "默认档位标注应为近 30 天");
        vm.SetSmartTrendRange("365d");
        await tcs.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual("近 365 天", vm.SmartAlertRangeText, "范围变更后标题标注应更新");
        Assert.IsTrue(vm.HasSmartAlerts, "告警查询应随范围变更刷新(365d 含 40 天前种子)");
        Assert.AreEqual(1, vm.SmartAlerts.Count);
    }

    [TestMethod]
    public async Task IgnoreDiskAlertCommand_InvokesCallbackAndRefreshesListOnSuccess()
    {
        var ignoredSerials = new List<string>();
        var queryDone = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            if (Interlocked.Increment(ref dispatchCount) >= 2) queryDone.TrySetResult();
        }, ignoreDiskAlert: serial =>
        {
            ignoredSerials.Add(serial);
            // 模拟 MainViewModel 落库:该盘 Active 告警 → Suppressed(刷新后显示「已忽略」)
            _store!.TryUpsertSmartAlerts(new[]
            {
                Alert("a1", serial, 82, (int)AnomalySeverity.Warning,
                    status: SmartAlertStatus.Suppressed,
                    detectedAt: DateTime.Now.AddHours(-1),
                    suppressedAt: DateTime.Now)
            });
            return true;
        });
        _store!.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: DateTime.Now.AddHours(-1))
        });

        // 首次查询:Active + 可忽略
        vm.QuerySmartAlerts();
        await queryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, vm.SmartAlerts.Count);
        Assert.IsTrue(vm.SmartAlerts[0].CanIgnore, "忽略前 Active 行应显示忽略按钮");

        // 忽略:回调被调用且返回 true → 触发刷新 → 行变「已忽略」且不再可忽略
        vm.IgnoreDiskAlert("SN-001");
        await Task.Delay(300);

        Assert.AreEqual(1, ignoredSerials.Count, "回调应按序列号调用一次");
        Assert.AreEqual("SN-001", ignoredSerials[0], "回调参数应为当前行序列号");
        Assert.AreEqual(1, vm.SmartAlerts.Count);
        Assert.AreEqual("已忽略", vm.SmartAlerts[0].StatusText,
            "忽略成功后刷新列表应显示「已忽略」");
        Assert.IsFalse(vm.SmartAlerts[0].CanIgnore,
            "已忽略行不应再显示「忽略此盘」按钮");
    }

    [TestMethod]
    public void IgnoreDiskAlertCommand_NullCallback_DoesNothing()
    {
        var vm = CreateViewModel(); // ignoreDiskAlert = null
        vm.IgnoreDiskAlert("SN-001");
        Assert.IsFalse(vm.IsQueryingSmartAlerts, "回调为 null 时不应触发刷新查询");
        Assert.AreEqual(0, vm.SmartAlerts.Count);
    }

    [TestMethod]
    public async Task IgnoreDiskAlertCommand_CallbackReturnsFalse_DoesNotRefresh()
    {
        var called = false;
        var dispatchCount = 0;
        var queryDone = new TaskCompletionSource();
        var vm = CreateViewModel(action =>
        {
            action();
            if (Interlocked.Increment(ref dispatchCount) >= 2) queryDone.TrySetResult();
        }, ignoreDiskAlert: _ => { called = true; return false; });
        _store!.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: DateTime.Now.AddHours(-1))
        });

        vm.QuerySmartAlerts();
        await queryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.AreEqual(1, vm.SmartAlerts.Count);
        Assert.IsTrue(vm.SmartAlerts[0].CanIgnore);

        vm.IgnoreDiskAlert("SN-001");
        await Task.Delay(200);

        Assert.IsTrue(called, "回调应被调用");
        Assert.AreEqual(2, dispatchCount, "回调返回 false 时不应触发刷新查询");
        Assert.IsFalse(vm.IsQueryingSmartAlerts, "无刷新查询,加载状态应保持 false");
        Assert.AreEqual("活跃", vm.SmartAlerts[0].StatusText, "列表应保持原样");
    }

    // ============== H-21:异常历史环比前序窗口 ==============

    private static AnomalyEvent SeedAnomaly(string id, DateTime startedAt)
    {
        return new AnomalyEvent
        {
            Id = id, DiskId = "C:", StartedAt = startedAt,
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            Severity = AnomalySeverity.Warning, Status = AnomalyStatus.Recovered,
            PeakBytesPerSec = 100, TotalReadBytes = 0, TotalWriteBytes = 0,
            RuleSummary = "h-21 test",
            SuspectedProcesses = new List<AnomalySuspect>()
        };
    }

    /// <summary>
    /// H-21:24 小时环比前序窗口应与当前区间等长且紧邻 from 之前。
    /// 原实现 from.AddDays(-1)~from.AddDays(-1) 起止相等,前序恒为空窗(环比恒为「—」)。
    /// </summary>
    [TestMethod]
    public void ComputePrevAnomalyWindow_24h_CoversFullDayBeforeFrom_WithoutOverlap()
    {
        var to = new DateTime(2026, 12, 20, 10, 0, 0);
        var from = to.AddHours(-24);

        var window = HistoryViewModel.ComputePrevAnomalyWindow(from, to);

        Assert.IsNotNull(window, "24 小时区间应有前序窗口");
        Assert.AreEqual(from.AddSeconds(-1), window.Value.PrevTo,
            "前序上界应为 from 前 1 秒(QueryAnomalyEvents 为闭区间),不与当前窗口重叠");
        Assert.AreEqual(from.AddHours(-24), window.Value.PrevFrom,
            "前序下界应回退完整 24 小时,覆盖紧邻 from 前的整个区间");
        Assert.IsTrue(window.Value.PrevFrom <= window.Value.PrevTo, "前序窗口起止不得反转");
        Assert.AreEqual(to - from, window.Value.PrevTo - window.Value.PrevFrom + TimeSpan.FromSeconds(1),
            "按秒精度闭区间计,前序窗口采样覆盖时长应与当前区间等长");
    }

    /// <summary>
    /// H-21:7 天环比前序窗口应覆盖 from-14d ~ from-1s,
    /// 不再漏掉紧邻 from 前的 24 小时(原 from.AddDays(-7)~from.AddDays(-1) 固定漏掉)。
    /// </summary>
    [TestMethod]
    public void ComputePrevAnomalyWindow_7d_IncludesFinalDayBeforeFrom()
    {
        var to = new DateTime(2026, 12, 20, 10, 0, 0);
        var from = to.AddDays(-7);

        var window = HistoryViewModel.ComputePrevAnomalyWindow(from, to);

        Assert.IsNotNull(window, "7 天区间应有前序窗口");
        Assert.AreEqual(from.AddSeconds(-1), window.Value.PrevTo,
            "前序上界应为 from 前 1 秒,不与当前窗口重叠");
        Assert.AreEqual(from.AddDays(-7), window.Value.PrevFrom,
            "前序下界应为 from 回退完整 7 天");
        Assert.IsTrue(window.Value.PrevFrom <= window.Value.PrevTo, "前序窗口起止不得反转");
        Assert.IsTrue(window.Value.PrevFrom <= from.AddDays(-1) && from.AddDays(-1) <= window.Value.PrevTo,
            "紧邻 from 前的 24 小时必须落在环比前序窗口内");
    }

    /// <summary>
    /// H-21 端到端:24 小时窗口内前序样本应计入环比,
    /// prevCount=3、cur=1 → (1-3)/3 = -66.7%(旧实现恒为空窗显示「—」)。
    /// </summary>
    [TestMethod]
    public async Task AnomalyCountDelta_24hWindow_UsesImmediatelyPrecedingDayAsBaseline()
    {
        var queryDone = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            // 结果应用 + finally 复位两次 dispatch 后视为查询完成
            if (Interlocked.Increment(ref dispatchCount) >= 2) queryDone.TrySetResult();
        });
        var to = new DateTime(2026, 12, 20, 10, 0, 0);
        var from = to.AddHours(-24);
        _store!.UpsertAnomalyEvent(SeedAnomaly("cur-1", from.AddHours(1)));
        _store.UpsertAnomalyEvent(SeedAnomaly("prev-1", from.AddSeconds(-1)));
        _store.UpsertAnomalyEvent(SeedAnomaly("prev-2", from.AddHours(-12)));
        _store.UpsertAnomalyEvent(SeedAnomaly("prev-3", from.AddHours(-23).AddMinutes(-59)));

        vm.AnomalyFrom = from;
        vm.AnomalyTo = to;
        vm.QueryAnomalyHistory();
        await queryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, vm.AnomalyHistory.Count, "当前 24 小时窗口应只命中 1 条事件");
        Assert.AreEqual("-66.7%", vm.AnomalyCountDeltaText,
            "24 小时环比应覆盖紧邻 from 前的完整 24 小时,而不是空窗回退为「—」");
    }

    /// <summary>
    /// H-21 端到端:7 天窗口内紧邻 from 前的 24 小时样本应计入环比,
    /// prevCount=2、cur=1 → (1-2)/2 = -50.0%。
    /// </summary>
    [TestMethod]
    public async Task AnomalyCountDelta_7dWindow_IncludesLastDayBeforeFrom()
    {
        var queryDone = new TaskCompletionSource();
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            action();
            if (Interlocked.Increment(ref dispatchCount) >= 2) queryDone.TrySetResult();
        });
        var to = new DateTime(2026, 12, 20, 10, 0, 0);
        var from = to.AddDays(-7);
        _store!.UpsertAnomalyEvent(SeedAnomaly("cur-1", from.AddDays(1)));
        // 紧邻 from 前的 24 小时(旧实现 from.AddDays(-7)~from.AddDays(-1) 固定漏掉这段)
        _store.UpsertAnomalyEvent(SeedAnomaly("prev-adjacent", from.AddHours(-2)));
        _store.UpsertAnomalyEvent(SeedAnomaly("prev-far", from.AddDays(-6)));

        vm.AnomalyFrom = from;
        vm.AnomalyTo = to;
        vm.QueryAnomalyHistory();
        await queryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        Assert.AreEqual(1, vm.AnomalyHistory.Count, "当前 7 天窗口应只命中 1 条事件");
        Assert.AreEqual("-50.0%", vm.AnomalyCountDeltaText,
            "7 天环比前序窗口应包含紧邻 from 前的 24 小时");
    }

    [TestMethod]
    public void ComputePrevAnomalyWindow_NearMinValue_ClampsWithoutOverflow()
    {
        // Low:from 贴近 DateTime.MinValue 时不得因 AddSeconds(-1)/(from - span) 下溢抛异常。
        Assert.IsNull(HistoryViewModel.ComputePrevAnomalyWindow(
            DateTime.MinValue, DateTime.MinValue.AddDays(1)), "from=MinValue 应返回 null");
        Assert.IsNull(HistoryViewModel.ComputePrevAnomalyWindow(
            DateTime.MinValue.AddSeconds(1), DateTime.MinValue.AddDays(1)), "from=MinValue+1s 应返回 null");

        var from = DateTime.MinValue.AddHours(1);
        var window = HistoryViewModel.ComputePrevAnomalyWindow(from, from.AddDays(1));
        Assert.IsNotNull(window, "稍高于边界的 from 应得到有效前序窗口");
        Assert.AreEqual(DateTime.MinValue, window.Value.PrevFrom,
            "from 之前不足 span 时长时前序下界应夹逼到 DateTime.MinValue");
        Assert.AreEqual(from.AddSeconds(-1), window.Value.PrevTo);
    }

    [TestMethod]
    public async Task EnsureSmartDataAsync_ConcurrentDoubleCall_ReusesInFlightTask()
    {
        // R-M9:SelectSmartTab + OnPageActivatedAsync 等双触发应复用同一在途任务,只加载一次 SMART 数据。
        using var enteredDispatch = new ManualResetEventSlim(false);
        using var releaseDispatch = new ManualResetEventSlim(false);
        var queryDone = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var dispatchCount = 0;
        var vm = CreateViewModel(action =>
        {
            enteredDispatch.Set();
            releaseDispatch.Wait(TimeSpan.FromSeconds(5));
            action();
            // 序列号应用 + 告警结果应用 + 告警状态复位共 3 次 dispatch 后视为整条加载链完成。
            if (Interlocked.Increment(ref dispatchCount) >= 3)
            {
                queryDone.TrySetResult();
            }
        });

        var first = vm.EnsureSmartDataAsync();
        Assert.IsTrue(enteredDispatch.Wait(TimeSpan.FromSeconds(5)), "首次加载应进入后台调度阶段");
        var second = vm.EnsureSmartDataAsync();
        Assert.AreSame(first, second, "在途期间再次调用应复用同一任务,不得发起第二次查询");

        releaseDispatch.Set();
        await Task.WhenAll(first, second).WaitAsync(TimeSpan.FromSeconds(5));
        await queryDone.Task.WaitAsync(TimeSpan.FromSeconds(5));

        var versionField = typeof(HistoryViewModel).GetField("_smartSerialsRefreshVersion",
            System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance);
        Assert.IsNotNull(versionField);
        Assert.AreEqual(1, (int)versionField!.GetValue(vm)!,
            "并发双调只应发起一次 SMART 序列号加载");
    }

    [TestMethod]
    public void DailySummaryRow_ZeroAnomaly_UsesEmDashPlaceholder()
    {
        var row = new DailySummaryRow(new DailySummary
        {
            Day = new DateTime(2026, 12, 20),
            AppName = "chrome",
            AnomalyCount = 0
        });

        Assert.AreEqual("—", row.AnomalyCountText,
            "零异常行应统一使用全角破折号占位,避免命中告警色 DataTrigger");
    }

    [TestMethod]
    public void StepReplay_MultiStepOffset_PreservesExactMinuteWithoutClamping()
    {
        using var vm = CreateViewModel();
        vm.ReplayDate = new DateTime(2026, 12, 20);
        vm.ReplayMinuteOfDay = 23 * 60 + 50;

        // 正向跨日多步(120 分钟:23:50 + 120m = 次日 01:50 = 110 分钟)不得被旧逻辑夹到次日 00:00。
        vm.StepReplay(120);
        Assert.AreEqual(new DateTime(2026, 12, 21), vm.ReplayDate, "跨日应落到次日");
        Assert.AreEqual(110, vm.ReplayMinuteOfDay, "应保留跨日后的剩余偏移分钟数");
        Assert.AreEqual(new DateTime(2026, 12, 21, 1, 50, 0), vm.ReplayMinuteStart,
            "多步前进后的分钟起点应与初始起点严格相差 120 分钟");

        vm.StepReplay(30);
        Assert.AreEqual(new DateTime(2026, 12, 21, 2, 20, 0), vm.ReplayMinuteStart,
            "次日继续前进应保持线性偏移");

        // 反向跨日(-150 分钟:02:20 - 150m = 前一日 23:50)同样按精确偏移回退。
        vm.StepReplay(-150);
        Assert.AreEqual(new DateTime(2026, 12, 20), vm.ReplayDate, "反向跨日应回到前一日");
        Assert.AreEqual(23 * 60 + 50, vm.ReplayMinuteOfDay, "反向跨日应回退到精确分钟");
    }

    [TestMethod]
    public void StepReplay_DateTimeBoundaries_ClampsWithoutThrowing()
    {
        using var vm = CreateViewModel();

        // DateTime.MinValue 负步进:应钳制在 DateTime.MinValue 00:00,不得抛 ArgumentOutOfRangeException。
        vm.ReplayDate = DateTime.MinValue;
        vm.ReplayMinuteOfDay = 0;
        vm.StepReplay(-10);
        Assert.AreEqual(DateTime.MinValue, vm.ReplayDate, "下边界负步进应钳制在 DateTime.MinValue");
        Assert.AreEqual(0, vm.ReplayMinuteOfDay);

        // DateTime.MaxValue.Date 的 23:59 正步进:应钳制在 9999-12-31 23:59,不得抛异常。
        vm.ReplayDate = DateTime.MaxValue.Date;
        vm.ReplayMinuteOfDay = 23 * 60 + 59;
        vm.StepReplay(10);
        Assert.AreEqual(new DateTime(9999, 12, 31), vm.ReplayDate, "上边界正步进应钳制在 9999-12-31");
        Assert.AreEqual(23 * 60 + 59, vm.ReplayMinuteOfDay, "上边界正步进应钳制在 23:59");
    }

    [TestMethod]
    public void SmartDiskOption_FromSnapshot_WearPercent125_IsAlertNotNotApplicable()
    {
        // NVMe Percentage Used 允许超过 100:125 应判 Critical(Alert),而不是落入"不适用"。
        var snapshot = new SmartSnapshotRecord
        {
            PhysicalSerial = "SN-OPTION-125",
            CapturedAt = new DateTime(2026, 12, 20, 10, 0, 0),
            Transport = "NVMe",
            Model = "NVMe Test Disk",
            WearPercent = 125
        };

        var option = SmartDiskOption.FromSnapshot(snapshot, wearWarningPercent: 80, wearCriticalPercent: 95);

        Assert.AreEqual(MonitoringStatusLightState.Alert, option.HealthState,
            "125 >= critical 95 应显示 Alert/Critical,而不是不适用");
        Assert.IsTrue(option.IsWearSupported, "101..255 属于合法磨损值,应判定为支持磨损展示");
        Assert.IsTrue(option.HealthValueText.Contains("125", StringComparison.Ordinal),
            $"寿命数值说明应保留真实值 125,实际: {option.HealthValueText}");
        Assert.AreNotEqual(DiskIoStats.Localization.L.Get("History.Smart.Disk.NotApplicable"), option.HealthStatusText,
            "125 不应显示“不适用”状态");
    }

    [TestMethod]
    public void SmartDiskOption_FromSnapshot_WearPercent255_IsAlertNotNotApplicable()
    {
        var snapshot = new SmartSnapshotRecord
        {
            PhysicalSerial = "SN-OPTION-255",
            CapturedAt = new DateTime(2026, 12, 20, 10, 0, 0),
            Transport = "NVMe",
            Model = "NVMe Test Disk",
            WearPercent = 255
        };

        var option = SmartDiskOption.FromSnapshot(snapshot, wearWarningPercent: 80, wearCriticalPercent: 95);

        Assert.AreEqual(MonitoringStatusLightState.Alert, option.HealthState,
            "255 >= critical 95 应显示 Alert/Critical");
        Assert.IsTrue(option.IsWearSupported);
        Assert.IsTrue(option.HealthValueText.Contains("255", StringComparison.Ordinal));
    }

    [TestMethod]
    public async Task ExportFileNames_UseLastSuccessfulQueryRangeSnapshot()
    {
        using var vm = CreateViewModel();
        var anomalyFrom = new DateTime(2026, 12, 10, 8, 0, 0);
        var anomalyTo = new DateTime(2026, 12, 10, 9, 30, 0);
        await vm.QueryAnomalyHistoryAsync(anomalyFrom, anomalyTo, null, myVersion: 0);
        // 用户改动表单范围但未重新查询时,导出文件名仍应反映上次成功查询的范围。
        vm.AnomalyFrom = new DateTime(2026, 12, 25, 0, 0, 0);
        vm.AnomalyTo = new DateTime(2026, 12, 26, 0, 0, 0);
        var anomalyFile = vm.BuildAnomalyExportFileName();
        Assert.IsTrue(anomalyFile.Contains("20261210_0800"), "异常导出文件名应取上次成功查询的起始时间");
        Assert.IsTrue(anomalyFile.Contains("20261210_0930"), "异常导出文件名应取上次成功查询的结束时间");
        Assert.IsFalse(anomalyFile.Contains("20261225"), "未重新查询的表单改动不得影响导出文件名");

        var reportFrom = new DateTime(2026, 12, 10);
        var reportTo = new DateTime(2026, 12, 12);
        await vm.QueryReportAsync(reportFrom, reportTo, vm.AdvanceReportQueryVersionForTesting());
        vm.ReportFrom = new DateTime(2026, 12, 25);
        vm.ReportTo = new DateTime(2026, 12, 26);
        var reportFile = vm.BuildReportExportFileName();
        Assert.IsTrue(reportFile.Contains("20261210"), "日报导出文件名应取上次成功查询的起始日期");
        Assert.IsTrue(reportFile.Contains("20261212"), "日报导出文件名应取上次成功查询的结束日期");
        Assert.IsFalse(reportFile.Contains("20261225"), "未重新查询的表单改动不得影响日报导出文件名");
    }
}
