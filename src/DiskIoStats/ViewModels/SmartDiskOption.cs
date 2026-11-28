using DiskIoStats.History;

namespace DiskIoStats.ViewModels;

/// <summary>
/// SMART 佐证页的物理盘展示摘要。
/// Serial 仍是稳定选择键，但用户可见的主名称优先使用 Model。
/// </summary>
public sealed class SmartDiskOption
{
    private SmartDiskOption(
        string serial,
        string model,
        string transport,
        string logicalDrives,
        MonitoringStatusLightState healthState,
        string healthStatusText,
        string healthValueText,
        string healthDescription,
        string readStatusText,
        bool isWearSupported)
    {
        Serial = serial;
        Model = model;
        Transport = transport;
        LogicalDrives = logicalDrives;
        HealthState = healthState;
        HealthStatusText = healthStatusText;
        HealthValueText = healthValueText;
        HealthDescription = healthDescription;
        ReadStatusText = readStatusText;
        IsWearSupported = isWearSupported;
    }

    /// <summary>物理盘稳定选择键，不作为下拉主显示文本。</summary>
    public string Serial { get; }

    /// <summary>硬盘型号。</summary>
    public string Model { get; }

    /// <summary>原始传输类型。</summary>
    public string Transport { get; }

    /// <summary>面向用户显示的型号，型号缺失时显示兜底文本。</summary>
    public string DisplayName => string.IsNullOrWhiteSpace(Model) ? "未知型号" : Model.Trim();

    /// <summary>面向用户显示的接口类型。</summary>
    public string TransportDisplay => string.IsNullOrWhiteSpace(Transport) || Transport.Equals("Unknown", StringComparison.OrdinalIgnoreCase)
        ? "未知类型"
        : Transport.Trim();

    /// <summary>用于下拉第二行的简短摘要。</summary>
    public string TypeAndStatusText => $"{TransportDisplay} · {HealthStatusText}";

    /// <summary>规范化后的逻辑盘显示文本。</summary>
    public string LogicalDrives { get; }

    /// <summary>寿命状态灯语义状态。</summary>
    public MonitoringStatusLightState HealthState { get; }

    /// <summary>寿命状态的用户可读文本。</summary>
    public string HealthStatusText { get; }

    /// <summary>寿命数值说明；NVMe Percentage Used 明确为已用寿命。</summary>
    public string HealthValueText { get; }

    /// <summary>解释状态而不作硬盘损坏诊断。</summary>
    public string HealthDescription { get; }

    /// <summary>最近一次采集是否成功。</summary>
    public string ReadStatusText { get; }

    /// <summary>是否至少有一条可用的寿命百分比记录。</summary>
    public bool IsWearSupported { get; }

    /// <summary>序列号只放在提示中，便于同型号硬盘区分。</summary>
    public string SerialHint => $"序列号：{Serial}";

    internal static SmartDiskOption FromSnapshot(
        SmartSnapshotRecord? snapshot,
        int wearWarningPercent,
        int wearCriticalPercent,
        bool? wearSupported = null)
    {
        if (snapshot is null)
        {
            return new SmartDiskOption(
                string.Empty,
                string.Empty,
                "Unknown",
                "未关联逻辑盘",
                MonitoringStatusLightState.Unready,
                "暂无数据",
                "暂无寿命数据",
                "还没有读到这块硬盘的健康数据。",
                "暂无读取记录",
                false);
        }

        var isWearSupported = wearSupported ?? snapshot.WearPercent.HasValue;
        var transport = snapshot.Transport ?? string.Empty;
        var hasReadFailure = !string.IsNullOrWhiteSpace(snapshot.Error)
            && !snapshot.WearPercent.HasValue
            && !snapshot.PowerOnHours.HasValue
            && !snapshot.TotalBytesRead.HasValue
            && !snapshot.TotalBytesWritten.HasValue;
        var isExplicitlyUnsupported = IsExplicitlyUnsupported(snapshot);

        MonitoringStatusLightState healthState;
        string healthStatus;
        string healthValue;
        string healthDescription;

        if (hasReadFailure)
        {
            healthState = MonitoringStatusLightState.Unready;
            healthStatus = isExplicitlyUnsupported ? "不适用" : "读取失败";
            healthValue = "暂时无法读取";
            healthDescription = isExplicitlyUnsupported
                ? "这块硬盘没有提供可用的寿命数据，不代表硬盘损坏。"
                : "最近一次读取没有成功，稍后会自动重试。";
        }
        else if (snapshot.WearPercent is int wear && wear is >= 0 and <= 100)
        {
            if (wear >= wearCriticalPercent)
            {
                healthState = MonitoringStatusLightState.Alert;
                healthStatus = "寿命接近上限";
                healthDescription = $"已用寿命达到 {wearCriticalPercent}% 高危线，建议尽快备份重要文件。";
            }
            else if (wear >= wearWarningPercent)
            {
                healthState = MonitoringStatusLightState.Caution;
                healthStatus = "需要留意";
                healthDescription = $"已用寿命达到 {wearWarningPercent}% 提醒线，请留意后续变化。";
            }
            else
            {
                healthState = MonitoringStatusLightState.Normal;
                healthStatus = "良好";
                healthDescription = "硬盘报告的已用寿命低于提醒线。";
            }

            healthValue = $"已用寿命 {wear}%";
        }
        else
        {
            healthState = MonitoringStatusLightState.Unready;
            healthStatus = "不适用";
            healthValue = "寿命百分比不适用";
            healthDescription = "该硬盘类型通常不提供寿命百分比。不显示不代表硬盘损坏。";
        }

        var logicalDrives = HistoryStore.ParseLogicalDrives(snapshot.LogicalDrives);
        var logicalDriveText = logicalDrives.Count == 0
            ? "未关联逻辑盘"
            : string.Join("、", logicalDrives);

        return new SmartDiskOption(
            snapshot.PhysicalSerial,
            snapshot.Model,
            transport,
            logicalDriveText,
            healthState,
            healthStatus,
            healthValue,
            healthDescription,
            string.IsNullOrWhiteSpace(snapshot.Error)
                ? "最近一次读取成功"
                : "最近一次读取失败，稍后会自动重试",
            isWearSupported);
    }

    private static bool IsExplicitlyUnsupported(SmartSnapshotRecord snapshot)
    {
        if (!string.Equals(snapshot.Transport, "Unknown", StringComparison.OrdinalIgnoreCase)
            || string.IsNullOrWhiteSpace(snapshot.Error))
        {
            return false;
        }

        return snapshot.Error.Contains("not supported", StringComparison.OrdinalIgnoreCase)
            || snapshot.Error.Contains("unsupported", StringComparison.OrdinalIgnoreCase)
            || snapshot.Error.Contains("不支持", StringComparison.OrdinalIgnoreCase);
    }
}
