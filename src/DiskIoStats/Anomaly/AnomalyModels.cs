using System.Text.Json.Serialization;
using DiskIoStats.Helpers;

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
        AnomalySuspectSource.ProcessIo => "进程 I/O",
        AnomalySuspectSource.FileRequest => "文件读写请求（ETW）",
        _ => "历史来源未记录"
    };

    [JsonIgnore]
    public string ReadDisplayText => Source switch
    {
        AnomalySuspectSource.ProcessIo => ReadSpeedText,
        AnomalySuspectSource.FileRequest => $"文件请求 {FormatHelper.FormatBytes(ReadBytesPerSec)}",
        _ => "历史来源未记录"
    };

    [JsonIgnore]
    public string WriteDisplayText => Source switch
    {
        AnomalySuspectSource.ProcessIo => WriteSpeedText,
        AnomalySuspectSource.FileRequest => $"文件请求 {FormatHelper.FormatBytes(WriteBytesPerSec)}",
        _ => "历史来源未记录"
    };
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
