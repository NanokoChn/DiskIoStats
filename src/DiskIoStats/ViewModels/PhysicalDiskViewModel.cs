using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskIoStats.Collector;
using DiskIoStats.Helpers;
using DiskIoStats.Models;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 物理磁盘卡片/列表的显示模型。身份来自采集器确认的稳定键,盘符只作映射展示;
/// 累计量与曲线来自独立物理盘 StatsAggregator,不与逻辑卷或应用数据相加。
/// </summary>
public partial class PhysicalDiskViewModel : ObservableObject
{
    public PhysicalDiskDevice Device { get; private set; }

    public string DeviceKey => Device.Key;

    public string Label => Device.Label;

    /// <summary>模板兼容别名;展示层标题使用 <see cref="DriveTitleText"/>。</summary>
    public string DiskId => Device.Label;

    public bool IsSystemDisk =>
        Device.VolumeIds.Any(v => v.Equals("C:", StringComparison.OrdinalIgnoreCase));

    /// <summary>盘符主标题;无盘符时用物理盘编号,避免把型号/序列号当主标题。</summary>
    public string DriveTitleText => HasVolumeMapping
        ? VolumeText
        : $"物理磁盘 {Device.Number}";

    public string DiskTitleText => DriveTitleText;

    public string DiskSubtitleText => ModelText;

    /// <summary>型号只作副标题;序列号不进入展示层,但仍保留在采集 Label/历史中。</summary>
    public string ModelText => string.IsNullOrWhiteSpace(Device.Model)
        ? "型号未知"
        : Device.Model;

    public string VolumeText => Device.VolumeIds.Count == 0
        ? "无盘符"
        : string.Join(" / ", Device.VolumeIds
            .OrderBy(v => v, StringComparer.OrdinalIgnoreCase));

    /// <summary>展示层排序键:最小盘符优先,无盘符排最后;同键再按物理盘编号。</summary>
    public string SortDriveLetter => Device.VolumeIds
        .Select(v => v.Trim().ToUpperInvariant())
        .Where(v => v.Length == 2 && char.IsLetter(v[0]) && v[1] == ':')
        .OrderBy(v => v, StringComparer.Ordinal)
        .FirstOrDefault() ?? "\uFFFF";

    public bool HasVolumeMapping => Device.VolumeIds.Count > 0;

    public bool IsVolumeEventEnabled => HasVolumeMapping;

    public string VolumeEventButtonText => Device.VolumeIds.Count switch
    {
        0 => "无卷映射",
        1 => "查看卷事件",
        _ => "选择卷事件"
    };

    /// <summary>固定为空:物理卡不继承按盘符得到的健康/异常结论。</summary>
    public string DeviceVerificationText => string.Empty;

    public bool HasDeviceVerificationText => false;

    public string DeviceVerificationInfo => string.Empty;

    public PhysicalDiskViewModel(PhysicalDiskDevice device)
    {
        Device = device;
    }

    public void UpdateDevice(PhysicalDiskDevice device)
    {
        if (Device == device) return;
        Device = device;
        OnPropertyChanged(nameof(DeviceKey));
        OnPropertyChanged(nameof(Label));
        OnPropertyChanged(nameof(DiskId));
        OnPropertyChanged(nameof(IsSystemDisk));
        OnPropertyChanged(nameof(DiskTitleText));
        OnPropertyChanged(nameof(DiskSubtitleText));
        OnPropertyChanged(nameof(VolumeText));
        OnPropertyChanged(nameof(DriveTitleText));
        OnPropertyChanged(nameof(ModelText));
        OnPropertyChanged(nameof(SortDriveLetter));
        OnPropertyChanged(nameof(HasVolumeMapping));
        OnPropertyChanged(nameof(IsVolumeEventEnabled));
        OnPropertyChanged(nameof(VolumeEventButtonText));
    }

    [ObservableProperty]
    private string _readSpeedText = "缺测";

    [ObservableProperty]
    private string _writeSpeedText = "缺测";

    [ObservableProperty]
    private string _totalSpeedText = "缺测";

    [ObservableProperty]
    private long _readBytesPerSec;

    [ObservableProperty]
    private long _writeBytesPerSec;

    [ObservableProperty]
    private long _totalBytesPerSec;

    [ObservableProperty]
    private string _statusText = "待采样";

    [ObservableProperty]
    private bool _isActive;

    [ObservableProperty]
    private string _sinceStartReadText = "0 B";

    [ObservableProperty]
    private string _sinceStartWriteText = "0 B";

    [ObservableProperty]
    private string _lastHourReadText = "0 B";

    [ObservableProperty]
    private string _lastHourWriteText = "0 B";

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

    public ObservableCollection<double> ReadSpeedSeries { get; } = new();

    public ObservableCollection<double> WriteSpeedSeries { get; } = new();

    // 物理卡不参与逻辑卷阈值告警;保留模板兼容字段,默认值即"无告警"。
    public string StatusThresholdText => "未触发";

    public string StatusDurationText => "-";

    public string StatusPeakLabelText => "峰值写入";

    public string StatusPeakText => "0 B/s";

    public string StatusLastEventText => "-";

    public void UpdateSpeed(long readBytesPerSec, long writeBytesPerSec)
    {
        ReadBytesPerSec = readBytesPerSec;
        WriteBytesPerSec = writeBytesPerSec;
        TotalBytesPerSec = readBytesPerSec + writeBytesPerSec;
        ReadSpeedText = FormatHelper.FormatBytesPerSecond(readBytesPerSec);
        WriteSpeedText = FormatHelper.FormatBytesPerSecond(writeBytesPerSec);
        TotalSpeedText = FormatHelper.FormatBytesPerSecond(readBytesPerSec + writeBytesPerSec);
        IsActive = readBytesPerSec > 0 || writeBytesPerSec > 0;
        StatusText = "正常";
    }

    public void MarkMissing(string reason)
    {
        ReadBytesPerSec = 0;
        WriteBytesPerSec = 0;
        TotalBytesPerSec = 0;
        ReadSpeedText = "缺测";
        WriteSpeedText = "缺测";
        TotalSpeedText = "缺测";
        IsActive = false;
        StatusText = reason;
    }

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
        SyncSeries(ReadSpeedSeries, acc.ReadSpeedSeries);
        SyncSeries(WriteSpeedSeries, acc.WriteSpeedSeries);
    }

    private static void SyncSeries(ObservableCollection<double> target, IReadOnlyList<double> source)
    {
        if (target.Count == source.Count)
        {
            var same = true;
            for (var i = 0; i < source.Count; i++)
            {
                if (target[i] != source[i])
                {
                    same = false;
                    break;
                }
            }
            if (same) return;
        }

        target.Clear();
        foreach (var value in source)
        {
            target.Add(value);
        }
    }
}
