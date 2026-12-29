using System.Globalization;
using System.IO;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DiskIoStats.Export;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using Microsoft.Win32;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 日报主区的物理盘装配结果。日柱、周报与全局热力图全部来自物理盘分钟记录;
/// 应用日报、Top 5 与应用明细仍由 daily_summary 独立提供,两者不混合相加。
/// </summary>
internal sealed record PhysicalReportViewData(
    IReadOnlyList<PhysicalDiskDailyTotal> Daily,
    IReadOnlyList<HeatmapRow> HeatmapRows,
    IReadOnlyList<WeeklySummaryRow> Weekly,
    long TotalRead,
    long TotalWrite,
    int CoveredDays,
    int ObservedMinutes,
    DateTime PrevFrom,
    DateTime PrevToExclusive,
    long PrevRead,
    long PrevWrite,
    PhysicalComparisonState ComparisonState)
{
    public bool HasData => Daily.Count > 0;
}

/// <summary>
/// 物理盘两期总量是否具备环比资格。顶部读写卡与周报行共用同一判定,
/// 避免出现"表格写覆盖不足、顶部仍给百分比"的分叉。
/// </summary>
internal enum PhysicalComparisonState
{
    Comparable,
    CoverageInsufficient,
    NoComparableBase
}

public partial class HistoryViewModel
{
    /// <summary>
    /// 按本地日、周一起始的周和小时聚合物理盘分钟量。
    /// 未采样的日/小时不出现在结果中;实测 0 B 的日/小时保留为 0。
    /// </summary>
    internal PhysicalReportViewData BuildPhysicalReportView(
        DateTime fromDate,
        DateTime toDate,
        IReadOnlyDictionary<DateTime, int>? anomalyByWeek = null)
    {
        var from = fromDate.Date;
        var toExclusive = toDate.Date.AddDays(1);
        var rangeDays = (toExclusive - from).Days;

        // 区间对比取紧邻的等长上一范围;周报另需最早一周的前一周,最多再向前 13 天。
        var fetchDays = Math.Max(rangeDays, 13);
        var fetchFrom = from.AddDays(-fetchDays);
        // 日总量与按设备覆盖来自同一读事务;展示用观测分钟和可比性用的设备日覆盖
        // 都按去重后的 UTC 分钟键统计,避免跨会话边界分钟重复计数。
        var dailySnapshot = _store.QueryPhysicalDiskDailyReport(fetchFrom, toExclusive);
        var dailyByDevice = dailySnapshot.ByDevice;
        var distinctMinutesByDay = dailySnapshot.DistinctMinutes
            .ToDictionary(r => r.Day, r => r.ObservedMinutes);
        var hourly = _store.QueryPhysicalDiskHourly(from, toExclusive);

        var currentRows = dailyByDevice.Where(r => r.Day >= from && r.Day < toExclusive).ToList();
        var daily = currentRows
            .GroupBy(r => r.Day)
            .Select(g => new PhysicalDiskDailyTotal(
                g.Key,
                g.Sum(r => r.ReadBytes),
                g.Sum(r => r.WriteBytes),
                distinctMinutesByDay.TryGetValue(g.Key, out var observed)
                    ? observed
                    : g.Max(r => r.ObservedMinutes)))
            .OrderBy(d => d.Day)
            .ToList();

        var prevFrom = from.AddDays(-rangeDays);
        var prevRows = dailyByDevice.Where(r => r.Day >= prevFrom && r.Day < from).ToList();
        var rangeDaysList = Enumerable.Range(0, rangeDays).Select(i => from.AddDays(i)).ToList();
        var previousDaysList = Enumerable.Range(0, rangeDays).Select(i => prevFrom.AddDays(i)).ToList();
        var comparisonState = EvaluatePhysicalComparison(
            currentRows, prevRows, rangeDaysList, previousDaysList);

        var weekly = BuildPhysicalWeeklyRows(
            from, toExclusive, dailyByDevice, distinctMinutesByDay, anomalyByWeek);

        return new PhysicalReportViewData(
            daily,
            BuildPhysicalHeatmapRows(hourly),
            weekly,
            daily.Sum(d => d.ReadBytes),
            daily.Sum(d => d.WriteBytes),
            daily.Count,
            daily.Sum(d => d.ObservedMinutes),
            prevFrom,
            from,
            prevRows.Sum(r => r.ReadBytes),
            prevRows.Sum(r => r.WriteBytes),
            comparisonState);
    }

