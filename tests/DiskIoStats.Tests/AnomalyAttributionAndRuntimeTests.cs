using DiskIoStats.Anomaly;
using DiskIoStats.Models;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// 覆盖本轮修复:应用运行时间透传(诉求4)与异常嫌疑归因排序(诉求3)。
/// </summary>
[TestClass]
public sealed class AnomalyAttributionAndRuntimeTests
{
    [TestMethod]
    public void UpdateProcesses_PropagatesStartTimeToRunningDurationText()
    {
        // 主实例的 StartTime 应透传到侧栏 RunningDurationText(非 N/A)。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 9, 12, 0, 0);
        var startTime = DateTime.Now.AddHours(-2).AddMinutes(-15);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("app", 10, @"C:\Tools\app.exe", 1000, 2000, 100, 200, now, startTime)
        });

        Assert.AreEqual(1, viewModel.Processes.Count);
        Assert.AreEqual(startTime, viewModel.Processes[0].StartTime);
        // 运行时长文本应包含 "2h" 且非 N/A
        StringAssert.Contains(viewModel.Processes[0].RunningDurationText, "2h");
        Assert.AreNotEqual("N/A", viewModel.Processes[0].RunningDurationText);
    }

    [TestMethod]
    public void UpdateProcesses_NullStartTimeShowsNaForRunningDuration()
    {
        // 无法获取 StartTime(系统进程)时显示 N/A。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 9, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("app", 10, @"C:\Tools\app.exe", 1000, 2000, 100, 200, now, null)
        });

        Assert.AreEqual(1, viewModel.Processes.Count);
        Assert.IsNull(viewModel.Processes[0].StartTime);
        Assert.AreEqual("N/A", viewModel.Processes[0].RunningDurationText);
    }

    [TestMethod]
    public void UpdateProcesses_AggregatesStartTimeFromPrimaryInstance()
    {
        // 多实例同名进程:取主实例(总速度最高)的 StartTime。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 9, 12, 0, 0);
        var primaryStart = DateTime.Now.AddHours(-1);
        var otherStart = DateTime.Now.AddMinutes(-5);

        viewModel.UpdateProcesses(new[]
        {
            // primaryStart 实例总速度更高(300+400=700),应被选为主实例
            new ProcessIoSample("app", 10, @"C:\Tools\app.exe", 1000, 2000, 300, 400, now, primaryStart),
            new ProcessIoSample("app", 11, @"C:\Tools\app.exe", 3000, 4000, 10, 20, now, otherStart)
        });

        Assert.AreEqual(1, viewModel.Processes.Count);
        Assert.AreEqual(primaryStart, viewModel.Processes[0].StartTime);
    }

    [TestMethod]
    public void GetSuspectedApplications_ReturnsTopByWriteSpeedDescending()
    {
        // 异常嫌疑归因(诉求3):写入方向应按写入速度降序取 Top5,
        // 确保概览"疑似应用"显示的是真正高 IO 的应用而非任意顺序。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 9, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("slow", 10, @"C:\Tools\slow.exe", 1000, 2000, 10, 10, now),
            new ProcessIoSample("fast", 20, @"C:\Tools\fast.exe", 1000, 2000, 500, 800, now),
            new ProcessIoSample("mid", 30, @"C:\Tools\mid.exe", 1000, 2000, 100, 200, now)
        });

        var suspects = viewModel.GetSuspectedApplications(AnomalyDirection.Write);

        Assert.AreEqual(3, suspects.Count);
        Assert.AreEqual("fast", suspects[0].ProcessName);   // 800 写入最高
        Assert.AreEqual("mid", suspects[1].ProcessName);    // 200
        Assert.AreEqual("slow", suspects[2].ProcessName);   // 10
    }

    [TestMethod]
    public void GetSuspectedApplications_FiltersZeroSpeedAndLimitsToFive()
    {
        // 无 IO 的应用不应出现在嫌疑榜,且最多 5 个。
        var viewModel = new ProcessListViewModel();
        var now = new DateTime(2026, 7, 9, 12, 0, 0);

        viewModel.UpdateProcesses(new[]
        {
            new ProcessIoSample("a1", 1, @"C:\a1.exe", 0, 0, 0, 100, now),
            new ProcessIoSample("a2", 2, @"C:\a2.exe", 0, 0, 0, 90, now),
            new ProcessIoSample("a3", 3, @"C:\a3.exe", 0, 0, 0, 80, now),
            new ProcessIoSample("a4", 4, @"C:\a4.exe", 0, 0, 0, 70, now),
            new ProcessIoSample("a5", 5, @"C:\a5.exe", 0, 0, 0, 60, now),
            new ProcessIoSample("a6", 6, @"C:\a6.exe", 0, 0, 0, 50, now),
            new ProcessIoSample("idle", 7, @"C:\idle.exe", 0, 0, 0, 0, now) // 0 速度应被过滤
        });

        var suspects = viewModel.GetSuspectedApplications(AnomalyDirection.Write);

        Assert.AreEqual(5, suspects.Count);
        Assert.IsFalse(suspects.Any(s => s.ProcessName == "idle"));
    }

    /// <summary>P0-2 回归:磁盘筛选 DiskId 大小写/空白差异不应导致筛选失败。</summary>
    [TestMethod]
    public void AnomalyDiskFilter_DiskIdComparison_IsTrimAndCaseInsensitive()
    {
        var viewModel = AnomalyTestHarness.CreateMainViewModelWithAnomalyOnDisk("C:", out _);

        // Act:用带空白与不同大小写的筛选值
        viewModel.AnomalyDiskFilter = "  c:  ";

        // Assert:仍能筛出 C: 盘的事件
        var filtered = viewModel.FilteredAnomalyEvents.ToList();
        Assert.IsTrue(filtered.Count > 0, "DiskId 比较应 trim 且忽略大小写");
        Assert.IsTrue(filtered.All(e => string.Equals(e.DiskId?.Trim(), "C:", StringComparison.OrdinalIgnoreCase)));
    }
}
