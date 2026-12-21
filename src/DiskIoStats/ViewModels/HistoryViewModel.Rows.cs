using System.Collections.ObjectModel;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Media;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using Microsoft.Win32;

namespace DiskIoStats.ViewModels;

public sealed class DailySummaryRow
{
    public string DayText { get; }
    public string AppName { get; }
    public string TotalReadText { get; }
    public string TotalWriteText { get; }
    public string AnomalyCountText { get; }
    public string PeakHourText { get; }
    public string PeakReadSpeedText { get; }
    public string PeakWriteSpeedText { get; }

    /// <summary>原始读字节量(M-14:排序专用,不直接绑定 UI)。</summary>
    public long TotalRead { get; }
    /// <summary>原始写字节量(M-14:排序专用,不直接绑定 UI)。</summary>
    public long TotalWrite { get; }

    public DailySummaryRow(DailySummary s)
    {
        DayText = s.Day.ToString("yyyy-MM-dd");
        AppName = s.AppName;
        TotalRead = s.TotalRead;
        TotalWrite = s.TotalWrite;
        TotalReadText = FormatHelper.FormatBytes(s.TotalRead);
        TotalWriteText = FormatHelper.FormatBytes(s.TotalWrite);
        AnomalyCountText = s.AnomalyCount > 0
            ? L.Plural("History.Report.AnomalyCount.Singular", "History.Report.AnomalyCount.Plural", s.AnomalyCount, s.AnomalyCount)
            : "-";
        PeakHourText = s.PeakHour.HasValue ? $"{s.PeakHour.Value:00}:00" : "-";
        PeakReadSpeedText = FormatHelper.FormatBytesPerSecond(s.PeakReadBps);
        PeakWriteSpeedText = FormatHelper.FormatBytesPerSecond(s.PeakWriteBps);
    }
}

/// <summary>
/// 贡献排行行视图模型(供 XAML 绑定)。
/// TotalText 为总读写量(读+写),PercentText 为占全部的百分比。
/// </summary>
public sealed class AppContributionRow
{
    public string AppName { get; }
    public string TotalReadText { get; }
    public string TotalWriteText { get; }
    public string TotalText { get; }
    public string PeakReadText { get; }
    public string PeakWriteText { get; }
    public string PercentText { get; }
    /// <summary>占比(0-100),供 UI 横条宽度绑定。</summary>
    public double Percent { get; }

    public AppContributionRow(AppContribution c, long grandTotal = 0)
    {
        AppName = c.AppName;
        TotalReadText = FormatHelper.FormatBytes(c.TotalRead);
        TotalWriteText = FormatHelper.FormatBytes(c.TotalWrite);
        TotalText = FormatHelper.FormatBytes(c.TotalRead + c.TotalWrite);
        PeakReadText = FormatHelper.FormatBytesPerSecond(c.PeakReadBps);
        PeakWriteText = FormatHelper.FormatBytesPerSecond(c.PeakWriteBps);
        var total = c.TotalRead + c.TotalWrite;
        Percent = grandTotal > 0 ? total * 100.0 / grandTotal : 0;
        PercentText = $"{Percent:F1}%";
    }
}

/// <summary>
/// 物理盘按设备明细行(历史页"物理磁盘设备读写"区)。
/// </summary>
public sealed class DiskBreakdownRowVm
{
    public string DiskId { get; }
    public string ReadText { get; }
    public string WriteText { get; }
    public string PeakReadText { get; }
    public string PeakWriteText { get; }

    public DiskBreakdownRowVm(DiskBreakdownRow row)
    {
        DiskId = row.DiskId;
        ReadText = FormatHelper.FormatBytes(row.ReadBytes);
        WriteText = FormatHelper.FormatBytes(row.WriteBytes);
        PeakReadText = FormatHelper.FormatBytesPerSecond(row.PeakReadBps);
        PeakWriteText = FormatHelper.FormatBytesPerSecond(row.PeakWriteBps);
    }
}

