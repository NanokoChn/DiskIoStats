using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Text.Json;
using DiskIoStats.Attribution.Contracts;
using DiskIoStats.Helpers;
using DiskIoStats.Localization;
using Microsoft.Win32.SafeHandles;

namespace DiskIoStats.Ipc;

/// <summary>
/// IPC 客户端(WP-G:WPF 端连接 TraceHost 的命名管道)。
///
/// 职责:
/// 1. 连接 TraceHost 的命名管道(NamedPipeClientStream)
/// 2. 执行 nonce 握手(ADR §六:第二层安全)
/// 3. 发送请求/接收响应(GetStatus/GetSnapshots/GetProtocolInfo)
/// 4. 超时控制(单请求总超时 10s,连接超时 5s)
/// 5. 连接断开检测 + 清理
///
/// 线程安全:单连接,不支持并发请求。WPF 采样 tick 在 UI 线程调用,无并发问题。
/// 失败处理:连接/握手/请求失败时返回 null 或空集合,由 MainViewModel 显示故障提示。
/// </summary>
public sealed class IpcClient : IIpcClient
{
    private readonly JsonSerializerOptions _jsonOptions = new()
    {
        PropertyNameCaseInsensitive = true,
        DefaultIgnoreCondition = System.Text.Json.Serialization.JsonIgnoreCondition.WhenWritingNull
    };

    private NamedPipeClientStream? _stream;
    private bool _disposed;

    // U5:连接失败日志节流。UAC 拒绝/归因未启用时,连接失败是预期降级而非异常,
    // 每次重试都写 error.log 会刷屏(实测 8 天产生 20 条 ConnectAsync 超时噪音,
    // 掩盖真实错误)。同一窗口内仅记录首次,后续失败只更新 LastError 供 UI 显示。
    private DateTime _lastConnectErrorLogUtc = DateTime.MinValue;

    /// <summary>U5:连接失败日志节流窗口(5 分钟)。</summary>
    internal static readonly TimeSpan ConnectErrorLogThrottle = TimeSpan.FromMinutes(5);

    /// <summary>U5:是否应记录连接失败日志(距上次记录已超过节流窗口)。纯函数,便于单测。</summary>
    internal static bool IsConnectErrorLogDue(DateTime lastLoggedUtc, DateTime nowUtc)
        => nowUtc - lastLoggedUtc >= ConnectErrorLogThrottle;

    /// <summary>U5:节流记录连接失败日志——窗口内只记首次,避免降级场景刷屏 error.log。</summary>
    private void LogConnectErrorThrottled(Exception ex)
    {
        var nowUtc = DateTime.UtcNow;
        if (IsConnectErrorLogDue(_lastConnectErrorLogUtc, nowUtc))
        {
            _lastConnectErrorLogUtc = nowUtc;
            ErrorLogger.Log(ex, "IpcClient.ConnectAsync");
        }
    }

    /// <summary>Stop 请求超时(3s):关闭路径需快速判定,不等满响应写入周期。</summary>
    internal const int StopRequestTimeoutMs = 3000;

    /// <summary>普通请求(GetStatus/GetSnapshots/GetProtocolInfo)默认超时(10s),语义为客户端请求超时。</summary>
    internal const int DefaultRequestTimeoutMs = 10000;

    /// <summary>当前是否已连接且握手成功。</summary>
    public bool IsConnected => _stream?.IsConnected == true;

    /// <summary>最后一次握手返回的协议信息(诊断用)。</summary>
    public ProtocolInfo? ProtocolInfo { get; private set; }

    /// <summary>
    /// 期望的 TraceHost 服务端 PID(可选)。设置后 ConnectAsync 在连接成功、执行握手前校验
    /// 管道服务端进程 PID;调用失败或不匹配时立即清理连接并返回 false(防止同用户其他进程伪装管道)。
    /// 不放入 IIpcClient 接口,避免破坏测试 mock。
    /// </summary>
    public int? ExpectedServerPid { get; set; }

    /// <summary>最后一次错误信息(诊断用,供 UI 显示故障原因)。
    /// WP3:不含原始 ex.Message(不安全且可能含路径/管道名),仅含异常类型名和 HResult。
    /// 完整异常写本地 ErrorLogger,不暴露给 UI。</summary>
    public string? LastError { get; set; }

