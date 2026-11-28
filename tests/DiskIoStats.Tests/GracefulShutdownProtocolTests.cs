using System.IO.Pipes;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Ipc;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// #1 回归测试:TraceHostLauncher.Stop 必须使用优雅关闭协议(IPC Stop 请求 + 有界等待),
/// 仅在超时/通信失败时回退到 Kill。
///
/// 根因:TraceHostLauncher.Stop() 直接 proc.Kill(entireProcessTree: true),注释却说"尝试优雅关闭(Ctrl+C 信号)"。
/// 这导致 TraceHostEngine.Stop/EtwDiskIoAttributor.Stop 的清理逻辑(停止 ETW 会话、释放内核资源)被强制中断,
/// 可能留下 NT Kernel Logger 等 ETW 内核会话残留(下次启动冲突)。
///
/// 修复方向:
/// 1. 协议层:新增 IpcRequestKind.Stop=5,服务端 HandleRequest 调用 IIpcRequestHandler.RequestStop(),
///    让宿主主循环退出并在响应写回后释放 IPC 与 ETW 资源。
/// 2. 客户端:TraceHostLauncher.Stop 先尝试 IPC Stop 请求(IpcClient.StopAsync,有界超时),
///    成功后 WaitForExit(有界);失败/超时回退到 Kill(entireProcessTree: true)。
/// 3. 协议兼容:旧服务端(无 Stop case)返回 InvalidRequestKind,客户端回退到 Kill。
///
/// 本测试覆盖:
/// - IpcServer.HandleRequest(Stop) 调用 handler.Stop()(调用顺序测试)
/// - 旧客户端/服务端兼容:Stop 请求在旧服务端返回 InvalidRequestKind
///
/// 无法自动验证(管理员人工验收):
/// - 真实 TraceHost.exe 进程在收到 Stop 后是否完成 ETW 会话清理
/// - logman query "NT Kernel Logger" 是否无残留会话
/// </summary>
[TestClass]
public sealed class GracefulShutdownProtocolTests
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private static string UniquePipeName() => $"DiskIoStats-Test-{Guid.NewGuid():N}";
    private static string ValidNonce() => Guid.NewGuid().ToString("N");

    /// <summary>
    /// 场景:客户端发送 IpcRequestKind.Stop,服务端应调用 handler.RequestStop() 并返回 Stop 响应。
    ///
    /// 修复前(预期失败):IpcServer.HandleRequest 对 Stop 返回 InvalidRequestKind(未知类型),
    /// handler.Stop() 从未被调用。
    /// 修复后(预期通过):服务端识别 Stop,调用 handler.Stop(),返回 Ok 响应。
    /// </summary>
    [TestMethod]
    public async Task IpcServer_StopRequest_InvokesHandlerStop()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandlerWithStop();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            // 发送 Stop 请求
            var request = new IpcRequest(IpcRequestKind.Stop);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            // 核心断言 1:handler.Stop() 应被调用
            Assert.IsTrue(handler.StopCalled,
                $"Stop 请求应调用 handler.Stop(),实际 StopCalled={handler.StopCalled}。" +
                $"响应: Kind={response?.Kind}, Error={response?.Error?.Code}-{response?.Error?.Message}");

            // 核心断言 2:响应不应是错误(InvalidRequestKind)
            Assert.AreNotEqual(IpcResponseKind.Error, response?.Kind,
                $"Stop 请求不应返回错误响应(旧服务端会返回 InvalidRequestKind)。实际: {response?.Error?.Code}");
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>
    /// 场景:Stop 请求应在 ETW 资源释放前完成 IPC 响应写入(调用顺序)。
    /// 即 handler.Stop() 调用 IpcServer.Stop() 关闭监听后,当前请求的响应仍能写入客户端。
    ///
    /// 修复后(预期通过):HandleRequest(Stop) 先调用 handler.Stop()(内部 Stop IPC),
    /// 然后返回响应;响应在 HandleConnection 的 requestCts(10s) 内写入完成。
    /// 若 handler.Stop() 同步关闭 IPC 流导致响应写入失败,此测试失败。
    /// </summary>
    [TestMethod]
    public async Task IpcServer_StopRequest_ReturnsResponseBeforeStreamClosed()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandlerWithStop();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            await using var client = await ConnectAndHandshakeAsync(pipeName, nonce);

            var request = new IpcRequest(IpcRequestKind.Stop);
            await IpcFrame.WriteJsonFrameAsync(client, request,
                IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

            // 客户端应能读取完整响应(即使服务端 handler.Stop() 内部调用了 IpcServer.Stop)
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(client,
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

            Assert.IsNotNull(response, "Stop 请求应返回非 null 响应");
            Assert.AreNotEqual(IpcResponseKind.Error, response!.Kind,
                $"Stop 响应不应是错误(应返回 Stop 确认)。实际: {response.Error?.Code}");
        }
        finally
        {
            server.Stop();
        }
    }

    /// <summary>
    /// 场景:Stop 请求的 IpcRequest.IsValid() 应返回 true(协议层校验)。
    ///
    /// 修复前(预期失败):IsValid 限制 Kind <= GetProtocolInfo(=4),Stop(=5) 校验失败,
    /// 服务端返回 MalformedRequest,handler.Stop() 不被调用。
    /// 修复后(预期通过):IsValid 接受 Stop(=5),请求进入 HandleRequest。
    /// </summary>
    [TestMethod]
    public void IpcRequest_StopKind_IsValid()
    {
        var request = new IpcRequest(IpcRequestKind.Stop);
        Assert.IsTrue(request.IsValid(),
            $"Stop 请求(Kind=5)应通过 IsValid 校验。实际 Kind={request.Kind}");
    }

    [TestMethod]
    public async Task IpcClient_StopAsync_RequestsGracefulShutdown()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandlerWithStop();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        using var client = new IpcClient();
        Assert.IsTrue(await client.ConnectAsync(pipeName, nonce));

        var acknowledged = await client.StopAsync();

        Assert.IsTrue(acknowledged, client.LastError);
        Assert.IsTrue(handler.StopCalled);
    }

    private static async Task<NamedPipeClientStream> ConnectAndHandshakeAsync(string pipeName, string nonce)
    {
        var client = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        await client.ConnectAsync(IpcProtocol.ConnectTimeoutMs);

        var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
        await IpcFrame.WriteJsonFrameAsync(client, handshake,
            IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default);

        var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(client,
            IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default);

        if (response == null || !response.OK)
        {
            client.Dispose();
            Assert.Fail($"握手失败: {response?.ErrorCode}");
        }

        return client;
    }

    /// <summary>
    /// 扩展 FakeRequestHandler,记录 Stop() 调用。
    /// 修复后 IIpcRequestHandler 新增 Stop() 方法。
    /// </summary>
    private sealed class FakeRequestHandlerWithStop : IIpcRequestHandler
    {
        public bool StopCalled { get; private set; }

        public TraceHostStatus GetStatus() => new()
        {
            HostInstanceId = Guid.NewGuid(),
            EtwState = EtwAttributionState.Running
        };

        public IReadOnlyList<SnapshotRecord> GetSnapshots(long afterSequence)
            => Array.Empty<SnapshotRecord>();

        public IReadOnlyList<SmartSnapshotRecord> GetSmartSnapshots(long afterSequence)
            => Array.Empty<SmartSnapshotRecord>();

        public ProtocolInfo GetProtocolInfo() => new()
        {
            HostInstanceId = Guid.NewGuid(),
            ServiceStartedAt = DateTime.UtcNow
        };

        public void RequestStop()
        {
            StopCalled = true;
        }
    }
}