/// <summary>
/// 每日柱状图行(按日期聚合的总读写量)。
/// ReadRatio/WriteRatio 为占最大值的比例(0-1),供 UI 横条宽度绑定。
/// </summary>
public sealed class DailyBarRow
{
    public string DayText { get; }
    public string TotalReadText { get; }
    public string TotalWriteText { get; }
    public string TotalText { get; }
    public double ReadRatio { get; }
    public double WriteRatio { get; }

    public DailyBarRow(DateTime day, long totalRead, long totalWrite, long maxTotal)
    {
        DayText = day.ToString("MM-dd");
        TotalReadText = FormatHelper.FormatBytes(totalRead);
        TotalWriteText = FormatHelper.FormatBytes(totalWrite);
        TotalText = FormatHelper.FormatBytes(totalRead + totalWrite);
        ReadRatio = maxTotal > 0 ? (double)totalRead / maxTotal : 0;
        WriteRatio = maxTotal > 0 ? (double)totalWrite / maxTotal : 0;
    }
}

/// <summary>
/// 周报行(按周聚合)。
/// prevTotal:上一周(本周起始前 7 天)的读写总量,用于计算环比。
/// </summary>
public sealed class WeeklySummaryRow
{
    public string WeekRangeText { get; }
    public string TotalReadText { get; }
    public string TotalWriteText { get; }
    public string TotalText { get; }
    public string AnomalyCountText { get; }
    public string CoveredDaysText { get; }
    public string TopAppText { get; }
    /// <summary>环比上周(本周总量相对上周的变化百分比,带符号)。</summary>
    public string PrevTotalText { get; }
    /// <summary>峰值日期:该周内总读写量最大的那一天。</summary>
    public string PeakDayText { get; }

    /// <summary>物理周报导出用:周一零点、周日、原始读写字节与观测分钟数。</summary>
    internal DateTime WeekStart { get; private init; }
    internal DateTime WeekEnd { get; private init; }
    internal long PhysicalReadBytes { get; private init; }
    internal long PhysicalWriteBytes { get; private init; }
    internal int ObservedMinutes { get; private init; }

    /// <summary>
    /// 物理盘周报主行:总量、覆盖天与峰值日来自物理分钟记录;应用明细另列参考。
    /// prevTotalText 由调用方按两期设备集合与覆盖可比性计算,不可比时直接给出原因。
    /// </summary>
    internal WeeklySummaryRow(
        DateTime weekStart,
        IReadOnlyList<PhysicalDiskDailyTotal> daily,
        string prevTotalText,
        int anomalyCount)
    {
        var weekEnd = weekStart.AddDays(6);
        WeekRangeText = $"{weekStart:MM-dd} ~ {weekEnd:MM-dd}";
        WeekStart = weekStart.Date;
        WeekEnd = weekEnd.Date;
        var totalRead = daily.Sum(d => d.ReadBytes);
        var totalWrite = daily.Sum(d => d.WriteBytes);
        PhysicalReadBytes = totalRead;
        PhysicalWriteBytes = totalWrite;
        ObservedMinutes = daily.Sum(d => d.ObservedMinutes);
        var total = totalRead + totalWrite;
        TotalReadText = FormatHelper.FormatBytes(totalRead);
        TotalWriteText = FormatHelper.FormatBytes(totalWrite);
        TotalText = FormatHelper.FormatBytes(total);
        AnomalyCountText = anomalyCount > 0
            ? L.Plural("History.Report.AnomalyCount.Singular", "History.Report.AnomalyCount.Plural", anomalyCount, anomalyCount)
            : "—";
        CoveredDaysText = L.Plural("History.Report.Days.Singular", "History.Report.Days.Plural", daily.Count, daily.Count);
        TopAppText = L.Get("History.Report.TopAppReference");
        PrevTotalText = prevTotalText;

        var peak = daily.OrderByDescending(d => d.ReadBytes + d.WriteBytes).FirstOrDefault();
        PeakDayText = peak is null ? "—" : peak.Day.ToString("MM-dd");
    }
}

/// <summary>
/// 日报页"区间读写量 Top 5"横向条形图行。
/// ReadRatio/WriteRatio 为占最大值的比例(0-1),供 UI 横条宽度绑定。
/// </summary>
public sealed class TopAppBarRow
{
    public string AppName { get; }
    public string TotalReadText { get; }
    public string TotalWriteText { get; }
    public string TotalText { get; }
    public double ReadRatio { get; }
    public double WriteRatio { get; }

