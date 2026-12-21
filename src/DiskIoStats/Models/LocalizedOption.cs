namespace DiskIoStats.Models;

/// <summary>
/// 稳定逻辑键 + 本地化展示文案的选项。
/// 供 ComboBox 等控件使用:<c>DisplayMemberPath="Label"</c> + <c>SelectedValuePath="Key"</c>
/// + <c>SelectedValue</c> 绑定,让业务判断只依赖 ASCII Key,展示文案可随语言切换而不破坏逻辑。
/// </summary>
/// <param name="Key">稳定 ASCII 逻辑键,用于判断、筛选、排序与持久化。</param>
/// <param name="Label">当前语言的展示文案。</param>
public sealed record LocalizedOption(string Key, string Label)
{
    public override string ToString() => Label;
}
