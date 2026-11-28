namespace DiskIoStats.Attribution.Core;

/// <summary>
/// 高级精准定位模式配置(基于 ETW 内核 FileIO 事件,按逻辑盘符归属进程 IO)。
/// 文档要求:"默认完全关闭,缺失 JSON 字段保持关闭以兼容旧配置"。
/// 旧 settings.json 无此字段时,System.Text.Json 反序列化取属性初始化器默认值,向后兼容。
/// </summary>
public sealed class ActualDiskAttributionSettings
{
    /// <summary>
    /// 是否启用高级精准定位。默认 false,确保默认行为不创建 ETW 会话、不影响原排行榜。
    /// 启用需要管理员权限(内核 ETW 会话);无权限时采集器降级为 PermissionDenied,不崩溃。
    /// </summary>
    public bool Enabled { get; set; }

    /// <summary>
    /// FileKey→盘符映射的 TTL(秒)。默认 300。
    ///
    /// 文档 §8.1 要求:
    /// - 主要清理由 FileIOClose 驱动(OnFileClosed 移除映射)
    /// - TTL 仅作漏 Close 的兜底,不再使用 60 秒短值
    /// - TTL 具体值必须由实验和内存预算确定,不能先写死为"长 TTL"
    /// - 必须设置映射容量上限和驱逐计数(由 DriveAttributionAggregator.MaxFileKeyMapSize 实现)
    ///
    /// 选 300s(5 分钟)的依据:
    /// - 比 60s 长 5 倍,足以覆盖"长期静置后再次读写"的兜底场景(文档 §3.3 已确认 60s 不适合)
    /// - 不会过长导致大量过期映射堆积;容量上限(65536)+ LRU 驱逐作为额外保护
    /// - 该值是生产默认值,具体部署可根据工作集内存预算调整
    ///
    /// 0 表示不启用 TTL(仅靠 Close + 容量上限清理)。
    /// 注意:该值不是采样周期。高级模式快照频率复用 ProcessSampleIntervalSeconds
    /// (进程采样 tick 同时调用 EtwDiskIoAttributor.Snapshot()),避免引入独立定时器。
    /// </summary>
    public int RetentionSeconds { get; set; } = 300;

    /// <summary>
    /// 每个盘符在快照中保留的 Top 进程数。默认 20。
    /// 用于限制 UI 与 IPC 传输体积(Phase 2 TraceHost 命名管道)。
    /// </summary>
    public int TopProcessesPerDrive { get; set; } = 20;

    public ActualDiskAttributionSettings Clone() => new()
    {
        Enabled = Enabled,
        RetentionSeconds = RetentionSeconds,
        TopProcessesPerDrive = TopProcessesPerDrive
    };
}
