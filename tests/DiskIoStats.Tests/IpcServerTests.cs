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

    // ===== C-1:管道名与 nonce 解耦 + 对端 PID 强绑定 =====

    [TestMethod]
    public async Task PipeName_IsBareAndDoesNotContainNonce_StillHandshakes()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);

        Assert.AreEqual(pipeName, server.PipeName, "PipeName 应保持裸管道名");
        Assert.IsFalse(server.PipeName.StartsWith(@"\\.\pipe\", StringComparison.Ordinal),
            "PipeName 不应带 \\\\.\\pipe\\ 前缀");
        Assert.IsFalse(server.PipeName.Contains(nonce, StringComparison.Ordinal),
            "PipeName 不应包含握手 nonce");

        server.Start();
        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Status, response!.Kind);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task HandleConnection_ExpectedParentPidMismatch_RejectsBeforeHandshake()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler, expectedParentPid: Environment.ProcessId);
        // 第一次连接模拟非期望父 PID,之后的连接模拟期望父 PID(当前测试进程)
        var connectionCount = 0;
        server.ClientPidResolverForTesting = _ =>
            Interlocked.Increment(ref connectionCount) == 1
                ? Environment.ProcessId + 12345
                : Environment.ProcessId;
        server.Start();

        try
        {
            Assert.IsFalse(await TryHandshakeAsync(pipeName, nonce),
                "非期望父进程的连接应在握手前被拒绝关闭");
            Assert.IsTrue(server.IsRunning, "拒绝单个非法连接不应终止服务端监听");

            // 加强:被拒绝后,期望父 PID 的正常客户端仍应能完成握手并请求成功
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            Assert.IsNotNull(response, "拒绝非法连接后正常客户端应收到响应");
            Assert.AreEqual(IpcResponseKind.Status, response!.Kind);
            Assert.AreEqual(FakeRequestHandler.FakeEventsProcessed, response.Status!.EventsProcessed);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task HandleConnection_ClientPidUnavailable_RejectsBeforeHandshake()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler, expectedParentPid: Environment.ProcessId);
        // 模拟 PID 查询失败(返回 null):按失败关闭处理,不得放行
        server.ClientPidResolverForTesting = _ => null;
        server.Start();

        try
        {
            Assert.IsFalse(await TryHandshakeAsync(pipeName, nonce),
                "无法解析对端 PID 时应拒绝连接");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Handshake_ExpectedParentPidMatchesCurrentProcess_Succeeds()
    {
        // 走真实 Win32 GetNamedPipeClientProcessId:同进程客户端 PID == 当前测试进程 PID
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler, expectedParentPid: Environment.ProcessId);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
            Assert.IsNotNull(client);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== H-3:单实例管道复用 / 握手超时恢复 =====

    [TestMethod]
    public async Task MultipleSequentialConnections_ReuseSinglePipeInstance()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            for (var i = 0; i < 3; i++)
            {
                await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
                var request = new IpcRequest(IpcRequestKind.GetStatus);
                await IpcFrame.WriteJsonFrameAsync(client, request,
                    IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
                var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                    IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

                Assert.IsNotNull(response, $"第 {i + 1} 次连接应收到响应");
                Assert.AreEqual(IpcResponseKind.Status, response!.Kind, $"第 {i + 1} 次连接响应类型");
                Assert.IsTrue(server.IsRunning, "复用同一管道实例期间服务端应持续运行");
            }
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Handshake_SilentClient_TimesOutAndListenerRecovers()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            // 第一个客户端:连接后不发送任何握手数据,模拟卡死/恶意连接
            await using var silent = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await silent.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            // 验证点:静默连接在 HandshakeTimeoutMs 后被服务端关闭,监听线程不退出、不永久阻塞,
            // 后续正常客户端仍可完成握手并请求成功。
            // 用有界轮询代替固定延时,避免慢机抖动导致偶发失败(总预算 HandshakeTimeoutMs + 5s)。
            var deadline = DateTime.UtcNow.AddMilliseconds(IpcProtocol.HandshakeTimeoutMs + 5000);
            NamedPipeClientStream? client = null;
            Exception? lastError = null;
            while (client == null && DateTime.UtcNow < deadline)
            {
                NamedPipeClientStream? candidate = null;
                try
                {
                    candidate = new NamedPipeClientStream(".", pipeName,
                        PipeDirection.InOut, PipeOptions.Asynchronous);
                    await candidate.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

                    var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
                    await IpcFrame.WriteJsonFrameAsync(candidate, handshake,
                        IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
                    var handshakeResp = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(candidate,
                        IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
                    if (handshakeResp?.OK == true)
                    {
                        client = candidate;
                        candidate = null;
                    }
                    else
                    {
                        lastError = new InvalidOperationException("握手响应未成功");
                    }
                }
                catch (Exception ex)
                {
                    lastError = ex;
                }
                finally
                {
                    if (candidate != null)
                    {
                        await candidate.DisposeAsync();
                    }
                }

                if (client == null)
                {
                    await Task.Delay(200);
                }
            }

            Assert.IsNotNull(client, $"握手超时后服务端未在预算内恢复: {lastError}");
            await using var validClient = client!;
            var request = new IpcRequest(IpcRequestKind.GetStatus);
            await IpcFrame.WriteJsonFrameAsync(validClient, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(validClient,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response, "握手超时后服务端应恢复并可处理新连接");
            Assert.AreEqual(IpcResponseKind.Status, response!.Kind);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== M-9: 超大 GetSnapshots 响应自动缩小批次数 =====

    [TestMethod]
    public async Task Request_GetSnapshots_OversizedBatch_ShrinksPrefixInsteadOfError()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        // 每条约 700KB,3 条合计 >1MB;服务端应按前缀缩小批次而不是返回 ResponseTooLarge
        handler.AddSnapshot(CreateSnapshotWithTopFiles(sequence: 1, fileCount: 300, pathLength: 2300));
        handler.AddSnapshot(CreateSnapshotWithTopFiles(sequence: 2, fileCount: 300, pathLength: 2300));
        handler.AddSnapshot(CreateSnapshotWithTopFiles(sequence: 3, fileCount: 300, pathLength: 2300));

        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
            var after = 0L;
            var fetched = new List<long>();
            for (var round = 0; round < 3; round++)
            {
                var request = new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: after);
                await IpcFrame.WriteJsonFrameAsync(client, request,
                    IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

                var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                    IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

                Assert.IsNotNull(response);
                Assert.AreEqual(IpcResponseKind.Snapshots, response!.Kind, "应返回缩小后的快照批次而非 ResponseTooLarge");
                Assert.IsNotNull(response.Snapshots);
                Assert.IsTrue(response.Snapshots!.Count > 0, "每批至少返回 1 条以推进游标");
                Assert.IsTrue(response.Snapshots.Count < 3, "超限批次应被缩小,不得一次返回全部 3 条");
                foreach (var snapshot in response.Snapshots)
                {
                    fetched.Add(snapshot.SequenceNumber);
                    after = snapshot.SequenceNumber;
                }
            }

            CollectionAssert.AreEqual(new long[] { 1, 2, 3 }, fetched,
                "按游标分批拉取后应连续拿到全部快照,不丢数据");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task Request_GetSnapshots_SingleSnapshotTooLarge_TrimsTopFiles()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        // 单条快照带 600 条长路径 TopFiles(~1.4MB),整条超限;应裁短 TopFiles 后返回而非报错
        handler.AddSnapshot(CreateSnapshotWithTopFiles(sequence: 1, fileCount: 600, pathLength: 2300));

        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);
            var request = new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: 0);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response);
            Assert.AreEqual(IpcResponseKind.Snapshots, response!.Kind, "单条裁剪 TopFiles 后应成功返回");
            Assert.AreEqual(1, response.Snapshots!.Count);
            Assert.AreEqual(1L, response.Snapshots[0].SequenceNumber);
            var topFiles = response.Snapshots[0].Samples[0].TopFiles;
            Assert.IsTrue(topFiles.Count <= 8, "TopFiles 应被裁短以压到 1MB 上限内");
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== 辅助方法 =====

    /// <summary>创建含大量长路径 TopFiles 的快照,用于构造超过 1MB 的 GetSnapshots 响应。</summary>
    private static SnapshotRecord CreateSnapshotWithTopFiles(long sequence, int fileCount, int pathLength)
    {
        var now = DateTime.UtcNow;
        var filePrefix = @"\Device\HarddiskVolume3\" + new string('a', pathLength);
        var files = new List<FileIoStat>(fileCount);
        for (var i = 0; i < fileCount; i++)
        {
            files.Add(new FileIoStat(filePrefix + i, ReadBytes: 1, WriteBytes: 0));
        }

        var sample = new ProcessDiskIoSample(
            Pid: 100,
            ProcessName: "proc",
            ExecutablePath: null,
            TargetDrive: "C:",
            ReadBytes: 1,
            WriteBytes: 0,
            Timestamp: now,
            Confidence: AttributionConfidence.High,
            TopFiles: files);

        return new SnapshotRecord(
            HostInstanceId: Guid.NewGuid(),
            SequenceNumber: sequence,
            WindowStartedAt: now.AddSeconds(-5),
            WindowEndedAt: now,
            GeneratedAt: now,
            Samples: new[] { sample },
            Status: new EtwAttributionStatus());
    }

    /// <summary>
    /// 尝试完成一次握手;连接被拒/提前关闭/超时等任何失败均返回 false。
    /// 用于断言服务端在握手前拒绝连接。
    /// </summary>
    private static async Task<bool> TryHandshakeAsync(string pipeName, string nonce)
    {
        try
        {
            await using var client = new NamedPipeClientStream(".", pipeName,
                PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

            var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
            await IpcFrame.WriteJsonFrameAsync(client, handshake,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);
            return response?.OK == true;
        }
        catch (Exception)
        {
            return false;
        }
    }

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
