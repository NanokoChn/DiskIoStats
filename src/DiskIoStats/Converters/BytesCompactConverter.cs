using System.Globalization;
using System.Windows.Data;
using DiskIoStats.Helpers;

namespace DiskIoStats.Converters;

/// <summary>long 字节数 -> 紧凑 K/M/G 字符串。用于空间受限的累计数字展示。</summary>
public class BytesCompactConverter : IValueConverter
{
    public object Convert(object value, Type targetType, object parameter, CultureInfo culture)
        => value is long bytes ? FormatHelper.FormatBytesCompact(bytes) : value?.ToString() ?? string.Empty;

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture)
        => throw new NotSupportedException();
}
