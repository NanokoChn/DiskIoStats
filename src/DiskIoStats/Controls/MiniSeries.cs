using System.Collections.Generic;

namespace DiskIoStats.Controls;

/// <summary>
/// 序列线型来源控制(SMART Phase 2 Task 4 spike):
/// Auto = 保持既有语义(多序列:读实线/写虚线;经典单序列:读/写均实线);
/// Solid / Dashed = 该序列的读线与写线都按此线型绘制。
/// 用于 SMART 佐证页按来源区分 SMART(实线)/OS(虚线),不复用"read 实线/write 虚线"固定语义。
/// </summary>
public enum LineStyle
{
    Auto,
    Solid,
    Dashed
}

/// <summary>
/// 趋势图的一组序列(对应一个应用或一个数据来源)。
/// ReadValues/WriteValues 分别为读取/写入速度序列(共享同一时间戳 Timestamps)。
/// ColorKey 为主题 Brush 的 ResourceKey(如 "WriteMetricBrush"),绘制时通过 FindResource 解析,
/// 避免硬编码颜色,与全局配色规范保持一致。
/// 序列值中的 double.NaN 表示该点无数据(缺口):绘制时断线,不连接到 0。
/// </summary>
public class MiniSeries
{
    /// <summary>序列标签(应用名/来源名),用于图例与 tooltip。</summary>
    public string? Label { get; set; }

    /// <summary>主色对应的主题 Brush 键(如 "WriteMetricBrush"/"AccentBrush")。</summary>
    public string? ColorKey { get; set; }

    /// <summary>来源线型:Auto=保持默认行为;Solid/Dashed 显式覆盖该序列所有线。</summary>
    public LineStyle LineStyle { get; set; } = LineStyle.Auto;

    /// <summary>读取速度序列(B/s)。实线绘制。</summary>
    public IEnumerable<double>? ReadValues { get; set; }

    /// <summary>写入速度序列(B/s)。虚线绘制。</summary>
    public IEnumerable<double>? WriteValues { get; set; }

    /// <summary>每点时间戳(与 Read/Write 等长,按显示顺序)。</summary>
    public IEnumerable<System.DateTime>? Timestamps { get; set; }
}
