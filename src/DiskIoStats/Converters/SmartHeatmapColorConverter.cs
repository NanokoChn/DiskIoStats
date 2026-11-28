using System;
using System.Globalization;
using System.Windows;
using System.Windows.Data;
using System.Windows.Media;

namespace DiskIoStats.Converters;

/// <summary>
/// SMART 天×盘热力图色阶(Phase 2 Task 5):将 (Ratio 0-1, HasData) 映射为
/// 「SmartHeatmapLowBrush -> SmartHeatmapHighBrush」的渐变笔刷,均为主题资源,避免硬编码。
/// 与现有 <see cref="HeatmapColorConverter"/> 的区别:
/// - 读取 SmartHeatmapLowBrush/SmartHeatmapHighBrush,不动既有 Heatmap 色阶;
/// - 通过 MultiBinding 接收 HasData:HasData=false 或空值(缺绑定/缺数据)返回主题空态色
///   SurfaceBrush,绝不进入 lerp,避免用 0 颜色伪装历史空洞;
/// - HasData=true 且 Ratio=0(覆盖内真实零值)映射到色阶低端(而非空态色),
///   区分"覆盖内无读写"与"覆盖范围外无数据"。
/// 量化缓存 + Freeze 与 HeatmapColorConverter 一致:按 32 档离散化缓存冻结 Brush,
/// 主题切换(通过 App.ResolvedIsDark 轮询检测)时整组缓存失效重建。
/// </summary>
public sealed class SmartHeatmapColorConverter : IMultiValueConverter
{
    /// <summary>量化档数:ratio 按 32 档离散化(0..32 共 33 个缓存槽),缓存对应 Brush。</summary>
    private const int QuantizationSteps = 32;

    private static readonly Brush[] _cache = new Brush[QuantizationSteps + 1];
    private static readonly object _cacheLock = new();
    /// <summary>缓存填充时的主题暗色状态。与 App.ResolvedIsDark 不一致时整组缓存失效。</summary>
    private static bool _cachedIsDark;
    /// <summary>缓存是否已初始化(区分"未填充"与"浅色主题下 isDark=false"的初始态)。</summary>
    private static bool _cacheInitialized;

    /// <summary>
    /// values[0] = Ratio(double,0-1);values[1] = HasData(bool)。
    /// HasData=false/缺失或 Ratio 非 double → 主题空态色 SurfaceBrush,不进 lerp。
    /// </summary>
    public object Convert(object[] values, Type targetType, object? parameter, CultureInfo culture)
    {
        // HasData 保护:false/null(或缺少 HasData 绑定)一律不上色,避免伪造历史空洞
        bool hasData = values is { Length: > 1 } && values[1] is bool b && b;
        if (!hasData)
        {
            return ThemeBrush("SurfaceBrush", Brushes.WhiteSmoke);
        }

        // 空值保护:Ratio 缺失/非 double 时按 0 处理(覆盖内真实零值 → 色阶低端)
        double ratio = values is { Length: > 0 } && values[0] is double d ? d : 0;
        ratio = Math.Max(0, Math.Min(1, ratio));

        // 主题切换检测(与 HeatmapColorConverter 相同的轮询策略):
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

        // 量化到 [0, QuantizationSteps] 档(0 = 色阶低端),缓存 Freeze 的 Brush。
        var step = (int)Math.Round(ratio * QuantizationSteps);
        if (step < 0) step = 0;
        if (step > QuantizationSteps) step = QuantizationSteps;

        // 无锁快速路径:已缓存则直接返回(Brush 已 Freeze,多线程读取安全)
        var cached = _cache[step];
        if (cached is not null) return cached;

        lock (_cacheLock)
        {
            // 双重检查:可能在等锁期间已被其他线程填充
            if (_cache[step] is null)
            {
                var low = BrushColor(ThemeBrush("SmartHeatmapLowBrush", Brushes.White));
                var high = BrushColor(ThemeBrush("SmartHeatmapHighBrush", Brushes.Orange));
                if (low is null || high is null)
                {
                    return ThemeBrush("SmartHeatmapHighBrush", Brushes.Orange);
                }

                var quantizedRatio = (double)step / QuantizationSteps;
                byte r = (byte)(low.Value.R + (high.Value.R - low.Value.R) * quantizedRatio);
                byte g = (byte)(low.Value.G + (high.Value.G - low.Value.G) * quantizedRatio);
                byte bl = (byte)(low.Value.B + (high.Value.B - low.Value.B) * quantizedRatio);
                var brush = new SolidColorBrush(Color.FromRgb(r, g, bl));
                brush.Freeze();  // 冻结:可跨线程共享,减少开销
                _cache[step] = brush;
                // 记录本次填充的主题状态(同一主题下所有档位颜色一致,首次填充即可)
                _cachedIsDark = currentIsDark;
                _cacheInitialized = true;
            }
            return _cache[step];
        }
    }

    public object[] ConvertBack(object value, Type[] targetTypes, object? parameter, CultureInfo culture)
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
