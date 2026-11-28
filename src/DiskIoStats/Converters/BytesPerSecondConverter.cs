using System.Globalization;
using System.Windows.Data;
using DiskIoStats.Helpers;

namespace DiskIoStats.Converters;

/// <summary>
/// 将字节/秒数值(double)转换为可读字符串(如 "12.3 MB/s")。
/// 用于 MiniLineChart 的 Y 轴标签绑定 MaxValue。
/// </summary>
[ValueConversion(typeof(double), typeof(string))]
public class BytesPerSecondConverter : IValueConverter
{
    public object Convert(object value, System.Type targetType, object parameter, CultureInfo culture)
    {
        if (value is double d)
        {
            if (d <= 0) return "0 B/s";
            return FormatHelper.FormatBytesPerSecond((long)d);
        }
        if (value is long l)
        {
            return FormatHelper.FormatBytesPerSecond(l);
        }
        return "0 B/s";
    }

    public object ConvertBack(object value, System.Type targetType, object parameter, CultureInfo culture)
    {
        throw new System.NotSupportedException();
    }
}
