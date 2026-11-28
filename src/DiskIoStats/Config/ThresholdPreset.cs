using DiskIoStats.Anomaly;

namespace DiskIoStats.Config;

/// <summary>
/// 阈值预设档位(WP9.7)。三档语义:宽松(减少打扰)/推荐(平衡默认)/严格(更早发现)。
/// 推荐档等于 <see cref="AnomalyRuleSettings"/> 的属性初始化默认值。
/// </summary>
public enum ThresholdPreset
{
    /// <summary>较少提醒,阈值约为推荐的 2 倍。</summary>
    Relaxed,

    /// <summary>平衡的默认配置,适合大多数用户。</summary>
    Recommended,

    /// <summary>更早发现异常,阈值约为推荐的 50%。</summary>
    Strict
}

/// <summary>
/// 阈值预设工厂(WP9.7)。提供三档预设的 <see cref="AnomalyRuleSettings"/> 数值,
/// 以及 <see cref="Apply"/> 方法把选定档位覆盖到现有配置上。
/// 只覆盖全局阈值与默认应用规则,保留用户已配置的 DiskRules/ApplicationRules 与保留策略。
/// </summary>
internal static class ThresholdPresets
{
    /// <summary>宽松档:阈值上调、窗口放宽,减少打扰。</summary>
    internal static AnomalyRuleSettings BuildRelaxed() => new()
    {
        // Burst:体积阈值翻倍、窗口放宽 50%
        BurstWriteBytes = 6L * 1024 * 1024 * 1024,
        BurstReadBytes = 20L * 1024 * 1024 * 1024,
        BurstWindowMinutes = 15,
        // SustainedHigh:速度阈值翻倍、窗口放宽
        SustainedHighWriteBytesPerSec = 40L * 1024 * 1024,
        SustainedHighReadBytesPerSec = 200L * 1024 * 1024,
        SustainedHighMinutes = 8,
        // LowSustained:速度门槛翻倍、窗口放宽、最小累计量翻倍
        LowSustainedWriteBytesPerSec = 1024L * 1024,
        LowSustainedReadBytesPerSec = 4L * 1024 * 1024,
        LowSustainedMinutes = 45,
        LowSustainedWriteMinimumBytes = 1000L * 1024 * 1024,
        LowSustainedReadMinimumBytes = 4L * 1024 * 1024 * 1024,
        // 默认应用规则:同步放宽
        DefaultApplicationWriteBytesPerSecLimit = 10L * 1024 * 1024,
        DefaultApplicationReadBytesPerSecLimit = 40L * 1024 * 1024,
        DefaultApplicationSustainedMinutes = 15,
        DefaultApplicationLastHourWriteBytesLimit = 10L * 1024 * 1024 * 1024,
        DefaultApplicationLastHourReadBytesLimit = 20L * 1024 * 1024 * 1024
    };

    /// <summary>推荐档:等于 <see cref="AnomalyRuleSettings"/> 默认值。</summary>
    internal static AnomalyRuleSettings BuildRecommended() => new();

    /// <summary>严格档:阈值下调、窗口收紧,更早发现异常。</summary>
    internal static AnomalyRuleSettings BuildStrict() => new()
    {
        // Burst:体积阈值减半、窗口收紧 50%
        BurstWriteBytes = 1536L * 1024 * 1024, // 1.5 GiB
        BurstReadBytes = 5L * 1024 * 1024 * 1024,
        BurstWindowMinutes = 5,
        // SustainedHigh:速度阈值减半、窗口收紧
        SustainedHighWriteBytesPerSec = 10L * 1024 * 1024,
        SustainedHighReadBytesPerSec = 50L * 1024 * 1024,
        SustainedHighMinutes = 3,
        // LowSustained:速度门槛减半、窗口收紧、最小累计量减半
        LowSustainedWriteBytesPerSec = 256L * 1024,
        LowSustainedReadBytesPerSec = 1L * 1024 * 1024,
        LowSustainedMinutes = 20,
        LowSustainedWriteMinimumBytes = 250L * 1024 * 1024,
        LowSustainedReadMinimumBytes = 1L * 1024 * 1024 * 1024,
        // 默认应用规则:同步收紧
        DefaultApplicationWriteBytesPerSecLimit = 3L * 1024 * 1024,
        DefaultApplicationReadBytesPerSecLimit = 10L * 1024 * 1024,
        DefaultApplicationSustainedMinutes = 5,
        DefaultApplicationLastHourWriteBytesLimit = 3L * 1024 * 1024 * 1024,
        DefaultApplicationLastHourReadBytesLimit = 5L * 1024 * 1024 * 1024
    };

