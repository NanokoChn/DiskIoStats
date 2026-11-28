using DiskIoStats.Config;

namespace DiskIoStats.Tests;

[TestClass]
public class AppSettingsDefaultsTests
{
    /// <summary>P1-22 回归:CSV 导出默认关闭,避免工具自身写盘。</summary>
    [TestMethod]
    public void CsvExportEnabled_DefaultsToFalse()
    {
        var settings = new AppSettings();
        Assert.IsFalse(settings.CsvExportEnabled, "CSV 导出应默认关闭");
    }

    /// <summary>SMART Phase 3 Task 5:磨损阈值默认 80/95,SMART 默认关闭。</summary>
    [TestMethod]
    public void SmartWearThresholds_DefaultTo80And95()
    {
        var settings = new AppSettings();
        Assert.AreEqual(80, settings.Smart.WearThresholdPercent, "磨损告警阈值默认应为 80");
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent, "磨损高危阈值默认应为 95");
        Assert.IsFalse(settings.Smart.Enabled, "SMART 默认应关闭");
    }
}