    public TopAppBarRow(AppContribution c, long maxTotal)
    {
        AppName = c.AppName;
        TotalReadText = FormatHelper.FormatBytes(c.TotalRead);
        TotalWriteText = FormatHelper.FormatBytes(c.TotalWrite);
        TotalText = FormatHelper.FormatBytes(c.TotalRead + c.TotalWrite);
        ReadRatio = maxTotal > 0 ? (double)c.TotalRead / maxTotal : 0;
        WriteRatio = maxTotal > 0 ? (double)c.TotalWrite / maxTotal : 0;
    }
}

/// <summary>
/// 热力图单个单元格:某小时的读/写字节与归一化比例。
/// HasData=false 表示该小时未采样,与实测 0 B 的空闲小时分开呈现。
/// </summary>
public sealed class HeatCell
{
    public string DayText { get; }
    public int Hour { get; }
    public long ReadBytes { get; }
    public long WriteBytes { get; }
    public long TotalBytes { get; }
    public double Ratio { get; }
    public bool HasData { get; }
    public string Tooltip { get; }
    public string DetailText { get; }

    public HeatCell(string dayText, int hour, long readBytes, long writeBytes, long totalBytes, double ratio, bool hasData = true)
    {
        DayText = dayText;
        Hour = hour;
        ReadBytes = readBytes;
        WriteBytes = writeBytes;
        TotalBytes = totalBytes;
        Ratio = ratio;
        HasData = hasData;
        DetailText = hasData
            ? L.Format(
                "History.Heatmap.Cell.Detail",
                dayText,
                hour.ToString("00", CultureInfo.InvariantCulture),
                FormatHelper.FormatBytes(readBytes),
                FormatHelper.FormatBytes(writeBytes),
                FormatHelper.FormatBytes(totalBytes))
            : L.Format(
                "History.Heatmap.Cell.NoSample",
                dayText,
                hour.ToString("00", CultureInfo.InvariantCulture));
        Tooltip = DetailText;
    }
}

/// <summary>热力图一行:一个日期 + 24 个单元格。</summary>
public sealed class HeatmapRow
{
    public string DayText { get; }
    public List<HeatCell> Cells { get; }

    public HeatmapRow(string dayText, List<HeatCell> cells)
    {
        DayText = dayText;
        Cells = cells;
    }
}

/// <summary>
/// 天×盘热力图单元格(Phase 2 Task 5):某天某(规范化)逻辑盘的读写总字节。
/// 保留 HeatCell 的 tooltip/detail 结构;HasData=false 表示该日超出实际覆盖范围
/// (早于实际最早 OS 数据日或晚于最晚数据日),不得送入颜色比例计算为 0,
/// 以 "无此范围数据" 明确标注,不以 0 颜色伪装历史空洞。
/// </summary>
public sealed class DiskHeatCell
{
    public string DayText { get; }
    public string DiskId { get; }
    public long TotalBytes { get; }
    /// <summary>归一化比例(0-1,相对覆盖内最大单元格);仅 HasData=true 时有意义。</summary>
    public double Ratio { get; }
    public bool HasData { get; }
    public string Tooltip { get; }
    public string DetailText { get; }

    public DiskHeatCell(string dayText, string diskId, long totalBytes, double ratio, bool hasData)
    {
        DayText = dayText;
        DiskId = diskId;
        TotalBytes = totalBytes;
        Ratio = ratio;
        HasData = hasData;
        DetailText = hasData
            ? L.Format("History.Heatmap.DiskCell.Detail", dayText, diskId, FormatHelper.FormatBytes(totalBytes))
            : L.Format("History.Heatmap.NoRangeData", dayText, diskId);
        Tooltip = DetailText;
    }
}

/// <summary>天×盘热力图一行:一个日期 + 每个映射盘一个单元格(列数 = 规范化盘数)。</summary>
public sealed class DiskHeatmapRow
{
    public string DayText { get; }
    public List<DiskHeatCell> Cells { get; }

