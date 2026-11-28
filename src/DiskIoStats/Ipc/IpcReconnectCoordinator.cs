using System;

namespace DiskIoStats.Ipc;

/// <summary>
/// IPC 自动重连状态机(工作包 A P0-1:从 MainViewModel 提取,支持确定性单元测试)。
///
/// 职责(纯状态对象,不执行真实连接,不访问系统时间):
/// - 判断当前是否允许发起重连(退避窗口 + 最大尝试次数)
/// - 记录重连成功/失败,计算下次退避时间
/// - 提供重置入口(手动关闭功能 / TraceHost 退出)
///
/// 退避策略:1s, 2s, 4s, 8s, 16s(指数退避,上限 16s),最多 10 次后放弃。
/// 时间由调用方传入(注入时钟),避免测试依赖真实时间等待。
/// 连接动作由调用方执行,本对象只做状态判断和记录。
/// </summary>
internal sealed class IpcReconnectCoordinator
{
    /// <summary>最大重连尝试次数,达到后停止自动重连。</summary>
    public const int MaxAttempts = 10;

    /// <summary>退避时间上限(毫秒)。</summary>
    private const int MaxBackoffMs = 16000;

    /// <summary>基础退避(毫秒),第 n 次失败后退避 = min(Base * 2^(n-1), Max)。</summary>
    private const int BaseBackoffMs = 1000;

    private int _failureCount;
    private DateTime _nextAttemptAt = DateTime.MinValue;

    // D4 修复:累计重连成功次数,独立于 FailureCount(失败计数)。
    // FailureCount 在成功后清零(用于退避状态机),TotalReconnectCount 只增不减(用于 UI 诊断)。
    // 新 TraceHost 会话启动时由 MainViewModel 调用 Reset() 清零。
    private int _totalReconnectCount;

    /// <summary>当前连续失败次数(用于退避状态机,成功后清零)。</summary>
    public int FailureCount => _failureCount;

    /// <summary>
    /// 累计重连成功次数(D4 修复:独立于 FailureCount,只增不减)。
    /// UI 显示此值反映历史重连次数,不受成功清零影响。
    /// </summary>
    public int TotalReconnectCount => _totalReconnectCount;

    /// <summary>下次允许尝试重连的时刻(UTC)。DateTime.MinValue 表示立即可尝试。</summary>
    public DateTime NextAttemptAt => _nextAttemptAt;

    /// <summary>是否已达到最大重连次数(达到后调用方应停止自动重连并提示用户)。</summary>
    public bool IsExhausted => _failureCount >= MaxAttempts;

    /// <summary>
    /// 判断当前是否允许发起重连。
    /// 不递增计数,不消耗尝试次数——仅在调用方真正执行连接并失败后才调用 <see cref="RecordFailure"/>。
    /// </summary>
    /// <param name="utcNow">当前 UTC 时间(由调用方传入,支持注入时钟)。</param>
    /// <returns>true=可以立即重连;false=仍在退避窗口内或已耗尽尝试次数。</returns>
    public bool CanAttempt(DateTime utcNow)
    {
        if (IsExhausted) return false;
        return utcNow >= _nextAttemptAt;
    }

    /// <summary>
    /// 记录一次真实连接失败:递增失败次数,计算下次退避时间。
    /// 必须在调用方真正执行连接并失败后才调用。
    /// </summary>
    /// <param name="utcNow">当前 UTC 时间(由调用方传入)。</param>
    public void RecordFailure(DateTime utcNow)
    {
        _failureCount++;
        // 第 n 次失败后的退避 = min(1000 * 2^(n-1), 16000)
        // n=1 → 1s, n=2 → 2s, n=3 → 4s, n=4 → 8s, n=5+ → 16s
        var shift = Math.Max(0, _failureCount - 1);
        var backoffMs = Math.Min(BaseBackoffMs << shift, MaxBackoffMs);
        _nextAttemptAt = utcNow.AddMilliseconds(backoffMs);
    }

    /// <summary>
    /// 记录重连成功(真实断线→恢复时调用):清零连续失败次数和退避时间,递增累计重连次数。
    /// E1 修复:正常轮询连接不要调用此方法,使用 RecordNormalConnectionSuccess。
    /// </summary>
    public void RecordSuccess()
    {
        _failureCount = 0;
        _nextAttemptAt = DateTime.MinValue;
        _totalReconnectCount++;
    }

    /// <summary>
    /// 记录正常轮询连接成功(E1 修复):仅清零连续失败计数,不递增累计重连次数。
    /// 用于"连接正常"分支,区别于"断线→重连成功"分支。
    /// </summary>
    public void RecordNormalConnectionSuccess()
    {
        _failureCount = 0;
        _nextAttemptAt = DateTime.MinValue;
    }

    /// <summary>
    /// 完全重置状态(手动关闭功能 / TraceHost 退出 / 新会话启动时调用)。
    /// 同时清零失败次数和累计重连次数。
    /// </summary>
    public void Reset()
    {
        _failureCount = 0;
        _nextAttemptAt = DateTime.MinValue;
        _totalReconnectCount = 0;
    }

    /// <summary>
    /// 计算指定失败次数对应的退避毫秒数(测试断言用)。
    /// </summary>
    public static int ComputeBackoffMs(int failureCount)
    {
        var shift = Math.Max(0, failureCount - 1);
        return Math.Min(BaseBackoffMs << shift, MaxBackoffMs);
    }
}
