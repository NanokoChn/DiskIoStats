using System.Buffers.Binary;
using System.Text.Json;

namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// IPC 帧读写器(ADR §六:4 字节 little-endian 长度前缀 + UTF-8 JSON payload)。
///
/// 帧格式:
/// [4 字节 uint32 LE payload 长度][payload bytes]
///
/// WPF 客户端和 TraceHost 服务端共享此实现(WP-G 迁移自 TraceHost 项目)。
///
/// 安全:
/// - 读取时校验 payload 长度不超过 <paramref name="maxLength"/>,超过抛 <see cref="IpcFrameException"/>
/// - 写入时校验 payload 长度不超过 <paramref name="maxLength"/>
/// - 超时由调用方通过 <see cref="CancellationToken"/> 控制
/// </summary>
public static class IpcFrame
{
    private const int LengthPrefixSize = 4;

    /// <summary>读取一帧,返回 payload 字节。</summary>
    /// <param name="stream">管道流(已连接)。</param>
    /// <param name="maxLength">payload 最大长度,超过则抛 <see cref="IpcFrameException"/>。</param>
    /// <param name="ct">取消令牌。</param>
    /// <returns>payload 字节。流末尾返回 null(对端正常关闭)。</returns>
    /// <exception cref="IpcFrameException">长度前缀无效或 payload 超长。</exception>
    public static async Task<byte[]?> ReadFrameAsync(Stream stream, int maxLength, CancellationToken ct)
    {
        // 读取 4 字节长度前缀
        var lengthBuffer = new byte[LengthPrefixSize];
        var read = await ReadExactAsync(stream, lengthBuffer, ct);
        if (read == 0) return null;  // 流末尾,对端关闭连接

        // S1:前缀部分读取(0 < read < 4)说明连接在长度前缀中途中断。剩余字节为 0,
        // 直接按小长度解析会产出伪长度(如读 2 字节 [0xFF,0x00] → 长度 255)甚至进入
        // 后续 payload 读取,掩盖真实失步原因。明确抛"前缀不完整"使调用方清理连接重连。
        if (read < LengthPrefixSize)
            throw new IpcFrameException("长度前缀读取不完整(连接中断)", IpcErrorCode.MalformedRequest);

        var payloadLength = BinaryPrimitives.ReadUInt32LittleEndian(lengthBuffer);

        // 校验长度(文档 §10.4:消息长度限制)
        if (payloadLength == 0)
            throw new IpcFrameException("Payload 长度为 0", IpcErrorCode.MalformedRequest);
        if (payloadLength > (uint)maxLength)
            throw new IpcFrameException(
                $"Payload 长度 {payloadLength} 超过最大值 {maxLength}",
                IpcErrorCode.RequestTooLarge);

        // 读取 payload
        var payload = new byte[payloadLength];
        read = await ReadExactAsync(stream, payload, ct);
        if (read < payload.Length)
            throw new IpcFrameException("Payload 读取不完整(连接中断)", IpcErrorCode.MalformedRequest);

        return payload;
    }

    /// <summary>写入一帧。</summary>
    /// <param name="stream">管道流(已连接)。</param>
    /// <param name="payload">payload 字节。</param>
    /// <param name="maxLength">payload 最大长度,超过则抛 <see cref="IpcFrameException"/>。</param>
    /// <param name="ct">取消令牌。</param>
    public static async Task WriteFrameAsync(Stream stream, byte[] payload, int maxLength, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(payload);
        if (payload.Length == 0)
            throw new IpcFrameException("Payload 长度为 0", IpcErrorCode.MalformedRequest);
        if (payload.Length > maxLength)
            throw new IpcFrameException(
                $"Payload 长度 {payload.Length} 超过最大值 {maxLength}",
                IpcErrorCode.RequestTooLarge);

        var lengthBuffer = new byte[LengthPrefixSize];
        BinaryPrimitives.WriteUInt32LittleEndian(lengthBuffer, (uint)payload.Length);

        await stream.WriteAsync(lengthBuffer, ct);
        await stream.WriteAsync(payload, ct);
        await stream.FlushAsync(ct);
    }

    /// <summary>读取 JSON 帧并反序列化为指定类型。</summary>
    public static async Task<T?> ReadJsonFrameAsync<T>(
        Stream stream, int maxLength, JsonSerializerOptions jsonOptions, CancellationToken ct)
    {
        var payload = await ReadFrameAsync(stream, maxLength, ct);
        if (payload == null) return default;  // 流末尾
        return JsonSerializer.Deserialize<T>(payload, jsonOptions);
    }

    /// <summary>序列化对象为 JSON 并写入帧。</summary>
    public static async Task WriteJsonFrameAsync<T>(
        Stream stream, T value, int maxLength, JsonSerializerOptions jsonOptions, CancellationToken ct)
    {
        var payload = JsonSerializer.SerializeToUtf8Bytes(value, jsonOptions);
        await WriteFrameAsync(stream, payload, maxLength, ct);
    }

    /// <summary>从流中精确读取指定字节数。返回实际读取字节数(0=流末尾)。</summary>
    private static async Task<int> ReadExactAsync(Stream stream, byte[] buffer, CancellationToken ct)
    {
        var totalRead = 0;
        while (totalRead < buffer.Length)
        {
            var read = await stream.ReadAsync(buffer.AsMemory(totalRead, buffer.Length - totalRead), ct);
            if (read == 0) break;  // 流末尾
            totalRead += read;
        }
        return totalRead;
    }
}

/// <summary>IPC 帧异常,携带错误码供 IpcServer/IpcClient 处理。</summary>
public sealed class IpcFrameException : Exception
{
    public IpcErrorCode ErrorCode { get; }

    public IpcFrameException(string message, IpcErrorCode errorCode) : base(message)
    {
        ErrorCode = errorCode;
    }
}
