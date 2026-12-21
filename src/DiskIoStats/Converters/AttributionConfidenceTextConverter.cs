using System.Globalization;
using System.Windows.Data;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Localization;

namespace DiskIoStats.Converters;

/// <summary>
/// WP7-R2(T14):归因置信度枚举 -> 面向普通用户的中文文案。
/// 直接绑定枚举会显示 High/Low 调试风格值。
/// </summary>
public class AttributionConfidenceTextConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value switch
        {
            AttributionConfidence.High => L.Get("Attribution.Confidence.High"),
            AttributionConfidence.Low => L.Get("Attribution.Confidence.Low"),
            _ => value?.ToString() ?? string.Empty
        };

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
