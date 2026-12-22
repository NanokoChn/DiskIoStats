using DiskIoStats.Anomaly;
using DiskIoStats.Attribution.Core;
using DiskIoStats.Config;
using DiskIoStats.Stats;
using DiskIoStats.Views;

namespace DiskIoStats.Tests;

/// <summary>
/// P1 复审:恢复默认必须把所有字段完整覆盖为默认值,不得遗漏。
/// 旧实现手动逐字段复位,遗漏了采样周期/读写阈值/连续次数/CSV 大小与归档数/
/// 进程采样周期/CloseToTrayHintShown/归因子配置等,导致"部分默认"混合配置。
/// </summary>
[TestClass]
public sealed class SettingsRestoreDefaultsTests
{
    /// <summary>
    /// 用一组"非默认"值填充 AppSettings,调用 ApplyDefaultsTo 后,
    /// 逐字段断言等于 new AppSettings() 的默认值,确保无遗漏。
    /// </summary>
    [TestMethod]
    public void ApplyDefaultsTo_OverwritesEveryFieldToDefault()
    {
        // 构造一个所有字段都被改成"非默认"的配置
        var settings = new AppSettings
        {
            SampleIntervalSeconds = 30,
            ReadThresholdBytesPerSec = 999,
            WriteThresholdBytesPerSec = 888,
            ThresholdConsecutiveCount = 99,
            CsvExportEnabled = true,
            CsvDirectory = @"D:\some\path",
            CsvFlushInterval = 50,
            CsvMaxFileSizeBytes = 9999,
            CsvMaxArchiveCount = 99,
            ProcessSampleIntervalSeconds = 99,
            ProcessCollectionEnabled = false,
            StartWithWindows = true,
            MinimizeToTrayOnStartup = true,
            CloseToTrayEnabled = false,
            CloseToTrayHintShown = true,
            OnboardingCompleted = true,
            NotifyInStatusBar = false,
            NotifyByTrayBalloon = false,
            NotifyByWindowsToast = true,
            NotificationCooldownSeconds = 1,
            Theme = "Dark",
            CheckForUpdatesOnStartup = false,
            CheckGitHubUpdatesOnStartup = true,
            RankingFocus = RankingFocusMode.LastHour,
            MinuteRetentionDays = 14,
            ActualDiskAttribution = new ActualDiskAttributionSettings
            {
                Enabled = true,
                RetentionSeconds = 999,
                TopProcessesPerDrive = 999
            },
            // SMART 阈值/轮询配置也改成"非默认"值,验证恢复默认覆盖
            Smart = new SmartSettings
            {
                Enabled = true,
                WearThresholdPercent = 10,
                WearCriticalPercent = 20,
                PollIntervalSeconds = 1800
            }
        };
        settings.AnomalyRules.Enabled = false;
        settings.AnomalyRules.TimeSlotBaselineEnabled = true;
        settings.AnomalyRules.CautionThresholdEnabled = true;
        settings.AnomalyRules.BurstWriteBytes = 1;
        settings.AnomalyRules.SustainedHighWriteBytesPerSec = 1;
        settings.AnomalyRules.DiskRules.Add(new DiskAnomalyRuleSettings());
        settings.AnomalyRules.ApplicationRules.Add(new ApplicationAnomalyRuleSettings());
        settings.ProcessColumns.ShowPid = false;
        settings.ProcessColumnLayout = new ProcessColumnLayout();

        // 期望:ApplyDefaultsTo 后等于全新默认(含默认列布局)
        var expected = new AppSettings
        {
            ProcessColumnLayout = ProcessColumnLayout.CreateDefault(legacy: null)
        };

        SettingsWindow.ApplyDefaultsTo(settings);

        Assert.AreEqual(expected.SampleIntervalSeconds, settings.SampleIntervalSeconds, "SampleIntervalSeconds 未恢复默认");
        Assert.AreEqual(expected.ReadThresholdBytesPerSec, settings.ReadThresholdBytesPerSec, "ReadThresholdBytesPerSec 未恢复默认");
        Assert.AreEqual(expected.WriteThresholdBytesPerSec, settings.WriteThresholdBytesPerSec, "WriteThresholdBytesPerSec 未恢复默认");
        Assert.AreEqual(expected.ThresholdConsecutiveCount, settings.ThresholdConsecutiveCount, "ThresholdConsecutiveCount 未恢复默认");
        Assert.AreEqual(expected.CsvExportEnabled, settings.CsvExportEnabled, "CsvExportEnabled 未恢复默认");
        Assert.AreEqual(expected.CsvDirectory, settings.CsvDirectory, "CsvDirectory 未恢复默认");
        Assert.AreEqual(expected.CsvFlushInterval, settings.CsvFlushInterval, "CsvFlushInterval 未恢复默认");
        Assert.AreEqual(expected.CsvMaxFileSizeBytes, settings.CsvMaxFileSizeBytes, "CsvMaxFileSizeBytes 未恢复默认");
        Assert.AreEqual(expected.CsvMaxArchiveCount, settings.CsvMaxArchiveCount, "CsvMaxArchiveCount 未恢复默认");
        Assert.AreEqual(expected.ProcessSampleIntervalSeconds, settings.ProcessSampleIntervalSeconds, "ProcessSampleIntervalSeconds 未恢复默认");
        Assert.AreEqual(expected.ProcessCollectionEnabled, settings.ProcessCollectionEnabled, "ProcessCollectionEnabled 未恢复默认");
        Assert.AreEqual(expected.StartWithWindows, settings.StartWithWindows, "StartWithWindows 未恢复默认");
        Assert.AreEqual(expected.MinimizeToTrayOnStartup, settings.MinimizeToTrayOnStartup, "MinimizeToTrayOnStartup 未恢复默认");
        Assert.AreEqual(expected.CloseToTrayEnabled, settings.CloseToTrayEnabled, "CloseToTrayEnabled 未恢复默认");
        Assert.AreEqual(expected.CloseToTrayHintShown, settings.CloseToTrayHintShown, "CloseToTrayHintShown 未恢复默认");
        // P2:OnboardingCompleted 是状态标记而非偏好,恢复默认必须保留,否则老用户会再次被弹首启引导
        Assert.IsTrue(settings.OnboardingCompleted, "恢复默认不应重置 OnboardingCompleted(首启引导完成标记)");
        Assert.AreEqual(expected.NotifyInStatusBar, settings.NotifyInStatusBar, "NotifyInStatusBar 未恢复默认");
        Assert.AreEqual(expected.NotifyByTrayBalloon, settings.NotifyByTrayBalloon, "NotifyByTrayBalloon 未恢复默认");
        Assert.AreEqual(expected.NotifyByWindowsToast, settings.NotifyByWindowsToast, "NotifyByWindowsToast 未恢复默认");
        Assert.AreEqual(expected.NotificationCooldownSeconds, settings.NotificationCooldownSeconds, "NotificationCooldownSeconds 未恢复默认");
        Assert.AreEqual(expected.RankingFocus, settings.RankingFocus, "RankingFocus 未恢复默认");
        Assert.AreEqual(expected.MinuteRetentionDays, settings.MinuteRetentionDays, "MinuteRetentionDays 未恢复默认");
        Assert.IsFalse(settings.AnomalyRules.TimeSlotBaselineEnabled, "TimeSlotBaselineEnabled 未恢复默认");
        Assert.IsFalse(settings.AnomalyRules.CautionThresholdEnabled, "CautionThresholdEnabled 未恢复默认");
        Assert.AreEqual(expected.Theme, settings.Theme, "Theme 未恢复默认");
        Assert.IsTrue(settings.CheckForUpdatesOnStartup, "CheckForUpdatesOnStartup 未恢复默认");
        Assert.IsFalse(settings.CheckGitHubUpdatesOnStartup, "CheckGitHubUpdatesOnStartup 未恢复默认(false)");

        // 归因子配置:Enabled/RetentionSeconds/TopProcessesPerDrive 全部恢复默认
        Assert.AreEqual(expected.ActualDiskAttribution.Enabled, settings.ActualDiskAttribution.Enabled, "Attribution.Enabled 未恢复默认");
        Assert.AreEqual(expected.ActualDiskAttribution.RetentionSeconds, settings.ActualDiskAttribution.RetentionSeconds, "Attribution.RetentionSeconds 未恢复默认");
        Assert.AreEqual(expected.ActualDiskAttribution.TopProcessesPerDrive, settings.ActualDiskAttribution.TopProcessesPerDrive, "Attribution.TopProcessesPerDrive 未恢复默认");

        // SMART 配置:Enabled/磨损阈值/轮询间隔全部恢复默认(阈值默认 80/95)
        Assert.AreEqual(expected.Smart.Enabled, settings.Smart.Enabled, "Smart.Enabled 未恢复默认");
        Assert.AreEqual(expected.Smart.WearThresholdPercent, settings.Smart.WearThresholdPercent, "WearThresholdPercent 未恢复默认(应为 80)");
        Assert.AreEqual(expected.Smart.WearCriticalPercent, settings.Smart.WearCriticalPercent, "WearCriticalPercent 未恢复默认(应为 95)");
        Assert.AreEqual(expected.Smart.PollIntervalSeconds, settings.Smart.PollIntervalSeconds, "PollIntervalSeconds 未恢复默认");
        Assert.AreEqual(80, settings.Smart.WearThresholdPercent, "恢复默认后磨损告警阈值应为 80");
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent, "恢复默认后磨损高危阈值应为 95");

