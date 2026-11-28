using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;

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
/// 1. ACL:管道 DACL 仅 Allow 当前用户 SID,其他用户无法连接
/// 2. nonce:握手帧校验 nonce,不匹配则关闭连接
/// 3. 协议校验:版本/枚举/PID 数量/序列号/数值范围
///
/// 畸形/未授权请求仅关闭该连接,不终止 ETW 采集线程(文档 §10.4)。
/// </summary>
public sealed class IpcServer : IDisposable
{
    private readonly string _pipeName;
    private readonly string _nonce;
    private readonly IIpcRequestHandler _handler;
    private readonly JsonSerializerOptions _jsonOptions;

    private NamedPipeServerStream? _serverStream;
    // D3 修复:跟踪活动连接,Stop 时立即关闭,避免空闲连接滞留到 60s IdleTimeout。
    private NamedPipeServerStream? _activeConnection;
    private readonly object _streamGate = new();
    private Thread? _listenThread;
    private volatile bool _running;
    private volatile bool _disposed;

    /// <summary>构造 IPC 服务端。</summary>
    /// <param name="pipeName">完整管道名,如 \\.\pipe\DiskIoStats-TraceHost-{WpfPid}-{nonce}。</param>
    /// <param name="nonce">WPF 生成的 nonce(Guid 32 位十六进制),握手校验用。</param>
    /// <param name="handler">请求处理器(通常由 TraceHostEngine 实现)。</param>
    public IpcServer(string pipeName, string nonce, IIpcRequestHandler handler)
    {
        if (string.IsNullOrWhiteSpace(pipeName))
            throw new ArgumentException("管道名不能为空", nameof(pipeName));
        if (string.IsNullOrWhiteSpace(nonce))
            throw new ArgumentException("nonce 不能为空", nameof(nonce));
        ArgumentNullException.ThrowIfNull(handler);

        _pipeName = pipeName;
        _nonce = nonce;
        _handler = handler;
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

        _serverStream = CreateSecuredPipeStream();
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
    /// DACL(ADR §六):
    /// - Allow 当前用户 SID:ReadWrite(同用户进程可连接,但仍需 nonce 校验)
    /// - 不添加其他 ACE(默认拒绝远程 + 其他用户)
    /// </remarks>
    private NamedPipeServerStream CreateSecuredPipeStream()
    {
        var currentSid = WindowsIdentity.GetCurrent().User
            ?? throw new InvalidOperationException("无法获取当前用户 SID");

        var security = new PipeSecurity();
        // Allow 当前用户 SID:ReadWrite(普通权限的同用户进程可连接)
        security.AddAccessRule(new PipeAccessRule(
            currentSid,
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));

        // NamedPipeServerStreamAcl.Create:显式 DACL(不使用默认安全描述符)
        // 文档 §10.4:"显式设置 DACL,不使用默认安全描述符"
        return NamedPipeServerStreamAcl.Create(
            pipeName: _pipeName,
            direction: PipeDirection.InOut,
            maxNumberOfServerInstances: 1,
            transmissionMode: PipeTransmissionMode.Byte,
            options: PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 65536,
            pipeSecurity: security);
    }

    /// <summary>监听循环:等待连接 → 处理 → 继续等待。</summary>
    private void ListenLoop()
    {
        while (_running && !_disposed)
        {
            NamedPipeServerStream? connection = null;
            try
            {
                if (_serverStream == null) break;

                // 等待连接(带超时,避免 Stop 时无限阻塞)
                // 注意:NamedPipeServerStream.WaitForConnection 不支持 CancellationToken,
                // 通过 Dispose _serverStream 来中断等待
                _serverStream.WaitForConnection();

                // D3 修复:用锁保护流转移,Stop 可同时关闭活动连接
                lock (_streamGate)
                {
                    connection = _serverStream;
                    _serverStream = null;  // 当前连接正在处理
                    _activeConnection = connection;  // 跟踪活动连接供 Stop 关闭
                }

                if (!_running) break;

                // 处理连接(同步处理,单客户端模式)
                // ADR §六:WPF 是单客户端,不需要并发处理
                HandleConnection(connection);

                // 连接结束后,创建新管道继续监听
                lock (_streamGate)
                {
                    try { connection.Dispose(); } catch { }
                    connection = null;
                    _activeConnection = null;
                }

                // E5 修复:新流创建后在锁内检查 _running/_disposed 再发布,避免 Stop 后发布泄漏流。
                if (_running && !_disposed)
                {
                    var nextStream = CreateSecuredPipeStream();
                    lock (_streamGate)
                    {
                        if (_running && !_disposed)
                        {
                            _serverStream = nextStream;
                        }
                        else
                        {
                            // Stop 已完成,立即 Dispose 新创建的流
                            try { nextStream.Dispose(); } catch { }
                        }
                    }
                }
            }
            catch (ThreadInterruptedException)
            {
                // Stop() 中断
                break;
            }
            catch (ObjectDisposedException)
            {
                // Stop() 期间 Dispose
                break;
            }
            catch
            {
                // 监听异常(如管道名冲突),不终止引擎
                // 短暂等待避免忙循环
                try { Thread.Sleep(1000); } catch { break; }
            }
            finally
            {
                try { connection?.Dispose(); } catch { }
            }
        }
    }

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
            // 帧格式错误,尝试返回错误响应
            TrySendHandshakeResponse(connection, new HandshakeResponse(false, null, ex.ErrorCode));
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
            TrySendHandshakeResponse(connection, new HandshakeResponse(false, null, IpcErrorCode.Unauthorized));
            return (false, IpcErrorCode.Unauthorized);
        }

        // 校验协议版本(ADR §六:第三层安全)
        if (handshake.ProtocolVersion != IpcProtocol.Version)
        {
            TrySendHandshakeResponse(connection,
                new HandshakeResponse(false, null, IpcErrorCode.VersionMismatch));
            return (false, IpcErrorCode.VersionMismatch);
        }

        // 握手成功:返回 ProtocolInfo
        var protocolInfo = _handler.GetProtocolInfo();
        TrySendHandshakeResponse(connection, new HandshakeResponse(true, protocolInfo));
        return (true, null);
    }

    /// <summary>尝试发送握手响应(失败则忽略,连接将被关闭)。</summary>
    private void TrySendHandshakeResponse(NamedPipeServerStream connection, HandshakeResponse response)
    {
        try
        {
            IpcFrame.WriteJsonFrameAsync(
                connection, response, IpcProtocol.MaxResponsePayloadBytes, _jsonOptions, CancellationToken.None)
                .GetAwaiter().GetResult();
        }
        catch
        {
            // 发送失败:忽略,连接将被关闭
        }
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