    private static List<DailyBarRow> BuildPhysicalDailyBars(IReadOnlyList<PhysicalDiskDailyTotal> daily)
    {
        var result = new List<DailyBarRow>(daily.Count);
        if (daily.Count == 0) return result;

        long maxTotal = daily.Max(d => d.ReadBytes + d.WriteBytes);
        if (maxTotal <= 0) maxTotal = 1;
        foreach (var day in daily)
        {
            result.Add(new DailyBarRow(day.Day, day.ReadBytes, day.WriteBytes, maxTotal));
        }
        return result;
    }

    private static List<HeatmapRow> BuildPhysicalHeatmapRows(IReadOnlyList<PhysicalDiskHourCell> hourly)
    {
        var result = new List<HeatmapRow>();
        if (hourly.Count == 0) return result;

        long maxCell = hourly.Max(c => c.TotalBytes);
        if (maxCell <= 0) maxCell = 1;

        foreach (var dayGroup in hourly.GroupBy(c => c.Day).OrderBy(g => g.Key))
        {
            var dayText = dayGroup.Key.ToString("yyyy-MM-dd");
            var cells = new List<HeatCell>(24);
            for (var hour = 0; hour < 24; hour++)
            {
                var found = dayGroup.FirstOrDefault(c => c.Hour == hour);
                long read = found?.ReadBytes ?? 0;
                long write = found?.WriteBytes ?? 0;
                long total = found?.TotalBytes ?? 0;
                var hasData = found is not null;
                var ratio = hasData && maxCell > 0 ? (double)total / maxCell : 0;
                cells.Add(new HeatCell(dayText, hour, read, write, total, ratio, hasData));
            }
            result.Add(new HeatmapRow(dayText, cells));
        }
        return result;
    }

    /// <summary>
    /// 周报仅在两期都完整落在查询范围、设备集合相同、每台设备逐日都有记录且两期采样密度可比时才给环比;
    /// 其余情况返回"覆盖不足",基数为 0 返回"无可比基数"。
    /// </summary>
    private static List<WeeklySummaryRow> BuildPhysicalWeeklyRows(
        DateTime from,
        DateTime toExclusive,
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> dailyByDevice,
        IReadOnlyDictionary<DateTime, int> distinctMinutesByDay,
        IReadOnlyDictionary<DateTime, int>? anomalyByWeek)
    {
        var result = new List<WeeklySummaryRow>();
        var inRange = dailyByDevice.Where(r => r.Day >= from && r.Day < toExclusive).ToList();
        if (inRange.Count == 0) return result;

        var weekStarts = inRange
            .Select(r => WeekStart(r.Day))
            .Distinct()
            .OrderBy(d => d)
            .ToList();

        foreach (var weekStart in weekStarts)
        {
            var weekEnd = weekStart.AddDays(7);
            var currentRows = inRange.Where(r => r.Day >= weekStart && r.Day < weekEnd).ToList();
            var daily = currentRows
                .GroupBy(r => r.Day)
                .Select(g => new PhysicalDiskDailyTotal(
                    g.Key,
                    g.Sum(r => r.ReadBytes),
                    g.Sum(r => r.WriteBytes),
                    distinctMinutesByDay.TryGetValue(g.Key, out var observed)
                        ? observed
                        : g.Max(r => r.ObservedMinutes)))
                .OrderBy(d => d.Day)
                .ToList();

            var previousStart = weekStart.AddDays(-7);
            var previousRows = dailyByDevice
                .Where(r => r.Day >= previousStart && r.Day < weekStart)
                .ToList();

            var prevText = BuildPhysicalWeekComparison(
                weekStart, from, toExclusive, currentRows, previousRows, daily);
            var anomaly = anomalyByWeek is not null && anomalyByWeek.TryGetValue(weekStart, out var value)
                ? value
                : 0;
            result.Add(new WeeklySummaryRow(weekStart, daily, prevText, anomaly));
        }
        return result;
    }

