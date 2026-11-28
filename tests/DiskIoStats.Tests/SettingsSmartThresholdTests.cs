using DiskIoStats.Config;
using DiskIoStats.Views;

namespace DiskIoStats.Tests;

/// <summary>
/// SMART Phase 3 Task 5:设置页磨损阈值控件相关逻辑。
/// - SettingsWindow.ValidateSmartWearThresholds:保存前的纯校验(0-100、critical > threshold,按当前区域性解析)。
/// - SettingsStore.NormalizeSmart:加载兜底(旧配置缺字段/非法值回退默认 80/95)。
/// - SaveToPath/LoadFromPath 往返:新阈值持久化,保存后加载仍为新值。
/// </summary>
[TestClass]
public sealed class SettingsSmartThresholdTests
{
    // ===== 设置页保存校验(ValidateSmartWearThresholds) =====

    [TestMethod]
    public void ValidateSmartWearThresholds_ValidValues_ReturnsNullAndParsedValues()
    {
        var error = SettingsWindow.ValidateSmartWearThresholds("80", "95", out var threshold, out var critical);

        Assert.IsNull(error, "合法输入不应返回错误");
        Assert.AreEqual(80, threshold);
        Assert.AreEqual(95, critical);
    }

    [TestMethod]
    public void ValidateSmartWearThresholds_NonNumeric_Rejected()
    {
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("abc", "95", out _, out _), "告警阈值非数字应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("80", "xyz", out _, out _), "高危阈值非数字应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("", "95", out _, out _), "空值应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("80", "", out _, out _), "空值应被拒绝");
    }

    [TestMethod]
    public void ValidateSmartWearThresholds_OutOfRange_Rejected()
    {
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("-1", "95", out _, out _), "负值应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("101", "95", out _, out _), ">100 应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("80", "-5", out _, out _), "高危阈值为负应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("80", "101", out _, out _), "高危阈值 >100 应被拒绝");
    }

    [TestMethod]
    public void ValidateSmartWearThresholds_CriticalNotGreaterThanThreshold_Rejected()
    {
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("80", "80", out _, out _), "critical == threshold 应被拒绝");
        Assert.IsNotNull(SettingsWindow.ValidateSmartWearThresholds("95", "80", out _, out _), "critical < threshold 应被拒绝");
    }

    // ===== NormalizeSmart 加载兜底 =====

    [TestMethod]
    public void NormalizeSmart_ValidThresholds_Preserved()
    {
        var settings = new AppSettings
        {
            Smart = new SmartSettings { WearThresholdPercent = 60, WearCriticalPercent = 90 }
        };

        SettingsStore.NormalizeSmart(settings);

        Assert.AreEqual(60, settings.Smart.WearThresholdPercent, "合法告警阈值应保留");
        Assert.AreEqual(90, settings.Smart.WearCriticalPercent, "合法高危阈值应保留");
    }

    [TestMethod]
    public void NormalizeSmart_OutOfRangeThresholds_FallbackToDefaults()
    {
        var settings = new AppSettings
        {
            Smart = new SmartSettings { WearThresholdPercent = 150, WearCriticalPercent = -5 }
        };

        SettingsStore.NormalizeSmart(settings);

        Assert.AreEqual(80, settings.Smart.WearThresholdPercent, "超范围告警阈值应回退 80");
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent, "超范围高危阈值应回退 95");
    }

    [TestMethod]
    public void NormalizeSmart_CriticalNotGreaterThanThreshold_FallbackToDefaults()
    {
        var settings = new AppSettings
        {
            Smart = new SmartSettings { WearThresholdPercent = 90, WearCriticalPercent = 90 }
        };

        SettingsStore.NormalizeSmart(settings);

        Assert.AreEqual(80, settings.Smart.WearThresholdPercent, "critical<=threshold 时告警阈值应双双回退 80");
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent, "critical<=threshold 时高危阈值应双双回退 95");
    }

    [TestMethod]
    public void NormalizeSmart_NullSmart_CreatesDefaultSettings()
    {
        var settings = new AppSettings { Smart = null! };

        SettingsStore.NormalizeSmart(settings);

        Assert.IsNotNull(settings.Smart, "Smart 为 null 时应创建默认配置");
        Assert.AreEqual(80, settings.Smart.WearThresholdPercent);
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent);
        Assert.AreEqual(3600, settings.Smart.PollIntervalSeconds);
    }

    [TestMethod]
    public void Load_OldJsonMissingSmartFields_TakesDefaults()
    {
        // 旧 settings.json 无 Smart 字段:反序列化取属性初始化器默认值,NormalizeSmart 兜底
        var json = "{}";
        var settings = System.Text.Json.JsonSerializer.Deserialize<AppSettings>(json)!;

        SettingsStore.NormalizeSmart(settings);

        Assert.AreEqual(80, settings.Smart.WearThresholdPercent, "旧配置缺字段应取默认 80");
        Assert.AreEqual(95, settings.Smart.WearCriticalPercent, "旧配置缺字段应取默认 95");
        Assert.AreEqual(3600, settings.Smart.PollIntervalSeconds, "旧配置缺字段应取默认 3600");
    }

    // ===== 保存/加载往返(新阈值持久化) =====

    [TestMethod]
    public void SaveLoad_Roundtrip_PersistsNewThresholds()
    {
        // 在临时目录保存/加载,验证阈值经 SettingsStore 生产逻辑持久化
        var tmpDir = Path.Combine(Path.GetTempPath(), $"DiskIoStats_SmartThreshold_{Guid.NewGuid():N}");
        var settingsPath = Path.Combine(tmpDir, "settings.json");
        try
        {
            Directory.CreateDirectory(tmpDir);

            var original = new AppSettings
            {
                Smart = new SmartSettings { Enabled = true, WearThresholdPercent = 70, WearCriticalPercent = 92 }
            };
            Assert.IsTrue(SettingsStore.SaveToPath(original, tmpDir, settingsPath), "SaveToPath 应成功");

            var loaded = SettingsStore.LoadFromPath(settingsPath);
            Assert.AreEqual(70, loaded.Smart.WearThresholdPercent, "保存新告警阈值后加载应为 70");
            Assert.AreEqual(92, loaded.Smart.WearCriticalPercent, "保存新高危阈值后加载应为 92");
        }
        finally
        {
            try { Directory.Delete(tmpDir, recursive: true); } catch { }
        }
    }
}
