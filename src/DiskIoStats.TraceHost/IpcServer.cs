using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using Microsoft.Win32.SafeHandles;

namespace DiskIoStats.TraceHost;

/// <summary>
/// IPC 请求处理器接口(由 TraceHostEngine 实现,解耦 IpcServer 与引擎)。
/// </summary>
public interface IIpcRequestHandler
{
    /// <summary>获取采集状态(文档 §10.1 GetStatusAsync)。</summary>
    TraceHostStatus GetStatus();

    /// <summary>获取序列号大于 afterSequence 的快照(文档 §10.1 GetSnapshotsAsync)。</summary>
    IReadOnlyList<SnapshotRecord> GetSnapshots(long afterSequence);

    /// <summary>获取序列号大于 afterSequence 的 SMART 快照(文档 §10.1 GetSmartSnapshotsAsync)。</summary>
    IReadOnlyList<SmartSnapshotRecord> GetSmartSnapshots(long afterSequence);

    /// <summary>获取协议信息(文档 §10.1 GetProtocolInfoAsync)。</summary>
    ProtocolInfo GetProtocolInfo();

    /// <summary>
    /// 请求引擎优雅关闭(#1 修复)。
    /// IpcServer 完整写回 Stop 响应后调用，触发 TraceHostEngine 设置 ManualStop 退出信号。
    /// 实现应是非阻塞的；实际 IPC/ETW 清理由主循环退出后的 Dispose 完成。
    /// </summary>
    void RequestStop();
}

