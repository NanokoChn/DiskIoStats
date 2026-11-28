using DiskIoStats.Models;

namespace DiskIoStats.Stats;

/// <summary>
/// 统计聚合器。按 DiskId 维护每磁盘累计统计,负责:
/// - 区间计量:采集器给出精确区间字节时直接计入;否则以 rate × Δt 估算(首样本或恢复后首样本用配置周期)
/// - 滑动窗口:最近1小时样本按时间戳剔除过期(由 DiskAccumulator 维护运行总和)
/// - 跨零点:检测本地自然日变化时重置所有磁盘"当天"累计
/// - 速度序列:供折线图绑定
/// </summary>
public sealed class StatsAggregator
{
    private readonly Dictionary<string, DiskAccumulator> _accumulators = new();
    private readonly Dictionary<string, DateTime> _lastSampleTime = new();
    private DateTime _todayBaseDate;
    private readonly int _maxSpeedPoints;

    /// <summary>
    /// 采样周期(秒)。仅用于"无上一采样时间"时(首样本或恢复后首样本)的 Δt 兜底。
    /// 正常样本的 Δt 取实际时间差。
    /// </summary>
    public int SampleIntervalSeconds { get; set; }

    public StatsAggregator(int sampleIntervalSeconds, int maxSpeedPoints = 60)
    {
        SampleIntervalSeconds = sampleIntervalSeconds < 1 ? 1 : sampleIntervalSeconds;
        _maxSpeedPoints = maxSpeedPoints < 1 ? 1 : maxSpeedPoints;
        // 一律使用本地时间判定自然日边界(规避时区/夏令时影响)
        _todayBaseDate = DateTime.Now.Date;
    }

    public void AddSample(DiskSample sample)
    {
        // 跨零点检测:本地自然日变化时,重置所有磁盘的"当天"累计
        if (sample.Timestamp.Date != _todayBaseDate)
        {
            foreach (var a in _accumulators.Values)
            {
                a.ResetToday();
            }
            _todayBaseDate = sample.Timestamp.Date;
        }

        if (!_accumulators.TryGetValue(sample.DiskId, out var acc))
        {
            acc = new DiskAccumulator(_maxSpeedPoints);
            _accumulators[sample.DiskId] = acc;
        }

        // 优先采用采集器差分出的精确区间字节:不做 rate × Δt 积分,也就无需 M-09 的 Δt 钳制
        // (该钳制存在的唯一原因是把睡眠/挂起造成的巨大 Δt 乘进速率会让累计量暴涨)。
        if (sample.IntervalReadBytes is { } exactRead && sample.IntervalWriteBytes is { } exactWrite)
        {
            acc.ApplyIntervalSample(sample.ReadBytesPerSec, sample.WriteBytesPerSec,
                exactRead, exactWrite, sample.Timestamp, TimeSpan.FromHours(1));
            _lastSampleTime[sample.DiskId] = sample.Timestamp;
            return;
        }

        // 计算 Δt:有上一采样时间取实际时间差;无(首样本/恢复后)用配置周期
        // 时钟回退异常兜底:负值时回落到配置周期
        // M-09:系统睡眠/长时间挂起后 Δt 可能达数小时,直接乘入速率会导致累计量暴涨;
        //      限制上限为 max(10×采样周期, 60秒),超限时回落到采样周期,避免误触发。
        double deltaSeconds;
        if (_lastSampleTime.TryGetValue(sample.DiskId, out var prev))
        {
            deltaSeconds = (sample.Timestamp - prev).TotalSeconds;
            if (deltaSeconds < 0)
            {
                deltaSeconds = SampleIntervalSeconds;
            }
            else
            {
                var maxDelta = Math.Max(SampleIntervalSeconds * 10, 60.0);
                if (deltaSeconds > maxDelta)
                {
                    deltaSeconds = SampleIntervalSeconds;
                }
            }
        }
        else
        {
            deltaSeconds = SampleIntervalSeconds;
        }

        acc.ApplySample(sample.ReadBytesPerSec, sample.WriteBytesPerSec, deltaSeconds, sample.Timestamp, TimeSpan.FromHours(1));
        _lastSampleTime[sample.DiskId] = sample.Timestamp;
    }

    public IReadOnlyDictionary<string, DiskAccumulator> GetAccumulators() => _accumulators;

    /// <summary>
    /// 清理已移除磁盘的累积器和上次采样时间,防止盘符复用时残留旧数据导致误算。
    /// 由 MainViewModel 在每轮采样后调用,传入本轮活跃的磁盘 ID 集合。
    /// </summary>
    public void PurgeStaleDisks(IReadOnlyCollection<string> activeDiskIds)
    {
        var stale = _accumulators.Keys
            .Where(k => !activeDiskIds.Contains(k))
            .ToList();
        foreach (var key in stale)
        {
            _accumulators.Remove(key);
            _lastSampleTime.Remove(key);
        }
    }

    /// <summary>
    /// 重置"本次启动后"累计与速度序列(不影响"最近1小时"与"当天")。
    /// </summary>
    public void ResetSinceStart()
    {
        foreach (var acc in _accumulators.Values)
        {
            acc.ResetSinceStart();
        }
    }

    /// <summary>
    /// 暂停后恢复调用:清空每磁盘"上一采样时间",使下一样本的 Δt 仅覆盖恢复后区间,
    /// 从而不计入暂停期间的时间差。
    /// </summary>
    public void OnResume()
    {
        _lastSampleTime.Clear();
    }
}
