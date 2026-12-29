using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>
/// 根据进程累计 I/O 快照计算瞬时读写速率。
/// </summary>
public sealed class ProcessIoRateTracker
{
    /// <summary>
    /// P2:差分时间窗上限(秒)。系统睡眠/休眠恢复后,首个差分的 Δt 覆盖整个睡眠区间,
    /// 睡眠期间累计的字节会被一次性折算进恢复时刻的单个样本(分钟桶/近1小时被错误归因,
    /// 速率被稀释)。磁盘链已由 OnPowerResume 重置基线,进程链此前无任何上限。
    /// 超上限视为基线过期:仅更新基线、不产出样本,下一周期恢复正常差分。
    /// 取最大进程采样周期(60s)的 5 倍,容忍定时器抖动/UI 卡顿,不误伤正常采样。
    /// </summary>
    internal const double MaxDeltaSeconds = 300;

    /// <summary>
    /// 计算速率时采用的最小时间间隔(秒),与磁盘采集器 PerformanceCounterDiskIoCollector 对齐:
    /// 采样间隔过小(定时器抖动/相邻刷新)时钳制分母,避免 Δ字节/Δt 放大成 GB/s 级荒谬速率。
    /// </summary>
    internal const double MinRateDeltaSeconds = 0.2;

    private readonly Dictionary<int, ProcessIoCounterSnapshot> _previous = new();
    // 采样在后台线程执行;关闭进程采集时 DiscardRateBaseline 可能在采样返回前调用,
    // 必须串行化 Update/Reset,否则 Dictionary 并发读写可能损坏或抛异常。
    private readonly object _gate = new();

    public IReadOnlyList<ProcessIoSample> Update(IReadOnlyList<ProcessIoCounterSnapshot> snapshots)
    {
        lock (_gate)
        {
            var currentPids = snapshots.Select(s => s.Pid).ToHashSet();
            var removed = _previous.Keys.Where(pid => !currentPids.Contains(pid)).ToList();
            foreach (var pid in removed)
            {
                _previous.Remove(pid);
            }

            var samples = new List<ProcessIoSample>(snapshots.Count);
            foreach (var snapshot in snapshots)
            {
                if (_previous.TryGetValue(snapshot.Pid, out var previous))
                {
                    // PID 复用检测:如果 StartTime 不同,说明 PID 被新进程复用,
                    // 旧快照的累计值对新进程无意义,跳过本周期差分计算。
                    // P2-4:任一 StartTime 缺失时无法可靠区分 PID 复用(旧实现回退到名称/路径相等,
                    // 同名应用多实例仍可能算跨进程差分产出失真样本)。改为只更新基线、不产出样本。
                    var sameProcess = previous.StartTime is not null && snapshot.StartTime is not null
                        ? previous.StartTime.Value == snapshot.StartTime.Value
                        : false;
                    var deltaSeconds = (snapshot.Timestamp - previous.Timestamp).TotalSeconds;

                    if (sameProcess
                        && deltaSeconds > 0
                        && deltaSeconds <= MaxDeltaSeconds
                        && snapshot.ReadBytes >= previous.ReadBytes
                        && snapshot.WriteBytes >= previous.WriteBytes)
                    {
                        var readBytes = ToLong(snapshot.ReadBytes - previous.ReadBytes);
                        var writeBytes = ToLong(snapshot.WriteBytes - previous.WriteBytes);
                        var read = ToBytesPerSecond(snapshot.ReadBytes - previous.ReadBytes, deltaSeconds);
                        var write = ToBytesPerSecond(snapshot.WriteBytes - previous.WriteBytes, deltaSeconds);
                        samples.Add(new ProcessIoSample(
                            snapshot.ProcessName,
                            snapshot.Pid,
                            snapshot.ExecutablePath,
                            readBytes,
                            writeBytes,
                            read,
                            write,
                            snapshot.Timestamp,
                            snapshot.StartTime));
                    }
                    // PID 复用时:不产出样本(新进程首周期无法计算差分),但仍更新快照
                }

                _previous[snapshot.Pid] = snapshot;
            }

            return samples;
        }
    }

    public void Reset()
    {
        lock (_gate)
        {
            _previous.Clear();
        }
    }

    private static long ToBytesPerSecond(ulong deltaBytes, double deltaSeconds)
    {
        var value = deltaBytes / Math.Max(deltaSeconds, MinRateDeltaSeconds);
        return value >= long.MaxValue ? long.MaxValue : (long)Math.Round(value);
    }

    private static long ToLong(ulong value)
    {
        return value >= long.MaxValue ? long.MaxValue : (long)value;
    }
}
