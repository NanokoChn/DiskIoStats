using System;
using System.Globalization;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// 根据 Slider 的 Value/Maximum/Minimum 和 ActualWidth 计算已选区域的宽度。
/// 用于自定义 Slider 模板中已选(Accent 色)区域的宽度绑定。
/// </summary>
public class SliderRatioConverter : IMultiValueConverter
{
    public static readonly SliderRatioConverter Instance = new();

    public object Convert(object[] values, Type targetType, object parameter, CultureInfo culture)
    {
        if (values.Length < 4
            || values[0] is not double value
            || values[1] is not double maximum
            || values[2] is not double minimum
            || values[3] is not double actualWidth)
        {
            return 0d;
        }

        var range = maximum - minimum;
        if (range <= 0)
        {
            return 0d;
        }

        var ratio = (value - minimum) / range;
        return Math.Max(0, Math.Min(1, ratio)) * actualWidth;
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
