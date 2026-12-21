namespace DiskIoStats.Anomaly;

/// <summary>
/// 异常事件页 Tab 的稳定逻辑键。展示文案由 XAML 提供,筛选逻辑只认这里的 ASCII Key。
/// </summary>
public static class AnomalyTabKeys
{
    /// <summary>当前异常。</summary>
    public const string Active = "Active";

    /// <summary>历史事件。</summary>
    public const string History = "History";

    /// <summary>已忽略。</summary>
    public const string Ignored = "Ignored";
}

/// <summary>筛选栏「时间」稳定逻辑键。</summary>
public static class AnomalyTimeFilterKeys
{
    /// <summary>全部。</summary>
    public const string All = "All";

    /// <summary>今天。</summary>
    public const string Today = "Today";

    /// <summary>最近 24 小时。</summary>
    public const string Last24Hours = "Last24Hours";

    /// <summary>最近 7 天。</summary>
    public const string Last7Days = "Last7Days";
}

/// <summary>筛选栏「对象」稳定逻辑键。</summary>
public static class AnomalyObjectFilterKeys
{
    /// <summary>全部。</summary>
    public const string All = "All";

    /// <summary>磁盘事件。</summary>
    public const string Disk = "Disk";

    /// <summary>应用事件。</summary>
    public const string Application = "Application";
}

/// <summary>筛选栏「方向」稳定逻辑键(匹配时直接用 <see cref="AnomalyDirection"/> 枚举)。</summary>
public static class AnomalyDirectionFilterKeys
{
    /// <summary>全部。</summary>
    public const string All = "All";

    /// <summary>写入。</summary>
    public const string Write = "Write";

    /// <summary>读取。</summary>
    public const string Read = "Read";
}

/// <summary>筛选栏「状态」稳定逻辑键(匹配时直接用 <see cref="AnomalyStatus"/> 枚举)。</summary>
public static class AnomalyStatusFilterKeys
{
    /// <summary>全部。</summary>
    public const string All = "All";

    /// <summary>持续中。</summary>
    public const string Active = "Active";

    /// <summary>已恢复。</summary>
    public const string Recovered = "Recovered";

    /// <summary>已确认。</summary>
    public const string Acknowledged = "Acknowledged";

    /// <summary>已忽略(含已信任)。</summary>
    public const string Ignored = "Ignored";
}

/// <summary>筛选栏「类型/级别」稳定逻辑键(匹配时直接用 <see cref="AnomalySeverity"/> 枚举)。</summary>
public static class AnomalySeverityFilterKeys
{
    /// <summary>全部。</summary>
    public const string All = "All";

    /// <summary>严重。</summary>
    public const string Critical = "Critical";

    /// <summary>警告。</summary>
    public const string Warning = "Warning";

    /// <summary>提示。</summary>
    public const string Info = "Info";
}

/// <summary>筛选栏「磁盘」稳定逻辑键;其余取值是真实盘符。</summary>
public static class AnomalyDiskFilterKeys
{
    /// <summary>全部(不过滤)。</summary>
    public const string All = "All";
}
