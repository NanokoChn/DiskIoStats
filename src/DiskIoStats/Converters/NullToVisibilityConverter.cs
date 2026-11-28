using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// null → Visibility 转换器。
/// ConverterParameter 为 "Inverse" 时:null → Visible,非 null → Collapsed;
/// 默认(无参数):null → Collapsed,非 null → Visible。
/// 供详情面板根据选中项是否为 null 切换占位提示与详情内容。
/// </summary>
public sealed class NullToVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isNull = value == null;
        var inverse = parameter is string s && s.Equals("Inverse", StringComparison.OrdinalIgnoreCase);
        return (isNull, inverse) switch
        {
            (true, false) => Visibility.Collapsed,
            (true, true) => Visibility.Visible,
            (false, false) => Visibility.Visible,
            (false, true) => Visibility.Collapsed,
        };
    }

    public object? ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
