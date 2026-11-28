using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// 反向布尔转可见性:true→Collapsed,false→Visible。
/// 用于空状态显示:绑定 HasXxxData,有数据时隐藏空状态。
/// </summary>
[ValueConversion(typeof(bool), typeof(Visibility))]
public sealed class InverseBooleanToVisibilityConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is bool b && b ? Visibility.Collapsed : Visibility.Visible;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
    {
        return value is Visibility v && v == Visibility.Collapsed;
    }
}
