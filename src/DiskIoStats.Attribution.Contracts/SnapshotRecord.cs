namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// 固定周期不可变快照(文档 §8.2)。
///
/// 与 EtwDiskIoAttributor.Snapshot() 的破坏性读取不同,本记录是不可变的:
/// 客户端可按 SequenceNumber 重试读取,IPC 发送失败不会导致数据被提前消费。
/// TraceHost 按固定周期生成,保留有限数量最近快照(见 SnapshotStore)。
///
/// 作为 WPF 与 TraceHost 共享的 DTO(WP-F 迁移自 TraceHost 项目,供 IPC 契约引用)。
/// </summary>
/// <param name="HostInstanceId">宿主实例 ID,每次 TraceHost 启动时生成新 Guid。
/// 客户端通过此 ID 检测服务重启,重启后丢弃旧 SequenceNumber 状态。</param>
/// <param name="SequenceNumber">递增序列号,从 1 开始。同一 HostInstanceId 内严格递增。</param>
/// <param name="WindowStartedAt">本快照窗口的起始时刻(上一个快照生成时刻或宿主启动时刻)。</param>
/// <param name="WindowEndedAt">本快照窗口的结束时刻(本次调用 Snapshot 的时刻)。</param>
/// <param name="GeneratedAt">快照生成时刻(与 WindowEndedAt 接近,但语义为"记录产生时刻")。</param>
/// <param name="Samples">本窗口的进程盘符归因样本(每盘 Top-N)。</param>
/// <param name="Status">本窗口结束时的采集状态快照(EtwAttributionStatus 克隆)。</param>
public sealed record SnapshotRecord(
    Guid HostInstanceId,
    long SequenceNumber,
    DateTime WindowStartedAt,
    DateTime WindowEndedAt,
    DateTime GeneratedAt,
    IReadOnlyList<ProcessDiskIoSample> Samples,
    EtwAttributionStatus Status)
{
    /// <summary>协议版本(文档 §10.2:客户端校验版本兼容性)。与 <see cref="IpcProtocol.Version"/> 对齐。</summary>
    public int ProtocolVersion => IpcProtocol.Version;
}