    /// <summary>
    /// 连接 TraceHost 管道并执行握手。
    /// </summary>
    /// <param name="pipeName">管道名(如 \\.\pipe\DiskIoStats-TraceHost-{pid}-{nonce})。</param>
    /// <param name="nonce">WPF 生成的 nonce,与服务端校验。</param>
    /// <param name="timeoutMs">连接 + 握手总超时(默认 5s)。</param>
    /// <returns>true=握手成功;false=连接/握手失败(见 <see cref="LastError"/>)。</returns>
    public async Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs)
    {
        if (_disposed) throw new ObjectDisposedException(nameof(IpcClient));

        LastError = null;

        try
        {
            // 断开旧连接
            Disconnect();

            // 连接管道
            // C-1:CurrentUserOnly 仅允许连接当前用户创建的管道实例
            _stream = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut,
                PipeOptions.Asynchronous | PipeOptions.CurrentUserOnly);
            await _stream.ConnectAsync(timeoutMs);

            if (!_stream.IsConnected)
            {
                LastError = L.Get("Ipc.Error.PipeConnectFailed");
                _stream.Dispose();
                _stream = null;
                return false;
            }

            // C-1:握手前校验服务端进程 PID,防止同用户其他进程伪装 TraceHost 管道
            if (ExpectedServerPid.HasValue && !IsExpectedServerProcess(_stream))
            {
                // LastError 不包含原始路径/管道名,仅错误码标记
                LastError = L.Format("Ipc.Error.HandshakeFailed", "ServerPidMismatch");
                CleanupStream();
                return false;
            }

            // 执行握手
            return await PerformHandshakeAsync(nonce);
        }
        catch (TimeoutException ex)
        {
            // U5:UAC 拒绝/归因未启用时连接超时是预期降级,节流日志避免刷屏
            LogConnectErrorThrottled(ex);
            LastError = L.Format("Ipc.Error.ConnectTimeout", timeoutMs);
            CleanupStream();
            return false;
        }
        catch (IOException ex)
        {
            LogConnectErrorThrottled(ex);
            LastError = IpcClientErrors.ConnectIoFailed(ex);
            CleanupStream();
            return false;
        }
        catch (Exception ex)
        {
            LogConnectErrorThrottled(ex);
            LastError = IpcClientErrors.ConnectFailed(ex);
            CleanupStream();
            return false;
        }
    }

    /// <summary>
    /// 校验管道服务端进程 PID 是否等于 <see cref="ExpectedServerPid"/>。
    /// 查询失败或 PID 不匹配返回 false(调用方按拒绝处理)。
    /// </summary>
    private bool IsExpectedServerProcess(NamedPipeClientStream stream)
    {
        try
        {
            if (!GetNamedPipeServerProcessId(stream.SafePipeHandle, out var serverPid))
            {
                return false;
            }
            return serverPid == (uint)ExpectedServerPid!.Value;
        }
        catch
        {
            return false;
        }
    }

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetNamedPipeServerProcessId(SafePipeHandle pipe, out uint serverProcessId);

    /// <summary>执行 nonce 握手。</summary>
    private async Task<bool> PerformHandshakeAsync(string nonce)
    {
        if (_stream == null) return false;

        try
        {
            using var cts = new CancellationTokenSource(IpcProtocol.HandshakeTimeoutMs);

            // 发送握手请求
            var handshake = new HandshakeRequest(IpcProtocol.Version, nonce);
            await IpcFrame.WriteJsonFrameAsync(_stream, handshake,
                IpcProtocol.MaxRequestPayloadBytes, _jsonOptions, cts.Token);

            // 读取握手响应
            var response = await IpcFrame.ReadJsonFrameAsync<HandshakeResponse>(_stream,
                IpcProtocol.MaxResponsePayloadBytes, _jsonOptions, cts.Token);

            if (response == null)
            {
                LastError = L.Get("Ipc.Error.HostClosedHandshake");
                CleanupStream();
                return false;
            }

            if (!response!.OK)
            {
                LastError = L.Format("Ipc.Error.HandshakeFailed", response.ErrorCode);
                CleanupStream();
                return false;
            }

            ProtocolInfo = response.ProtocolInfo;
            return true;
        }
        catch (IpcFrameException ex)
        {
            ErrorLogger.Log(ex, "IpcClient.PerformHandshakeAsync");
            LastError = IpcClientErrors.HandshakeFrameError(ex);
            CleanupStream();
            return false;
        }
        catch (IOException ex)
        {
            ErrorLogger.Log(ex, "IpcClient.PerformHandshakeAsync");
            LastError = IpcClientErrors.HandshakeIoFailed(ex);
            CleanupStream();
            return false;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "IpcClient.PerformHandshakeAsync");
            LastError = IpcClientErrors.HandshakeFailed(ex);
            CleanupStream();
            return false;
        }
    }

    /// <summary>
    /// 发送请求并接收响应(内部方法)。
    /// 失败时返回 null 并设置 LastError。
    /// ct 外部取消时中止底层 I/O 并重新抛出 OperationCanceledException(调用方按取消处理);
    /// 内部超时仍按原语义设置 LastError 返回 null。
    /// </summary>
    private async Task<IpcResponse?> SendRequestAsync(IpcRequest request, int? timeoutMs = null, CancellationToken ct = default)
    {
        if (_stream == null || !_stream.IsConnected)
        {
            LastError = L.Get("Ipc.Error.NotConnected");
            return null;
        }

        try
        {
            var effectiveTimeout = timeoutMs ?? DefaultRequestTimeoutMs;
            // P0-2:外部取消令牌与内部超时链接——取消真正中止底层请求,闸门释放时管道空闲,
            // 消除"外层 WaitAsync 取消后底层请求继续占用管道"的交叉读写窗口。
            using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
            cts.CancelAfter(effectiveTimeout);

            // 发送请求
            await IpcFrame.WriteJsonFrameAsync(_stream, request,
                IpcProtocol.MaxRequestPayloadBytes, _jsonOptions, cts.Token);

            // 读取响应
            var response = await IpcFrame.ReadJsonFrameAsync<IpcResponse>(_stream,
                IpcProtocol.MaxResponsePayloadBytes, _jsonOptions, cts.Token);

            if (response == null)
            {
                // TraceHost 关闭连接
                LastError = L.Get("Ipc.Error.HostClosed");
                CleanupStream();
                return null;
            }

            // 检查错误响应
            if (response!.Kind == IpcResponseKind.Error && response.Error != null)
            {
                LastError = IpcClientErrors.TraceHostError(response.Error.Code, response.Error.Message);
                return response;
            }

            LastError = null;
            return response;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // 外部取消:中止底层请求并向上传播(不设 LastError,调用方按取消路径处理)
            CleanupStream();
            throw;
        }
        catch (IpcFrameException ex)
        {
            ErrorLogger.Log(ex, "IpcClient.SendRequestAsync");
            LastError = IpcClientErrors.FrameError(ex);
            CleanupStream();
            return null;
        }
        catch (IOException ex)
        {
            ErrorLogger.Log(ex, "IpcClient.SendRequestAsync");
            LastError = IpcClientErrors.RequestIoFailed(ex);
            CleanupStream();
            return null;
        }
        catch (Exception ex)
        {
            ErrorLogger.Log(ex, "IpcClient.SendRequestAsync");
            LastError = IpcClientErrors.RequestFailed(ex);
            CleanupStream();
            return null;
        }
    }

    /// <summary>获取采集状态(文档 §10.1 GetStatusAsync)。</summary>
    /// <returns>状态;失败返回 null(见 <see cref="LastError"/>)。</returns>
    public async Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default)
    {
        var response = await SendRequestAsync(new IpcRequest(IpcRequestKind.GetStatus), ct: ct);
        return response?.Status;
    }

    /// <summary>获取序列号大于 afterSequence 的快照(文档 §10.1 GetSnapshotsAsync)。</summary>
    /// <returns>快照列表;失败返回空列表(见 <see cref="LastError"/>)。</returns>
    public async Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default)
    {
        var response = await SendRequestAsync(
            new IpcRequest(IpcRequestKind.GetSnapshots, AfterSequence: afterSequence), ct: ct);
        return response?.Snapshots ?? Array.Empty<SnapshotRecord>();
    }

    /// <summary>获取序列号大于 afterSequence 的 SMART 快照(文档 §10.1 GetSmartSnapshotsAsync)。</summary>
    /// <returns>SMART 快照列表;失败返回空列表(见 <see cref="LastError"/>)。</returns>
    public async Task<IReadOnlyList<SmartSnapshotRecord>> GetSmartSnapshotsAsync(long afterSequence, CancellationToken ct = default)
    {
        var response = await SendRequestAsync(
            new IpcRequest(IpcRequestKind.GetSmartSnapshots, AfterSequence: afterSequence), ct: ct);
        return response?.SmartSnapshots ?? Array.Empty<SmartSnapshotRecord>();
    }

    /// <summary>获取协议信息(文档 §10.1 GetProtocolInfoAsync)。</summary>
    /// <returns>协议信息;失败返回 null(见 <see cref="LastError"/>)。</returns>
    public async Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default)
    {
        var response = await SendRequestAsync(new IpcRequest(IpcRequestKind.GetProtocolInfo), ct: ct);
        return response?.ProtocolInfo;
    }

    /// <summary>请求 TraceHost 在响应写回后优雅退出。使用独立 Stop 超时(3s),不绑定采样周期。</summary>
    public async Task<bool> StopAsync(CancellationToken ct = default)
    {
        var response = await SendRequestAsync(new IpcRequest(IpcRequestKind.Stop), timeoutMs: StopRequestTimeoutMs, ct: ct);
        return response?.Kind == IpcResponseKind.Stop;
    }

    /// <summary>断开当前连接。</summary>
    public void Disconnect()
    {
        CleanupStream();
        ProtocolInfo = null;
    }

    private void CleanupStream()
    {
        try { _stream?.Dispose(); } catch { }
        _stream = null;
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        Disconnect();
    }
}

