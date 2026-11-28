using DiskIoStats.Config;
using DiskIoStats.ViewModels;

namespace DiskIoStats.Tests;

/// <summary>
/// P1 回顾倒计时 + 重置反馈状态机 回归测试。
/// 复用 MainViewModel 构造(historyBaseDirectory 隔离 SQLite)。
/// </summary>
[TestClass]
public sealed class ReviewCountdownAndResetFlashTests
{
    private static string CreateTempDir()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }

    [TestMethod]
    public void EnterHistoryReview_WhenAlreadyInReview_ExitsImmediately()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            // 直接设置进入回顾模式(不依赖历史数据加载)
            SetReviewMode(vm, true);
            Assert.IsTrue(vm.IsHistoryReviewMode);

            // 再次调用 EnterHistoryReview 应退出
            vm.EnterHistoryReviewCommand.Execute(null);

            Assert.IsFalse(vm.IsHistoryReviewMode, "回顾模式下再次点击应立即退出");
            Assert.AreEqual(0, vm.ReviewCountdownSeconds, "退出后倒计时归零");
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void TickReviewCountdown_DecrementsAndExitsAtZero()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            SetReviewMode(vm, true);
            vm.ReviewCountdownSeconds = 2;
            Assert.IsFalse(vm.IsReviewCountdownPaused);

            vm.TickReviewCountdown();
            Assert.AreEqual(1, vm.ReviewCountdownSeconds);
            Assert.IsTrue(vm.IsHistoryReviewMode);

            vm.TickReviewCountdown();
            Assert.AreEqual(0, vm.ReviewCountdownSeconds);
            Assert.IsFalse(vm.IsHistoryReviewMode, "倒计时归零应自动退出回顾");
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void TickReviewCountdown_PausedDoesNotDecrement()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            SetReviewMode(vm, true);
            vm.ReviewCountdownSeconds = 5;
            vm.IsReviewCountdownPaused = true;

            vm.TickReviewCountdown();
            Assert.AreEqual(5, vm.ReviewCountdownSeconds, "暂停时不应递减");
            Assert.IsTrue(vm.IsHistoryReviewMode);
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void TickReviewCountdown_NotInReview_DoesNothing()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            vm.ReviewCountdownSeconds = 5;
            vm.TickReviewCountdown();
            Assert.AreEqual(5, vm.ReviewCountdownSeconds, "非回顾模式不应递减");
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void ResetReviewCountdown_ResetsToAutoReturnSeconds()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            SetReviewMode(vm, true);
            vm.ReviewCountdownSeconds = 1;

            vm.ResetReviewCountdown();
            Assert.AreEqual(MainViewModel.ReviewAutoReturnSeconds, vm.ReviewCountdownSeconds);
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void Reset_SetsIsResetFlashTrueThenTextShowsReset()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            vm.ApplySettings(new AppSettings { CsvExportEnabled = false });

            // Reset 需要聚合器,通过 ApplySettings 已构造
            vm.ResetCommand.Execute(null);

            Assert.IsTrue(vm.IsResetFlash, "重置后应立即设 IsResetFlash=true");
            Assert.AreEqual("已重置", vm.ResetButtonText);
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    [TestMethod]
    public void ResetButtonText_DefaultIsReset()
    {
        var directory = CreateTempDir();
        try
        {
            using var vm = new MainViewModel(historyBaseDirectory: directory);
            Assert.AreEqual("重置", vm.ResetButtonText);
        }
        finally
        {
            CleanupDir(directory);
        }
    }

    /// <summary>通过反射设置 IsHistoryReviewMode(绕过历史数据加载,直接进入回顾态供倒计时测试)。</summary>
    private static void SetReviewMode(MainViewModel vm, bool value)
    {
        var prop = typeof(MainViewModel).GetProperty(nameof(MainViewModel.IsHistoryReviewMode));
        if (prop?.CanWrite == true)
        {
            prop.SetValue(vm, value);
        }
        else
        {
            // [ObservableProperty] 生成的属性是 public set,直接赋值
            vm.IsHistoryReviewMode = value;
        }
    }

    private static void CleanupDir(string directory)
    {
        try { Directory.Delete(directory, recursive: true); } catch { }
    }
}
