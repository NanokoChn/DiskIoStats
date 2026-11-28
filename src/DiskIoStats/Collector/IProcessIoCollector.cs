using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>
/// 进程 I/O 采集接口。后续阶段可扩展为 ETW / Process.GetProcesses 差值法的 Mock 与替换。
/// </summary>
public interface IProcessIoCollector : IDisposable
{
    /// <summary>
    /// 获取所有进程的当前采样。返回值已是经过预热丢弃首次值后的真实数据;
    /// 同名多实例(chrome / chrome#1 / chrome#2)的速率已按 ProcessName 聚合累加。
    /// </summary>
    IReadOnlyList<ProcessIoSample> GetSamples();

    /// <summary>
    /// 丢弃速率差分基线(暂停恢复/电源恢复后调用),避免把停采期间的累计 I/O 算进下一采样。
    /// </summary>
    void DiscardRateBaseline() { }
}
