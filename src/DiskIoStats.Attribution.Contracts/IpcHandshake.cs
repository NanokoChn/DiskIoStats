namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// IPC 握手请求(ADR §六)。
///
/// WPF 连接管道后发送的第一个帧,携带协议版本和 nonce。
/// TraceHost 校验 nonce 匹配后建立会话;不匹配则关闭连接,不返回任何数据。
/// </summary>
public sealed record HandshakeRequest(int ProtocolVersion, string Nonce);

/// <summary>
/// IPC 握手响应。
///
/// 握手成功:返回 OK=true + ProtocolInfo。
/// 握手失败:返回 OK=false + ErrorCode,TraceHost 随后关闭连接。
/// </summary>
public sealed record HandshakeResponse(bool OK, ProtocolInfo? ProtocolInfo = null, IpcErrorCode? ErrorCode = null);