/// <summary>
/// IPC 服务端(ADR §六:方案 A 命名管道 + 显式 DACL + nonce 握手)。
///
/// 三层安全:
/// 1. ACL:管道 DACL Allow 当前用户 SID,并显式 Deny 远程登录(NETWORK SID),其他用户/远程无法连接
/// 2. 对端 PID 强绑定:配置 expectedParentPid 时,握手前校验连接方进程 PID,非期望父进程立即拒绝
/// 3. nonce + 协议校验:握手帧校验 nonce/版本/枚举/PID 数量/序列号/数值范围
///
/// 畸形/未授权请求仅关闭该连接,不终止 ETW 采集线程(文档 §10.4)。
/// </summary>
public sealed class IpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly string _nonce;
    private readonly IIpcRequestHandler _handler;
    private readonly int? _expectedParentPid;
    private readonly JsonSerializerOptions _jsonOptions;

    private NamedPipeServerStream? _serverStream;
    // D3 修复:跟踪活动连接,Stop 时立即关闭,避免空闲连接滞留到 60s IdleTimeout。
    private NamedPipeServerStream? _activeConnection;
    private readonly object _streamGate = new();
    private Thread? _listenThread;
    private volatile bool _running;
    private volatile bool _disposed;

    /// <summary>
    /// 测试 seam:解析连接到管道的客户端 PID。为 null 时走 Win32 GetNamedPipeClientProcessId。
    /// </summary>
    internal Func<NamedPipeServerStream, int?>? ClientPidResolverForTesting { get; set; }

    /// <summary>构造 IPC 服务端。</summary>
    /// <param name="pipeName">裸管道名,如 DiskIoStats-TraceHost-{WpfPid}-{随机 Guid}。</param>
    /// <param name="nonce">WPF 生成的 nonce(Guid 32 位十六进制),握手校验用。</param>
    /// <param name="handler">请求处理器(通常由 TraceHostEngine 实现)。</param>
    /// <param name="expectedParentPid">期望的对端父进程 PID(可选);提供时握手前强校验客户端进程 PID。</param>
    public IpcServer(string pipeName, string nonce, IIpcRequestHandler handler, int? expectedParentPid = null)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("管道名不能为空", nameof(pipeName));
        if (string.IsNullOrWhiteSpace(nonce))
            throw new ArgumentException("nonce 不能为空", nameof(nonce));
        ArgumentNullException.ThrowIfNull(handler);

        _pipeName = pipeName;
        _nonce = nonce;
        _handler = handler;
        _expectedParentPid = expectedParentPid;
        _jsonOptions = new JsonSerializerOptions
        {
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
        };
    }

    /// <summary>启动监听线程。重复调用安全(已运行则 no-op)。</summary>
    public void Start()
    {
        if (_disposed) throw new ObjectDisposedException(nameof(IpcServer));
        if (_running) return;

        // R-M5: 当前无持有管道实例时始终传 FirstPipeInstance,
        // 防止 Start() 与重建流之间的窗口被低权限进程抢先注册同名管道。
        _serverStream = CreateSecuredPipeStream(firstInstance: true);
        _running = true;

        _listenThread = new Thread(ListenLoop)
        {
            IsBackground = true,
            Name = "TraceHost-IpcListen"
        };
        _listenThread.Start();
    }

    /// <summary>停止监听并关闭管道。可重复调用。</summary>
    public void Stop()
    {
        if (!_running) return;
        _running = false;

        // D3 修复:同时关闭监听管道和活动连接,避免空闲连接滞留到 60s IdleTimeout。
        lock (_streamGate)
        {
            try { _serverStream?.Dispose(); } catch { }
            _serverStream = null;
            try { _activeConnection?.Dispose(); } catch { }
            _activeConnection = null;
        }

        // 中断监听线程
        try { _listenThread?.Interrupt(); } catch { }
        if (_listenThread?.IsAlive == true)
        {
            var joined = _listenThread.Join(TimeSpan.FromSeconds(2));
            // D3 修复:检查 Join 返回值,失败时记录诊断(不抛异常,避免 Stop 失败)
            if (!joined)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[IpcServer.Stop] 监听线程 Join 超时(2s),可能仍在处理连接。PipeName={_pipeName}");
            }
        }
        _listenThread = null;
    }

    /// <summary>当前是否正在运行。</summary>
    public bool IsRunning => _running;

    /// <summary>使用的管道名(诊断用)。</summary>
    public string PipeName => _pipeName;

    /// <summary>创建带显式 DACL 的命名管道服务端流。</summary>
    /// <remarks>
    /// DACL(ADR §六 + C-1 加固):
    /// - Allow 当前用户 SID:ReadWrite(同用户进程可连接,仍需对端 PID + nonce 校验)
    /// - Deny NETWORK SID:拒绝所有远程登录会话访问
    /// - firstInstance=true 时附带 PipeOptions.FirstPipeInstance(防低权限进程抢先注册同名管道)
    /// </remarks>
    private NamedPipeServerStream CreateSecuredPipeStream(bool firstInstance)
    {
        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法获取当前用户 SID");

        var security = new PipeSecurity();
        // Allow 当前用户 SID:ReadWrite(普通权限的同用户进程可连接)
        security.AddAccessRule(new PipeAccessRule(
            currentSid,
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        // C-1:显式拒绝远程登录会话(NETWORK SID)访问管道
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.NetworkSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Deny));

        var options = PipeOptions.Asynchronous;
        if (firstInstance)
        {
            options |= PipeOptions.FirstPipeInstance;
        }

        // NamedPipeServerStreamAcl.Create:显式 DACL(不使用默认安全描述符)
        // 文档 §10.4:"显式设置 DACL,不使用默认安全描述符"
        return NamedPipeServerStreamAcl.Create(
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            transmissionMode: PipeTransmissionMode.Byte,
            options: options,
            inBufferSize: 4096,
            outBufferSize: 65536,
            pipeSecurity: security);
    }

    /// <summary>
    /// 监听循环:等待连接 → 处理 → 复用同一管道实例继续等待。
    /// H-3 修复:
    /// - 优先用 <see cref="NamedPipeServerStream.Disconnect"/> 复用同一个单实例管道流,
    ///   消除每轮连接结束销毁重建的抢注窗口与句柄泄漏;
    /// - 仅 Disconnect 失败/流已损坏时 Dispose 并置 _serverStream = null,下一轮重试重建;
    /// - 流缺失且仍在运行时重建,而不是永久退出监听循环。
    /// </summary>
    private void ListenLoop()
    {
        while (_running && !_disposed)
        {
            NamedPipeServerStream? stream;
            lock (_streamGate)
            {
                if (_disposed || !_running) break;
                stream = _serverStream;
            }

            // H-3 修复:流缺失(Disconnect 失败被丢弃等)时重建并重试,不得直接退出循环。
            if (stream == null)
            {
                try
                {
                    // R-M5: 当前无持有实例(重建窗口),重新带上 FirstPipeInstance 防抢注。
                    stream = CreateSecuredPipeStream(firstInstance: true);
                }
                catch (Exception ex)
                {
                    System.Diagnostics.Trace.WriteLine(
                        $"[IpcServer.ListenLoop] 重建管道失败,1s 后重试: {ex.GetType().Name} (HResult=0x{ex.HResult:X})");
                    try { Thread.Sleep(1000); } catch (ThreadInterruptedException) { break; }
                    continue;
                }

                lock (_streamGate)
                {
                    // E5 修复:新流创建后在锁内检查 _running/_disposed 再发布,避免 Stop 后发布泄漏流。
                    if (_running && !_disposed)
                    {
                        _serverStream = stream;
                    }
                    else
                    {
                        // Stop 已完成,立即 Dispose 新创建的流
                        try { stream.Dispose(); } catch { }
                        break;
                    }
                }
            }

            try
            {
                // 等待连接(带超时,避免 Stop 时无限阻塞)
                // 注意:NamedPipeServerStream.WaitForConnection 不支持 CancellationToken,
                // 通过 Dispose _serverStream 来中断等待
                stream.WaitForConnection();
            }
            catch (ThreadInterruptedException)
            {
                break;
            }
            catch (ObjectDisposedException)
            {
                // Stop() 期间 Dispose
                break;
            }
            catch (IOException)
            {
                // 流已损坏:丢弃实例,下一轮重建
                DiscardStream(stream);
                // R-M2: 退避 500ms,防止持续 IOException 造成忙循环打满 CPU
                if (_running && !_disposed)
                {
                    try { Thread.Sleep(500); } catch (ThreadInterruptedException) { break; }
                }
                continue;
            }
            catch (Exception ex)
            {
                // 监听异常(如管道名冲突),不终止引擎
                System.Diagnostics.Trace.WriteLine(
                    $"[IpcServer.ListenLoop] WaitForConnection 异常: {ex.GetType().Name} (HResult=0x{ex.HResult:X})");
                DiscardStream(stream);
                try { Thread.Sleep(1000); } catch (ThreadInterruptedException) { break; }
                continue;
            }

            if (!_running || _disposed) break;

            // D3 修复:用锁跟踪活动连接,Stop 可同时关闭活动连接
            lock (_streamGate)
            {
                _activeConnection = stream;
            }

            // 处理连接(同步处理,单客户端模式)
            // ADR §六:WPF 是单客户端,不需要并发处理
            HandleConnection(stream);

            lock (_streamGate)
            {
                if (ReferenceEquals(_activeConnection, stream)) _activeConnection = null;
            }

            if (!_running || _disposed) break;

            // H-3 修复:客户端断开后复用同一管道实例;仅 Disconnect 失败时才丢弃重建。
            try
            {
                stream.Disconnect();
            }
            catch (Exception ex)
            {
                System.Diagnostics.Trace.WriteLine(
                    $"[IpcServer.ListenLoop] 管道 Disconnect 失败,丢弃实例: {ex.GetType().Name}");
                DiscardStream(stream);
            }
        }
    }

    /// <summary>丢弃并释放已损坏的管道实例(仅当它仍是当前持有实例时清空字段)。</summary>
    private void DiscardStream(NamedPipeServerStream stream)
    {
        lock (_streamGate)
        {
            if (ReferenceEquals(_serverStream, stream)) _serverStream = null;
            if (ReferenceEquals(_activeConnection, stream)) _activeConnection = null;
            try { stream.Dispose(); } catch { }
        }
    }

    /// <summary>
    /// 校验连接到管道的客户端进程 PID 是否等于期望父 PID。
    /// 查询失败或 PID 不匹配返回 false(连接应在握手前被拒绝关闭)。
    /// </summary>
    private bool IsExpectedClientProcess(NamedPipeServerStream connection)
    {
        if (!_expectedParentPid.HasValue) return true;

        int? clientPid;
        try
        {
            var resolver = ClientPidResolverForTesting;
            if (resolver != null)
            {
                clientPid = resolver(connection);
            }
            else
            {
                clientPid = GetNamedPipeClientProcessId(connection.SafePipeHandle, out var pid)
                    ? (int)pid
                    : null;
            }
        }
        catch
        {
            clientPid = null;
        }

        return clientPid.HasValue && clientPid.Value == _expectedParentPid.Value;
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeClientProcessId(SafePipeHandle pipe, out uint clientProcessId);

    /// <summary>处理单个客户端连接:握手 → 请求循环。</summary>
    /// <remarks>
    /// 超时契约(工作包 B P1-1:三阶段独立 CTS,常量名与真实行为一致):
    /// - 握手:HandshakeTimeoutMs(10s),握手完成即释放
    /// - 空闲等待:IdleTimeoutMs(60s),等待下一帧请求的最大时长
    /// - 响应写入:ResponseWriteTimeoutMs(10s),仅中止响应写入
    /// 注意:当前 HandleRequest 为同步内存操作,CTS 仅能中止响应写入,不能中止处理本身。
    /// 长连接可持续运行,仅当 60s 内无任何请求或客户端主动关闭时才断开。
    /// </remarks>
    private void HandleConnection(NamedPipeServerStream connection)
    {
        // C-1 加固:对端 PID 强绑定。配置了 expectedParentPid 时,在读取握手前校验连接方进程,
        // 非期望父进程(如其他同用户进程抢先连接)立即关闭连接,不进入握手。
        if (!IsExpectedClientProcess(connection))
        {
            System.Diagnostics.Trace.WriteLine(
                $"[IpcServer.HandleConnection] 拒绝非期望父进程的连接(期望 ParentPid={_expectedParentPid?.ToString() ?? "<null>"})");
            return;
        }

        // 注意:PipeOptions.Asynchronous 管道不支持 ReadTimeout/WriteTimeout(会抛 InvalidOperationException)
        // 超时通过 CancellationToken 控制

        try
        {
            // === 握手阶段:独立 CTS,握手完成即释放 ===
            using (var handshakeCts = new CancellationTokenSource(IpcProtocol.HandshakeTimeoutMs))
            {
                var handshakeResult = PerformHandshake(connection, handshakeCts.Token);
                if (!handshakeResult.Success)
                {
                    // 握手失败:已发送错误响应,直接关闭连接
                    return;
                }
            }

            // === 请求循环:区分"等待下一帧"与"响应写入"两个阶段 ===
            while (_running && connection.IsConnected)
            {
                // 阶段 1:空闲等待下一帧,使用 IdleTimeoutMs(60s)
                using var idleCts = new CancellationTokenSource(IpcProtocol.IdleTimeoutMs);

                var requestPayload = IpcFrame.ReadFrameAsync(
                    connection, IpcProtocol.MaxRequestPayloadBytes, idleCts.Token).GetAwaiter().GetResult();

                // 客户端正常关闭连接
                if (requestPayload == null) break;

                // 阶段 2:响应写入超时(10s)
                // 注意:CTS 仅能中止响应写入,HandleRequest 为同步内存操作不可取消
                using var requestCts = new CancellationTokenSource(IpcProtocol.ResponseWriteTimeoutMs);

                IpcResponse response;
                IpcRequest? request = null;
                try
                {
                    request = JsonSerializer.Deserialize<IpcRequest>(requestPayload, _jsonOptions);
                    if (request == null)
                    {
                        response = IpcResponse.ErrorResponse(IpcErrorCode.MalformedRequest, "请求反序列化为 null");
                    }
                    else if (!request.IsValid())
                    {
                        response = IpcResponse.ErrorResponse(IpcErrorCode.MalformedRequest, "请求字段无效");
                    }
                    else
                    {
                        response = HandleRequest(request);
                    }
                }
                catch (JsonException)
                {
                    response = IpcResponse.ErrorResponse(IpcErrorCode.MalformedRequest, "JSON 解析失败");
                }
                catch (IpcFrameException ex)
                {
                    response = IpcResponse.ErrorResponse(ex.ErrorCode, ex.Message);
                }

                // 发送响应(使用请求级 deadline)
                // WP8-7: 预序列化检测响应大小,超限返回小型错误响应而非裸断连接
                var responsePayload = JsonSerializer.SerializeToUtf8Bytes(response, _jsonOptions);
                if (responsePayload.Length > IpcProtocol.MaxResponsePayloadBytes
                    && response.Kind == IpcResponseKind.Snapshots
                    && response.Snapshots is { Count: > 0 } snapshots
                    && TrySerializeSnapshotsWithinLimit(snapshots) is { } shrunkPayload)
                {
                    // M-9: GetSnapshots 整批超限时自动缩小返回前缀批次(必要时裁剪 TopFiles),
                    // 客户端按最后一条 SequenceNumber 推进游标,下次自动拉取剩余批次,避免死锁丢数据。
                    responsePayload = shrunkPayload;
                }
                if (responsePayload.Length > IpcProtocol.MaxResponsePayloadBytes)
                {
                    // 响应超限:返回小型错误响应,不裸断连接
                    var errorResponse = IpcResponse.ErrorResponse(
                        IpcErrorCode.ResponseTooLarge,
                        $"响应 payload {responsePayload.Length} 字节超过上限 {IpcProtocol.MaxResponsePayloadBytes}");
                    var errorPayload = JsonSerializer.SerializeToUtf8Bytes(errorResponse, _jsonOptions);
                    IpcFrame.WriteFrameAsync(connection, errorPayload, IpcProtocol.MaxResponsePayloadBytes, requestCts.Token)
                        .GetAwaiter().GetResult();
                }
                else
                {
                    IpcFrame.WriteFrameAsync(connection, responsePayload, IpcProtocol.MaxResponsePayloadBytes, requestCts.Token)
                        .GetAwaiter().GetResult();
                }

                // Stop 是“请求已接受”响应；必须先完整写回，再通知宿主退出，
                // 否则主线程可能先 Dispose IpcServer 并关闭当前管道，导致客户端收不到确认。
                if (request?.Kind == IpcRequestKind.Stop && response.Kind == IpcResponseKind.Stop)
                {
                    _handler.RequestStop();
                }
            }
        }
        catch (IpcFrameException)
        {
            // 帧错误:直接关闭连接(已在读取时记录)
        }
        catch (OperationCanceledException)
        {
            // 超时(空闲 60s 或请求处理 10s):关闭连接
        }
        catch (IOException)
        {
            // 管道异常(客户端中断):关闭连接
        }
        catch
        {
            // 其他异常:不终止引擎,仅关闭连接(文档 §10.4)
        }
    }

    /// <summary>执行握手:读取 HandshakeRequest,校验 nonce 和版本。</summary>
    private (bool Success, IpcErrorCode? ErrorCode) PerformHandshake(
        NamedPipeServerStream connection, CancellationToken ct)
    {
        HandshakeRequest? handshake;
        try
        {
            handshake = IpcFrame.ReadJsonFrameAsync<HandshakeRequest>(
                connection, IpcProtocol.MaxRequestPayloadBytes, _jsonOptions, ct).GetAwaiter().GetResult();
        }
        catch (IpcFrameException ex)
        {
            // 帧格式错误,尝试返回错误响应(透传握手超时 ct)
            TrySendHandshakeResponse(connection, new HandshakeResponse(false, null, ex.ErrorCode), ct);
            return (false, ex.ErrorCode);
        }
        catch
        {
            return (false, IpcErrorCode.MalformedRequest);
        }

        if (handshake == null)
        {
            // 客户端未发送握手就关闭
            return (false, IpcErrorCode.MalformedRequest);
        }

        // 校验 nonce(ADR §六:第二层安全)
        if (!string.Equals(handshake.Nonce, _nonce, StringComparison.Ordinal))
        {
            TrySendHandshakeResponse(connection, new HandshakeResponse(false, null, IpcErrorCode.Unauthorized), ct);
            return (false, IpcErrorCode.Unauthorized);
        }

        // 校验协议版本(ADR §六:第三层安全)
        if (handshake.ProtocolVersion != IpcProtocol.Version)
        {
            TrySendHandshakeResponse(connection,
                new HandshakeResponse(false, null, IpcErrorCode.VersionMismatch), ct);
            return (false, IpcErrorCode.VersionMismatch);
        }

        // 握手成功:返回 ProtocolInfo
        var protocolInfo = _handler.GetProtocolInfo();
        TrySendHandshakeResponse(connection, new HandshakeResponse(true, protocolInfo), ct);
        return (true, null);
    }

    /// <summary>尝试发送握手响应(失败/超时取消则忽略,连接将被关闭)。</summary>
    private void TrySendHandshakeResponse(
        NamedPipeServerStream connection, HandshakeResponse response, CancellationToken ct)
    {
        try
        {
            // H-3 修复:透传握手阶段 ct,禁止硬编码 CancellationToken.None 导致响应写入无超时
            IpcFrame.WriteJsonFrameAsync(
                connection, response, IpcProtocol.MaxResponsePayloadBytes, _jsonOptions, ct)
                .GetAwaiter().GetResult();
        }
        catch
        {
            // 发送失败/超时取消:忽略,连接将被关闭
        }
    }

    /// <summary>单条快照仍超限时,依次尝试的每样本 TopFiles 保留上限(最后一个 0 表示置空)。</summary>
    private static readonly int[] SingleSnapshotTopFileLimits = { 8, 2, 0 };

    /// <summary>
    /// M-9: 为超限的 GetSnapshots 响应生成不超限的序列化 payload。
    /// 1. 整批超限时二分查找可容纳的最大前缀条数,保持序列号连续;
    /// 2. 单条仍超限时复制该快照并依次裁短/置空各样本 TopFiles 后重试;
    /// 3. 仍超限返回 null,由调用方按原逻辑返回 ResponseTooLarge。
    /// </summary>
    private byte[]? TrySerializeSnapshotsWithinLimit(IReadOnlyList<SnapshotRecord> snapshots)
    {
        const int maxBytes = IpcProtocol.MaxResponsePayloadBytes;
        var count = snapshots.Count;

        // 二分查找可容纳的最大前缀条数(1..count-1);数组元素只增不减,响应大小随条数单调递增
        var low = 1;
        var high = count - 1;
        byte[]? best = null;
        while (low <= high)
        {
            var mid = low + (high - low) / 2;
            var prefix = new List<SnapshotRecord>(mid);
            for (var i = 0; i < mid; i++)
            {
                prefix.Add(snapshots[i]);
            }

            var payload = SerializeSnapshots(prefix);
            if (payload.Length <= maxBytes)
            {
                best = payload;
                low = mid + 1;
            }
            else
            {
                high = mid - 1;
            }
        }

        if (best is not null)
        {
            return best;
        }

        // 即使仅剩 1 条仍超限:裁剪 TopFiles 后重试
        var single = snapshots[0];
        foreach (var limit in SingleSnapshotTopFileLimits)
        {
            var trimmed = TrimSnapshotTopFiles(single, limit);
            var payload = SerializeSnapshots(new[] { trimmed });
            if (payload.Length <= maxBytes)
            {
                return payload;
            }
        }

        return null;
    }

    private byte[] SerializeSnapshots(IReadOnlyList<SnapshotRecord> snapshots)
        => JsonSerializer.SerializeToUtf8Bytes(
            new IpcResponse(IpcResponseKind.Snapshots, Snapshots: snapshots),
            _jsonOptions);

    /// <summary>复制快照并将各样本 TopFiles 截断到最多 maxFilesPerSample 条(0 = 置空)。</summary>
    private static SnapshotRecord TrimSnapshotTopFiles(SnapshotRecord snapshot, int maxFilesPerSample)
    {
        var samples = new List<ProcessDiskIoSample>(snapshot.Samples.Count);
        foreach (var sample in snapshot.Samples)
        {
            IReadOnlyList<FileIoStat> topFiles;
            if (maxFilesPerSample <= 0 || sample.TopFiles is null || sample.TopFiles.Count == 0)
            {
                topFiles = ProcessDiskIoSample.EmptyTopFiles;
            }
            else if (sample.TopFiles.Count <= maxFilesPerSample)
            {
                topFiles = sample.TopFiles;
            }
            else
            {
                var truncated = new List<FileIoStat>(maxFilesPerSample);
                for (var i = 0; i < maxFilesPerSample; i++)
                {
                    truncated.Add(sample.TopFiles[i]);
                }
                topFiles = truncated;
            }

            samples.Add(sample with { TopFiles = topFiles });
        }

        return snapshot with { Samples = samples };
    }

    /// <summary>处理请求,返回响应。</summary>
    private IpcResponse HandleRequest(IpcRequest request)
    {
        try
        {
            return request.Kind switch
            {
                IpcRequestKind.GetStatus =>
                    new IpcResponse(IpcResponseKind.Status, Status: _handler.GetStatus()),

                IpcRequestKind.GetSnapshots =>
                    new IpcResponse(IpcResponseKind.Snapshots, Snapshots: _handler.GetSnapshots(request.AfterSequence)),

                IpcRequestKind.GetSmartSnapshots =>
                    new IpcResponse(IpcResponseKind.SmartSnapshots, SmartSnapshots: _handler.GetSmartSnapshots(request.AfterSequence)),

                IpcRequestKind.GetProtocolInfo =>
                    new IpcResponse(IpcResponseKind.ProtocolInfo, ProtocolInfo: _handler.GetProtocolInfo()),

                IpcRequestKind.GetCoverage =>
                    // WP-F 占位:GetCoverage 预留,当前返回空状态
                    new IpcResponse(IpcResponseKind.Coverage),

                IpcRequestKind.Stop =>
                    new IpcResponse(IpcResponseKind.Stop),

                _ => IpcResponse.ErrorResponse(IpcErrorCode.InvalidRequestKind, $"未知请求类型: {request.Kind}")
            };
        }
        catch (Exception ex)
        {
            // WP3/BH-008:不把 raw ex.Message 回传客户端(可能含路径/管道名等);完整异常仅留服务端日志通道。
            return IpcResponse.ErrorResponse(
                IpcErrorCode.Unknown,
                $"内部错误 ({ex.GetType().Name}, HResult=0x{ex.HResult:X})");
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Stop();
    }
}