/// <summary>
/// WP3:IpcClient 安全 LastError 格式化。
/// 不把原始 ex.Message 暴露给 UI 的 LastError(Message 可能含管道名、nonce、测试路径等敏感信息)。
/// 沿用服务端的异常类型 + HResult 安全格式;完整异常仅写本地错误日志。
/// </summary>
internal static class IpcClientErrors
{
    public static string ConnectIoFailed(IOException ex)
        => L.Format("Ipc.Error.ConnectIo", ex.GetType().Name, FormatHResult(ex));

    public static string ConnectFailed(Exception ex)
        => L.Format("Ipc.Error.Connect", ex.GetType().Name, FormatHResult(ex));

    public static string HandshakeFrameError(IpcFrameException ex)
        => L.Format("Ipc.Error.HandshakeFrame", ex.GetType().Name, FormatHResult(ex));

    public static string HandshakeIoFailed(IOException ex)
        => L.Format("Ipc.Error.HandshakeIo", ex.GetType().Name, FormatHResult(ex));

    public static string HandshakeFailed(Exception ex)
        => L.Format("Ipc.Error.Handshake", ex.GetType().Name, FormatHResult(ex));

    public static string FrameError(IpcFrameException ex)
        => L.Format("Ipc.Error.Frame", ex.GetType().Name, FormatHResult(ex));

