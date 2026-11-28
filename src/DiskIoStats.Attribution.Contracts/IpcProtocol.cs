namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// IPC 协议常量(文档 §10 + ADR §六)。
///
/// 帧格式:4 字节 little-endian uint32 长度前缀 + JSON payload(UTF-8)。
/// 请求/响应均为单帧,以长度前缀分隔。
/// </summary>
public static class IpcProtocol
{
    /// <summary>协议版本。客户端握手时携带,服务端校验。版本不匹配则关闭连接。</summary>
    public const int Version = 1;

    /// <summary>握手 nonce 长度(字节)。nonce 由 WPF 生成 Guid,以 32 位十六进制字符串传递。</summary>
    public const int NonceLength = 32;

    /// <summary>最大请求帧 payload 长度(64KB,ADR §六)。</summary>
    public const int MaxRequestPayloadBytes = 64 * 1024;

    /// <summary>最大响应帧 payload 长度(1MB,ADR §六)。</summary>
    public const int MaxResponsePayloadBytes = 1024 * 1024;

    /// <summary>连接超时(5s,ADR §六)。</summary>
    public const int ConnectTimeoutMs = 5000;

    /// <summary>单次读取超时(5s,ADR §六)。</summary>
    public const int ReadTimeoutMs = 5000;

    /// <summary>单次写入超时(5s,ADR §六)。</summary>
    public const int WriteTimeoutMs = 5000;

    // ===== 超时契约(工作包 B P1-1:常量改名与真实行为一致)=====
    // 三个独立阶段,各自独立 CTS,互不影响:
    // 1. 握手:HandshakeTimeoutMs(10s)
    // 2. 空闲等待:IdleTimeoutMs(60s)
    // 3. 响应写入:ResponseWriteTimeoutMs(10s)
    // 注意:当前 HandleRequest 为同步内存操作,不承诺可取消;CTS 仅能中止响应写入。
    //       长期方案见审查报告 P1-1(仅在引入磁盘/远程查询时改为 HandleRequestAsync)。

    /// <summary>握手超时(10s):客户端建立连接后必须在此时长内完成握手。</summary>
    public const int HandshakeTimeoutMs = 10000;

    /// <summary>
    /// 连接空闲等待超时(60s):已建立握手的长连接在等待下一帧请求时的最大等待时间。
    /// 超过此时间无任何请求则关闭连接(防止泄漏空闲连接)。
    /// 客户端采样周期通常 5s,60s 空闲超时可容纳 12 个采样周期内的抖动。
    /// </summary>
    public const int IdleTimeoutMs = 60000;

    /// <summary>响应写入超时(10s):服务端处理完请求后写入响应帧的最大时长。</summary>
    /// <remarks>
    /// 注意:当前 HandleRequest 为同步内存操作,CTS 仅能中止响应写入,不能中止处理本身。
    /// 仅当未来请求处理加入磁盘查询、远程访问或昂贵计算时,才需要改为 HandleRequestAsync。
    /// </remarks>
    public const int ResponseWriteTimeoutMs = 10000;

    /// <summary>
    /// [已弃用] 单请求总超时。保留用于协议兼容,新代码应使用 HandshakeTimeoutMs / ResponseWriteTimeoutMs。
    /// 工作包 B P1-1:原语义不准确(暗示包含处理+读+写),实际仅用于握手和响应写入。
    /// </summary>
    [Obsolete("使用 HandshakeTimeoutMs 或 ResponseWriteTimeoutMs 替代")]
    public const int RequestTotalTimeoutMs = HandshakeTimeoutMs;
}

/// <summary>IPC 请求类型(文档 §10.1 建议接口)。</summary>
public enum IpcRequestKind : byte
{
    /// <summary>获取采集状态(TraceHostStatus)。</summary>
    GetStatus = 1,

    /// <summary>获取序列号大于 AfterSequence 的快照列表。</summary>
    GetSnapshots = 2,

    /// <summary>获取指定 PID 列表的覆盖状态(预留,WP-F 占位实现)。</summary>
    GetCoverage = 3,

    /// <summary>获取协议信息(版本、HostInstanceId、启动时刻)。</summary>
    GetProtocolInfo = 4,

    /// <summary>
    /// 请求 TraceHost 优雅关闭(#1 修复)。
    /// 服务端收到后通知宿主退出；响应写回后由宿主生命周期释放 IPC 与 ETW 资源。
    /// 客户端发送后等待进程退出(有界),超时则回退到 Kill。
    /// 协议兼容:旧服务端(无 Stop case)返回 InvalidRequestKind,客户端回退到 Kill。
    /// </summary>
    Stop = 5,

    /// <summary>
    /// 获取序列号大于 AfterSequence 的 SMART 快照列表。
    /// 协议兼容:旧服务端(无 GetSmartSnapshots case)返回 InvalidRequestKind,
    /// 客户端据此降级为"SMART 不可用(TraceHost 版本过旧)"。
    /// </summary>
    GetSmartSnapshots = 6
}

/// <summary>IPC 响应类型。</summary>
public enum IpcResponseKind : byte
{
    /// <summary>错误响应(畸形请求/未授权/版本不匹配)。</summary>
    Error = 0,

    /// <summary>状态响应(TraceHostStatus)。</summary>
    Status = 1,

    /// <summary>快照列表响应。</summary>
    Snapshots = 2,

    /// <summary>覆盖状态响应(预留)。</summary>
    Coverage = 3,

    /// <summary>协议信息响应。</summary>
    ProtocolInfo = 4,

    /// <summary>Stop 请求的确认响应(#1 修复):服务端已接受请求,写回后将通知宿主退出。</summary>
    Stop = 5,

    /// <summary>SMART 快照列表响应(只读 SMART 佐证)。</summary>
    SmartSnapshots = 6
}

/// <summary>IPC 错误码(非敏感,可返回客户端)。</summary>
public enum IpcErrorCode : byte
{
    /// <summary>未知错误。</summary>
    Unknown = 0,

    /// <summary>nonce 不匹配(未授权)。</summary>
    Unauthorized = 1,

    /// <summary>协议版本不匹配。</summary>
    VersionMismatch = 2,

    /// <summary>请求格式错误(反序列化失败/字段越界)。</summary>
    MalformedRequest = 3,

    /// <summary>请求类型无效。</summary>
    InvalidRequestKind = 4,

    /// <summary>请求超过最大长度。</summary>
    RequestTooLarge = 5,

    /// <summary>
    /// WP8-7: 响应 payload 超过最大长度。
    /// 服务端预序列化后检测到超限,返回此错误码而非裸断连接。
    /// 客户端应按序列号分批重试获取快照。
    /// </summary>
    ResponseTooLarge = 6
}
