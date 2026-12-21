using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.Models;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 单个磁盘的展示数据。速度文本与累计文本刷新时更新,ReadSpeedSeries/WriteSpeedSeries 绑定到折线图。
/// </summary>
public partial class DiskViewModel : ObservableObject
{
    public string DiskId { get; }

    public bool IsSystemDisk => DiskId.Equals("C:", StringComparison.OrdinalIgnoreCase);

    public string DiskDisplayName => DiskId.Equals("C:", StringComparison.OrdinalIgnoreCase)
        ? L.Get("Disk.DisplayName.System")
        : L.Get("Disk.DisplayName.Data");

    public string DiskTypeText => L.Get("Disk.Type.Local");

    public string DiskTitleText => $"{DiskId} {DiskDisplayName}";

    public string DiskSubtitleText => DiskTypeText;

    [ObservableProperty]
    private string _readSpeedText = "0 B/s";

    [ObservableProperty]
    private string _writeSpeedText = "0 B/s";

    [ObservableProperty]
    private string _totalSpeedText = "0 B/s";

    [ObservableProperty]
    private long _readBytesPerSec;

    [ObservableProperty]
    private long _writeBytesPerSec;

    [ObservableProperty]
    private long _totalBytesPerSec;

    [ObservableProperty]
    private string _statusText = L.Get("Disk.Status.Normal");

    /// <summary>状态语义键;展示文案可本地化,逻辑判断只认它。</summary>
    [ObservableProperty]
    private DiskStatusKind _statusKind = DiskStatusKind.Normal;

    /// <summary>是否处于正常状态(取代 <c>StatusText == "正常"</c> 判断)。</summary>
    public bool IsStatusNormal => StatusKind == DiskStatusKind.Normal;

    /// <summary>是否处于读写偏高状态(取代 XAML 对"读写偏高"文案的 DataTrigger)。</summary>
    public bool IsStatusAlert => StatusKind == DiskStatusKind.Alert;

    partial void OnStatusKindChanged(DiskStatusKind value)
    {
        OnPropertyChanged(nameof(IsStatusNormal));
        OnPropertyChanged(nameof(IsStatusAlert));
    }

    /// <summary>
    /// 设备计数校验状态(对账层结论)的展示文本。空 = 没有可显示的结论
    /// (SMART 未启用、窗口还不能判定、或结论已超过可信期),此时卡片不占位,
    /// 默认配置下的界面与改动前一致。
    /// </summary>
    [ObservableProperty]
    private string _deviceVerificationText = string.Empty;

    /// <summary>是否有校验状态要显示(控制药丸位 Visibility,避免留一个空药丸)。</summary>
    public bool HasDeviceVerificationText => !string.IsNullOrEmpty(DeviceVerificationText);

    partial void OnDeviceVerificationTextChanged(string value) => OnPropertyChanged(nameof(HasDeviceVerificationText));

    /// <summary>
    /// 药丸 ToolTip:口径说明 + 该结论实际覆盖的窗口时间。
    /// 卡片上只显示最新一条"能判定"的结论(重启等造成的不可判定窗口不会覆盖它),
    /// 因此窗口时间必须可见,否则旧结论会被误读成刚刚测出的结果。
    /// </summary>
    [ObservableProperty]
    private string _deviceVerificationInfo = VerificationToolTipBase;

    internal static string VerificationToolTipBase => L.Get("Disk.Verification.TooltipBase");

    /// <summary>由对账记录生成 ToolTip(静态口径说明 + 结论窗口起止时间)。</summary>
    internal static string DescribeVerificationInfo(ReconcileState state, DateTime windowFrom, DateTime windowTo)
    {
        var windowLine = L.Format(
            "Disk.Verification.WindowLine",
            windowFrom.ToString("MM-dd HH:mm"),
            windowTo.ToString("MM-dd HH:mm"));
        var suffix = IsVerificationDisplayable(state) ? string.Empty : L.Get("Disk.Verification.NotDecidable");
        return $"{VerificationToolTipBase}\n{windowLine}{suffix}";
    }

