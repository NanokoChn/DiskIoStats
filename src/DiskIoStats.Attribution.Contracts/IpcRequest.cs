namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// IPC 请求(文档 §10.1)。
///
/// 帧格式:4 字节长度前缀 + JSON payload(UTF-8)。
/// 字段说明:
/// - <see cref="Kind"/>:请求类型,客户端必须指定
/// - <see cref="AfterSequence"/>:GetSnapshots 请求专用,返回序列号 &gt; 该值的快照
/// - <see cref="ProcessIds"/>:GetCoverage 请求专用(WP-F 占位,不强制实现)
/// </summary>
public sealed record IpcRequest(
    IpcRequestKind Kind,
    long AfterSequence = 0,
    int[]? ProcessIds = null)
{
    /// <summary>校验请求字段范围(文档 §10.4:对 PID 数量、序列号、数值范围做校验)。</summary>
    public bool IsValid()
    {
        if (AfterSequence < 0) return false;
        if (ProcessIds != null && ProcessIds.Length > 1024) return false;  // 防止超大 PID 数组
        // #1 修复:接受 Stop(=5),与枚举同步。旧版仅校验到 GetProtocolInfo(=4)。
        // SMART:接受 GetSmartSnapshots(=6),与枚举同步。
        return Kind is >= IpcRequestKind.GetStatus and <= IpcRequestKind.GetSmartSnapshots;
    }
}

/// <summary>
/// IPC 响应(文档 §10.1)。
///
/// 根据 <see cref="Kind"/> 携带不同的 payload 字段,其余为 null。
/// 客户端按 Kind 解析对应字段。
/// </summary>
public sealed record IpcResponse(
    IpcResponseKind Kind,
    TraceHostStatus? Status = null,
    IReadOnlyList<SnapshotRecord>? Snapshots = null,
    IReadOnlyList<SmartSnapshotRecord>? SmartSnapshots = null,
    ProtocolInfo? ProtocolInfo = null,
    IpcError? Error = null)
{
    /// <summary>构造错误响应的便捷工厂。</summary>
    public static IpcResponse ErrorResponse(IpcErrorCode code, string message)
        => new(IpcResponseKind.Error, Error: new IpcError(code, message));
}

/// <summary>IPC 错误详情。</summary>
public sealed record IpcError(IpcErrorCode Code, string Message);
