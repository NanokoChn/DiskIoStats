using System.Buffers.Binary;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-F IpcFrame 帧读写器单元测试。
///
/// 覆盖文档 §10.4 + ADR §六:
/// - 帧格式(4 字节长度前缀 + payload)
/// - 最大长度校验(拒绝超长帧)
/// - 空帧拒绝
/// - 流末尾处理(客户端正常关闭)
/// - JSON 帧读写
/// </summary>
[TestClass]
public sealed class IpcFrameTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    // ===== 帧读写 =====

    [TestMethod]
    public async Task WriteAndReadFrame_RoundTrip()
    {
        using var stream = new MemoryStream();
        var payload = new byte[] { 1, 2, 3, 4, 5 };

        await IpcFrame.WriteFrameAsync(stream, payload, 1024, default);
        stream.Position = 0;

        var read = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        Assert.IsNotNull(read);
        CollectionAssert.AreEqual(payload, read);
    }

    [TestMethod]
    public async Task ReadFrame_EmptyStream_ReturnsNull()
    {
        using var stream = new MemoryStream();
        // 空流:返回 null(客户端正常关闭)
        var result = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        Assert.IsNull(result);
    }

    [TestMethod]
    public async Task WriteFrame_EmptyPayload_Throws()
    {
        using var stream = new MemoryStream();
        await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.WriteFrameAsync(stream, Array.Empty<byte>(), 1024, default));
    }

    [TestMethod]
    public async Task WriteFrame_PayloadExceedsMaxLength_Throws()
    {
        using var stream = new MemoryStream();
        var payload = new byte[100];
        await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.WriteFrameAsync(stream, payload, maxLength: 50, default));
    }

    [TestMethod]
    public async Task ReadFrame_PayloadExceedsMaxLength_Throws()
    {
        using var stream = new MemoryStream();
        var payload = new byte[100];
        await IpcFrame.WriteFrameAsync(stream, payload, 200, default);
        stream.Position = 0;

        await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.ReadFrameAsync(stream, maxLength: 50, default));
    }

    [TestMethod]
    public async Task ReadFrame_ZeroLengthPayload_Throws()
    {
        // 手动构造长度为 0 的帧
        using var stream = new MemoryStream();
        stream.Write(BitConverter.GetBytes((uint)0), 0, 4);
        stream.Position = 0;

        await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.ReadFrameAsync(stream, 1024, default));
    }

    // ===== S1: 长度前缀部分读取 =====

    /// <summary>
    /// S1:连接在长度前缀中途断开(0 &lt; read &lt; 4)时,必须抛"前缀不完整"异常,
    /// 而不是用 0 填充的伪长度继续解析(避免产出伪长度/掩盖真实失步原因)。
    /// 实测 error.log 出现过 "Payload 长度 1263477371 超过最大值" 的脏帧。
    /// </summary>
    [TestMethod]
    public async Task ReadFrame_PartialLengthPrefix_ThrowsMalformed()
    {
        // 只写 2 字节长度前缀(模拟连接中断)
        using var stream = new MemoryStream();
        stream.Write(new byte[] { 0xFF, 0x00 }, 0, 2);
        stream.Position = 0;

        var ex = await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.ReadFrameAsync(stream, 1024, default));

        Assert.AreEqual(IpcErrorCode.MalformedRequest, ex.ErrorCode,
            "部分长度前缀应报 MalformedRequest(连接中断),而非用伪长度解析");
    }

    /// <summary>完整 4 字节前缀仍应正常读取(回归:加固不破坏正常帧)。</summary>
    [TestMethod]
    public async Task ReadFrame_FullLengthPrefix_StillWorks()
    {
        using var stream = new MemoryStream();
        var payload = new byte[] { 1, 2, 3, 4, 5 };
        await IpcFrame.WriteFrameAsync(stream, payload, 1024, default);
        stream.Position = 0;

        var read = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        Assert.IsNotNull(read);
        CollectionAssert.AreEqual(payload, read);
    }

    // ===== JSON 帧读写 =====

    [TestMethod]
    public async Task WriteAndReadJsonFrame_RoundTrip()
    {
        using var stream = new MemoryStream();
        var request = new IpcRequest(IpcRequestKind.GetStatus, AfterSequence: 42);

        await IpcFrame.WriteJsonFrameAsync(stream, request, 1024, JsonOptions, default);
        stream.Position = 0;

        var read = await IpcFrame.ReadJsonFrameAsync<IpcRequest>(stream, 1024, JsonOptions, default);
        Assert.IsNotNull(read);
        Assert.AreEqual(IpcRequestKind.GetStatus, read.Kind);
        Assert.AreEqual(42L, read.AfterSequence);
    }

    [TestMethod]
    public async Task ReadJsonFrame_EmptyStream_ReturnsDefault()
    {
        using var stream = new MemoryStream();
        var result = await IpcFrame.ReadJsonFrameAsync<IpcRequest>(stream, 1024, JsonOptions, default);
        Assert.IsNull(result);
    }

    [TestMethod]
    public async Task WriteJsonFrame_LargePayloadExceedsMax_Throws()
    {
        using var stream = new MemoryStream();
        // 构造一个大的请求(ProcessIds 数组很大)
        var bigRequest = new IpcRequest(
            IpcRequestKind.GetCoverage,
            ProcessIds: Enumerable.Range(0, 10000).ToArray());

        await Assert.ThrowsExceptionAsync<IpcFrameException>(() =>
            IpcFrame.WriteJsonFrameAsync(stream, bigRequest, maxLength: 100, JsonOptions, default));
    }

    // ===== 多帧连续读写 =====

    [TestMethod]
    public async Task WriteAndReadMultipleFrames_Sequential()
    {
        using var stream = new MemoryStream();
        var payload1 = new byte[] { 1, 2, 3 };
        var payload2 = new byte[] { 4, 5, 6, 7 };
        var payload3 = new byte[] { 8, 9 };

        await IpcFrame.WriteFrameAsync(stream, payload1, 1024, default);
        await IpcFrame.WriteFrameAsync(stream, payload2, 1024, default);
        await IpcFrame.WriteFrameAsync(stream, payload3, 1024, default);
        stream.Position = 0;

        var r1 = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        var r2 = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        var r3 = await IpcFrame.ReadFrameAsync(stream, 1024, default);
        var r4 = await IpcFrame.ReadFrameAsync(stream, 1024, default);  // 应为 null

        CollectionAssert.AreEqual(payload1, r1);
        CollectionAssert.AreEqual(payload2, r2);
        CollectionAssert.AreEqual(payload3, r3);
        Assert.IsNull(r4, "第 4 次读取应为 null(流末尾)");
    }

    // ===== IpcFrameException =====

    [TestMethod]
    public void IpcFrameException_PreservesErrorCode()
    {
        var ex = new IpcFrameException("test", IpcErrorCode.RequestTooLarge);
        Assert.AreEqual(IpcErrorCode.RequestTooLarge, ex.ErrorCode);
        Assert.AreEqual("test", ex.Message);
    }
}

