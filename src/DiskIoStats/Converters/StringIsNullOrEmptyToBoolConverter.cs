using System;
using System.Globalization;
using System.Windows.Data;

namespace DiskIoStats.Converters;

/// <summary>
/// 字符串 null 或空 -> bool 转换器。
/// 默认:null/空 -> true,非空 -> false。
/// ConverterParameter 为 "Inverse" 时反转:null/空 -> false,非空 -> true。
/// 供搜索框 Placeholder 和清除按钮根据是否有内容切换可见性。
/// </summary>
public sealed class StringIsNullOrEmptyToBoolConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var isEmpty = string.IsNullOrEmpty(value as string);
        var inverse = parameter is string s && s.Equals("Inverse", StringComparison.OrdinalIgnoreCase);
        return isEmpty ^ inverse;
    }

    public object? ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
