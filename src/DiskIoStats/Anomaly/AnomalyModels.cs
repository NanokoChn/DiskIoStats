using System.Text.Json.Serialization;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;

namespace DiskIoStats.Anomaly;

public enum AnomalyDirection
{
    Read,
    Write
}

public enum AnomalyType
{
    Burst,
    SustainedHigh,
    LowSustained,
    ApplicationLimit,
    SlowIo
}

public enum AnomalyStatus
{
    Active,
    Recovered,
    Acknowledged,
    Ignored,
    Trusted
}

public enum AnomalySeverity
{
    Info,
    Warning,
    Critical
}

/// <summary>嫌疑量来源。不写入 JSON:旧记录反序列化后保持 Unknown,显示为“历史来源未记录”。</summary>
public enum AnomalySuspectSource
{
    Unknown,
    ProcessIo,
    FileRequest
}

/// <summary>
/// 异常事件的稳定逻辑键。展示文案可以本地化,逻辑判断与持久化只认这里的常量。
/// </summary>
public static class AnomalyConstants
{
    /// <summary>
    /// 应用级异常事件使用的 DiskId 取值。
    /// SQLite 历史库已按该值落库(存量记录与后续写入),不得改写,否则旧数据无法识别。
    /// </summary>
    public const string ApplicationDiskId = "应用";

    /// <summary>
    /// 事件是否属于应用级异常:类型判定优先,兼容只写了 DiskId 的旧记录。
    /// 取代散落的 <c>ev.DiskId == "应用"</c> 硬编码判断。
    /// </summary>
    public static bool IsApplicationEvent(AnomalyEvent ev)
        => ev.Type == AnomalyType.ApplicationLimit
            || string.Equals(ev.DiskId, ApplicationDiskId, StringComparison.Ordinal);
}

/// <summary>
/// 异常处理动作在 SQLite <c>user_action</c> 列中的持久化取值。
/// 存量记录已按这些字面值落库,不得改写;展示时统一走 <see cref="ToDisplayText"/> 映射到当前语言。
/// </summary>
public static class AnomalyUserActions
{
    /// <summary>确认(标记为已知)。</summary>
    public const string Acknowledge = "确认";

    /// <summary>本次忽略。</summary>
    public const string IgnoreOnce = "本次忽略";

    /// <summary>暂停此类提醒 1 小时。</summary>
    public const string SnoozeOneHour = "暂停 1 小时";

    /// <summary>永久信任疑似应用。</summary>
    public const string TrustApplication = "永久信任疑似应用";

    /// <summary>把持久化动作值映射为当前语言的展示文案;未知值原样返回,保证旧数据仍可读。</summary>
    public static string ToDisplayText(string? action) => action switch
    {
        Acknowledge => L.Get("Anomaly.Action.Acknowledge"),
        IgnoreOnce => L.Get("Anomaly.Action.IgnoreOnce"),
        SnoozeOneHour => L.Get("Anomaly.Action.Snooze1h"),
        TrustApplication => L.Get("Anomaly.Action.Trust"),
        _ => action ?? string.Empty
    };
}

public sealed record AnomalySuspect(
    string ProcessName,
    string PidText,
    string? ExecutablePath,
    string ReadSpeedText,
    string WriteSpeedText,
    long ReadBytesPerSec,
    long WriteBytesPerSec,
    long LastHourReadBytes = 0,
    long LastHourWriteBytes = 0,
    long SinceStartReadBytes = 0,
    long SinceStartWriteBytes = 0,
    DateTime Timestamp = default)
{
    /// <summary>来源只在当前会话内可知;JsonIgnore 保持历史序列化合同不变。</summary>
    [JsonIgnore]
    public AnomalySuspectSource Source { get; init; } = AnomalySuspectSource.Unknown;

    [JsonIgnore]
    public string SourceLabel => Source switch
    {
        AnomalySuspectSource.ProcessIo => L.Get("Anomaly.Suspect.Source.ProcessIo"),
        AnomalySuspectSource.FileRequest => L.Get("Anomaly.Suspect.Source.FileRequest"),
        _ => L.Get("Anomaly.Suspect.Source.Unknown")
    };

    [JsonIgnore]
    public string ReadDisplayText => Source switch
    {
        AnomalySuspectSource.ProcessIo => ReadSpeedText,
        AnomalySuspectSource.FileRequest => L.Format("Anomaly.Suspect.FileRequestRate", FormatHelper.FormatBytes(ReadBytesPerSec)),
        _ => L.Get("Anomaly.Suspect.Source.Unknown")
    };

    [JsonIgnore]
    public string WriteDisplayText => Source switch
    {
        AnomalySuspectSource.ProcessIo => WriteSpeedText,
        AnomalySuspectSource.FileRequest => L.Format("Anomaly.Suspect.FileRequestRate", FormatHelper.FormatBytes(WriteBytesPerSec)),
        _ => L.Get("Anomaly.Suspect.Source.Unknown")
    };

    /// <summary>概览"疑似应用"拨盘下的读写行(方向 + 数值),整句本地化。</summary>
    [JsonIgnore]
    public string ReadLineText => L.Format("Anomaly.Suspect.ReadLine", ReadDisplayText);

    [JsonIgnore]
    public string WriteLineText => L.Format("Anomaly.Suspect.WriteLine", WriteDisplayText);
}

public sealed class AnomalyEvent
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string DiskId { get; set; } = string.Empty;

    public AnomalyType Type { get; set; }

    public AnomalyDirection Direction { get; set; }

    public AnomalySeverity Severity { get; set; }

    public AnomalyStatus Status { get; set; } = AnomalyStatus.Active;

    public DateTime StartedAt { get; set; }

    public DateTime? EndedAt { get; set; }

    public long PeakBytesPerSec { get; set; }

    public long TotalReadBytes { get; set; }

    public long TotalWriteBytes { get; set; }

    public string RuleSummary { get; set; } = string.Empty;

    public List<AnomalySuspect> SuspectedProcesses { get; set; } = new();

    public DateTime? UserActionAt { get; set; }

    public string? UserAction { get; set; }
}

public sealed class SuppressionRule
{
    public string Id { get; set; } = Guid.NewGuid().ToString("N");

    public string TargetType { get; set; } = "Event";

    public string TargetValue { get; set; } = string.Empty;

    public AnomalyType? Type { get; set; }

    public AnomalyDirection? Direction { get; set; }

    public DateTime CreatedAt { get; set; } = DateTime.Now;

    public DateTime? ExpiresAt { get; set; }

    public bool IsExpired(DateTime now) => ExpiresAt is not null && ExpiresAt <= now;

    /// <summary>
    /// 语义键(P1-4):TargetType + 规范化 TargetValue + Type + Direction。
    /// 用于 Snooze/Trust 去重:同语义键的新规则替换旧规则,不生成重复 Id。
    /// TargetValue 去空白并大写化,使 "C:" 与 "c:" 视为同一目标。
    /// </summary>
    public string SemanticKey() =>
        $"{TargetType}|{(TargetValue ?? string.Empty).Trim().ToUpperInvariant()}|{Type}|{Direction}";
}