    private static string BuildPhysicalWeekComparison(
        DateTime weekStart,
        DateTime from,
        DateTime toExclusive,
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> currentRows,
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> previousRows,
        IReadOnlyList<PhysicalDiskDailyTotal> currentDaily)
    {
        var weekEnd = weekStart.AddDays(7);
        if (weekStart < from || weekEnd > toExclusive)
        {
            return L.Get("History.Comparison.InsufficientCoverage");
        }

        var weekDays = Enumerable.Range(0, 7).Select(i => weekStart.AddDays(i)).ToList();
        var previousDays = weekDays.Select(d => d.AddDays(-7)).ToList();
        var state = EvaluatePhysicalComparison(currentRows, previousRows, weekDays, previousDays);
        if (state == PhysicalComparisonState.NoComparableBase)
        {
            return L.Get("History.Comparison.NoBaseline");
        }
        if (state == PhysicalComparisonState.CoverageInsufficient)
        {
            return L.Get("History.Comparison.InsufficientCoverage");
        }

        var currentTotal = currentDaily.Sum(d => d.ReadBytes + d.WriteBytes);
        var previousTotal = previousRows.Sum(r => r.ReadBytes + r.WriteBytes);
        var ratio = (currentTotal - previousTotal) * 100.0 / previousTotal;
        return $"{(ratio >= 0 ? "+" : "")}{ratio.ToString("F1", CultureInfo.InvariantCulture)}%";
    }

    /// <summary>
    /// 两期可比的统一判定:设备集合一致、每台设备逐日都有足够的有效分钟,
    /// 且两期采样密度相差不超过一倍。顶部读写卡与周报行必须共用此结果。
    /// </summary>
    private static PhysicalComparisonState EvaluatePhysicalComparison(
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> currentRows,
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> previousRows,
        IReadOnlyList<DateTime> currentDays,
        IReadOnlyList<DateTime> previousDays)
    {
        if (currentRows.Count == 0 || previousRows.Count == 0)
        {
            return PhysicalComparisonState.NoComparableBase;
        }
        if (currentDays.Count == 0 || previousDays.Count == 0)
        {
            return PhysicalComparisonState.CoverageInsufficient;
        }

        var currentDevices = currentRows.Select(r => r.DeviceKey).Distinct().OrderBy(k => k).ToList();
        var previousDevices = previousRows.Select(r => r.DeviceKey).Distinct().OrderBy(k => k).ToList();
        if (previousDevices.Count == 0)
        {
            return PhysicalComparisonState.NoComparableBase;
        }
        if (!currentDevices.SequenceEqual(previousDevices))
        {
            return PhysicalComparisonState.CoverageInsufficient;
        }

        foreach (var device in currentDevices)
        {
            if (!CoversEveryDayWithSamples(currentRows, device, currentDays)
                || !CoversEveryDayWithSamples(previousRows, device, previousDays))
            {
                return PhysicalComparisonState.CoverageInsufficient;
            }

            // "每天出现过"不够:两期都只有零星样本时也能通过比例门槛,
            // 所以逐日有效分钟数还要有绝对下限。密度相差超过一倍同样不可比。
            var currentMinutes = currentRows
                .Where(r => r.DeviceKey == device)
                .Sum(r => r.ObservedMinutes);
            var previousMinutes = previousRows
                .Where(r => r.DeviceKey == device)
                .Sum(r => r.ObservedMinutes);
            if (Math.Min(currentMinutes, previousMinutes) * 2 < Math.Max(currentMinutes, previousMinutes))
            {
                return PhysicalComparisonState.CoverageInsufficient;
            }
        }

        return previousRows.Sum(r => r.ReadBytes + r.WriteBytes) <= 0
            ? PhysicalComparisonState.NoComparableBase
            : PhysicalComparisonState.Comparable;
    }

    /// <summary>每天每台设备至少 60 个有效分钟,避免用一分钟样本外推整日用量。</summary>
    private const int MinimumComparableMinutesPerDay = 60;

    private static bool CoversEveryDayWithSamples(
        IReadOnlyList<PhysicalDiskDailyDeviceTotal> rows,
        string deviceKey,
        IReadOnlyList<DateTime> days)
    {
        var minutesByDay = rows
            .Where(r => r.DeviceKey == deviceKey)
            .GroupBy(r => r.Day)
            .ToDictionary(g => g.Key, g => g.Sum(r => r.ObservedMinutes));
        return days.All(day => minutesByDay.TryGetValue(day, out var minutes)
            && minutes >= MinimumComparableMinutesPerDay);
    }

