using System.IO;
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

        var sorted = MainViewModel.SortDisksForOverview(disks, "默认顺序");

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

        var sorted = MainViewModel.SortDisksForOverview(disks, "写入优先");

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
    }

    [TestMethod]
    public void SortDisksForOverview_WriteSpeedLabelSortsByWriteSpeed()
    {
        var disks = new[]
        {
            CreateDisk("C:", readBytesPerSec: 1000, writeBytesPerSec: 100),
            CreateDisk("D:", readBytesPerSec: 100, writeBytesPerSec: 900)
        };

        var sorted = MainViewModel.SortDisksForOverview(disks, "写入速度");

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

        var sorted = MainViewModel.SortDisksForOverview(disks, "读取优先");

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

        var sorted = MainViewModel.SortDisksForOverview(disks, "总速度");

        Assert.AreEqual("D:", sorted[0].DiskId);
        Assert.AreEqual("C:", sorted[1].DiskId);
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
