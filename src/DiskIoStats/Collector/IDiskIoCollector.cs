using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>
/// 磁盘 I/O 采集接口。后续阶段可扩展为 ETW / NVMe 驱动接口的 Mock 与替换。
/// </summary>
public interface IDiskIoCollector : IDisposable
{
    /// <summary>
    /// 获取所有磁盘的当前采样。
    /// 预热首轮(尚无任何区间)返回空集;此后每轮都为其仍在管的每个盘符产出样本
    /// (读数失败或基线刚丢弃时为 0 速率占位样本),使调用方能据此区分"磁盘已移除"。
    /// </summary>
    IReadOnlyList<DiskSample> GetSamples();

    /// <summary>
    /// 丢弃采集层的区间差分基线:暂停后恢复 / 系统睡眠恢复时调用,使暂停期间的磁盘 I/O
    /// 不计入累计量与"近 1 小时"窗口。默认空实现,供不维护区间的采集器(测试桩等)直接复用。
    /// </summary>
    void DiscardIntervalBaseline()
    {
    }
}