    private static DateTime WeekStart(DateTime day)
    {
        var date = day.Date;
        var diff = (7 + (int)date.DayOfWeek - (int)DayOfWeek.Monday) % 7;
        return date.AddDays(-diff);
    }

    /// <summary>物理盘区间覆盖说明:范围、有记录天数与设备分钟数;应用参考单独计数。</summary>
    internal static string BuildPhysicalReportStatus(
        PhysicalReportViewData data,
        int appReferenceRows)
    {
        if (!data.HasData)
        {
            return appReferenceRows == 0
                ? L.Get("History.Report.Physical.Empty")
                : L.Plural(
                    "History.Report.Physical.EmptyWithAppRef.Singular",
                    "History.Report.Physical.EmptyWithAppRef.Plural",
                    appReferenceRows,
                    appReferenceRows);
        }
        var daysText = L.Plural("History.Report.Days.Singular", "History.Report.Days.Plural", data.CoveredDays, data.CoveredDays);
        var minutesText = L.Plural(
            "History.Report.ObservedMinutes.Singular",
            "History.Report.ObservedMinutes.Plural",
            data.ObservedMinutes,
            data.ObservedMinutes);
        var appRowsText = L.Plural(
            "History.Report.AppRefRows.Singular",
            "History.Report.AppRefRows.Plural",
            appReferenceRows,
            appReferenceRows);
        return L.Format("History.Report.Physical.SummaryPrefix", daysText, minutesText, appRowsText);
    }

    /// <summary>物理盘区间对比文案;基数为 0 或上一范围无记录时显示"无"。</summary>
    internal static string FormatPhysicalDelta(long current, long previous)
    {
        if (previous <= 0) return "—";
        return DeltaPercent(current, previous);
    }

    /// <summary>覆盖不可比时与周报行使用同一结论,不再给出可能误导的百分比。</summary>
    internal static string FormatPhysicalComparison(
        PhysicalComparisonState state, long current, long previous)
    {
        return state == PhysicalComparisonState.CoverageInsufficient
            ? L.Get("History.Comparison.InsufficientCoverage")
            : FormatPhysicalDelta(current, previous);
    }

    // ============== 物理盘 CSV 导出 ==============

