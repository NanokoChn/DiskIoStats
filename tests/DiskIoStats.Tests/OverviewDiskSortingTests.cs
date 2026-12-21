using System.IO;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class OverviewDiskSortingTests
{
    [TestMethod]
    public void SortDisksForOverview_DefaultSortsByDiskId()
    {
        var disks = new[]
        {
            CreateDisk("D:", readBytesPerSec: 500, writeBytesPerSec: 100),
            CreateDisk("C:", readBytesPerSec: 100, writeBytesPerSec: 500)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, OverviewDiskSortModes.Default);

        Assert.AreEqual("C:", sorted[0].DiskId);
        Assert.AreEqual("D:", sorted[1].DiskId);
    }

    [TestMethod]
    public void SortDisksForOverview_WriteFirstSortsByWriteSpeed()
    {
        var disks = new[]
        {
            CreateDisk("C:", readBytesPerSec: 1000, writeBytesPerSec: 100),
            CreateDisk("D:", readBytesPerSec: 100, writeBytesPerSec: 900)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, OverviewDiskSortModes.WriteFirst);

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
    }

    /// <summary>历史标签"写入速度"与"写入优先"同义,保留为独立稳定 Key 以兼容既有选择值。</summary>
    [TestMethod]
    public void SortDisksForOverview_WriteSpeedKeySortsByWriteSpeed()
    {
        var disks = new[]
        {
            CreateDisk("C:", readBytesPerSec: 1000, writeBytesPerSec: 100),
            CreateDisk("D:", readBytesPerSec: 100, writeBytesPerSec: 900)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, OverviewDiskSortModes.WriteSpeed);

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
    }

    [TestMethod]
    public void SortDisksForOverview_ReadFirstSortsByReadSpeed()
    {
        var disks = new[]
        {
            CreateDisk("C:", readBytesPerSec: 100, writeBytesPerSec: 1000),
            CreateDisk("D:", readBytesPerSec: 900, writeBytesPerSec: 100)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, OverviewDiskSortModes.ReadFirst);

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
    }

    [TestMethod]
    public void SortDisksForOverview_TotalSpeedSortsByTotalSpeed()
    {
        var disks = new[]
        {
            CreateDisk("C:", readBytesPerSec: 100, writeBytesPerSec: 100),
            CreateDisk("D:", readBytesPerSec: 150, writeBytesPerSec: 200)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, OverviewDiskSortModes.TotalSpeed);

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
    }

    /// <summary>排序键必须是稳定 ASCII Key:展示文案变化不得影响排序分支。</summary>
    [TestMethod]
    public void OverviewDiskSortModes_ExposeStableKeysWithChineseLabels()
    {
        CollectionAssert.AreEquivalent(
            new[]
            {
                OverviewDiskSortModes.Default,
                OverviewDiskSortModes.WriteFirst,
                OverviewDiskSortModes.WriteSpeed,
                OverviewDiskSortModes.ReadFirst,
                OverviewDiskSortModes.ReadSpeed,
                OverviewDiskSortModes.TotalSpeed
            },
            OverviewDiskSortModes.Options.Select(o => o.Key).ToArray());

        Assert.IsTrue(OverviewDiskSortModes.Options.All(o => o.Key.All(char.IsAscii)),
            "排序 Key 必须是 ASCII,不得用展示文案当逻辑键");
        Assert.AreEqual("写入优先", OverviewDiskSortModes.Options.Single(o => o.Key == OverviewDiskSortModes.WriteFirst).Label);
        Assert.AreEqual("总速度", OverviewDiskSortModes.Options.Single(o => o.Key == OverviewDiskSortModes.TotalSpeed).Label);
    }

    /// <summary>视图模式键同样必须是稳定 ASCII Key。</summary>
    [TestMethod]
    public void OverviewDiskViewModes_ExposeStableKeysWithChineseLabels()
    {
        CollectionAssert.AreEquivalent(
            new[] { OverviewDiskViewModes.Cards, OverviewDiskViewModes.Compact },
            OverviewDiskViewModes.Options.Select(o => o.Key).ToArray());

        Assert.IsTrue(OverviewDiskViewModes.Options.All(o => o.Key.All(char.IsAscii)),
            "视图模式 Key 必须是 ASCII,不得用展示文案当逻辑键");
    }

    [TestMethod]
    public void OpenSettingsTabCommand_RaisesRequestedTabIndex()
    {
        // MainViewModel 构造时会创建 HistoryStore(打开 history.db)。
        // 单元测试不应依赖真实数据库,通过构造函数注入临时目录隔离 SQLite 文件。
        // (Environment.SetEnvironmentVariable("APPDATA", ...) 无效,因为 GetFolderPath 使用缓存值。)
        var tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Test_" + Guid.NewGuid().ToString("N"));
        try
        {
            using var viewModel = new MainViewModel(historyBaseDirectory: tempDir);
            int? requestedTab = null;
            viewModel.SettingsTabRequested += (_, index) => requestedTab = index;

            viewModel.OpenSettingsTabCommand.Execute("4");

            Assert.AreEqual(4, requestedTab);
        }
        finally
        {
            try { Directory.Delete(tempDir, recursive: true); } catch { }
        }
    }

    private static DiskViewModel CreateDisk(string diskId, long readBytesPerSec, long writeBytesPerSec)
    {
        var disk = new DiskViewModel(diskId);
        disk.UpdateSpeed(readBytesPerSec, writeBytesPerSec);
        return disk;
    }
}
