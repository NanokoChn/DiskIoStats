using DiskIoStats.Localization;

namespace DiskIoStats.Models;

/// <summary>
/// 历史页筛选哨兵键。筛选逻辑只认这里的稳定 ASCII 值,展示文案由 UI 层映射,
/// 避免切换语言后逻辑分支失效。
/// </summary>
public static class HistoryFilterKeys
{
    /// <summary>"全部应用"筛选哨兵。</summary>
    public const string AllApps = "__ALL_APPS__";

    /// <summary>"全部磁盘"筛选哨兵。</summary>
    public const string AllDisks = "__ALL_DISKS__";

    /// <summary>"全部应用"展示文案（随界面语言切换）。</summary>
    public static string AllAppsLabel => L.Get("History.Filter.AllApps");

    /// <summary>"全部磁盘"展示文案（随界面语言切换）。</summary>
    public static string AllDisksLabel => L.Get("History.Filter.AllDisks");

    /// <summary>是否为"全部应用"哨兵(严格匹配,null/空不算)。</summary>
    public static bool IsAllAppsKey(string? value)
        => string.Equals(value, AllApps, StringComparison.Ordinal);

    /// <summary>是否为"全部磁盘"哨兵(严格匹配,null/空不算)。</summary>
    public static bool IsAllDisksKey(string? value)
        => string.Equals(value, AllDisks, StringComparison.Ordinal);

    /// <summary>应用筛选值是否等价于"不过滤"(含 null/空)。查询侧使用。</summary>
    public static bool IsAllApps(string? value)
        => string.IsNullOrEmpty(value) || IsAllAppsKey(value);

    /// <summary>磁盘筛选值是否等价于"不过滤"(含 null/空)。查询侧使用。</summary>
    public static bool IsAllDisks(string? value)
        => string.IsNullOrEmpty(value) || IsAllDisksKey(value);

    /// <summary>应用筛选值 -&gt; 展示名(哨兵与 null/空映射为本地化文案,其余原样)。</summary>
    public static string DisplayAppName(string? value)
        => IsAllApps(value) ? AllAppsLabel : value!;

    /// <summary>磁盘筛选值 -&gt; 展示名(哨兵与 null/空映射为本地化文案,其余原样)。</summary>
    public static string DisplayDiskName(string? value)
        => IsAllDisks(value) ? AllDisksLabel : value!;
}

/// <summary>
/// 历史页子页 Tab 的稳定逻辑键。TabItem 的 <c>Tag</c> 用这里的 ASCII 值,
/// 代码只按 Tag 匹配,展示文案由 <c>Header</c> 提供,切换语言后识别不失效。
/// </summary>
public static class HistoryTabKeys
{
    /// <summary>时间轴回放。</summary>
    public const string Replay = "Replay";

    /// <summary>应用趋势。</summary>
    public const string Trend = "Trend";

    /// <summary>异常回溯。</summary>
    public const string Anomalies = "Anomalies";

    /// <summary>日报与周报。</summary>
    public const string Reports = "Reports";

    /// <summary>SMART 佐证。</summary>
    public const string Smart = "Smart";
}