    private PhysicalReportViewData? _lastPhysicalReport;
    private DateTime _lastReportFrom;
    private DateTime _lastReportTo;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhysicalTrendExportStatus))]
    private string _physicalTrendExportStatusText = string.Empty;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasPhysicalReportExportStatus))]
    private string _physicalReportExportStatusText = string.Empty;

    public bool HasPhysicalTrendExportStatus => !string.IsNullOrEmpty(PhysicalTrendExportStatusText);
    public bool HasPhysicalReportExportStatus => !string.IsNullOrEmpty(PhysicalReportExportStatusText);

    /// <summary>物理趋势导出仅对应当前表单范围的上一次成功查询;改日期未重查时禁用。</summary>
    public bool CanExportPhysicalTrend =>
        HasQueriedTrend
        && !_trendQueryFailed
        && !IsQueryingTrend
        && _allDiskTrendPoints.Count > 0
        && _lastTrendFrom == TrendFrom
        && _lastTrendTo == TrendTo;

    /// <summary>物理报表导出仅对应上一次成功查询且与当前表单日期一致。</summary>
    public bool CanExportPhysicalReport =>
        !IsQueryingReport
        && _lastPhysicalReport is { HasData: true }
        && _lastReportFrom == ReportFrom.Date
        && _lastReportTo == ReportTo.Date;

    [RelayCommand]
    public void ExportPhysicalTrendCsv()
    {
        if (!CanExportPhysicalTrend)
        {
            PhysicalTrendExportStatusText = L.Get("History.Export.PhysicalTrend.NoData");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildPhysicalTrendExportFileName()
        };
        if (dlg.ShowDialog() != true) return;

        var points = _allDiskTrendPoints.ToList();
        var path = dlg.FileName;
        PhysicalTrendExportStatusText = L.Get("History.Export.PhysicalTrend.InProgress");
        _ = Task.Run(() =>
        {
            var (success, error) = HistoryCsvWriter.Write(path, BuildPhysicalTrendCsv(points));
            SafeDispatch(() => PhysicalTrendExportStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(path))
                : error ?? L.Get("History.Export.Failed"));
        });
    }

    [RelayCommand]
    public void ExportPhysicalReportCsv()
    {
        if (!CanExportPhysicalReport || _lastPhysicalReport is null)
        {
            PhysicalReportExportStatusText = L.Get("History.Export.PhysicalReport.NoData");
            return;
        }

        var dlg = new SaveFileDialog
        {
            Filter = L.Get("History.Export.CsvDialogFilter"),
            FileName = BuildPhysicalReportExportFileName()
        };
        if (dlg.ShowDialog() != true) return;

        var data = _lastPhysicalReport;
        var mode = ReportViewMode;
        var path = dlg.FileName;
        PhysicalReportExportStatusText = L.Get("History.Export.PhysicalReport.InProgress");
        _ = Task.Run(() =>
        {
            var (success, error) = HistoryCsvWriter.Write(path, BuildPhysicalReportCsv(data, mode));
            SafeDispatch(() => PhysicalReportExportStatusText = success
                ? L.Format("History.Export.ExportedTo", Path.GetFileName(path))
                : error ?? L.Get("History.Export.Failed"));
        });
    }

    internal string BuildPhysicalTrendExportFileName() =>
        L.Format(
            "History.Export.PhysicalTrend.FileName",
            _lastTrendFrom.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture),
            _lastTrendTo.ToString("yyyyMMdd_HHmm", CultureInfo.InvariantCulture));

    internal string BuildPhysicalReportExportFileName()
    {
        // 优先使用上次成功查询的范围快照;尚未查询成功时回退当前表单属性。
        var from = _lastReportFrom != default ? _lastReportFrom : ReportFrom;
        var to = _lastReportTo != default ? _lastReportTo : ReportTo;
        return L.Format(
            "History.Export.PhysicalReport.FileName",
            from.ToString("yyyyMMdd", CultureInfo.InvariantCulture),
            to.ToString("yyyyMMdd", CultureInfo.InvariantCulture));
    }

    /// <summary>
    /// 物理趋势 CSV:每行一个已查询分钟,时间带本地偏移;空区间只写表头,不补 0。
    /// </summary>
    internal static string BuildPhysicalTrendCsv(IReadOnlyList<DiskIoMinutePoint> points)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.PhysicalTrend.Header"));
        foreach (var point in points)
        {
            // 数据层保留 UTC;导出按用户本地时间并带偏移。
            sb.AppendLine(string.Join(",",
                point.Timestamp.ToLocalTime().ToString("yyyy-MM-dd HH:mm:ss zzz", CultureInfo.InvariantCulture),
                point.ReadBytes.ToString(CultureInfo.InvariantCulture),
                point.WriteBytes.ToString(CultureInfo.InvariantCulture),
                point.PeakReadBps.ToString(CultureInfo.InvariantCulture),
                point.PeakWriteBps.ToString(CultureInfo.InvariantCulture)));
        }
        return sb.ToString();
    }

    /// <summary>
    /// 物理报表 CSV:按当前日/周视图输出起止、观测分钟数与原始读写字节。
    /// 只导出有命中记录的日/周,空区间只写表头。
    /// </summary>
    internal static string BuildPhysicalReportCsv(PhysicalReportViewData data, string viewMode)
    {
        var sb = new StringBuilder();
        sb.AppendLine(L.Get("History.Csv.PhysicalReport.Header"));
        if (string.Equals(viewMode, "Weekly", StringComparison.Ordinal))
        {
            foreach (var week in data.Weekly)
            {
                sb.AppendLine(string.Join(",",
                    week.WeekStart.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    week.WeekEnd.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                    week.ObservedMinutes.ToString(CultureInfo.InvariantCulture),
                    week.PhysicalReadBytes.ToString(CultureInfo.InvariantCulture),
                    week.PhysicalWriteBytes.ToString(CultureInfo.InvariantCulture)));
            }
            return sb.ToString();
        }

        foreach (var day in data.Daily)
        {
            var text = day.Day.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
            sb.AppendLine(string.Join(",",
                text,
                text,
                day.ObservedMinutes.ToString(CultureInfo.InvariantCulture),
                day.ReadBytes.ToString(CultureInfo.InvariantCulture),
                day.WriteBytes.ToString(CultureInfo.InvariantCulture)));
        }
        return sb.ToString();
    }
}
