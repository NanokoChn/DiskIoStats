namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// TraceHost 状态(文档 §10.2),通过 GetStatusAsync 返回客户端。
///
/// 字段对应文档 §10.2 清单:
/// ProtocolVersion, HostInstanceId, ServiceStartedAt, EtwState, LastHealthyAt,
/// EventsProcessed, FileNameEvents, ResolvedNameEvents, MappingHits,
/// UnmappedEvents, EventsLost, FileKeyMapSize, MappingsEvicted, LatestSequenceNumber。
///
/// IPC 数据限制(§10.3):状态通道仅传诊断计数和非敏感错误码,不传完整文件路径。
/// 注:ADR 修订 R1(2026-08)仅放开数据通道的 Top-N 文件路径(ProcessDiskIoSample.TopFiles),
/// 状态/错误通道的路径禁传约束不变。
/// </summary>
public sealed class TraceHostStatus
{
    /// <summary>协议版本(与 <see cref="IpcProtocol.Version"/> 对齐)。</summary>
    public int ProtocolVersion { get; set; } = IpcProtocol.Version;

    /// <summary>宿主实例 ID,每次 TraceHost 启动时生成新 Guid。</summary>
    public Guid HostInstanceId { get; set; }

    /// <summary>TraceHost 启动时刻(UTC)。</summary>
    public DateTime ServiceStartedAt { get; set; }

    /// <summary>ETW 采集状态。</summary>
    public EtwAttributionState EtwState { get; set; } = EtwAttributionState.Disabled;

    /// <summary>最后一次健康(无错误)状态时刻,null 表示从未健康。</summary>
    public DateTime? LastHealthyAt { get; set; }

    /// <summary>累计处理的 FileIO Read/Write 事件数。</summary>
    public long EventsProcessed { get; set; }

    /// <summary>收到的 FileIOName 事件数。</summary>
    public long FileNameEvents { get; set; }

    /// <summary>成功解析到逻辑盘符的 FileIOName 事件数。</summary>
    public long ResolvedNameEvents { get; set; }

    /// <summary>读写事件命中 FileKey 映射的次数。</summary>
    public long MappingHits { get; set; }

    /// <summary>FileKey 未命中路径映射表的事件数。</summary>
    public long UnmappedEvents { get; set; }

    /// <summary>FileIOName 事件到达但路径无法解析到盘符的事件数(如 UNC/裸文件名)。</summary>
    public long UnresolvedNames { get; set; }

    /// <summary>ETW 缓冲区丢失事件数。</summary>
    public long EventsLost { get; set; }

    /// <summary>当前 FileKey→盘符 映射表条目数。</summary>
    public int FileKeyMapSize { get; set; }

    /// <summary>累计因容量上限被 LRU 驱逐的映射条目数。</summary>
    public long MappingsEvicted { get; set; }

    /// <summary>
    /// 停止/释放资源时的总失败次数(兼容字段)。
    /// 非零说明可能存在残留内核会话或线程未正常退出,下次启动可能冲突。
    /// 工作包 B P1-2:保留用于旧客户端兼容,新客户端应使用分类字段。
    /// E4 修复:恢复序列化输出(不用 JsonIgnore),旧客户端可读取;新客户端用分类字段。
    /// </summary>
    public int StopFailures { get; set; }

    /// <summary>Rundown 预收集阶段失败次数(工作包 B P1-2)。旧客户端忽略此字段。</summary>
    public int RundownFailures { get; set; }

    /// <summary>主会话停止/释放资源失败次数(工作包 B P1-2)。旧客户端忽略此字段。</summary>
    public int ShutdownFailures { get; set; }

    /// <summary>快照生成失败次数(工作包 B P1-2)。旧客户端忽略此字段。</summary>
    public int SnapshotFailures { get; set; }

    /// <summary>最后错误阶段(如 "Rundown"/"Shutdown"/"Snapshot"),null 表示无错误。旧客户端忽略。</summary>
    public string? LastFailureStage { get; set; }

    /// <summary>最后错误消息(非敏感)。null 表示无错误。旧客户端忽略。</summary>
    public string? LastFailureMessage { get; set; }

    /// <summary>最后错误时刻(UTC)。null 表示无错误。旧客户端忽略。</summary>
    public DateTime? LastFailureAt { get; set; }

    // ===== 性能可观测性指标(工作包 C P2-1)=====
    // 旧客户端忽略新字段,JSON 反序列化兼容。

    /// <summary>最近一次快照耗时(毫秒)。0 表示尚未测量。旧客户端忽略。</summary>
    public long SnapshotDurationMs { get; set; }