    /// <summary>
    /// 把对账状态翻成卡片上的一句话。措辞保持"口径说明"而不是健康诊断
    /// (PRODUCT.md 禁止把 SMART 做成诊断/仪表盘),偏差方向与幅度才是用户能核对的信息。
    /// </summary>
    internal static string DescribeVerification(ReconcileState state, double? readRatio, double? writeRatio)
    {
        switch (state)
        {
            case ReconcileState.WithinTolerance:
                if (readRatio is not null && writeRatio is not null)
                    return L.Get("Disk.Verification.WithinTolerance.Both");
                if (readRatio is not null)
                    return L.Get("Disk.Verification.WithinTolerance.Read");
                if (writeRatio is not null)
                    return L.Get("Disk.Verification.WithinTolerance.Write");
                return string.Empty;
            case ReconcileState.OsOverReports:
                if (double.IsPositiveInfinity(readRatio ?? double.NaN)
                    || double.IsPositiveInfinity(writeRatio ?? double.NaN))
                    return L.Get("Disk.Verification.OsOverReports.NoDeviceIncrease");
                return L.Format("Disk.Verification.OsOverReports", DeviationPercent(readRatio, writeRatio));
            case ReconcileState.OsUnderReports:
                return L.Format("Disk.Verification.OsUnderReports", DeviationPercent(readRatio, writeRatio));
            case ReconcileState.NeedsUnitCalibration:
                return L.Get("Disk.Verification.NeedsUnitCalibration");
            case ReconcileState.NoDeviceCounter:
                return L.Get("Disk.Verification.NoDeviceCounter");
            default:
                // NotCollected / OsCoverageInsufficient / SmallSample:说不清就不说。
                return string.Empty;
        }
    }

    /// <summary>
    /// 该状态的结论是否值得占用卡片位置。未采集 / OS 覆盖不足 / 样本太小属于"说不清",
    /// 不显示 —— 卡片宁可空白也不给出无依据的判断。
    /// </summary>
    internal static bool IsVerificationDisplayable(ReconcileState state) => state switch
    {
        ReconcileState.WithinTolerance
            or ReconcileState.OsOverReports
            or ReconcileState.OsUnderReports
            or ReconcileState.NeedsUnitCalibration
            or ReconcileState.NoDeviceCounter => true,
        _ => false,
    };

    /// <summary>取读、写两方向中偏差更大的那个,四舍五入到整数百分比(至少 1%)。</summary>
    private static int DeviationPercent(double? readRatio, double? writeRatio)
    {
        var deviations = new[] { readRatio, writeRatio }
            .Where(r => r is not null && double.IsFinite(r.Value) && r.Value > 0)
            .Select(r => Math.Abs(r!.Value - 1.0))
            .ToArray();
        if (deviations.Length == 0) return 1;
        return Math.Max(1, (int)Math.Round(deviations.Max() * 100));
    }

    // 本次启动后累计
    [ObservableProperty]
    private string _sinceStartReadText = "0 B";

    [ObservableProperty]
    private string _sinceStartWriteText = "0 B";

    // 最近1小时累计
    [ObservableProperty]
    private string _lastHourReadText = "0 B";

    [ObservableProperty]
    private string _lastHourWriteText = "0 B";

    // 当天累计
    [ObservableProperty]
    private string _todayReadText = "0 B";

    [ObservableProperty]
    private string _todayWriteText = "0 B";

    [ObservableProperty]
    private string _sinceStartTotalText = "0 B";

    [ObservableProperty]
    private string _lastHourTotalText = "0 B";

    [ObservableProperty]
    private string _todayTotalText = "0 B";

    /// <summary>近 1 小时累计是否与本次启动相同(相同时弱化显示)。</summary>
    [ObservableProperty]
    private bool _isLastHourSameAsSinceStart;

    /// <summary>今天累计是否与本次启动相同(相同时弱化显示)。</summary>
    [ObservableProperty]
    private bool _isTodaySameAsSinceStart;

    /// <summary>磁盘是否活跃(写入或读取速度 > 0)。</summary>
    [ObservableProperty]
    private bool _isActive;

    /// <summary>当前选中的累计统计时间范围索引(0=本次启动, 1=近1小时, 2=今天)。</summary>
    [ObservableProperty]
    private int _selectedStatsRangeIndex;