/// <summary>
/// WP-F IPC DTO 校验单元测试(文档 §10.4:对版本、枚举、PID 数量、序列号、数值范围做校验)。
/// </summary>
[TestClass]
public sealed class IpcDtoTests
{
    [TestMethod]
    public void IpcRequest_IsValid_ValidRequest()
    {
        var req = new IpcRequest(IpcRequestKind.GetStatus);
        Assert.IsTrue(req.IsValid());

        var req2 = new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: 10);
        Assert.IsTrue(req2.IsValid());

        var req3 = new IpcRequest(IpcRequestKind.GetCoverage, ProcessIds: new[] { 1, 2, 3 });
        Assert.IsTrue(req3.IsValid());
    }

    [TestMethod]
    public void IpcRequest_IsValid_NegativeAfterSequence_ReturnsFalse()
    {
        var req = new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: -1);
        Assert.IsFalse(req.IsValid());
    }

    [TestMethod]
    public void IpcRequest_IsValid_TooManyProcessIds_ReturnsFalse()
    {
        // 文档 §10.4:PID 数量校验,防止超大数组
        var req = new IpcRequest(IpcRequestKind.GetCoverage,
            ProcessIds: Enumerable.Range(0, 2000).ToArray());
        Assert.IsFalse(req.IsValid(), "PID 数量 > 1024 应无效");
    }

    [TestMethod]
    public void IpcRequest_IsValid_InvalidKind_ReturnsFalse()
    {
        var req = new IpcRequest((IpcRequestKind)99);
        Assert.IsFalse(req.IsValid());
    }

    [TestMethod]
    public void IpcResponse_ErrorResponse_Factory()
    {
        var resp = IpcResponse.ErrorResponse(IpcErrorCode.Unauthorized, "nonce 不匹配");
        Assert.AreEqual(IpcResponseKind.Error, resp.Kind);
        Assert.IsNotNull(resp.Error);
        Assert.AreEqual(IpcErrorCode.Unauthorized, resp.Error.Code);
        Assert.AreEqual("nonce 不匹配", resp.Error.Message);
    }

    [TestMethod]
    public void IpcProtocol_Constants_MatchSpec()
    {
        // ADR §六:最大请求 64KB,最大响应 1MB
        Assert.AreEqual(64 * 1024, IpcProtocol.MaxRequestPayloadBytes);
        Assert.AreEqual(1024 * 1024, IpcProtocol.MaxResponsePayloadBytes);
        // 超时各 5s
        Assert.AreEqual(5000, IpcProtocol.ConnectTimeoutMs);
        Assert.AreEqual(5000, IpcProtocol.ReadTimeoutMs);
        Assert.AreEqual(5000, IpcProtocol.WriteTimeoutMs);
        // 协议版本
        Assert.AreEqual(1, IpcProtocol.Version);
        // nonce 长度(Guid 32 位十六进制)
        Assert.AreEqual(32, IpcProtocol.NonceLength);
    }
}