        // 异常规则:磁盘/应用专属规则被清空,全局阈值恢复默认
        Assert.AreEqual(0, settings.AnomalyRules.DiskRules.Count, "DiskRules 未清空");
        Assert.AreEqual(0, settings.AnomalyRules.ApplicationRules.Count, "ApplicationRules 未清空");
        Assert.AreEqual(expected.AnomalyRules.Enabled, settings.AnomalyRules.Enabled, "AnomalyRules.Enabled 未恢复默认");
        Assert.AreEqual(expected.AnomalyRules.BurstWriteBytes, settings.AnomalyRules.BurstWriteBytes, "BurstWriteBytes 未恢复默认");
        Assert.AreEqual(expected.AnomalyRules.SustainedHighWriteBytesPerSec, settings.AnomalyRules.SustainedHighWriteBytesPerSec, "SustainedHighWriteBytesPerSec 未恢复默认");

        // 列布局恢复为默认(非空、含全部默认列、默认顺序)
        Assert.IsNotNull(settings.ProcessColumnLayout);
        Assert.AreEqual(ProcessColumnKeys.DefaultOrder.Length, settings.ProcessColumnLayout!.Entries.Count);
        for (int i = 0; i < ProcessColumnKeys.DefaultOrder.Length; i++)
        {
            Assert.AreEqual(ProcessColumnKeys.DefaultOrder[i], settings.ProcessColumnLayout.Entries[i].Key, $"列顺序第 {i} 项未恢复默认");
        }
    }
}
