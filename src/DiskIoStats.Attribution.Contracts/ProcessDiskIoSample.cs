namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// 单个进程在指定逻辑盘符上的 I/O 归因样本(高级精准定位模式产物)。
/// 与现有 ProcessIoSample(全局聚合,来自 GetProcessIoCounters)严格隔离,
/// 不混入既有累计统计或 ProcessIoSample 集合。
/// 文档要求:"高级模式单独产生 ProcessDiskIoSample,避免把两种统计口径混在一起"。
/// </summary>
/// <param name="Pid">进程 ID。</param>
/// <param name="ProcessName">进程名(无扩展名)。</param>
/// <param name="ExecutablePath">可执行路径,可能为 null(权限不足或已退出)。</param>
/// <param name="TargetDrive">逻辑盘符,如 "C:";未映射时为 "&lt;unknown&gt;"。</param>
/// <param name="ReadBytes">本采样窗口内从该盘读取的字节数。</param>
/// <param name="WriteBytes">本采样窗口内写入该盘的字节数。</param>
/// <param name="Timestamp">样本时刻。</param>
/// <param name="Confidence">归因置信度,反映"进程→盘符"映射可靠程度。</param>
/// <param name="TopFiles">本样本内该进程在该盘的 Top-N 文件路径统计(P1:文件级归因)。
/// 无路径信息(pending/unmapped 事件或未启用捕获)时为空列表。</param>
public sealed record ProcessDiskIoSample(
    int Pid,
    string ProcessName,
    string? ExecutablePath,
    string TargetDrive,
    long ReadBytes,
    long WriteBytes,
    DateTime Timestamp,
    AttributionConfidence Confidence,
    IReadOnlyList<FileIoStat> TopFiles,
    long AvgServiceTime100ns = 0,
    long MaxServiceTime100ns = 0,
    int? IoPriority = null)
{
    /// <summary>无文件路径信息的空列表,供未启用 P1 文件级归因时使用。</summary>
    public static IReadOnlyList<FileIoStat> EmptyTopFiles { get; } = Array.Empty<FileIoStat>();
}

/// <summary>
/// 归因置信度:反映"进程→盘符"映射的可靠程度,供 UI 向用户标注数据可信度。
/// </summary>
public enum AttributionConfidence
{
    /// <summary>高:通过 FileIO_Name 事件建立 FileKey→路径映射,Read/Write 事件命中映射表。</summary>
    High,

    /// <summary>低:FileKey 未命中路径表(事件乱序或 Name 事件丢失),归因到 &lt;unknown&gt;。UI 应明确标注。</summary>
    Low
}
