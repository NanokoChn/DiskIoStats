using System.Windows.Markup;

namespace DiskIoStats.Localization;

/// <summary>
/// XAML 本地化扩展:{loc:Tr Key} 在解析时返回当前语言文本。
/// Key 为空时返回空字符串,避免尚未迁移的属性直接显示 [missing:] 标记。
/// </summary>
[MarkupExtensionReturnType(typeof(string))]
public sealed class TrExtension : MarkupExtension
{
    public TrExtension()
    {
        Key = string.Empty;
    }

    public TrExtension(string key)
    {
        Key = key;
    }

    [ConstructorArgument("Key")]
    public string Key { get; set; }

    public override object ProvideValue(IServiceProvider serviceProvider)
    {
        return string.IsNullOrEmpty(Key) ? string.Empty : L.Get(Key);
    }
}
