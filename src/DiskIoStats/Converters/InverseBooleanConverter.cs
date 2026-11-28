using System;
using System.Globalization;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// bool → bool 取反。用于查询按钮 IsEnabled 绑定 "!(IsQueryingX)"。
/// </summary>
public sealed class InverseBooleanConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && !b;

    public object? ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => value is bool b && !b;
}
