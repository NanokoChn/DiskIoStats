using DiskIoStats.Anomaly;
using DiskIoStats.Config;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ThresholdPresetTests
{
    /// <summary>推荐档应与 new AnomalyRuleSettings() 的每个字段完全一致。</summary>
    [TestMethod]
    public void BuildRecommended_EqualsNewAnomalyRuleSettings()
    {
        var recommended = ThresholdPresets.Build(ThresholdPreset.Recommended);
        var expected = new AnomalyRuleSettings();

        Assert.AreEqual(expected.BurstWriteBytes, recommended.BurstWriteBytes);
        Assert.AreEqual(expected.BurstReadBytes, recommended.BurstReadBytes);
        Assert.AreEqual(expected.BurstWindowMinutes, recommended.BurstWindowMinutes);
        Assert.AreEqual(expected.SustainedHighWriteBytesPerSec, recommended.SustainedHighWriteBytesPerSec);
        Assert.AreEqual(expected.SustainedHighReadBytesPerSec, recommended.SustainedHighReadBytesPerSec);
        Assert.AreEqual(expected.SustainedHighMinutes, recommended.SustainedHighMinutes);
        Assert.AreEqual(expected.LowSustainedWriteBytesPerSec, recommended.LowSustainedWriteBytesPerSec);
        Assert.AreEqual(expected.LowSustainedReadBytesPerSec, recommended.LowSustainedReadBytesPerSec);
        Assert.AreEqual(expected.LowSustainedMinutes, recommended.LowSustainedMinutes);
        Assert.AreEqual(expected.LowSustainedWriteMinimumBytes, recommended.LowSustainedWriteMinimumBytes);
        Assert.AreEqual(expected.LowSustainedReadMinimumBytes, recommended.LowSustainedReadMinimumBytes);
        Assert.AreEqual(expected.DefaultApplicationWriteBytesPerSecLimit, recommended.DefaultApplicationWriteBytesPerSecLimit);
        Assert.AreEqual(expected.DefaultApplicationReadBytesPerSecLimit, recommended.DefaultApplicationReadBytesPerSecLimit);
        Assert.AreEqual(expected.DefaultApplicationSustainedMinutes, recommended.DefaultApplicationSustainedMinutes);
        Assert.AreEqual(expected.DefaultApplicationLastHourWriteBytesLimit, recommended.DefaultApplicationLastHourWriteBytesLimit);
        Assert.AreEqual(expected.DefaultApplicationLastHourReadBytesLimit, recommended.DefaultApplicationLastHourReadBytesLimit);
    }

    /// <summary>宽松档每个阈值都应"更难触发":体积/速度阈值更大,窗口更长,最小累计量更大。</summary>
    [TestMethod]
    public void BuildRelaxed_AllThresholdsLooserThanRecommended()
    {
        var relaxed = ThresholdPresets.Build(ThresholdPreset.Relaxed);
        var recommended = ThresholdPresets.Build(ThresholdPreset.Recommended);

        // 体积阈值:宽松更大(更难触发)
        Assert.IsTrue(relaxed.BurstWriteBytes > recommended.BurstWriteBytes, "BurstWriteBytes 宽松应更大");
        Assert.IsTrue(relaxed.BurstReadBytes > recommended.BurstReadBytes, "BurstReadBytes 宽松应更大");
        Assert.IsTrue(relaxed.BurstWindowMinutes > recommended.BurstWindowMinutes, "BurstWindowMinutes 宽松应更长");
        // SustainedHigh 速度阈值:宽松更高(更难触发)
        Assert.IsTrue(relaxed.SustainedHighWriteBytesPerSec > recommended.SustainedHighWriteBytesPerSec);
        Assert.IsTrue(relaxed.SustainedHighReadBytesPerSec > recommended.SustainedHighReadBytesPerSec);
        Assert.IsTrue(relaxed.SustainedHighMinutes > recommended.SustainedHighMinutes);
        // LowSustained 速度门槛:宽松更高(更难触发);窗口更长;最小累计量更大
        Assert.IsTrue(relaxed.LowSustainedWriteBytesPerSec > recommended.LowSustainedWriteBytesPerSec);
        Assert.IsTrue(relaxed.LowSustainedReadBytesPerSec > recommended.LowSustainedReadBytesPerSec);
        Assert.IsTrue(relaxed.LowSustainedMinutes > recommended.LowSustainedMinutes);
        Assert.IsTrue(relaxed.LowSustainedWriteMinimumBytes > recommended.LowSustainedWriteMinimumBytes);
        Assert.IsTrue(relaxed.LowSustainedReadMinimumBytes > recommended.LowSustainedReadMinimumBytes);
        // 默认应用规则:宽松更高(更难触发)
        Assert.IsTrue(relaxed.DefaultApplicationWriteBytesPerSecLimit > recommended.DefaultApplicationWriteBytesPerSecLimit);
        Assert.IsTrue(relaxed.DefaultApplicationReadBytesPerSecLimit > recommended.DefaultApplicationReadBytesPerSecLimit);
        Assert.IsTrue(relaxed.DefaultApplicationSustainedMinutes > recommended.DefaultApplicationSustainedMinutes);
        Assert.IsTrue(relaxed.DefaultApplicationLastHourWriteBytesLimit > recommended.DefaultApplicationLastHourWriteBytesLimit);
        Assert.IsTrue(relaxed.DefaultApplicationLastHourReadBytesLimit > recommended.DefaultApplicationLastHourReadBytesLimit);
    }

    /// <summary>严格档每个阈值都应"更易触发":体积/速度阈值更小,窗口更短,最小累计量更小。</summary>
    [TestMethod]
    public void BuildStrict_AllThresholdsStricterThanRecommended()
    {
        var strict = ThresholdPresets.Build(ThresholdPreset.Strict);
        var recommended = ThresholdPresets.Build(ThresholdPreset.Recommended);

        Assert.IsTrue(strict.BurstWriteBytes < recommended.BurstWriteBytes, "BurstWriteBytes 严格应更小");
        Assert.IsTrue(strict.BurstReadBytes < recommended.BurstReadBytes, "BurstReadBytes 严格应更小");
        Assert.IsTrue(strict.BurstWindowMinutes < recommended.BurstWindowMinutes, "BurstWindowMinutes 严格应更短");
        Assert.IsTrue(strict.SustainedHighWriteBytesPerSec < recommended.SustainedHighWriteBytesPerSec);
        Assert.IsTrue(strict.SustainedHighReadBytesPerSec < recommended.SustainedHighReadBytesPerSec);
        Assert.IsTrue(strict.SustainedHighMinutes < recommended.SustainedHighMinutes);
        Assert.IsTrue(strict.LowSustainedWriteBytesPerSec < recommended.LowSustainedWriteBytesPerSec);
        Assert.IsTrue(strict.LowSustainedReadBytesPerSec < recommended.LowSustainedReadBytesPerSec);
        Assert.IsTrue(strict.LowSustainedMinutes < recommended.LowSustainedMinutes);
        Assert.IsTrue(strict.LowSustainedWriteMinimumBytes < recommended.LowSustainedWriteMinimumBytes);
        Assert.IsTrue(strict.LowSustainedReadMinimumBytes < recommended.LowSustainedReadMinimumBytes);
        Assert.IsTrue(strict.DefaultApplicationWriteBytesPerSecLimit < recommended.DefaultApplicationWriteBytesPerSecLimit);
        Assert.IsTrue(strict.DefaultApplicationReadBytesPerSecLimit < recommended.DefaultApplicationReadBytesPerSecLimit);
        Assert.IsTrue(strict.DefaultApplicationSustainedMinutes < recommended.DefaultApplicationSustainedMinutes);
        Assert.IsTrue(strict.DefaultApplicationLastHourWriteBytesLimit < recommended.DefaultApplicationLastHourWriteBytesLimit);
        Assert.IsTrue(strict.DefaultApplicationLastHourReadBytesLimit < recommended.DefaultApplicationLastHourReadBytesLimit);
    }

    /// <summary>Apply 应覆盖 17 个全局阈值字段,但保留用户已配置的 DiskRules/ApplicationRules 列表。</summary>
    [TestMethod]
    public void Apply_PreservesUserDiskAndApplicationRules()
    {
        var current = new AnomalyRuleSettings
        {
            DiskRules = new List<DiskAnomalyRuleSettings>
            {
                new() { DiskId = "D:", SustainedHighWriteBytesPerSec = 999 }
            },
            ApplicationRules = new List<ApplicationAnomalyRuleSettings>
            {
                new() { ProcessName = "myapp", WriteBytesPerSecLimit = 12345 }
            }
        };

        var result = ThresholdPresets.Apply(ThresholdPreset.Strict, current);

        // 用户规则保留
        Assert.AreEqual(1, result.DiskRules.Count, "用户 DiskRules 不应被预设覆盖");
        Assert.AreEqual("D:", result.DiskRules[0].DiskId);
        Assert.AreEqual(999L, result.DiskRules[0].SustainedHighWriteBytesPerSec);
        Assert.AreEqual(1, result.ApplicationRules.Count, "用户 ApplicationRules 不应被预设覆盖");
        Assert.AreEqual("myapp", result.ApplicationRules[0].ProcessName);
        Assert.AreEqual(12345L, result.ApplicationRules[0].WriteBytesPerSecLimit);

        // 全局阈值已被覆盖为严格档
        var strict = ThresholdPresets.Build(ThresholdPreset.Strict);
        Assert.AreEqual(strict.BurstWriteBytes, result.BurstWriteBytes);
        Assert.AreEqual(strict.SustainedHighWriteBytesPerSec, result.SustainedHighWriteBytesPerSec);
        Assert.AreEqual(strict.DefaultApplicationWriteBytesPerSecLimit, result.DefaultApplicationWriteBytesPerSecLimit);
    }

    /// <summary>Apply 不应改动保留策略(RetentionMode/Days/Count)。</summary>
    [TestMethod]
    public void Apply_PreservesRetentionSettings()
    {
        var current = new AnomalyRuleSettings
        {
            RetentionMode = "Count",
            RetentionDays = 99,
            RetentionCount = 5000
        };

        var result = ThresholdPresets.Apply(ThresholdPreset.Relaxed, current);

        Assert.AreEqual("Count", result.RetentionMode, "RetentionMode 不应被预设改动");
        Assert.AreEqual(99, result.RetentionDays, "RetentionDays 不应被预设改动");
        Assert.AreEqual(5000, result.RetentionCount, "RetentionCount 不应被预设改动");
    }

    /// <summary>连续 Apply 两次,最终值应等于最后一次档位,不被中间状态污染。</summary>
    [TestMethod]
    public void Apply_RelaxedThenStrict_FinalEqualsStrict()
    {
        var current = new AnomalyRuleSettings();

        ThresholdPresets.Apply(ThresholdPreset.Relaxed, current);
        ThresholdPresets.Apply(ThresholdPreset.Strict, current);

        var strict = ThresholdPresets.Build(ThresholdPreset.Strict);
        Assert.AreEqual(strict.BurstWriteBytes, current.BurstWriteBytes);
        Assert.AreEqual(strict.SustainedHighReadBytesPerSec, current.SustainedHighReadBytesPerSec);
        Assert.AreEqual(strict.LowSustainedMinutes, current.LowSustainedMinutes);
        Assert.AreEqual(strict.DefaultApplicationLastHourReadBytesLimit, current.DefaultApplicationLastHourReadBytesLimit);
    }

    /// <summary>Apply 返回同一对象引用(就地修改),便于调用方链式赋值。</summary>
    [TestMethod]
    public void Apply_ReturnsSameReference()
    {
        var current = new AnomalyRuleSettings();
        var result = ThresholdPresets.Apply(ThresholdPreset.Recommended, current);
        Assert.AreSame(current, result, "Apply 应就地修改并返回同一引用");
    }

    /// <summary>B1:Apply 不得覆盖用户显式设置的 Enabled/DefaultApplicationRulesEnabled 开关状态。</summary>
    [TestMethod]
    public void Apply_PreservesExplicitSwitchStates()
    {
        var current = new AnomalyRuleSettings
        {
            Enabled = false,
            DefaultApplicationRulesEnabled = false
        };

        var result = ThresholdPresets.Apply(ThresholdPreset.Strict, current);

        Assert.IsFalse(result.Enabled, "用户显式关闭的 Enabled 不应被预设重新打开");
        Assert.IsFalse(result.DefaultApplicationRulesEnabled, "用户显式关闭的 DefaultApplicationRulesEnabled 不应被预设重新打开");

        // 数值阈值仍应被预设覆盖(确认修复只影响开关,不影响数值)
        var strict = ThresholdPresets.Build(ThresholdPreset.Strict);
        Assert.AreEqual(strict.BurstWriteBytes, result.BurstWriteBytes);
        Assert.AreEqual(strict.DefaultApplicationWriteBytesPerSecLimit, result.DefaultApplicationWriteBytesPerSecLimit);
    }

    [TestMethod]
    public void ApplyCaution_Recommended_MatchesAppSettingsDefaults()
    {
        var settings = new AppSettings
        {
            WriteThresholdBytesPerSec = 1,
            ReadThresholdBytesPerSec = 1,
            ThresholdConsecutiveCount = 99
        };

        ThresholdPresets.ApplyCaution(ThresholdPreset.Recommended, settings);

        var defaults = new AppSettings();
        Assert.AreEqual(defaults.WriteThresholdBytesPerSec, settings.WriteThresholdBytesPerSec);
        Assert.AreEqual(defaults.ReadThresholdBytesPerSec, settings.ReadThresholdBytesPerSec);
        Assert.AreEqual(defaults.ThresholdConsecutiveCount, settings.ThresholdConsecutiveCount);
    }

    [TestMethod]
    public void ApplyCaution_Relaxed_HarderToTriggerThanRecommended()
    {
        var relaxed = new AppSettings();
        var recommended = new AppSettings();
        ThresholdPresets.ApplyCaution(ThresholdPreset.Relaxed, relaxed);
        ThresholdPresets.ApplyCaution(ThresholdPreset.Recommended, recommended);

        Assert.IsTrue(relaxed.WriteThresholdBytesPerSec > recommended.WriteThresholdBytesPerSec);
        Assert.IsTrue(relaxed.ReadThresholdBytesPerSec > recommended.ReadThresholdBytesPerSec);
        Assert.IsTrue(relaxed.ThresholdConsecutiveCount > recommended.ThresholdConsecutiveCount);
    }

    [TestMethod]
    public void ApplyCaution_Strict_EasierToTriggerThanRecommended()
    {
        var strict = new AppSettings();
        var recommended = new AppSettings();
        ThresholdPresets.ApplyCaution(ThresholdPreset.Strict, strict);
        ThresholdPresets.ApplyCaution(ThresholdPreset.Recommended, recommended);

        Assert.IsTrue(strict.WriteThresholdBytesPerSec < recommended.WriteThresholdBytesPerSec);
        Assert.IsTrue(strict.ReadThresholdBytesPerSec < recommended.ReadThresholdBytesPerSec);
        Assert.IsTrue(strict.ThresholdConsecutiveCount < recommended.ThresholdConsecutiveCount);
    }
}
