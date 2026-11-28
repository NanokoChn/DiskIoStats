using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskIoStats.Converters;

/// <summary>
/// 环比文本 → 前景色:上升(+)用绿色(正常态),下降(-)用红色(告警态),其它(—/持平)用中性灰。
/// 复用主题状态色,避免硬编码。
/// </summary>
public sealed class DeltaToForegroundConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var text = value as string;
        if (string.IsNullOrEmpty(text)) return ThemeBrush("MutedForegroundBrush", Brushes.Gray);
        if (text.StartsWith("+", StringComparison.Ordinal)) return ThemeBrush("NormalForegroundBrush", Brushes.Green);
        if (text.StartsWith("-", StringComparison.Ordinal)) return ThemeBrush("AlertForegroundBrush", Brushes.Red);
        return ThemeBrush("MutedForegroundBrush", Brushes.Gray);
    }

    public object? ConvertBack(object value, Type targetType, object? parameter, CultureInfo culture)
        => throw new NotSupportedException();

    private static Brush ThemeBrush(string key, Brush fallback)
    {
        try
        {
            if (Application.Current?.TryFindResource(key) is Brush b) return b;
        }
        catch { /* 资源缺失回退 */ }
        return fallback;
    }
}
