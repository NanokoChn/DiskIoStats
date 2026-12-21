using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using DiskIoStats.Collector;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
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
        : L.Format("PhysicalDisk.Title.ByNumber", Device.Number);

    public string DiskTitleText => DriveTitleText;

    public string DiskSubtitleText => ModelText;

    /// <summary>型号只作副标题;序列号不进入展示层,但仍保留在采集 Label/历史中。</summary>
    public string ModelText => string.IsNullOrWhiteSpace(Device.Model)
        ? L.Get("PhysicalDisk.Model.Unknown")
        : Device.Model;

    public string VolumeText => Device.VolumeIds.Count == 0
        ? L.Get("PhysicalDisk.Volume.None")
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
        0 => L.Get("PhysicalDisk.VolumeEvent.None"),
        1 => L.Get("PhysicalDisk.VolumeEvent.Single"),
        _ => L.Get("PhysicalDisk.VolumeEvent.Multiple")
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
    private string _readSpeedText = L.Get("PhysicalDisk.Speed.Missing");

    [ObservableProperty]
    private string _writeSpeedText = L.Get("PhysicalDisk.Speed.Missing");

    [ObservableProperty]
    private string _totalSpeedText = L.Get("PhysicalDisk.Speed.Missing");

    [ObservableProperty]
    private long _readBytesPerSec;

    [ObservableProperty]
    private long _writeBytesPerSec;

    [ObservableProperty]
    private long _totalBytesPerSec;

    [ObservableProperty]
    private string _statusText = L.Get("PhysicalDisk.Status.Pending");

    /// <summary>状态语义键;展示文案可本地化,逻辑判断只认它。</summary>
    [ObservableProperty]
    private DiskStatusKind _statusKind = DiskStatusKind.WarmingUp;

    /// <summary>是否处于正常状态(取代 <c>StatusText == "正常"</c> 判断)。</summary>
    public bool IsStatusNormal => StatusKind == DiskStatusKind.Normal;

    /// <summary>是否处于读写偏高状态(物理盘不参与阈值告警,恒为 false,保留模板兼容)。</summary>
    public bool IsStatusAlert => StatusKind == DiskStatusKind.Alert;

    partial void OnStatusKindChanged(DiskStatusKind value)
    {
        OnPropertyChanged(nameof(IsStatusNormal));
        OnPropertyChanged(nameof(IsStatusAlert));
    }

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

    /// <summary>累计行文案(方向 + 数值),整句本地化,避免 XAML 用 StringFormat 拼中文。</summary>
    public string SinceStartWriteLineText => L.Format("Disk.Card.WriteShort", SinceStartWriteText);

    public string SinceStartReadLineText => L.Format("Disk.Card.ReadShort", SinceStartReadText);

    public string LastHourWriteLineText => L.Format("Disk.Card.WriteShort", LastHourWriteText);

    public string LastHourReadLineText => L.Format("Disk.Card.ReadShort", LastHourReadText);

    public string TodayWriteLineText => L.Format("Disk.Card.WriteShort", TodayWriteText);

    public string TodayReadLineText => L.Format("Disk.Card.ReadShort", TodayReadText);

    partial void OnSinceStartWriteTextChanged(string value) => OnPropertyChanged(nameof(SinceStartWriteLineText));

    partial void OnSinceStartReadTextChanged(string value) => OnPropertyChanged(nameof(SinceStartReadLineText));

    partial void OnLastHourWriteTextChanged(string value) => OnPropertyChanged(nameof(LastHourWriteLineText));

    partial void OnLastHourReadTextChanged(string value) => OnPropertyChanged(nameof(LastHourReadLineText));

    partial void OnTodayWriteTextChanged(string value) => OnPropertyChanged(nameof(TodayWriteLineText));

    partial void OnTodayReadTextChanged(string value) => OnPropertyChanged(nameof(TodayReadLineText));

    /// <summary>磁盘页紧凑行的整句文案(方向/时间 + 数值),避免 XAML 用 StringFormat 拼中文。</summary>
    public string WriteSpeedLineText => L.Format("Disk.Compact.WriteSpeedLine", WriteSpeedText);

    public string ReadSpeedLineText => L.Format("Disk.Compact.ReadSpeedLine", ReadSpeedText);

    public string TodayTotalLineText => L.Format("Disk.Compact.TodayLine", TodayTotalText);

    partial void OnWriteSpeedTextChanged(string value) => OnPropertyChanged(nameof(WriteSpeedLineText));

    partial void OnReadSpeedTextChanged(string value) => OnPropertyChanged(nameof(ReadSpeedLineText));

    partial void OnTodayTotalTextChanged(string value) => OnPropertyChanged(nameof(TodayTotalLineText));

    public ObservableCollection<double> ReadSpeedSeries { get; } = new();

    public ObservableCollection<double> WriteSpeedSeries { get; } = new();

    // 物理卡不参与逻辑卷阈值告警;保留模板兼容字段,默认值即"无告警"。
    public string StatusThresholdText => L.Get("Disk.Status.NotTriggered");

    public string StatusDurationText => "-";

    public string StatusPeakLabelText => L.Format("Disk.Status.PeakLabel", L.Get("Common.Write"));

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
        StatusText = L.Get("Disk.Status.Normal");
        StatusKind = DiskStatusKind.Normal;
    }

    public void MarkMissing(string reason)
    {
        ReadBytesPerSec = 0;
        WriteBytesPerSec = 0;
        TotalBytesPerSec = 0;
        ReadSpeedText = L.Get("PhysicalDisk.Speed.Missing");
        WriteSpeedText = L.Get("PhysicalDisk.Speed.Missing");
        TotalSpeedText = L.Get("PhysicalDisk.Speed.Missing");
        IsActive = false;
        StatusText = reason;
        StatusKind = DiskStatusKind.Missing;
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
