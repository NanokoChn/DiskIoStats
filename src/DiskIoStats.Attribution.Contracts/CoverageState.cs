namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// 采集覆盖状态(文档 9.2):反映归因数据的完整性,与 AttributionConfidence(单次归因可信度)独立。
///
/// 判定规则(文档 9.2,保守原则):
/// - <see cref="Full"/>:满足完整性条件且无已知事件丢失或映射缺口。
///   仅凭"进程启动晚于服务/Host 启动"不得直接判定为 Full。
/// - <see cref="Partial"/>:存在 Host 晚启动、重启、事件丢失、未知事件或映射驱逐。
/// - <see cref="Unknown"/>:缺少足够证据判断。
/// </summary>
public enum CoverageState
{
    /// <summary>满足完整性条件,无已知事件丢失或映射缺口。</summary>
    Full,

    /// <summary>存在 Host 晚启动、重启、事件丢失、未知事件或映射驱逐。</summary>
    Partial,

    /// <summary>缺少足够证据判断覆盖完整性。</summary>
    Unknown
}

/// <summary>
/// 覆盖状态计算器(工作包 A P0-2:提取为纯函数,支持确定性单元测试)。
/// 不依赖 ETW 实现或真实会话,仅根据输入的计数器和基线状态计算 Coverage。
/// </summary>
public static class CoverageCalculator
{
    /// <summary>
    /// 计算采集覆盖状态(纯函数,无副作用)。
    ///
    /// 判定规则:
    /// - Unknown:state != Running,或 eventsProcessed = 0(数据不足)
    /// - Partial:任一完整性计数器(eventsLost/unmappedEvents/unresolvedNames/evictedMappings)> 0,
    ///   或 Rundown 基线未完整建立(baselineEstablished = false)
    /// - Full:有事件且所有计数器为零且基线已建立
    ///
    /// 保守原则:即使计数全零,若 Rundown 基线未建立,仍只报告 Partial。
    /// 根因:未被观察到的映射缺口不会增加任何计数,无法仅凭"全零"证明全量覆盖。
    /// </summary>
    /// <param name="state">ETW 采集状态。</param>
    /// <param name="eventsProcessed">累计处理事件数。</param>
    /// <param name="eventsLost">ETW 缓冲区丢失事件数。</param>
    /// <param name="unmappedEvents">FileKey 未命中路径映射的事件数。</param>
    /// <param name="unresolvedNames">路径无法解析到盘符的事件数。</param>
    /// <param name="evictedMappings">因容量上限被 LRU 驱逐的映射数。</param>
    /// <param name="baselineEstablished">Rundown 基线是否已完整建立。</param>
    /// <returns>覆盖状态。</returns>
    public static CoverageState Compute(
        EtwAttributionState state,
        long eventsProcessed,
        long eventsLost,
        long unmappedEvents,
        long unresolvedNames,
        long evictedMappings,
        bool baselineEstablished)
    {
        if (state != EtwAttributionState.Running) return CoverageState.Unknown;
        if (eventsProcessed == 0) return CoverageState.Unknown;
        if (eventsLost > 0 || unmappedEvents > 0
            || unresolvedNames > 0 || evictedMappings > 0)
        {
            return CoverageState.Partial;
        }
        // 保守判定:即使计数全零,若 Rundown 基线未完整建立,仍只报告 Partial
        if (!baselineEstablished)
        {
            return CoverageState.Partial;
        }
        return CoverageState.Full;
    }
}
