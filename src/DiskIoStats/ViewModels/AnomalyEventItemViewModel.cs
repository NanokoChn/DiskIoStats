using CommunityToolkit.Mvvm.ComponentModel;
using DiskIoStats.Anomaly;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.ViewModels;

public sealed partial class AnomalyEventItemViewModel : ObservableObject
{
    private DateTime _startedAt;
    private DateTime? _endedAt;
    private bool _hasSuspectedProcesses;
    private IReadOnlyList<SuspectedProcessDisplay> _suspectedProcesses = Array.Empty<SuspectedProcessDisplay>();

    public AnomalyEventItemViewModel(AnomalyEvent ev)
    {
        Id = ev.Id;
        DiskId = ev.DiskId;
        Direction = ev.Direction;
        DirectionText = ev.Direction == AnomalyDirection.Write ? L.Get("Common.Write") : L.Get("Common.Read");
        Severity = ev.Severity;
        SeverityText = ev.Severity switch
        {
            AnomalySeverity.Critical => L.Get("Anomaly.Severity.Critical"),
            AnomalySeverity.Warning => L.Get("Anomaly.Severity.Warning"),
            _ => L.Get("Anomaly.Severity.Info")
        };
        ApplyFrom(ev);
    }

    public string Id { get; }

    public string DiskId { get; }

    /// <summary>原始开始时间,供筛选栏按时间范围过滤。</summary>
    public DateTime StartedAt => _startedAt;

    /// <summary>方向枚举,供筛选栏直接按枚举过滤(不再反查 <see cref="DirectionText"/> 文案)。</summary>
    public AnomalyDirection Direction { get; }

    /// <summary>是否为应用级异常事件(取代 <c>DiskId == "应用"</c> 判断)。</summary>
    public bool IsApplicationEvent { get; private set; }

    public string DirectionText { get; }

    public string SeverityText { get; }

    /// <summary>严重程度枚举，供 UI DataTrigger 区分颜色。</summary>
    public AnomalySeverity Severity { get; }

    /// <summary>是否存在额外嫌疑应用(AdditionalSuspectCount > 0),供 UI 控制可见性。</summary>
    public bool HasAdditionalSuspects => AdditionalSuspectCount > 0;

    /// <summary>关联应用 hover 时显示的完整列表文本(每行:进程名 + 读写量)。</summary>
    public string SuspectedProcessesToolTipText =>
        SuspectedProcesses.Count == 0 ? L.Get("Anomaly.Suspect.NoRelatedApps") :
        string.Join("\n", SuspectedProcesses.Select(s => $"{s.ProcessName}  {s.ReadWriteText}"));

    /// <summary>是否存在疑似应用。</summary>
    public bool HasSuspectedProcesses
    {
        get => _hasSuspectedProcesses;
        private set => SetProperty(ref _hasSuspectedProcesses, value);
    }

    /// <summary>
    /// 疑似应用的结构化展示列表(最多 3 条),供展开行显示完整应用列表。
    /// </summary>
    public IReadOnlyList<SuspectedProcessDisplay> SuspectedProcesses
    {
        get => _suspectedProcesses;
        private set
        {
            if (SetProperty(ref _suspectedProcesses, value))
            {
                OnPropertyChanged(nameof(SuspectedProcessesToolTipText));
            }
        }
    }

    /// <summary>原始状态枚举,供 UI 状态徽章 DataTrigger 区分颜色。</summary>
    [ObservableProperty]
    private AnomalyStatus _status;

    [ObservableProperty]
    private string _statusText = string.Empty;

    [ObservableProperty]
    private string _durationText = string.Empty;

    [ObservableProperty]
    private string _typeText = string.Empty;

    [ObservableProperty]
    private string _startedAtText = string.Empty;

    [ObservableProperty]
    private string _peakText = string.Empty;

    /// <summary>峰值量来源:磁盘事件为逻辑卷,应用限额事件为进程 I/O。</summary>
    [ObservableProperty]
    private string _peakSourceText = string.Empty;