    public DiskHeatmapRow(string dayText, List<DiskHeatCell> cells)
    {
        DayText = dayText;
        Cells = cells;
    }
}

/// <summary>
/// 应用×盘热力图单元格(Phase 2 Task 7):某应用在某(规范化)逻辑盘的读写总字节。
/// 仿 DiskHeatCell 的 tooltip/detail 结构;HasData=false 表示该 (应用,盘) 组合
/// 不在查询返回的覆盖范围内(应用非 Top-N / 盘无任何返回行),不得送入颜色比例
/// 计算为 0——矩阵补零只限"返回应用 × 实际盘列表"覆盖范围内的缺失组合。
/// </summary>
public sealed class AppDiskHeatCell
{
    public string AppName { get; }
    public string DiskId { get; }
    public long TotalBytes { get; }
    /// <summary>归一化比例(0-1,相对覆盖内最大单元格);仅 HasData=true 时有意义。</summary>
    public double Ratio { get; }
    public bool HasData { get; }
    public string Tooltip { get; }
    public string DetailText { get; }

    public AppDiskHeatCell(string appName, string diskId, long totalBytes, double ratio, bool hasData)
    {
        AppName = appName;
        DiskId = diskId;
        TotalBytes = totalBytes;
        Ratio = ratio;
        HasData = hasData;
        DetailText = hasData
            ? L.Format("History.Heatmap.DiskCell.Detail", appName, diskId, FormatHelper.FormatBytes(totalBytes))
            : L.Format("History.Heatmap.NoRangeData", appName, diskId);
        Tooltip = DetailText;
    }
}

/// <summary>应用×盘热力图一行:一个应用(行键) + 每个盘一个单元格(列数 = 实际返回盘数)。</summary>
public sealed class AppDiskHeatmapRow
{
    public string AppName { get; }
    public List<AppDiskHeatCell> Cells { get; }

    public AppDiskHeatmapRow(string appName, List<AppDiskHeatCell> cells)
    {
        AppName = appName;
        Cells = cells;
    }
}

/// <summary>
/// 应用占比条分段(Phase 2 Task 6):横向堆叠占比条的一段。
/// Ratio 由 VM 按全量已归属字节归一(0-1);PercentText 为展示字符串(如 "23.4%")。
/// 控件只消费 Ratio(0-1)与 ColorKey(按主题 Brush 键解析 DynamicResource,不传 Brush 进数据),
/// 规避 Percent(0-100)与 RatioToWidthConverter(0-1)换算风险(R2-9)。
/// </summary>
public sealed class AppContributionSegment
{
    /// <summary>应用名(或合并段名 "其余已归属")。</summary>
    public string Name { get; }

    /// <summary>该段读写总字节(读+写),供 tooltip 格式化展示。</summary>
    public long Bytes { get; }

    /// <summary>占全量比例(0-1,归一化),供控件换算分段宽度。</summary>
    public double Ratio { get; }

    /// <summary>主题 Brush 的 ResourceKey(如 "SharePalette1Brush"/"ShareRestBrush")。</summary>
    public string ColorKey { get; }

    /// <summary>展示字符串(如 "23.4%"),用于图例与 tooltip。</summary>
    public string PercentText { get; }

    public AppContributionSegment(string name, long bytes, double ratio, string colorKey, string percentText)
    {
        Name = name;
        Bytes = bytes;
        Ratio = ratio;
        ColorKey = colorKey;
        PercentText = percentText;
    }
}

/// <summary>
/// 应用搜索列表项:应用名 + 图标。图标从运行中进程的 exe 路径提取,
/// 已退出的历史应用无图标(null),UI 降级为不显示。
/// </summary>
public sealed class AppSearchItem
{
    /// <summary>稳定逻辑键(哨兵键或真实应用名),选择时回写 ViewModel。</summary>
    public string Key { get; }

    /// <summary>展示名(哨兵键映射为本地化文案)。</summary>
    public string Name { get; }

    public ImageSource? Icon { get; }

    public AppSearchItem(string key, string name, ImageSource? icon)
    {
        Key = key;
        Name = name;
        Icon = icon;
    }
}