    /// <summary>当前选中范围的写入累计文本。</summary>
    public string StatsRangeWriteText => SelectedStatsRangeIndex switch
    {
        1 => LastHourWriteText,
        2 => TodayWriteText,
        _ => SinceStartWriteText
    };

    /// <summary>当前选中范围的读取累计文本。</summary>
    public string StatsRangeReadText => SelectedStatsRangeIndex switch
    {
        1 => LastHourReadText,
        2 => TodayReadText,
        _ => SinceStartReadText
    };

    /// <summary>当前选中范围的标题(如"本次启动后")。</summary>
    public string StatsRangeTitle => SelectedStatsRangeIndex switch
    {
        1 => L.Get("Common.Range.LastHour"),
        2 => L.Get("Common.Range.Today"),
        _ => L.Get("Common.Range.SinceStart")
    };

    partial void OnSelectedStatsRangeIndexChanged(int value)
    {
        OnPropertyChanged(nameof(StatsRangeWriteText));
        OnPropertyChanged(nameof(StatsRangeReadText));
        OnPropertyChanged(nameof(StatsRangeTitle));
    }

    [ObservableProperty]
    private string _statusThresholdText = L.Get("Disk.Status.NotTriggered");

    [ObservableProperty]
    private string _statusDurationText = "-";

    [ObservableProperty]
    private string _statusPeakLabelText = L.Get("Disk.Status.PeakWrite60s");

    [ObservableProperty]
    private string _statusPeakText = "0 B/s";

    [ObservableProperty]
    private string _statusLastEventText = "-";

    /// <summary>
    /// [Obsolete] 旧总速度序列。已迁移到 ReadSpeedSeries/WriteSpeedSeries。
    /// 保留仅为公共 API 兼容；每次 ApplyAccumulator 按 read+write 更新。
    /// </summary>
    [Obsolete("Use ReadSpeedSeries/WriteSpeedSeries instead. This property is kept for public API compatibility only.")]
    public ObservableCollection<double> SpeedSeries { get; } = new();

    /// <summary>折线图读取速度序列。绑定到 MiniLineChart.ReadValues。</summary>
    public ObservableCollection<double> ReadSpeedSeries { get; } = new();

    /// <summary>折线图写入速度序列。绑定到 MiniLineChart.WriteValues。</summary>
    public ObservableCollection<double> WriteSpeedSeries { get; } = new();

    public DiskViewModel(string diskId)
    {
        DiskId = diskId;
    }

    public void UpdateSpeed(long readBytesPerSec, long writeBytesPerSec)
    {
        ReadBytesPerSec = readBytesPerSec;
        WriteBytesPerSec = writeBytesPerSec;
        TotalBytesPerSec = readBytesPerSec + writeBytesPerSec;
        ReadSpeedText = FormatHelper.FormatBytesPerSecond(readBytesPerSec);
        WriteSpeedText = FormatHelper.FormatBytesPerSecond(writeBytesPerSec);
        TotalSpeedText = FormatHelper.FormatBytesPerSecond(readBytesPerSec + writeBytesPerSec);
        IsActive = readBytesPerSec > 0 || writeBytesPerSec > 0;
        if (IsStatusNormal)
        {
            UpdatePeakWriteFromSeries();
        }
    }

