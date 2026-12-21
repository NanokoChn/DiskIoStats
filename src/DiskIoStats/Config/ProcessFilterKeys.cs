namespace DiskIoStats.Config;

/// <summary>
/// 应用排行页筛选器的稳定逻辑键。展示文案由 <c>LocalizedOption.Label</c> 提供,
/// 筛选逻辑只认这里的 ASCII Key,不再比较中文文案。
/// </summary>
public static class ProcessFilterKeys
{
    /// <summary>仅活跃(默认,隐藏零速应用)。</summary>
    public const string Active = "Active";

    /// <summary>全部应用。</summary>
    public const string All = "All";
}

/// <summary>应用详情"累计数据"时间周期的稳定逻辑键。</summary>
public static class AccumulationPeriodKeys
{
    /// <summary>本次启动以来。</summary>
    public const string SinceStart = "SinceStart";

    /// <summary>最近 1 小时。</summary>
    public const string LastHour = "LastHour";

    /// <summary>今天。</summary>
    public const string Today = "Today";
}
