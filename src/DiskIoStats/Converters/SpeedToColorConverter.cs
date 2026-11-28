using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskIoStats.Converters;

/// <summary>
/// 根据速度(字节/秒)返回语义颜色:
/// 0          -> MutedForegroundBrush(无活动,中性灰)
/// 1 ~ 1MB/s   -> NormalForegroundBrush(绿)
/// 1MB ~ 50MB  -> CautionForegroundBrush(黄)
/// > 50MB/s    -> AlertForegroundBrush(红)
/// 全部通过 TryFindResource 实时解析主题资源(不缓存画刷),主题切换时自动跟随。
/// 资源缺失时回退到硬编码颜色,保证转换器在无 Application 上下文时仍可用。
/// </summary>
[ValueConversion(typeof(long), typeof(Brush))]
public class SpeedToColorConverter : IValueConverter
{
    private const long OneMB = 1L * 1024 * 1024;
    private const long FiftyMB = 50L * 1024 * 1024;

    public object Convert(object value, System.Type targetType, object parameter, CultureInfo culture)
    {
        if (value is long l)
        {
            if (l <= 0) return ThemeBrush("MutedForegroundBrush", Brushes.Black);
            if (l < OneMB) return ThemeBrush("NormalForegroundBrush", Green);
            if (l < FiftyMB) return ThemeBrush("CautionForegroundBrush", Yellow);
            return ThemeBrush("AlertForegroundBrush", Red);
        }
        if (value is double d)
        {
            if (d <= 0) return ThemeBrush("MutedForegroundBrush", Brushes.Black);
            if (d < OneMB) return ThemeBrush("NormalForegroundBrush", Green);
            if (d < FiftyMB) return ThemeBrush("CautionForegroundBrush", Yellow);
            return ThemeBrush("AlertForegroundBrush", Red);
        }
        return ThemeBrush("MutedForegroundBrush", Brushes.Black);
    }

    public object ConvertBack(object value, System.Type targetType, object parameter, CultureInfo culture)
    {
        throw new System.NotSupportedException();
    }

    private static Brush ThemeBrush(string key, Brush fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { /* 资源缺失回退 */ }
        return fallback;
    }

    // 仅作为资源缺失时的最终回退,不参与主题切换,因此可 Freeze。
    private static readonly SolidColorBrush Green = Freeze(new SolidColorBrush(Color.FromRgb(0x16, 0xA3, 0x4A)));
    private static readonly SolidColorBrush Yellow = Freeze(new SolidColorBrush(Color.FromRgb(0xCA, 0x8A, 0x04)));
    private static readonly SolidColorBrush Red = Freeze(new SolidColorBrush(Color.FromRgb(0xDC, 0x26, 0x26)));

    private static SolidColorBrush Freeze(Brush b)
    {
        b.Freeze();
        return (SolidColorBrush)b;
    }
}