    /// <summary>累计因单飞保护被跳过的快照次数。旧客户端忽略。</summary>
    public long SnapshotSkipped { get; set; }

    /// <summary>当前 FileObject→盘符 映射表条目数。旧客户端忽略。</summary>
    public int FileObjectMapSize { get; set; }

    /// <summary>WP8-5: 窗口峰值条目数(供容量规划)。旧客户端忽略。</summary>
    public int PeakWindowEntries { get; set; }

    /// <summary>最新快照序列号(0 表示尚无快照)。</summary>
    public long LatestSequenceNumber { get; set; }

    /// <summary>采集覆盖状态(文档 §9.2)。</summary>
    public CoverageState Coverage { get; set; } = CoverageState.Unknown;

    // ===== P0 归因质量状态机(方案 §6)=====
    // 旧客户端忽略新字段,JSON 反序列化兼容。

    /// <summary>P0:累计处理的字节数。旧客户端忽略。</summary>
    public long TotalBytes { get; set; }

    /// <summary>P0:累计未归因字节数。旧客户端忽略。</summary>
    public long UnmappedBytes { get; set; }

    /// <summary>P0:上一次快照窗口的未识别字节占比(0~1)。旧客户端忽略。</summary>
    public double LastWindowUnmappedRatio { get; set; }

    /// <summary>P0:归因质量状态(Normal/Degraded/Alert)。旧客户端忽略。</summary>
    public AttributionQualityState AttributionQuality { get; set; } = AttributionQualityState.Normal;

    /// <summary>P0:连续未识别占比 > 1% 的窗口数。旧客户端忽略。</summary>
    public int ConsecutiveHighWindows { get; set; }

    /// <summary>失败原因(权限不足等),非敏感错误码。null 表示无错误。</summary>
    public string? ErrorMessage { get; set; }

    // ===== WP8-P2c: ETW 重试与降级状态(文档 §10.2 要求报告下次重试/当前重试次数/最终降级)=====
    // 旧客户端忽略新字段,JSON 反序列化兼容(缺失字段取默认值)。

    /// <summary>
    /// WP8-P2c: 当前 ETW 重试尝试次数(已发生的重试次数)。
    /// 0 表示尚未触发重试(正常运行或首次启动)。1~3 表示正在退避重试中。
    /// UI 据此显示"正在重试(N/3)"。
    /// </summary>
    public int EtwRetryAttempt { get; set; }

    /// <summary>
    /// WP8-P2c: 下一次重试预计时刻(UTC)。null 表示无待执行的重试(正常运行或已降级停止)。
    /// UI 据此显示"预计 Xs 后再次尝试"。
    /// </summary>
    public DateTime? EtwNextRetryAtUtc { get; set; }

    /// <summary>
    /// WP8-P2c: ETW 是否已因重试耗尽而降级停止。
    /// true 表示 ProcessingLoop 连续失败达上限,TraceHost 已放弃重启并降级,
    /// 需要用户重启应用或检查权限/会话冲突。UI 据此显示降级提示。
    /// </summary>
    public bool EtwDegraded { get; set; }

    /// <summary>
    /// WP8-P2c: 最后一次重试的原因(诊断用,非敏感)。null 表示无重试记录。
    /// 与 <see cref="EtwRetryAttempt"/> 配合,帮助用户理解失败原因。
    /// </summary>
    public string? EtwRetryLastReason { get; set; }
}

/// <summary>
/// 协议信息(文档 §10.1 GetProtocolInfoAsync),用于客户端握手后查询服务端能力。
/// </summary>
public sealed class ProtocolInfo
{
    /// <summary>协议版本。</summary>
    public int ProtocolVersion { get; set; } = IpcProtocol.Version;

    /// <summary>宿主实例 ID。</summary>
    public Guid HostInstanceId { get; set; }

    /// <summary>TraceHost 启动时刻(UTC)。</summary>
    public DateTime ServiceStartedAt { get; set; }

    /// <summary>支持的最大请求 payload(字节)。</summary>
    public int MaxRequestPayloadBytes { get; set; } = IpcProtocol.MaxRequestPayloadBytes;

    /// <summary>支持的最大响应 payload(字节)。</summary>
    public int MaxResponsePayloadBytes { get; set; } = IpcProtocol.MaxResponsePayloadBytes;

    /// <summary>可选能力位。缺省 0。旧 TraceHost JSON 无此字段时反序列化为 0，功能隐藏。</summary>
    public int Capabilities { get; set; }
}

/// <summary>TraceHost 能力位（只加不改协议版本）。</summary>
public static class TraceHostCapabilities
{
    public const int SlowIoTiming = 1;
    public const int IoPriority = 2;
}