    public static string RequestIoFailed(IOException ex)
        => L.Format("Ipc.Error.RequestIo", ex.GetType().Name, FormatHResult(ex));

    public static string RequestFailed(Exception ex)
        => L.Format("Ipc.Error.Request", ex.GetType().Name, FormatHResult(ex));

    /// <summary>
    /// TraceHost 返回的错误响应:仅暴露错误码与按错误码本地化的说明。
    /// i18n(Task 5B):服务端消息是 TraceHost 侧文案,不随界面语言切换,
    /// 因此 UI 只显示错误码名称 + 本地化说明(服务端消息保留在协议里,不再拼进 LastError)。
    /// </summary>
    public static string TraceHostError(IpcErrorCode code, string traceHostMessage)
        => L.Format("Ipc.Error.TraceHost", code, DescribeCode(code));

    private static string FormatHResult(Exception ex) => $"0x{ex.HResult:X}";

    /// <summary>错误码 -> 本地化说明(未知码回退到通用未知错误)。</summary>
    private static string DescribeCode(IpcErrorCode code) => code switch
    {
        IpcErrorCode.Unauthorized => L.Get("Ipc.ErrorCode.Unauthorized"),
        IpcErrorCode.VersionMismatch => L.Get("Ipc.ErrorCode.VersionMismatch"),
        IpcErrorCode.MalformedRequest => L.Get("Ipc.ErrorCode.MalformedRequest"),
        IpcErrorCode.InvalidRequestKind => L.Get("Ipc.ErrorCode.InvalidRequestKind"),
        IpcErrorCode.RequestTooLarge => L.Get("Ipc.ErrorCode.RequestTooLarge"),
        IpcErrorCode.ResponseTooLarge => L.Get("Ipc.ErrorCode.ResponseTooLarge"),
        _ => L.Get("Ipc.ErrorCode.Unknown")
    };
}
