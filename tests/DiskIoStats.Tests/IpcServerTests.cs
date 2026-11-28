using System.IO.Pipes;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-F IpcServer 端到端单元测试。
///
/// 覆盖 ADR §六:
/// - 构造校验(空 pipeName/nonce)
/// - Start/Stop/Dispose 生命周期
/// - 握手校验(nonce 不匹配/版本不匹配/成功)
/// - 请求处理(GetStatus/GetSnapshots/GetProtocolInfo/畸形请求)
/// - 畸形请求不终止服务端(文档 §10.4)
///
/// 使用真实命名管道(同进程连接),验证 ACL + nonce + 帧格式完整链路。
/// </summary>
[TestClass]
public sealed class IpcServerTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    /// <summary>生成唯一管道名,避免并行测试冲突。</summary>
    private static string UniquePipeName() => $"DiskIoStats-Test-{Guid.NewGuid():N}";

    /// <summary>生成 32 位十六进制 nonce(模拟 WPF 生成的 Guid)。</summary>
    private static string ValidNonce() => Guid.NewGuid().ToString("N");

    // ===== 构造校验 =====

    [TestMethod]
    public void Constructor_EmptyPipeName_Throws()
    {
        var handler = new FakeRequestHandler();
        Assert.ThrowsException<ArgumentException>(() =>
            new IpcServer("", ValidNonce(), handler));
        Assert.ThrowsException<ArgumentException>(() =>
            new IpcServer("   ", ValidNonce(), handler));
    }

    [TestMethod]
    public void Constructor_EmptyNonce_Throws()
    {
        var handler = new FakeRequestHandler();
        Assert.ThrowsException<ArgumentException>(() =>
            new IpcServer(UniquePipeName(), "", handler));
        Assert.ThrowsException<ArgumentException>(() =>
            new IpcServer(UniquePipeName(), "   ", handler));
    }

    [TestMethod]
    public void Constructor_NullHandler_Throws()
    {
        Assert.ThrowsException<ArgumentNullException>(() =>
            new IpcServer(UniquePipeName(), ValidNonce(), null!));
    }

    // ===== 生命周期 =====

    [TestMethod]
    public void Start_Stop_IsRunningReflectsState()
    {
        var pipeName = UniquePipeName();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, ValidNonce(), handler);

        Assert.IsFalse(server.IsRunning);
        server.Start();
        Assert.IsTrue(server.IsRunning);

        server.Stop();
        Assert.IsFalse(server.IsRunning);
    }

    [TestMethod]
    public void Stop_WhenNotRunning_IsNoOp()
    {
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(UniquePipeName(), ValidNonce(), handler);
        server.Stop();  // 不应抛异常
        Assert.IsFalse(server.IsRunning);
    }

    [TestMethod]
    public void Dispose_AfterStart_DoesNotThrow()
    {
        var handler = new FakeRequestHandler();
        var server = new IpcServer(UniquePipeName(), ValidNonce(), handler);
        server.Start();
        server.Dispose();  // 不应抛异常
        server.Dispose();  // 重复 Dispose 安全
    }

    [TestMethod]
    public void Start_AfterDispose_ThrowsObjectDisposed()
    {
        var handler = new FakeRequestHandler();
        var server = new IpcServer(UniquePipeName(), ValidNonce(), handler);
        server.Dispose();
        Assert.ThrowsException<ObjectDisposedException>(() => server.Start());
    }

    [TestMethod]
    public void Start_CalledTwice_SecondIsNoOp()
    {
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(UniquePipeName(), ValidNonce(), handler);
        server.Start();
        server.Start();  // 不应抛异常,不应创建第二个监听线程
        Assert.IsTrue(server.IsRunning);
    }

    // ===== 握手校验 =====

    [TestMethod]
    public async Task Handshake_ValidNonce_Succeeds()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            // 发送握手
            var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
            await IpcFrame.WriteJsonFrameAsync(client, handshake,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            // 读取响应
            var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.IsTrue(response!.OK, "有效 nonce 握手应成功");
            Assert.IsNotNull(response.ProtocolInfo);
            Assert.AreEqual(IpcProtocol.Version, response.ProtocolInfo!.ProtocolVersion);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Handshake_WrongNonce_ReturnsUnauthorized()
    {
        var pipeName = UniquePipeName();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, ValidNonce(), handler);
        server.Start();

        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            // 发送错误 nonce
            var handshake = new HandshakeRequest(IpcProtocol.Version, "wrong-nonce-1234567890123456");
            await IpcFrame.WriteJsonFrameAsync(client, handshake,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.IsFalse(response!.OK, "错误 nonce 握手应失败");
            Assert.AreEqual(IpcErrorCode.Unauthorized, response.ErrorCode);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Handshake_WrongVersion_ReturnsVersionMismatch()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            // 发送错误版本
            var handshake = new HandshakeRequest(ProtocolVersion: 999, nonce);
            await IpcFrame.WriteJsonFrameAsync(client, handshake,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.IsFalse(response!.OK, "错误版本握手应失败");
            Assert.AreEqual(IpcErrorCode.VersionMismatch, response.ErrorCode);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== 请求处理 =====

    [TestMethod]
    public async Task Request_GetStatus_ReturnsStatusResponse()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 发送 GetStatus 请求
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Status, response!.Kind);
            Assert.IsNotNull(response.Status);
            Assert.AreEqual(FakeRequestHandler.FakeEventsProcessed, response.Status!.EventsProcessed);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Request_GetSnapshots_ReturnsSnapshotsResponse()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        handler.AddSnapshot(CreateTestSnapshot(sequence: 1));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 2));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 3));

        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 请求序列号 > 1 的快照
            var request = new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: 1);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Snapshots, response!.Kind);
            Assert.IsNotNull(response.Snapshots);
            Assert.AreEqual(2, response.Snapshots!.Count, "应返回序列号 > 1 的 2 个快照");
            Assert.AreEqual(2L, response.Snapshots[0].SequenceNumber);
            Assert.AreEqual(3L, response.Snapshots[1].SequenceNumber);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Request_GetProtocolInfo_ReturnsProtocolInfoResponse()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            var request = new IpcRequest(IpcRequestKind.GetProtocolInfo);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.ProtocolInfo, response!.Kind);
            Assert.IsNotNull(response.ProtocolInfo);
            Assert.AreEqual(IpcProtocol.Version, response.ProtocolInfo!.ProtocolVersion);
            Assert.AreEqual(IpcProtocol.MaxRequestPayloadBytes, response.ProtocolInfo.MaxRequestPayloadBytes);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Request_MalformedJson_ReturnsErrorAndKeepsConnection()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 发送畸形 JSON(不是有效的 IpcRequest)
            var malformedPayload = "{ not valid json"u8.ToArray();
            await IpcFrame.WriteFrameAsync(client, malformedPayload,
                IpcProtocol.MaxRequestPayloadBytes, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Error, response!.Kind);
            Assert.AreEqual(IpcErrorCode.MalformedRequest, response.Error!.Code);

            // 文档 §10.4:畸形请求不终止服务端,连接应仍可用
            // 发送正常请求验证
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response2 = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(response2);
            Assert.AreEqual(IpcResponseKind.Status, response2!.Kind);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Request_InvalidKind_ReturnsError()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 发送无效 Kind(IsValid 会返回 false)
            var request = new IpcRequest((IpcRequestKind)99);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Error, response!.Kind);
            Assert.AreEqual(IpcErrorCode.MalformedRequest, response.Error!.Code);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== 空闲超时(修复第二轮验证 P1)=====

    [TestMethod]
    public void IpcProtocol_IdleTimeout_GreaterThanResponseWriteTimeout()
    {
        // 工作包 B P1-1:空闲超时应大于响应写入超时,避免 10 秒空闲断线
        Assert.IsTrue(IpcProtocol.IdleTimeoutMs > IpcProtocol.ResponseWriteTimeoutMs,
            "IdleTimeoutMs 应大于 ResponseWriteTimeoutMs,避免空闲 10 秒后连接被取消");
        Assert.IsTrue(IpcProtocol.IdleTimeoutMs >= 60000,
            "IdleTimeoutMs 应至少 60 秒,容纳多个采样周期的抖动");
    }

    [TestMethod]
    public async Task Request_AfterIdleOver10Seconds_StillWorks()
    {
        // 工作包 B P1-1:原实现等待下一帧用 10 秒超时,
        // 客户端空闲 >10s 时连接被取消。修复后用 IdleTimeoutMs(60s),空闲 >10s 仍可请求。
        // 本测试空闲 11 秒(> ResponseWriteTimeoutMs),验证连接仍可用。
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 请求 1
            var request1 = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request1,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response1 = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(response1);
            Assert.AreEqual(IpcResponseKind.Status, response1!.Kind);

            // 空闲 11 秒(> ResponseWriteTimeoutMs=10s,< IdleTimeoutMs=60s)
            await Task.Delay(11000);

            // 请求 2:空闲超过 10 秒后连接应仍可用
            var request2 = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request2,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response2 = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(response2, "空闲 11 秒后连接应仍可用(IdleTimeoutMs=60s)");
            Assert.AreEqual(IpcResponseKind.Status, response2!.Kind);
            Assert.IsNotNull(response2.Status);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== 辅助方法 =====

    /// <summary>连接管道并完成握手,返回已认证的客户端流。</summary>
    private static async Task<NamedPipeClientStream> ConnectAndHandshakeAsync(string pipeName, string nonce)
    {
        var client = new NamedPipeClientStream(".", pipeName,
            PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

        var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
        await IpcFrame.WriteJsonFrameAsync(client, handshake,
            IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

        var handshakeResp = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
            IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

        Assert.IsNotNull(handshakeResp);
        Assert.IsTrue(handshakeResp!.OK, "握手应成功");
        return client;
    }

    /// <summary>创建测试快照(与 TraceHostTests.CreateTestSnapshot 类似)。</summary>
    private static SnapshotRecord CreateTestSnapshot(long sequence)
    {
        var now = DateTime.UtcNow;
        return new SnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: sequence,
            WindowStartedAt: now.AddSeconds(-5),
            WindowEndedAt: now,
            GeneratedAt: now,
            Samples: Array.Empty<ProcessDiskIoSample>(),
            Status: new EtwAttributionStatus());
    }

    // ===== Fake handler =====

    /// <summary>
    /// 假请求处理器,用于测试 IpcServer 的请求分发。
    /// 不依赖真实 ETW/TraceHostEngine。
    /// </summary>
    private sealed class FakeRequestHandler : IIpcRequestHandler
    {
        public const long FakeEventsProcessed = 12345;
        private readonly List<SnapshotRecord> _snapshots = new();
        private readonly Guid _hostInstanceId = Guid.NewGuid();

        public void AddSnapshot(SnapshotRecord snapshot) => _snapshots.Add(snapshot);

        public TraceHostStatus GetStatus() => new()
        {
            HostInstanceId = _hostInstanceId,
            EventsProcessed = FakeEventsProcessed,
            EtwState = EtwAttributionState.Running
        };

        public IReadOnlyList<SnapshotRecord> GetSnapshots(long afterSequence)
            => _snapshots.Where(s => s.SequenceNumber > afterSequence).ToList().AsReadOnly();

        public IReadOnlyList<SmartSnapshotRecord> GetSmartSnapshots(long afterSequence)
            => Array.Empty<SmartSnapshotRecord>();

        public ProtocolInfo GetProtocolInfo() => new()
        {
            HostInstanceId = _hostInstanceId,
            ServiceStartedAt = DateTime.UtcNow
        };

        public void RequestStop() { }
    }
}
