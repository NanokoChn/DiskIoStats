using System.Globalization;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// 将 0-1 的比例乘以容器 ActualWidth 得到像素宽度。
/// 用于每日柱状图横条:MultiBinding 的第一个值是比例(0-1),第二个值是容器 ActualWidth。
/// </summary>
public sealed class RatioToWidthConverter : IMultiValueConverter
{
    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 2
            || values[0] is not double ratio
            || values[1] is not double width)
        {
            return 0d;
        }

        if (width <= 0) return 0d;
        return Math.Max(0, Math.Min(1, ratio)) * width;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
