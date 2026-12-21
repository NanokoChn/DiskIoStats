using DiskIoStats.Localization;

namespace DiskIoStats.Models;

/// <summary>
/// 概览/磁盘页视图模式的稳定逻辑键。展示文案由 <see cref="Options"/> 的 Label 提供,
/// 业务判断与 XAML <c>RadioButton Tag</c> / <c>ConverterParameter</c> 只认这里的 ASCII Key。
/// </summary>
public static class OverviewDiskViewModes
{
    /// <summary>卡片视图。</summary>
    public const string Cards = "Cards";

    /// <summary>紧凑视图。</summary>
    public const string Compact = "Compact";

    /// <summary>稳定键 + 展示文案(供下拉/单选控件绑定);每次访问按当前语言重新生成。</summary>
    public static IReadOnlyList<LocalizedOption> Options => new[]
    {
        new LocalizedOption(Cards, L.Get("Overview.ViewMode.Cards")),
        new LocalizedOption(Compact, L.Get("Overview.ViewMode.Compact"))
    };
}

/// <summary>
/// 磁盘卡片排序方式的稳定逻辑键。展示文案由 <see cref="Options"/> 的 Label 提供,
/// <c>SortDisksForOverview</c> 只认这里的 ASCII Key,不再反查中文文案。
/// </summary>
public static class OverviewDiskSortModes
{
    /// <summary>默认顺序(按盘符)。</summary>
    public const string Default = "Default";

    /// <summary>写入优先。</summary>
    public const string WriteFirst = "WriteFirst";

    /// <summary>写入速度(与 <see cref="WriteFirst"/> 同义的历史标签,保留以兼容既有选择值)。</summary>
    public const string WriteSpeed = "WriteSpeed";

    /// <summary>读取优先。</summary>
    public const string ReadFirst = "ReadFirst";

    /// <summary>读取速度(与 <see cref="ReadFirst"/> 同义的历史标签,保留以兼容既有选择值)。</summary>
    public const string ReadSpeed = "ReadSpeed";

    /// <summary>总速度。</summary>
    public const string TotalSpeed = "TotalSpeed";

    /// <summary>稳定键 + 展示文案(供下拉控件绑定);每次访问按当前语言重新生成。</summary>
    public static IReadOnlyList<LocalizedOption> Options => new[]
    {
        new LocalizedOption(Default, L.Get("Overview.Sort.Default")),
        new LocalizedOption(WriteFirst, L.Get("Overview.Sort.WriteFirst")),
        new LocalizedOption(WriteSpeed, L.Get("Overview.Sort.WriteSpeed")),
        new LocalizedOption(ReadFirst, L.Get("Overview.Sort.ReadFirst")),
        new LocalizedOption(ReadSpeed, L.Get("Overview.Sort.ReadSpeed")),
        new LocalizedOption(TotalSpeed, L.Get("Overview.Sort.TotalSpeed"))
    };
}