    [ObservableProperty]
    private string _readText = string.Empty;

    [ObservableProperty]
    private string _writeText = string.Empty;

    /// <summary>事件对象：磁盘事件显示磁盘 ID，应用事件显示应用名。</summary>
    [ObservableProperty]
    private string _eventObjectText = string.Empty;

    /// <summary>累计数据量：根据方向显示对应的累计读取/写入量。</summary>
    [ObservableProperty]
    private string _totalDataText = string.Empty;

    /// <summary>主嫌疑应用名（或"暂无"）。</summary>
    [ObservableProperty]
    private string _primarySuspectText = string.Empty;

    /// <summary>额外嫌疑应用数量（用于显示"+N"）。</summary>
    [ObservableProperty]
    private int _additionalSuspectCount;

    partial void OnAdditionalSuspectCountChanged(int value)
    {
        OnPropertyChanged(nameof(HasAdditionalSuspects));
    }

    /// <summary>保留旧属性兼容（主应用 + "+N" 格式）。</summary>
    [ObservableProperty]
    private string _suspectedProcessText = string.Empty;

    [ObservableProperty]
    private string _detailText = string.Empty;

    /// <summary>恢复时间文本(进行中事件显示"进行中")。</summary>
    [ObservableProperty]
    private string _endedAtText = string.Empty;

    /// <summary>处理记录文本(用户操作时间 + 操作描述)。</summary>
    [ObservableProperty]
    private string _userActionText = string.Empty;

    /// <summary>
    /// 从数据模型更新可变字段（峰值/累计/状态/持续时间/嫌疑应用等）。
    /// 用于增量刷新，避免重建 VM 实例导致 SelectedItem 失配。
    /// Id/DiskId/DirectionText/Severity/SeverityText 在构造时确定，不在此更新。
    /// </summary>
    public void UpdateFrom(AnomalyEvent ev)
    {
        // ApplyFrom 统一刷新所有可变字段(含 Status/StatusText/DurationText/_endedAt)。
        // _endedAt 先更新,DurationText 依赖它计算。
        _endedAt = ev.EndedAt;
        ApplyFrom(ev);
    }