    /// <summary>
    /// 用聚合后的累计量刷新本磁盘的所有累计文本与速度序列。
    /// </summary>
    public void ApplyAccumulator(DiskAccumulator acc)
    {
        SinceStartReadText = FormatHelper.FormatBytes(acc.SinceStartReadBytes);
        SinceStartWriteText = FormatHelper.FormatBytes(acc.SinceStartWriteBytes);
        LastHourReadText = FormatHelper.FormatBytes(acc.LastHourReadBytes);
        LastHourWriteText = FormatHelper.FormatBytes(acc.LastHourWriteBytes);
        TodayReadText = FormatHelper.FormatBytes(acc.TodayReadBytes);
        TodayWriteText = FormatHelper.FormatBytes(acc.TodayWriteBytes);
        SinceStartTotalText = FormatHelper.FormatBytes(acc.SinceStartReadBytes + acc.SinceStartWriteBytes);
        LastHourTotalText = FormatHelper.FormatBytes(acc.LastHourReadBytes + acc.LastHourWriteBytes);
        TodayTotalText = FormatHelper.FormatBytes(acc.TodayReadBytes + acc.TodayWriteBytes);
        // 三列数值相同时弱化后两列
        IsLastHourSameAsSinceStart = SinceStartWriteText == LastHourWriteText && SinceStartReadText == LastHourReadText;
        IsTodaySameAsSinceStart = SinceStartWriteText == TodayWriteText && SinceStartReadText == TodayReadText;
        // 时间范围切换的派生属性同步刷新
        OnPropertyChanged(nameof(StatsRangeWriteText));
        OnPropertyChanged(nameof(StatsRangeReadText));
        UpdateSpeedSeries(acc.ReadSpeedSeries, acc.WriteSpeedSeries);
        if (IsStatusNormal)
        {
            UpdatePeakWriteFromSeries();
        }
    }

    public void ResetStatusInfo()
    {
        StatusText = L.Get("Disk.Status.Normal");
        StatusKind = DiskStatusKind.Normal;
        StatusThresholdText = L.Get("Disk.Status.NotTriggered");
        StatusDurationText = "-";
        StatusPeakLabelText = L.Get("Disk.Status.PeakWrite60s");
        UpdatePeakWriteFromSeries();
        StatusLastEventText = "-";
    }

    public void ApplyAlertStatus(string directionText, long currentBytesPerSec, long thresholdBytesPerSec)
    {
        StatusText = L.Get("Disk.Status.Alert");
        StatusKind = DiskStatusKind.Alert;
        StatusThresholdText = L.Format("Disk.Status.Threshold", directionText, FormatHelper.FormatBytesPerSecond(thresholdBytesPerSec));
        StatusDurationText = L.Get("Disk.Status.DurationCurrent");
        StatusPeakLabelText = L.Format("Disk.Status.PeakLabel", directionText);
        StatusPeakText = FormatHelper.FormatBytesPerSecond(currentBytesPerSec);
        StatusLastEventText = DateTime.Now.ToString("HH:mm:ss");
    }

    /// <summary>
    /// 仅在序列变化时重建集合,避免每秒清空+添加 60 点造成的 UI 抖动。
    /// </summary>
    private void UpdateSpeedSeries(IReadOnlyList<double> readSeries, IReadOnlyList<double> writeSeries)
    {
        SyncSeries(ReadSpeedSeries, readSeries);
        SyncSeries(WriteSpeedSeries, writeSeries);
        // 旧总速度序列兼容:按 read+write 计算
#pragma warning disable CS0618
        int count = Math.Max(readSeries.Count, writeSeries.Count);
        var totalList = new List<double>(count);
        for (int i = 0; i < count; i++)
        {
            double r = i < readSeries.Count ? readSeries[i] : 0;
            double w = i < writeSeries.Count ? writeSeries[i] : 0;
            totalList.Add(r + w);
        }
        SyncSeries(SpeedSeries, totalList);
#pragma warning restore CS0618
    }

    /// <summary>
    /// 从 WriteSpeedSeries 计算近 60 秒峰值写入速度,更新 StatusPeakText。
    /// 序列为空时退回当前写入速度。
    /// </summary>
    private void UpdatePeakWriteFromSeries()
    {
        if (WriteSpeedSeries.Count > 0)
        {
            StatusPeakText = FormatHelper.FormatBytesPerSecond((long)WriteSpeedSeries.Max());
        }
        else
        {
            StatusPeakText = WriteSpeedText;
        }
    }

    private static void SyncSeries(ObservableCollection<double> target, IReadOnlyList<double> source)
    {
        bool same = target.Count == source.Count;
        if (same)
        {
            for (int i = 0; i < source.Count; i++)
            {
                if (target[i] != source[i])
                {
                    same = false;
                    break;
                }
            }
        }
        if (same)
        {
            return;
        }

        target.Clear();
        for (int i = 0; i < source.Count; i++)
        {
            target.Add(source[i]);
        }
    }
}
