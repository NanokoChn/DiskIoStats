using DiskIoStats.Anomaly;
using DiskIoStats.History;
using DiskIoStats.Localization;

namespace DiskIoStats.ViewModels;

/// <summary>
/// 磨损告警行视图模型(供历史页「磨损告警」卡片绑定,字段均为展示用格式化值)。
/// 属性在构造时一次性确定:告警行内容不变(恢复/忽略由 MainViewModel 落库后整列表重查刷新)。
/// </summary>
public sealed class SmartAlertItemViewModel
{
    public SmartAlertItemViewModel(SmartAlertRecord record)
    {
        Id = record.Id;
        PhysicalSerial = record.PhysicalSerial;
        Model = string.IsNullOrWhiteSpace(record.Model) ? L.Get("History.Smart.Disk.UnknownModel") : record.Model;
        WearPercentText = $"{record.WearPercent}%";
        Severity = record.Severity;
        SeverityText = record.Severity >= (int)AnomalySeverity.Critical
            ? L.Get("History.Smart.Alert.Severity.Critical")
            : L.Get("History.Smart.Alert.Severity.Warning");
        Status = record.Status;
        StatusText = record.Status switch
        {
            SmartAlertStatus.Active => L.Get("History.Smart.AlertStatus.Active"),
            SmartAlertStatus.Recovered => L.Get("History.Smart.AlertStatus.Recovered"),
            SmartAlertStatus.Suppressed => L.Get("History.Smart.AlertStatus.Suppressed"),
            _ => record.Status.ToString()
        };
        DetectedAtText = record.DetectedAt.ToString("yyyy-MM-dd HH:mm");
        // 仅 Active 行可忽略:已恢复/已忽略不重复显示「忽略此盘」按钮
        CanIgnore = record.Status == SmartAlertStatus.Active;
    }

    /// <summary>告警唯一 Id(Guid 字符串)。</summary>
    public string Id { get; }

    /// <summary>物理盘序列号(「忽略此盘」命令参数与 ToolTip 全值)。</summary>
    public string PhysicalSerial { get; }

    /// <summary>磁盘型号(展示用;为空时显示「未知型号」)。</summary>
    public string Model { get; }

    /// <summary>磨损百分比展示字符串,如 "82%"。</summary>
    public string WearPercentText { get; }

    /// <summary>告警等级枚举值:AnomalySeverity.Warning=1 / Critical=2,供 UI DataTrigger 区分颜色。</summary>
    public int Severity { get; }

    /// <summary>告警等级文本:「警告」/「高危」。</summary>
    public string SeverityText { get; }

    /// <summary>原始状态枚举,供 UI 状态列 DataTrigger 区分颜色。</summary>
    public SmartAlertStatus Status { get; }

    /// <summary>状态文本:「活跃」/「已恢复」/「已忽略」。</summary>
    public string StatusText { get; }

    /// <summary>检测时间展示文本(yyyy-MM-dd HH:mm)。</summary>
    public string DetectedAtText { get; }

    /// <summary>是否可忽略(仅 Status==Active;控制「忽略此盘」按钮可见性)。</summary>
    public bool CanIgnore { get; }
}
