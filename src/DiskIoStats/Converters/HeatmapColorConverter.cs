using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskIoStats.Converters;

/// <summary>
/// 热力图色阶:将 0-1 的比例映射为「浅橙 -> 深橙」的渐变笔刷。
/// 浅端为 HeatmapLowBrush,深端复用 WriteMetricBrush(橙),均为主题资源,避免硬编码。
/// 比例为 0(无数据)时返回浅灰 SurfaceBrush,与有数据格区分。
/// WP7-E1: 按 32 档量化 ratio 并缓存对应 Freeze 的 SolidColorBrush,避免每次转换新建 Brush。
/// 原实现每次 Convert 都 new SolidColorBrush 且不 Freeze,高频滚动时产生大量未冻结对象。
/// WP7-E1(返工): 静态缓存键必须包含主题状态,否则 Light/Dark 切换后仍返回旧主题颜色。
/// 通过在 Convert 入口比对 App.ResolvedIsDark 与缓存时记录的 _cachedIsDark 检测主题变更,
/// 变更时清空整组缓存重新填充(无 ThemeChanged 事件,轮询代价极低:一次 bool 比较)。
/// </summary>
public sealed class HeatmapColorConverter : IValueConverter
{
    /// <summary>量化档数:ratio 按 32 档离散化,缓存对应 Brush。</summary>
    private const int QuantizationSteps = 32;

    private static readonly Brush[] _cache = new Brush[QuantizationSteps + 1];
    private static readonly object _cacheLock = new();
    /// <summary>缓存填充时的主题暗色状态。与 App.ResolvedIsDark 不一致时整组缓存失效。</summary>
    private static bool _cachedIsDark;
    /// <summary>缓存是否已初始化(区分"未填充"与"浅色主题下 isDark=false"的初始态)。</summary>
    private static bool _cacheInitialized;

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        double ratio = value is double d ? d : 0;
        ratio = Math.Max(0, Math.Min(1, ratio));

        if (ratio <= 0)
        {
            return ThemeBrush("SurfaceBrush", Brushes.WhiteSmoke);
        }

        // WP7-E1(返工): 主题切换检测。App.ResolvedIsDark 在 ApplyTheme/TryApplyTheme 时更新。
        // 缓存以某主题填充后,若主题变更,冻结的 Brush 颜色不再匹配新主题,必须清空重建。
        var currentIsDark = App.ResolvedIsDark;
        if (_cacheInitialized && _cachedIsDark != currentIsDark)
        {
            lock (_cacheLock)
            {
                // 双重检查:可能在等锁期间已被其他线程清空并重建
                if (_cacheInitialized && _cachedIsDark != currentIsDark)
                {
                    Array.Clear(_cache);
                    _cacheInitialized = false;
                }
            }
        }

        // WP7-E1: 量化到 [1, QuantizationSteps] 档,缓存 Freeze 的 Brush。
        // 量化后最多 32 种不同颜色,避免无界分配;同档复用同一冻结实例。
        var step = (int)Math.Ceiling(ratio * QuantizationSteps);
        if (step < 1) step = 1;
        if (step > QuantizationSteps) step = QuantizationSteps;

        // 无锁快速路径:已缓存则直接返回(Brush 已 Freeze,多线程读取安全)
        var cached = _cache[step];
        if (cached is not null) return cached;

        lock (_cacheLock)
        {
            // 双重检查:可能在等锁期间已被其他线程填充
            if (_cache[step] is null)
            {
                var low = BrushColor(ThemeBrush("HeatmapLowBrush", Brushes.White));
                var high = BrushColor(ThemeBrush("WriteMetricBrush", Brushes.Orange));
                if (low is null || high is null)
                {
                    return ThemeBrush("WriteMetricBrush", Brushes.Orange);
                }

                var quantizedRatio = (double)step / QuantizationSteps;
                byte r = (byte)(low.Value.R + (high.Value.R - low.Value.R) * quantizedRatio);
                byte g = (byte)(low.Value.G + (high.Value.G - low.Value.G) * quantizedRatio);
                byte b = (byte)(low.Value.B + (high.Value.B - low.Value.B) * quantizedRatio);
                var brush = new SolidColorBrush(Color.FromRgb(r, g, b));
                brush.Freeze();  // 冻结:可跨线程共享,减少开销
                _cache[step] = brush;
                // 记录本次填充的主题状态(同一主题下所有档位颜色一致,首次填充即可)
                _cachedIsDark = currentIsDark;
                _cacheInitialized = true;
            }
            return _cache[step];
        }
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

    private static Color? BrushColor(Brush brush) => brush is SolidColorBrush sb ? sb.Color : null;
}
