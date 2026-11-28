using DiskIoStats.Anomaly;
using DiskIoStats.Config;

namespace DiskIoStats.Tests;

/// <summary>
/// F-09:SettingsStore.NormalizeAnomalyRules 加载兜底。
/// 手改/损坏的 settings.json 中非正阈值会导致 Burst 判定永久成立且恢复分支
/// (要求阈值 > 0)永不执行,加载时统一回退默认值。
/// </summary>
[TestClass]
public sealed class SettingsAnomalyRulesNormalizationTests
{
    [TestMethod]
    public void NormalizeAnomalyRules_ValidValues_Preserved()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                BurstWriteBytes = 1024,
                BurstWindowMinutes = 5,
                RetentionMode = "Count",
                RetentionDays = 60,
                RetentionCount = 500
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        Assert.AreEqual(1024, settings.AnomalyRules.BurstWriteBytes, "合法阈值应保留");
        Assert.AreEqual(5, settings.AnomalyRules.BurstWindowMinutes);
        Assert.AreEqual("Count", settings.AnomalyRules.RetentionMode);
        Assert.AreEqual(60, settings.AnomalyRules.RetentionDays);
        Assert.AreEqual(500, settings.AnomalyRules.RetentionCount);
    }

    [TestMethod]
    public void NormalizeAnomalyRules_NonPositiveThresholds_FallbackToDefaults()
    {
        var defaults = new AnomalyRuleSettings();
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                BurstWriteBytes = 0,
                BurstReadBytes = -1,
                BurstWindowMinutes = 0,
                SustainedHighWriteBytesPerSec = -100,
                SustainedHighMinutes = -5,
                LowSustainedWriteBytesPerSec = 0,
                LowSustainedMinutes = 0
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        var rules = settings.AnomalyRules;
        Assert.AreEqual(defaults.BurstWriteBytes, rules.BurstWriteBytes, "0 阈值应回退默认(否则 Burst 永久触发且永不恢复)");
        Assert.AreEqual(defaults.BurstReadBytes, rules.BurstReadBytes, "负阈值应回退默认");
        Assert.AreEqual(defaults.BurstWindowMinutes, rules.BurstWindowMinutes, "非正窗口应回退默认");
        Assert.AreEqual(defaults.SustainedHighWriteBytesPerSec, rules.SustainedHighWriteBytesPerSec);
        Assert.AreEqual(defaults.SustainedHighMinutes, rules.SustainedHighMinutes);
        Assert.AreEqual(defaults.LowSustainedWriteBytesPerSec, rules.LowSustainedWriteBytesPerSec);
        Assert.AreEqual(defaults.LowSustainedMinutes, rules.LowSustainedMinutes);
    }

    [TestMethod]
    public void NormalizeAnomalyRules_InvalidRetention_FallbackToDefaults()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                RetentionMode = "Forever",
                RetentionDays = -30,
                RetentionCount = 0
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        Assert.AreEqual("Days", settings.AnomalyRules.RetentionMode, "未知保留模式应回退 Days");
        Assert.AreEqual(30, settings.AnomalyRules.RetentionDays, "非正保留天数应回退 30");
        Assert.AreEqual(1000, settings.AnomalyRules.RetentionCount, "非正保留条数应回退 1000");
    }

    [TestMethod]
    public void NormalizeAnomalyRules_DiskAndApplicationRules_Normalized()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                DiskRules = new List<DiskAnomalyRuleSettings>
                {
                    new() { DiskId = "C:", SustainedHighWriteBytesPerSec = 0, SustainedHighMinutes = -1 }
                },
                ApplicationRules = new List<ApplicationAnomalyRuleSettings>
                {
                    new() { ProcessName = "backup", SustainedMinutes = 0 }
                }
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        var disk = settings.AnomalyRules.DiskRules[0];
        Assert.AreEqual(new DiskAnomalyRuleSettings().SustainedHighWriteBytesPerSec, disk.SustainedHighWriteBytesPerSec);
        Assert.AreEqual(new DiskAnomalyRuleSettings().SustainedHighMinutes, disk.SustainedHighMinutes);
        Assert.AreEqual(new ApplicationAnomalyRuleSettings().SustainedMinutes,
            settings.AnomalyRules.ApplicationRules[0].SustainedMinutes);
    }

    [TestMethod]
    public void NormalizeAnomalyRules_NullRules_CreatesDefaults()
    {
        var settings = new AppSettings { AnomalyRules = null! };

        SettingsStore.NormalizeAnomalyRules(settings);

        Assert.IsNotNull(settings.AnomalyRules, "AnomalyRules 为 null 时应创建默认配置");
        Assert.IsNotNull(settings.AnomalyRules.DiskRules);
        Assert.IsNotNull(settings.AnomalyRules.ApplicationRules);
    }

    [TestMethod]
    public void LoadFromPath_HandEditedZeroThresholds_NormalizedOnLoad()
    {
        // 端到端:写入含 0 阈值的 settings.json,LoadFromPath 应返回归一化后的默认值
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_AnomalyNorm_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, """
                { "AnomalyRules": { "BurstWriteBytes": 0, "RetentionMode": "Whatever", "RetentionDays": -1 } }
                """);

            var loaded = SettingsStore.LoadFromPath(settingsPath);

            Assert.AreEqual(new AnomalyRuleSettings().BurstWriteBytes, loaded.AnomalyRules!.BurstWriteBytes);
            Assert.AreEqual("Days", loaded.AnomalyRules.RetentionMode);
            Assert.AreEqual(30, loaded.AnomalyRules.RetentionDays);
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void LoadFromPath_ExistingFileMissingOnboardingCompleted_GrandfathersOldUser()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_Onboard_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, """
                { "SampleIntervalSeconds": 5, "WriteThresholdBytesPerSec": 123456 }
                """);

            var loaded = SettingsStore.LoadFromPath(settingsPath);

            Assert.IsTrue(loaded.OnboardingCompleted,
                "已有配置缺 OnboardingCompleted 视为老用户,不得再弹引导覆盖阈值");
            Assert.AreEqual(123456, loaded.WriteThresholdBytesPerSec, "老用户自定义阈值应保留");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void LoadFromPath_MissingFile_OnboardingNotCompleted()
    {
        var settingsPath = Path.Combine(Path.GetTempPath(), $"DiskIoStats_OnboardMissing_{Guid.NewGuid():N}", "settings.json");
        var loaded = SettingsStore.LoadFromPath(settingsPath);
        Assert.IsFalse(loaded.OnboardingCompleted, "新用户无配置文件应走首次引导");
    }

    [TestMethod]
    public void LoadFromPath_ExplicitOnboardingCompletedFalse_RemainsIncomplete()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_OnboardFalse_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, """
                { "SampleIntervalSeconds": 5, "OnboardingCompleted": false }
                """);

            var loaded = SettingsStore.LoadFromPath(settingsPath);

            Assert.IsFalse(loaded.OnboardingCompleted,
                "显式 OnboardingCompleted=false 应保留,以便继续引导");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void LoadFromPath_InvalidTopNAndZeroRetention_NormalizedOnLoad()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_Attr_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, """
                { "ActualDiskAttribution": { "TopProcessesPerDrive": 0, "RetentionSeconds": 0 } }
                """);

            var loaded = SettingsStore.LoadFromPath(settingsPath);

            Assert.AreEqual(20, loaded.ActualDiskAttribution!.TopProcessesPerDrive);
            Assert.AreEqual(0, loaded.ActualDiskAttribution.RetentionSeconds,
                "RetentionSeconds=0 表示关闭 TTL,不得改成 300");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    [TestMethod]
    public void NormalizeAttribution_InvalidTopNAndRetention_FallbackToDefaults()
    {
        var settings = new AppSettings
        {
            ActualDiskAttribution = new DiskIoStats.Attribution.Core.ActualDiskAttributionSettings
            {
                TopProcessesPerDrive = 0,
                RetentionSeconds = -1
            }
        };

        SettingsStore.NormalizeAttribution(settings);

        Assert.AreEqual(20, settings.ActualDiskAttribution.TopProcessesPerDrive);
        Assert.AreEqual(300, settings.ActualDiskAttribution.RetentionSeconds);
    }
}
