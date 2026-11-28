using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Ipc;

/// <summary>
/// IPC 客户端抽象(测试 seam,供 MainViewModel 注入测试实现)。
///
/// 仅暴露 MainViewModel 实际使用的成员,保持最小接口面。
/// 生产实现 <see cref="IpcClient"/> 基于命名管道;测试实现可模拟失败/成功场景。
///
/// 设计动机(#9 修复):
/// 原实现 <c>_ipcClient</c> 为具体 <see cref="IpcClient"/> 且 <c>sealed</c>,
/// 无法在测试中模拟"快照请求失败但状态请求成功"的竞态。
/// 引入接口使 MainViewModel 可注入测试替身,不改变生产 IPC 行为。
/// </summary>
public interface IIpcClient : IDisposable
{
    /// <summary>当前是否已连接且握手成功。</summary>
    bool IsConnected { get; }

    /// <summary>最后一次握手返回的协议信息(诊断用)。</summary>
    ProtocolInfo? ProtocolInfo { get; }

    /// <summary>最后一次错误信息(诊断用,供 UI 显示故障原因)。</summary>
    string? LastError { get; set; }

    /// <summary>连接 TraceHost 管道并执行握手。</summary>
    Task<bool> ConnectAsync(string pipeName, string nonce, int timeoutMs = IpcProtocol.ConnectTimeoutMs);

    /// <summary>获取采集状态;失败返回 null(见 <see cref="LastError"/>)。ct 取消时中止底层请求。</summary>
    Task<TraceHostStatus?> GetStatusAsync(CancellationToken ct = default);

    /// <summary>获取序列号大于 afterSequence 的快照列表;失败返回空列表(见 <see cref="LastError"/>)。ct 取消时中止底层请求。</summary>
    Task<IReadOnlyList<SnapshotRecord>> GetSnapshotsAsync(long afterSequence, CancellationToken ct = default);

    /// <summary>获取序列号大于 afterSequence 的 SMART 快照列表;失败返回空列表(见 <see cref="LastError"/>)。ct 取消时中止底层请求。</summary>
    Task<IReadOnlyList<SmartSnapshotRecord>> GetSmartSnapshotsAsync(long afterSequence, CancellationToken ct = default);

    /// <summary>获取协议信息;失败返回 null(见 <see cref="LastError"/>)。ct 取消时中止底层请求。</summary>
    Task<ProtocolInfo?> GetProtocolInfoAsync(CancellationToken ct = default);

    /// <summary>请求 TraceHost 在响应写回后优雅退出。ct 取消时中止底层请求。</summary>
    Task<bool> StopAsync(CancellationToken ct = default);

    /// <summary>断开当前连接。</summary>
    void Disconnect();
}