    /// <summary>
    /// 从数据模型填充可变字段。构造与更新共用，保证字段计算逻辑一致。
    /// </summary>
    private void ApplyFrom(AnomalyEvent ev)
    {
        _startedAt = ev.StartedAt;
        _endedAt = ev.EndedAt;
        Status = ev.Status;
        StatusText = MapStatusText(ev.Status);
        TypeText = ev.RuleSummary;
        StartedAtText = ev.StartedAt.ToString("MM-dd HH:mm:ss");
        DurationText = FormatDuration((ev.EndedAt ?? DateTime.Now) - ev.StartedAt);
        PeakText = FormatHelper.FormatBytesPerSecond(ev.PeakBytesPerSec);
        ReadText = FormatHelper.FormatBytes(ev.TotalReadBytes);
        WriteText = FormatHelper.FormatBytes(ev.TotalWriteBytes);

        // 事件对象：磁盘事件显示磁盘 ID，应用事件显示主嫌疑进程名
        var isAppEvent = AnomalyConstants.IsApplicationEvent(ev);
        IsApplicationEvent = isAppEvent;
        PeakSourceText = isAppEvent ? L.Get("Anomaly.PeakSource.ProcessIo") : L.Get("Anomaly.PeakSource.LogicalVolume");
        EventObjectText = isAppEvent
            ? (ev.SuspectedProcesses.FirstOrDefault()?.ProcessName ?? L.Get("Anomaly.EventObject.UnknownApp"))
            : ev.DiskId;

        // 累计数据量：根据方向显示对应的数据
        TotalDataText = ev.Direction == AnomalyDirection.Write
            ? WriteText
            : ReadText;

        // 关联应用：主应用 + "+N"
        var suspects = ev.SuspectedProcesses;
        PrimarySuspectText = suspects.Count == 0 ? L.Get("Anomaly.Suspect.None") : suspects[0].ProcessName;
        AdditionalSuspectCount = Math.Max(0, suspects.Count - 1);
        HasSuspectedProcesses = suspects.Count > 0;

        // 保留旧属性兼容（主应用 + "+N" 格式）
        SuspectedProcessText = suspects.Count == 0
            ? L.Get("Anomaly.Suspect.None")
            : suspects.Count == 1
                ? suspects[0].ProcessName
                : $"{suspects[0].ProcessName} +{suspects.Count - 1}";

        SuspectedProcesses = suspects
            .Take(3)
            .Select(s => new SuspectedProcessDisplay(
                s.ProcessName,
                s.Source == AnomalySuspectSource.Unknown
                    ? s.SourceLabel
                    : L.Format("Anomaly.Suspect.ReadWriteLine", s.SourceLabel, s.ReadDisplayText, s.WriteDisplayText)))
            .ToList();

        DetailText = L.Format("Anomaly.Detail.Summary", EventObjectText, TypeText, PeakSourceText, PeakText, TotalDataText);

        // 恢复时间文本(进行中显示"进行中")
        EndedAtText = ev.EndedAt?.ToString("MM-dd HH:mm:ss") ?? L.Get("Anomaly.EndedAt.InProgress");

        // 处理记录(用户操作);持久化动作值统一映射到当前语言
        UserActionText = string.IsNullOrEmpty(ev.UserAction)
            ? L.Get("Anomaly.UserAction.None")
            : L.Format(
                "Anomaly.UserAction.Line",
                ev.UserActionAt?.ToString("MM-dd HH:mm:ss") ?? L.Get("Anomaly.UserAction.UnknownTime"),
                AnomalyUserActions.ToDisplayText(ev.UserAction));
    }

    /// <summary>
    /// 刷新持续时间文本。仅对 Active 状态(未结束)的事件有意义,
    /// 已结束事件的 EndedAt 固定,刷新结果不变。
    /// </summary>
    public void RefreshDuration()
    {
        DurationText = FormatDuration((_endedAt ?? DateTime.Now) - _startedAt);
    }

    /// <summary>更新事件状态文本(确认/忽略/信任操作后调用)。</summary>
    public void UpdateStatus(AnomalyStatus status)
    {
        Status = status;
        StatusText = MapStatusText(status);
    }

    private static string MapStatusText(AnomalyStatus status) => status switch
    {
        AnomalyStatus.Active => L.Get("Anomaly.Status.Active"),
        AnomalyStatus.Recovered => L.Get("Anomaly.Status.Recovered"),
        AnomalyStatus.Acknowledged => L.Get("Anomaly.Status.Acknowledged"),
        AnomalyStatus.Ignored => L.Get("Anomaly.Status.Ignored"),
        AnomalyStatus.Trusted => L.Get("Anomaly.Status.Trusted"),
        _ => status.ToString()
    };

    private static string FormatDuration(TimeSpan duration)
    {
        // WP7: 入口防御性 Clamp,避免 EndedAt < StartedAt 或时钟回退产生负值显示
        if (duration < TimeSpan.Zero) duration = TimeSpan.Zero;

        if (duration.TotalHours >= 1)
        {
            return L.Format("Common.Duration.HoursMinutes", (int)duration.TotalHours, duration.Minutes);
        }

        if (duration.TotalMinutes >= 1)
        {
            return L.Format("Common.Duration.MinutesSeconds", (int)duration.TotalMinutes, duration.Seconds);
        }

        return L.Format("Common.Duration.Seconds", Math.Max(0, (int)duration.TotalSeconds));
    }
}

/// <summary>
/// 疑似应用的结构化展示项:进程名单独一行(主要),读写量单独一行(次要)。
/// </summary>
public sealed record SuspectedProcessDisplay(string ProcessName, string ReadWriteText);
