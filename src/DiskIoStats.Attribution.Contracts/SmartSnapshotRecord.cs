namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// SMART 快照(固定周期不可变,与 <see cref="SnapshotRecord"/> 同款不可变模式)。
///
/// TraceHost 按固定周期(SmartIntervalSeconds,默认 3600s)读取所有物理盘 SMART 属性,
/// 包装成本记录存入环形缓存,主程序通过 IPC 按序列号增量拉取。
/// 客户端通过 <see cref="HostInstanceId"/> 检测服务重启,重启后丢弃旧 SequenceNumber 状态。
///
/// 作为 WPF 与 TraceHost 共享的 DTO(IPC 契约层,无依赖)。
/// </summary>
/// <param name="HostInstanceId">宿主实例 ID,与 <see cref="SnapshotRecord.HostInstanceId"/> 同源。</param>
/// <param name="SequenceNumber">递增序列号,从 1 开始。同一 HostInstanceId 内严格递增(独立于 ETW 快照序列号)。</param>
/// <param name="GeneratedAt">快照生成时刻(UTC)。</param>
/// <param name="Disks">本快照中所有物理盘的 SMART 读取结果。</param>
public sealed record SmartSnapshotRecord(
    Guid HostInstanceId,
    long SequenceNumber,
    DateTime GeneratedAt,
    IReadOnlyList<SmartDiskSnapshot> Disks)
{
    /// <summary>协议版本,与 <see cref="IpcProtocol.Version"/> 对齐。</summary>
    public int ProtocolVersion => IpcProtocol.Version;
}
