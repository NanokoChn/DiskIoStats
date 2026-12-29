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

    /// <summary>
    /// H-17 回归:损坏配置中的 null 规则元素应被剔除,不得在规范化时抛 NullReferenceException。
    /// </summary>
    [TestMethod]
    public void NormalizeAnomalyRules_NullRuleElements_AreRemoved()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                DiskRules = new List<DiskAnomalyRuleSettings> { null!, new() { DiskId = "C:" } },
                ApplicationRules = new List<ApplicationAnomalyRuleSettings> { null!, new() { ProcessName = "backup" } }
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        Assert.AreEqual(1, settings.AnomalyRules.DiskRules.Count);
        Assert.AreEqual(1, settings.AnomalyRules.ApplicationRules.Count);
    }

    /// <summary>
    /// H-17 回归:相同规范键的重复启用应用规则保留最后一条,移除较早启用项;
    /// 停用规则不参与去重,不同键规则不受影响。
    /// </summary>
    [TestMethod]
    public void NormalizeAnomalyRules_DuplicateEnabledApplicationRules_KeepsLast()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                ApplicationRules = new List<ApplicationAnomalyRuleSettings>
                {
                    new() { Enabled = true, ProcessName = "logger", ExecutablePath = @" C:\Tools\logger.exe ", WriteBytesPerSecLimit = 100 },
                    new() { Enabled = false, ProcessName = "logger", ExecutablePath = @"C:\Tools\logger.exe", WriteBytesPerSecLimit = 999 },
                    new() { Enabled = true, ProcessName = "logger", ExecutablePath = @"c:\tools\LOGGER.exe", WriteBytesPerSecLimit = 200 },
                    new() { Enabled = true, ProcessName = "backup", ExecutablePath = null, WriteBytesPerSecLimit = 300 },
                    new() { Enabled = true, ProcessName = "BACKUP", ExecutablePath = "  ", WriteBytesPerSecLimit = 400 }
                }
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        var apps = settings.AnomalyRules.ApplicationRules;
        Assert.AreEqual(3, apps.Count, "同键较早的启用项应移除,停用项与不同键规则保留");
        Assert.AreEqual(999, apps[0].WriteBytesPerSecLimit, "停用规则不应被去重移除");
        Assert.AreEqual(200, apps[1].WriteBytesPerSecLimit, "重复启用规则应保留最后一条");
        Assert.AreEqual(400, apps[2].WriteBytesPerSecLimit, "仅按进程名匹配的规则同键保留最后一条");
    }

    /// <summary>
    /// R-M6 回归:带首尾空格的重复启用应用规则先在规范化阶段 Trim 字段,
    /// 再按规范化键去重,避免带空白规则绕过比较被保留成失效重复项。
    /// </summary>
    [TestMethod]
    public void NormalizeAnomalyRules_WhitespaceEnabledApplicationRules_TrimmedAndDeduplicated()
    {
        var settings = new AppSettings
        {
            AnomalyRules = new AnomalyRuleSettings
            {
                ApplicationRules = new List<ApplicationAnomalyRuleSettings>
                {
                    new()
                    {
                        Enabled = true,
                        ProcessName = "  logger  ",
                        ExecutablePath = "  C:\\Tools\\logger.exe  ",
                        WriteBytesPerSecLimit = 100
                    },
                    new()
                    {
                        Enabled = true,
                        ProcessName = "logger\t",
                        ExecutablePath = @"c:\tools\LOGGER.exe",
                        WriteBytesPerSecLimit = 200
                    }
                }
            }
        };

        SettingsStore.NormalizeAnomalyRules(settings);

        var apps = settings.AnomalyRules.ApplicationRules;
        Assert.AreEqual(1, apps.Count, "带首尾空格的重复启用规则应在 Trim 后按规范键去重");
        Assert.AreEqual("logger", apps[0].ProcessName, "ProcessName 应 Trim 首尾空白");
        Assert.AreEqual(@"c:\tools\LOGGER.exe", apps[0].ExecutablePath, "ExecutablePath 应 Trim 首尾空白");
        Assert.AreEqual(200, apps[0].WriteBytesPerSecLimit, "后一条规则覆盖前一条并保留");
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

    /// <summary>
    /// M-6 回归:损坏 JSON 降级为默认配置时,必须与无文件首次默认一致地初始化 ProcessColumnLayout。
    /// </summary>
    [TestMethod]
    public void LoadFromPath_CorruptJson_FallbackDefaultsIncludeProcessColumnLayout()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_Corrupt_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, "{ this is not valid json");

            var loaded = SettingsStore.LoadFromPath(settingsPath);

            Assert.IsNotNull(loaded.ProcessColumnLayout, "损坏回退默认配置应初始化 ProcessColumnLayout");
            Assert.IsTrue(loaded.ProcessColumnLayout!.Entries.Count > 0, "默认列布局不应为空");
            Assert.IsTrue(loaded.ProcessColumnLayout.Entries.Any(e => e.Key == ProcessColumnKeys.App),
                "默认布局应包含 App 列");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }

    /// <summary>
    /// M-6 回归:加载时按 MainViewModel 同口径规范化 ProcessSampleIntervalSeconds(5/10/30/60)。
    /// </summary>
    [TestMethod]
    public void LoadFromPath_ProcessSampleInterval_NormalizedOnLoad()
    {
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_ProcInterval_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);
            File.WriteAllText(settingsPath, """{ "ProcessSampleIntervalSeconds": 99 }""");
            Assert.AreEqual(60, SettingsStore.LoadFromPath(settingsPath).ProcessSampleIntervalSeconds,
                "超出白名单的周期应按 MainViewModel 口径归并到 60");

            File.WriteAllText(settingsPath, """{ "ProcessSampleIntervalSeconds": 3 }""");
            Assert.AreEqual(5, SettingsStore.LoadFromPath(settingsPath).ProcessSampleIntervalSeconds,
                "小于 5 的周期应归并到 5");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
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
