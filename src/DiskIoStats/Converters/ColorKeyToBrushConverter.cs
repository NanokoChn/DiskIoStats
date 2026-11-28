using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskIoStats.Converters;

/// <summary>
/// 将 MiniSeries.ColorKey(主题 Brush 资源键,如 "WriteMetricBrush")解析为实际 Brush,
/// 供动态图例绘制色块。解析失败回退灰色。
/// </summary>
public sealed class ColorKeyToBrushConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var key = value as string;
        if (string.IsNullOrEmpty(key)) return Brushes.Gray;
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { /* 资源缺失回退 */ }
        return Brushes.Gray;
    }

    public object? ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
