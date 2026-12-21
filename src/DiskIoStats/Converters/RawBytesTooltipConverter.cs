using System.Globalization;
using System.Windows.Data;
using DiskIoStats.Localization;

namespace DiskIoStats.Converters;

/// <summary>
/// i18n(Task 5B):字节数 -> 本地化"原始值 {0} 字节" ToolTip 文案。
/// 替代 XAML 里硬编码中文的 StringFormat,保证英文界面不出现中文。
/// </summary>
public class RawBytesTooltipConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is null ? string.Empty : L.Format("Process.Detail.RawBytes", value);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