    /// <summary>
    /// 取指定档位的预设数值。<see cref="ThresholdPreset.Recommended"/> 返回 <c>new AnomalyRuleSettings()</c>。
    /// </summary>
    internal static AnomalyRuleSettings Build(ThresholdPreset preset) => preset switch
    {
        ThresholdPreset.Relaxed => BuildRelaxed(),
        ThresholdPreset.Strict => BuildStrict(),
        _ => BuildRecommended()
    };

    /// <summary>
    /// 把选定档位的全局阈值与默认应用规则覆盖到 <paramref name="current"/> 上,
    /// 返回新对象。<b>保留</b>用户已配置的 DiskRules/ApplicationRules 列表与保留策略
    /// (RetentionMode/Days/Count),以及 Enabled/DefaultApplicationRulesEnabled 开关状态
    /// (B1:预设只覆盖数值,不得把用户显式关闭的检测/应用规则重新打开)。
    /// </summary>
    internal static AnomalyRuleSettings Apply(ThresholdPreset preset, AnomalyRuleSettings current)
    {
        var p = Build(preset);
        // B1:不覆盖 Enabled / DefaultApplicationRulesEnabled——保留用户显式开关状态
        current.BurstWriteBytes = p.BurstWriteBytes;
        current.BurstReadBytes = p.BurstReadBytes;
        current.BurstWindowMinutes = p.BurstWindowMinutes;
        current.SustainedHighWriteBytesPerSec = p.SustainedHighWriteBytesPerSec;
        current.SustainedHighReadBytesPerSec = p.SustainedHighReadBytesPerSec;
        current.SustainedHighMinutes = p.SustainedHighMinutes;
        current.LowSustainedWriteBytesPerSec = p.LowSustainedWriteBytesPerSec;
        current.LowSustainedReadBytesPerSec = p.LowSustainedReadBytesPerSec;
        current.LowSustainedMinutes = p.LowSustainedMinutes;
        current.LowSustainedWriteMinimumBytes = p.LowSustainedWriteMinimumBytes;
        current.LowSustainedReadMinimumBytes = p.LowSustainedReadMinimumBytes;
        // B1:不覆盖 DefaultApplicationRulesEnabled,保留用户显式开关状态
        current.DefaultApplicationWriteBytesPerSecLimit = p.DefaultApplicationWriteBytesPerSecLimit;
        current.DefaultApplicationReadBytesPerSecLimit = p.DefaultApplicationReadBytesPerSecLimit;
        current.DefaultApplicationSustainedMinutes = p.DefaultApplicationSustainedMinutes;
        current.DefaultApplicationLastHourWriteBytesLimit = p.DefaultApplicationLastHourWriteBytesLimit;
        current.DefaultApplicationLastHourReadBytesLimit = p.DefaultApplicationLastHourReadBytesLimit;
        // DiskRules / ApplicationRules / Retention* 不被预设覆盖,保留用户既有配置
        return current;
    }

    /// <summary>
    /// 把选定档位的短时偏高阈值(黄色状态灯,ThresholdMonitor)覆盖到 <paramref name="settings"/>。
    /// 推荐档等于 <see cref="AppSettings"/> 属性初始化默认值(50 MB/s × 连续 3 次)。
    /// </summary>
    internal static void ApplyCaution(ThresholdPreset preset, AppSettings settings)
    {
        switch (preset)
        {
            case ThresholdPreset.Relaxed:
                settings.WriteThresholdBytesPerSec = 100L * 1024 * 1024;
                settings.ReadThresholdBytesPerSec = 100L * 1024 * 1024;
                settings.ThresholdConsecutiveCount = 5;
                break;
            case ThresholdPreset.Strict:
                settings.WriteThresholdBytesPerSec = 25L * 1024 * 1024;
                settings.ReadThresholdBytesPerSec = 25L * 1024 * 1024;
                settings.ThresholdConsecutiveCount = 2;
                break;
            default:
                settings.WriteThresholdBytesPerSec = 50L * 1024 * 1024;
                settings.ReadThresholdBytesPerSec = 50L * 1024 * 1024;
                settings.ThresholdConsecutiveCount = 3;
                break;
        }
    }
}
