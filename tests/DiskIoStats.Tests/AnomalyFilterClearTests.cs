using DiskIoStats.ViewModels;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

[TestClass]
public class AnomalyFilterClearTests
{
    /// <summary>P0-3 回归:ClearAnomalyFilters 应一并清除磁盘筛选。</summary>
    [TestMethod]
    public void ClearAnomalyFilters_AlsoClearsDiskFilter()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithAnomalyOnDisk("C:", out _);
        vm.AnomalyDiskFilter = "C:";
        vm.AnomalyTypeFilter = "严重";
        vm.AnomalySearchText = "foo";

        vm.ClearAnomalyFiltersCommand.Execute(null);

        Assert.AreEqual("全部", vm.AnomalyDiskFilter, "清除筛选应把磁盘筛选复位为'全部'(WP7-R2:不再用 null,否则下拉显示空白)");
        Assert.AreEqual("全部", vm.AnomalyTypeFilter);
        Assert.AreEqual(string.Empty, vm.AnomalySearchText);
    }

    /// <summary>P1-11 回归:磁盘筛选 ComboBox 选中"全部"应等价清除筛选。</summary>
    [TestMethod]
    public void AnomalyDiskFilter_SelectAll_ClearsFilter()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithAnomalyOnDisk("C:", out _);
        // Manually add disk to Disks collection since harness doesn't
        vm.Disks.Add(new DiskViewModel("C:"));
        vm.AnomalyDiskFilter = "C:";
        Assert.IsNotNull(vm.AnomalyDiskFilter);

        vm.AnomalyDiskFilter = "全部"; // ComboBox 选"全部"

        Assert.AreEqual("全部", vm.AnomalyDiskFilter, "选'全部'应保留选中项(下拉不显空白)且等价不过滤");
        // 不过滤:磁盘 C: 的事件仍可见
        Assert.IsTrue(vm.FilteredAnomalyEvents.Count() > 0);
    }

    /// <summary>P1-11 回归:AnomalyDiskFilterOptions 应含"全部"且含当前磁盘。</summary>
    [TestMethod]
    public void AnomalyDiskFilterOptions_ContainsAllAndDrives()
    {
        var vm = AnomalyTestHarness.CreateMainViewModelWithAnomalyOnDisk("C:", out _);
        // Manually add disk to Disks collection since harness doesn't
        vm.Disks.Add(new DiskViewModel("C:"));
        // Since Disks is ObservableCollection, OnDisksChanged should trigger RefreshAnomalyDiskFilterOptions
        Assert.IsTrue(vm.AnomalyDiskFilterOptions.Contains("全部"), "AnomalyDiskFilterOptions 应包含'全部'");
        Assert.IsTrue(vm.AnomalyDiskFilterOptions.Contains("C:"), "AnomalyDiskFilterOptions 应包含'C:'");
    }
}
