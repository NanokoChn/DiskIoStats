using System.IO.Pipes;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Ipc;
using DiskIoStats.TraceHost;

namespace DiskIoStats.Tests;

/// <summary>
/// WP-G IpcClient 端到端单元测试。
///
/// 覆盖 ADR §六 + 文档 §12.3:
/// - ConnectAsync 握手成功/失败(nonce/版本)
/// - GetStatusAsync / GetSnapshotsAsync / GetProtocolInfoAsync
/// - 未连接/已 Dispose 错误路径
/// - Disconnect 重置状态
/// - 连接不存在管道的超时/失败
///
/// 使用真实 IpcServer(同进程)作为服务端,验证客户端封装逻辑。
/// IpcServer 本身的握手/请求分发逻辑由 IpcServerTests 覆盖,此处聚焦客户端独有的封装:
/// ConnectAsync(连接+握手组合)、LastError 设置、ProtocolInfo 状态、未连接错误路径。
/// </summary>
[TestClass]
public sealed class IpcClientTests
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

    // ===== ConnectAsync 握手 =====

    [TestMethod]
    public async Task ConnectAsync_ValidNonce_SucceedsAndSetsProtocolInfo()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();

            var ok = await client.ConnectAsync(pipeName, nonce);

            Assert.IsTrue(ok, "有效 nonce 握手应成功");
            Assert.IsTrue(client.IsConnected, "IsConnected 应为 true");
            Assert.IsNotNull(client.ProtocolInfo, "ProtocolInfo 应在握手成功后设置");
            Assert.AreEqual(IpcProtocol.Version, client.ProtocolInfo!.ProtocolVersion);
            Assert.IsNull(client.LastError, "成功时 LastError 应为 null");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task ConnectAsync_WrongNonce_ReturnsFalseAndSetsLastError()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();

            var ok = await client.ConnectAsync(pipeName, "wrong-nonce-1234567890123456");

            Assert.IsFalse(ok, "错误 nonce 握手应失败");
            Assert.IsFalse(client.IsConnected, "失败后 IsConnected 应为 false");
            Assert.IsNull(client.ProtocolInfo, "失败后 ProtocolInfo 应为 null");
            Assert.IsNotNull(client.LastError, "LastError 应被设置");
            Assert.IsTrue(client.LastError!.Contains("握手失败"), $"LastError 应包含'握手失败',实际:{client.LastError}");
        }
        finally
        {
            server.Stop();
        }
    }

    // 注:握手版本不匹配路径由 IpcServerTests.Handshake_WrongVersion_ReturnsVersionMismatch 覆盖(服务端角度)。
    // 客户端角度的握手失败通用路径由 ConnectAsync_WrongNonce_ReturnsFalseAndSetsLastError 覆盖
    // (IpcClient.PerformHandshakeAsync 对所有握手失败统一设置"握手失败: {ErrorCode}"的 LastError)。

    [TestMethod]
    public async Task ConnectAsync_NonExistentPipe_ReturnsFalseAndSetsLastError()
    {
        // 连接明确不存在的管道,使用短超时(500ms)避免测试运行过久
        using var client = new IpcClient();

        var ok = await client.ConnectAsync(UniquePipeName(), ValidNonce(), timeoutMs: 500);

        Assert.IsFalse(ok, "不存在管道应连接失败");
        Assert.IsFalse(client.IsConnected);
        Assert.IsNotNull(client.LastError, "LastError 应被设置");
    }

    // ===== GetStatusAsync =====

    [TestMethod]
    public async Task GetStatusAsync_AfterConnect_ReturnsStatus()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);

            var status = await client.GetStatusAsync();

            Assert.IsNotNull(status);
            Assert.AreEqual(FakeRequestHandler.FakeEventsProcessed, status!.EventsProcessed);
            Assert.AreEqual(EtwAttributionState.Running, status.EtwState);
            Assert.IsNull(client.LastError);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task GetStatusAsync_WhenNotConnected_ReturnsNullAndSetsLastError()
    {
        using var client = new IpcClient();

        var status = await client.GetStatusAsync();

        Assert.IsNull(status);
        Assert.IsNotNull(client.LastError);
        Assert.IsTrue(client.LastError!.Contains("未连接"), $"LastError 应包含'未连接',实际:{client.LastError}");
    }

    // ===== GetSnapshotsAsync =====

    [TestMethod]
    public async Task GetSnapshotsAsync_ReturnsIncrementalSnapshots()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        handler.AddSnapshot(CreateTestSnapshot(sequence: 1));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 2));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 3));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 4));
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);

            // 请求序列号 > 2 的快照(增量语义,模拟 MainViewModel 的 _lastSequenceNumber)
            var snapshots = await client.GetSnapshotsAsync(afterSequence: 2);

            Assert.AreEqual(2, snapshots.Count, "应返回序列号 > 2 的 2 个快照");
            Assert.AreEqual(3L, snapshots[0].SequenceNumber);
            Assert.AreEqual(4L, snapshots[1].SequenceNumber);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task GetSnapshotsAsync_AfterSequenceZero_ReturnsAll()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        handler.AddSnapshot(CreateTestSnapshot(sequence: 1));
        handler.AddSnapshot(CreateTestSnapshot(sequence: 2));
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);

            var snapshots = await client.GetSnapshotsAsync(afterSequence: 0);

            Assert.AreEqual(2, snapshots.Count, "afterSequence=0 应返回全部快照");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task GetSnapshotsAsync_NoSnapshots_ReturnsEmptyList()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);

            var snapshots = await client.GetSnapshotsAsync(afterSequence: 0);

            Assert.IsNotNull(snapshots);
            Assert.AreEqual(0, snapshots.Count, "无快照时应返回空列表而非 null");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task GetSnapshotsAsync_WhenNotConnected_ReturnsEmptyAndSetsLastError()
    {
        using var client = new IpcClient();

        var snapshots = await client.GetSnapshotsAsync(afterSequence: 0);

        Assert.IsNotNull(snapshots);
        Assert.AreEqual(0, snapshots.Count, "未连接时应返回空列表(非 null)");
        Assert.IsNotNull(client.LastError);
        Assert.IsTrue(client.LastError!.Contains("未连接"));
    }

    // ===== GetSmartSnapshotsAsync 旧服务端兼容(try-error 降级链路) =====

    /// <summary>
    /// 旧 TraceHost 兼容:旧版 TraceHost(无 GetSmartSnapshots 支持)对 SMART 请求
    /// 返回 Error/InvalidRequestKind 响应。IpcClient.GetSmartSnapshotsAsync 应返回
    /// 空列表并设置 LastError(含 "InvalidRequestKind"),供 MainViewModel 显示
    /// "SMART 数据获取失败"降级文案,而不是把错误静默当作"无新数据"。
    ///
    /// 装配说明:当前 IpcServer 的 HandleRequest 已内置 GetSmartSnapshots 分支,
    /// IIpcRequestHandler.GetSmartSnapshots 返回 IReadOnlyList(被服务端包装为
    /// SmartSnapshots 响应),无法经 handler 触发 InvalidRequestKind 错误响应。
    /// 故按 GracefulShutdownProtocolTests 的旧服务端模拟思路,在真实命名管道上
    /// 用裸协议帧(IpcFrame)实现旧服务端线级行为;客户端侧仍是真实 IpcClient。
    /// </summary>
    [TestMethod]
    public async Task GetSmartSnapshotsAsync_OldServerInvalidRequestKind_ReturnsEmptyAndSetsLastError()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();

        // 后台线程运行旧服务端:握手成功后对 GetSmartSnapshots 请求返回 InvalidRequestKind
        var serverThread = new Thread(() => RunOldServerWithoutSmartSupport(pipeName, nonce))
        {
            IsBackground = true
        };
        serverThread.Start();

        try
        {
            using var client = new IpcClient();
            var ok = await client.ConnectAsync(pipeName, nonce);
            Assert.IsTrue(ok, "与旧服务端握手应成功(握手协议未变)");

            var snapshots = await client.GetSmartSnapshotsAsync(afterSequence: 0);

            Assert.IsNotNull(snapshots, "错误响应时应返回空列表而非 null");
            Assert.AreEqual(0, snapshots.Count, "旧服务端不支持 GetSmartSnapshots 时应返回空列表");
            Assert.IsNotNull(client.LastError, "LastError 应被设置");
            StringAssert.Contains(client.LastError!, "InvalidRequestKind",
                $"LastError 应含 InvalidRequestKind,实际:'{client.LastError}'");
        }
        finally
        {
            serverThread.Join(TimeSpan.FromSeconds(2));
        }
    }

    /// <summary>
    /// 旧版 TraceHost 服务端模拟:在真实命名管道上完成握手后,对 GetSmartSnapshots
    /// 请求返回 IpcResponse.ErrorResponse(IpcErrorCode.InvalidRequestKind, ...)。
    /// 与旧 IpcServer 的 HandleRequest 默认分支行为一致(未知请求类型 → InvalidRequestKind)。
    /// </summary>
    private static void RunOldServerWithoutSmartSupport(string pipeName, string nonce)
    {
        using var server = new NamedPipeServerStream(
            pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
        server.WaitForConnection();
        try
        {
            // 握手阶段(与 IpcServer.PerformHandshake 相同的帧格式)
            var handshake = IpcFrame.ReadJsonFrameAsync<HandshakeRequest>(
                server, IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default).GetAwaiter().GetResult();
            if (handshake == null || !string.Equals(handshake.Nonce, nonce, StringComparison.Ordinal))
            {
                return;
            }

            var protocolInfo = new ProtocolInfo
            {
                HostInstanceId = Guid.NewGuid(),
                ServiceStartedAt = DateTime.UtcNow,
                MaxRequestPayloadBytes = IpcProtocol.MaxRequestPayloadBytes,
                MaxResponsePayloadBytes = IpcProtocol.MaxResponsePayloadBytes
            };
            IpcFrame.WriteJsonFrameAsync(server, new HandshakeResponse(true, protocolInfo),
                IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default).GetAwaiter().GetResult();

            // 请求阶段:旧服务端不识别 GetSmartSnapshots → InvalidRequestKind 错误响应
            var request = IpcFrame.ReadJsonFrameAsync<IpcRequest>(
                server, IpcProtocol.MaxRequestPayloadBytes, JsonOptions, default).GetAwaiter().GetResult();
            if (request?.Kind == IpcRequestKind.GetSmartSnapshots)
            {
                var errorResponse = IpcResponse.ErrorResponse(
                    IpcErrorCode.InvalidRequestKind, $"未知请求类型: {request.Kind}");
                IpcFrame.WriteJsonFrameAsync(server, errorResponse,
                    IpcProtocol.MaxResponsePayloadBytes, JsonOptions, default).GetAwaiter().GetResult();
            }
        }
        catch
        {
            // 旧服务端模拟:任何异常只关闭连接,与旧 IpcServer 行为一致
        }
    }

    // ===== GetProtocolInfoAsync =====

    [TestMethod]
    public async Task GetProtocolInfoAsync_AfterConnect_ReturnsInfo()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);

            var info = await client.GetProtocolInfoAsync();

            Assert.IsNotNull(info);
            Assert.AreEqual(IpcProtocol.Version, info!.ProtocolVersion);
            Assert.AreEqual(IpcProtocol.MaxRequestPayloadBytes, info.MaxRequestPayloadBytes);
            Assert.AreEqual(IpcProtocol.MaxResponsePayloadBytes, info.MaxResponsePayloadBytes);
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public async Task GetProtocolInfoAsync_WhenNotConnected_ReturnsNullAndSetsLastError()
    {
        using var client = new IpcClient();

        var info = await client.GetProtocolInfoAsync();

        Assert.IsNull(info);
        Assert.IsNotNull(client.LastError);
        Assert.IsTrue(client.LastError!.Contains("未连接"));
    }

    // ===== Disconnect =====

    [TestMethod]
    public async Task Disconnect_ClearsProtocolInfoAndConnection()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);
            Assert.IsTrue(client.IsConnected);
            Assert.IsNotNull(client.ProtocolInfo);

            client.Disconnect();

            Assert.IsFalse(client.IsConnected, "Disconnect 后 IsConnected 应为 false");
            Assert.IsNull(client.ProtocolInfo, "Disconnect 后 ProtocolInfo 应被清空");
        }
        finally
        {
            server.Stop();
        }
    }

    [TestMethod]
    public void Disconnect_WhenNotConnected_IsNoOp()
    {
        using var client = new IpcClient();
        client.Disconnect();  // 不应抛异常
        Assert.IsFalse(client.IsConnected);
    }

    [TestMethod]
    public async Task ConnectAsync_AfterDisconnect_CanReconnect()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            using var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);
            client.Disconnect();

            // IpcServer 单客户端模式:处理完一个连接后会重新创建管道继续监听
            // 短暂等待确保服务端回到监听状态
            await Task.Delay(100);

            var ok = await client.ConnectAsync(pipeName, nonce);
            Assert.IsTrue(ok, "断开后应能重新连接");
            Assert.IsTrue(client.IsConnected);
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== Dispose =====

    [TestMethod]
    public void Dispose_PreventsSubsequentConnect_ThrowsObjectDisposed()
    {
        var client = new IpcClient();
        client.Dispose();

        Assert.ThrowsException<ObjectDisposedException>(() =>
            client.ConnectAsync(UniquePipeName(), ValidNonce()).GetAwaiter().GetResult());
    }

    [TestMethod]
    public void Dispose_CalledMultipleTimes_IsSafe()
    {
        var client = new IpcClient();
        client.Dispose();
        client.Dispose();  // 重复 Dispose 不应抛异常
    }

    [TestMethod]
    public async Task Dispose_AfterConnect_DoesNotThrow()
    {
        var pipeName = UniquePipeName();
        var nonce = ValidNonce();
        var handler = new FakeRequestHandler();
        using var server = new IpcServer(pipeName, nonce, handler);
        server.Start();

        try
        {
            var client = new IpcClient();
            await client.ConnectAsync(pipeName, nonce);
            client.Dispose();  // 连接中 Dispose 不应抛异常
            client.Dispose();  // 重复 Dispose 安全
        }
        finally
        {
            server.Stop();
        }
    }

    // ===== U5: 连接失败日志节流 =====

    /// <summary>U5:节流窗口内不应重复记录连接失败日志。</summary>
    [TestMethod]
    public void IsConnectErrorLogDue_WithinThrottleWindow_ReturnsFalse()
    {
        var last = DateTime.UtcNow.AddMinutes(-1);
        Assert.IsFalse(IpcClient.IsConnectErrorLogDue(last, DateTime.UtcNow),
            "距上次记录不足 5 分钟不应再次记日志");
    }

    /// <summary>U5:超过节流窗口后应允许再次记录。</summary>
    [TestMethod]
    public void IsConnectErrorLogDue_AfterThrottleWindow_ReturnsTrue()
    {
        var last = DateTime.UtcNow.AddMinutes(-6);
        Assert.IsTrue(IpcClient.IsConnectErrorLogDue(last, DateTime.UtcNow),
            "超过 5 分钟节流窗口应允许再次记录");
    }

    /// <summary>U5:首次失败(从未记录过)应允许记录。</summary>
    [TestMethod]
    public void IsConnectErrorLogDue_FirstFailure_ReturnsTrue()
    {
        Assert.IsTrue(IpcClient.IsConnectErrorLogDue(DateTime.MinValue, DateTime.UtcNow),
            "首次失败应记录日志");
    }

    // ===== 辅助方法 =====

    /// <summary>创建测试快照。</summary>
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

    // ===== Fake handler(与 IpcServerTests 相同语义,独立实现避免跨文件耦合) =====

    /// <summary>
    /// 假请求处理器,用于测试 IpcClient 的请求/响应封装。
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
            ServiceStartedAt = DateTime.UtcNow,
            MaxRequestPayloadBytes = IpcProtocol.MaxRequestPayloadBytes,
            MaxResponsePayloadBytes = IpcProtocol.MaxResponsePayloadBytes
        };

        public void RequestStop() { }
    }
}
