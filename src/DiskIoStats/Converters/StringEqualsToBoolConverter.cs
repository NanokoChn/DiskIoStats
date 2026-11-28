using System.Globalization;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// WP7-R2(T15/T8):string 等值比较 -> bool,供分段 Pill 单选的 IsChecked TwoWay 绑定
/// (选中值字符串 == 本按钮的 ConverterParameter 时选中)。
/// ConvertBack:勾选(含鼠标/键盘/UIA Select 等任意途径)时把本项参数写回选中值;
/// 取消勾选不写回,由选中值变更统一驱动其余项刷新。
/// </summary>
public class StringEqualsToBoolConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => string.Equals(value?.ToString(), parameter?.ToString(), StringComparison.Ordinal);

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => value is true ? parameter : Binding.DoNothing;
}
