using DiskIoStats.History;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART Phase 2 Task 7:应用×盘热力图。
/// - BuildAppDiskHeatmap 纯函数:Top-N 应用行 × 实际盘列、覆盖内补零/覆盖外不补、
///   空数据空态、盘规范化合并、行模型 Ratio/HasData;
/// - VM 查询流(真实 HistoryStore):Top-N 应用全部盘行进入矩阵、无数据空态标志、点击明细。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class SmartPhase2HeatmapTests
{
    private string _tempDir = string.Empty;
    private HistoryStore? _store;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Heatmap_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { _store?.Dispose(); } catch { }
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 文件锁定等 */ }
    }

    private HistoryViewModel CreateVm()
    {
        _store?.Dispose();
        _store = new HistoryStore(_tempDir);
        var vm = new HistoryViewModel(_store, action => action());
        vm.AutoQueryEnabled = false;
        return vm;
    }

    // ============== BuildAppDiskHeatmap:矩阵装配(纯函数) ==============

    [TestMethod]
    public void BuildAppDiskHeatmap_RowsByAppTotalDesc_CellsPerActualDisk()
    {
        var rows = new[]
        {
            new AppDiskShare { AppName = "Alpha", DiskId = "C:", TotalBytes = 1000 },
            new AppDiskShare { AppName = "Alpha", DiskId = "D:", TotalBytes = 2000 },
            new AppDiskShare { AppName = "Beta", DiskId = "C:", TotalBytes = 500 },
            new AppDiskShare { AppName = "Gamma", DiskId = "D:", TotalBytes = 300 },
        };
        var (matrix, labels, status) = HistoryViewModel.BuildAppDiskHeatmap(rows);

        Assert.IsNull(status, "有数据不显示空态");
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, labels.ToList(), "列 = 实际返回行涉及的规范化盘");
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" }, matrix.Select(r => r.AppName).ToList(),
            "行 = 按应用总量降序(Alpha=3000 > Beta=500 > Gamma=300)");
        Assert.AreEqual(2, matrix[0].Cells.Count, "每行每盘一列");
        Assert.AreEqual(3000, matrix[0].Cells.Sum(c => c.TotalBytes), "应用全部盘行完整进入矩阵");
    }

    [TestMethod]
    public void BuildAppDiskHeatmap_WithinCoverage_MissingCombosFilledWithZero()
    {
        // 覆盖范围 = 返回应用 × 实际盘列表:Alpha 只在 C: 有行 → D: 单元格补 0(HasData=true)
        var rows = new[]
        {
            new AppDiskShare { AppName = "Alpha", DiskId = "C:", TotalBytes = 600 },
            new AppDiskShare { AppName = "Beta", DiskId = "C:", TotalBytes = 300 },
            new AppDiskShare { AppName = "Beta", DiskId = "D:", TotalBytes = 100 },
        };
        var (matrix, labels, status) = HistoryViewModel.BuildAppDiskHeatmap(rows);

        Assert.IsNull(status);
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, labels.ToList());

        var alpha = matrix.Single(r => r.AppName == "Alpha");
        Assert.AreEqual(600, alpha.Cells[0].TotalBytes);
        Assert.AreEqual(0, alpha.Cells[1].TotalBytes, "覆盖内缺失组合(Alpha×D:)补 0");
        Assert.IsTrue(alpha.Cells[1].HasData, "覆盖内补零单元格 HasData=true(显示色阶低端,非空态)");
        Assert.AreEqual(0.0, alpha.Cells[1].Ratio);
        Assert.AreEqual(1.0, alpha.Cells[0].Ratio, "最大单元格(600) → 色阶高端");

        var beta = matrix.Single(r => r.AppName == "Beta");
        Assert.AreEqual(300.0 / 600.0, beta.Cells[0].Ratio, 1e-9);
        Assert.AreEqual(100.0 / 600.0, beta.Cells[1].Ratio, 1e-9);
    }

    [TestMethod]
    public void BuildAppDiskHeatmap_OutsideCoverage_NotFilledAsZero()
    {
        // 范围外:非 Top-N 应用与无返回行的盘根本不进入矩阵,不得补 0 成行/列
        var rows = new[]
        {
            new AppDiskShare { AppName = "Alpha", DiskId = "C:", TotalBytes = 100 },
            new AppDiskShare { AppName = "Beta", DiskId = "C:", TotalBytes = 200 },
        };
        var (matrix, labels, status) = HistoryViewModel.BuildAppDiskHeatmap(rows);

        Assert.IsNull(status);
        Assert.AreEqual(2, matrix.Count, "只有返回应用成为行");
        Assert.IsTrue(matrix.All(r => r.AppName != "Gamma"), "未返回的应用不补成 0 行");
        CollectionAssert.AreEqual(new[] { "C:" }, labels.ToList(), "无返回行的盘(E:)不补成 0 列");
        Assert.IsTrue(matrix.All(r => r.Cells.Count == 1), "列数 = 实际返回盘数");
    }

    [TestMethod]
    public void BuildAppDiskHeatmap_EmptyOrAllZero_ReturnsEmptyState()
    {
        var (r0, l0, s0) = HistoryViewModel.BuildAppDiskHeatmap(null!);
        Assert.AreEqual(0, r0.Count);
        Assert.AreEqual(0, l0.Count);
        Assert.IsNotNull(s0, "空输入 → 空态文案,不画全零网格");
        Assert.IsTrue(s0!.Contains("高级精准定位") && s0.Contains("文件读写"), $"实际: {s0}");

        var (r1, l1, s1) = HistoryViewModel.BuildAppDiskHeatmap(Array.Empty<AppDiskShare>());
        Assert.AreEqual(0, r1.Count);
        Assert.AreEqual(0, l1.Count);
        Assert.IsNotNull(s1);

        var (r2, l2, s2) = HistoryViewModel.BuildAppDiskHeatmap(new[]
        {
            new AppDiskShare { AppName = "A", DiskId = "C:", TotalBytes = 0 },
        });
        Assert.AreEqual(0, r2.Count, "全 0 → 空态,不显示全零网格");
        Assert.AreEqual(1, l2.Count, "盘列仍反映实际返回行(由空态控制 UI,而非隐藏列)");
        Assert.IsNotNull(s2);
    }

    [TestMethod]
    public void BuildAppDiskHeatmap_NormalizesDiskVariants_AndDedupesColumns()
    {
        var rows = new[]
        {
            new AppDiskShare { AppName = "A", DiskId = "C:\\", TotalBytes = 100 },
            new AppDiskShare { AppName = "A", DiskId = "c:", TotalBytes = 200 },
            new AppDiskShare { AppName = "B", DiskId = "D:", TotalBytes = 50 },
        };
        var (matrix, labels, _) = HistoryViewModel.BuildAppDiskHeatmap(rows);
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, labels.ToList(), "C:\\ 与 c: 视为同一盘列");
        var a = matrix.Single(r => r.AppName == "A");
        Assert.AreEqual(300, a.Cells[0].TotalBytes, "同盘不同拼写合并为 300");
        Assert.AreEqual(0, a.Cells[1].TotalBytes);
        Assert.AreEqual(1.0, a.Cells[0].Ratio, "最大单元格 300 → 色阶高端");
    }

    // ============== 行模型:Ratio / HasData ==============

    [TestMethod]
    public void AppDiskHeatCell_RatioAndHasData_Contract()
    {
        var cell = new AppDiskHeatCell("Alpha", "C:", 1234, 0.5, true);
        Assert.AreEqual("Alpha", cell.AppName);
        Assert.AreEqual("C:", cell.DiskId);
        Assert.AreEqual(1234, cell.TotalBytes);
        Assert.AreEqual(0.5, cell.Ratio);
        Assert.IsTrue(cell.HasData);
        Assert.IsTrue(cell.DetailText.Contains("Alpha") && cell.DetailText.Contains("C:"), $"明细含应用与盘,实际: {cell.DetailText}");
        Assert.IsTrue(cell.DetailText.Contains("1.21 KB"), $"明细含格式化字节,实际: {cell.DetailText}");
        Assert.AreEqual(cell.Tooltip, cell.DetailText, "tooltip 复用明细文案");

        var noData = new AppDiskHeatCell("Alpha", "E:", 0, 0, false);
        Assert.IsFalse(noData.HasData);
        Assert.AreEqual(0.0, noData.Ratio);
        Assert.IsTrue(noData.DetailText.Contains("无此范围数据"), $"实际: {noData.DetailText}");

        var row = new AppDiskHeatmapRow("Alpha", new List<AppDiskHeatCell> { cell });
        Assert.AreEqual("Alpha", row.AppName);
        Assert.AreEqual(1, row.Cells.Count);
    }

    // ============== VM:真实 HistoryStore 查询流 ==============

    private static void WriteAppDisk(HistoryStore store, string app, string disk, long bytes, DateTime minute)
    {
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat
            {
                SessionId = 1, AppName = app, DiskId = disk, MinuteStart = minute,
                ReadBytes = bytes / 2, WriteBytes = bytes - bytes / 2, SampleCount = 1
            }
        });
    }

    [TestMethod]
    public async Task QueryAppDiskHeatmapAsync_EndToEnd_TopNAppsWithAllDisks()
    {
        var vm = CreateVm();
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        WriteAppDisk(_store!, "Alpha", "C:", 1000, minute);
        WriteAppDisk(_store!, "Alpha", "D:", 2000, minute);
        WriteAppDisk(_store!, "Beta", "C:", 300, minute);
        WriteAppDisk(_store!, "Gamma", "D:", 100, minute);

        await vm.QueryAppDiskHeatmapAsync(minute.AddMinutes(-1), minute.AddMinutes(1), topN: 10);

        Assert.IsTrue(vm.HasAppDiskHeatmap, "有 app_disk 行应显示热力图");
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, vm.AppDiskHeatmapDiskLabels.ToList());
        CollectionAssert.AreEqual(new[] { "Alpha", "Beta", "Gamma" },
            vm.AppDiskHeatmapRows.Select(r => r.AppName).ToList(), "行按应用总量降序");
        var alpha = vm.AppDiskHeatmapRows[0];
        Assert.AreEqual(2, alpha.Cells.Count, "Top-1 应用全部盘行进入矩阵");
        Assert.AreEqual(3000, alpha.Cells.Sum(c => c.TotalBytes), "Alpha 两盘总量完整保留");
        Assert.IsTrue(alpha.Cells[1].HasData && alpha.Cells[1].TotalBytes == 2000);
        Assert.IsTrue(vm.HasAppDiskHeatmapStatus);
        Assert.IsTrue(vm.AppDiskHeatmapStatusText.Contains("只显示读写量最大的 10 个应用"),
            $"有数据时说明展示范围,实际: {vm.AppDiskHeatmapStatusText}");
    }

    [TestMethod]
    public async Task QueryAppDiskHeatmapAsync_NoData_SetsEmptyState()
    {
        var vm = CreateVm();
        var from = new DateTime(2026, 8, 8, 10, 0, 0);
        await vm.QueryAppDiskHeatmapAsync(from, from.AddHours(1), topN: 10);

        Assert.IsFalse(vm.HasAppDiskHeatmap, "无 app_disk 行 → 空态标志");
        Assert.AreEqual(0, vm.AppDiskHeatmapRows.Count, "不显示全零网格");
        Assert.AreEqual(0, vm.AppDiskHeatmapDiskLabels.Count);
        Assert.IsTrue(vm.HasAppDiskHeatmapStatus);
        Assert.IsTrue(vm.AppDiskHeatmapStatusText.Contains("高级精准定位") && vm.AppDiskHeatmapStatusText.Contains("文件读写"),
            $"空态文案应说明如何产生数据,实际: {vm.AppDiskHeatmapStatusText}");
    }

    [TestMethod]
    public async Task QueryAppDiskHeatmapAsync_SelectionDetail_AndClear()
    {
        var vm = CreateVm();
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        WriteAppDisk(_store!, "Alpha", "C:", 600, minute);
        await vm.QueryAppDiskHeatmapAsync(minute.AddMinutes(-1), minute.AddMinutes(1), topN: 10);

        var cell = vm.AppDiskHeatmapRows[0].Cells[0];
        vm.SelectAppDiskHeatCell(cell);
        Assert.IsTrue(vm.HasSelectedAppDiskHeatCell);
        Assert.AreSame(cell, vm.SelectedAppDiskHeatCell);
        Assert.IsTrue(vm.SelectedAppDiskHeatCell!.DetailText.Contains("Alpha"), $"明细含应用名,实际: {vm.SelectedAppDiskHeatCell.DetailText}");
        Assert.IsTrue(vm.SelectedAppDiskHeatCell.DetailText.Contains("C:"), $"明细含盘,实际: {vm.SelectedAppDiskHeatCell.DetailText}");

        vm.ClearSelectedAppDiskHeatCell();
        Assert.IsNull(vm.SelectedAppDiskHeatCell);
        Assert.IsFalse(vm.HasSelectedAppDiskHeatCell);
    }
}
