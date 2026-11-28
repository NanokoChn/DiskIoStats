namespace DiskIoStats.Models;

/// <summary>
/// 单磁盘累计统计。维护三档累计量(本次启动后 / 最近1小时 / 当天)与速度序列(供折线图)。
/// 累计量优先按采集器差分出的区间精确字节累加(ApplyIntervalSample);
/// 仅在没有区间字节时才退化为 Σ rate × Δt 的离散积分近似。
/// </summary>
public sealed class DiskAccumulator
{
    // 本次启动后累计(可被 ResetSinceStart 清零)
    public long SinceStartReadBytes { get; private set; }
    public long SinceStartWriteBytes { get; private set; }

    // 当天累计(跨零点由 StatsAggregator 触发 ResetToday)
    public long TodayReadBytes { get; private set; }
    public long TodayWriteBytes { get; private set; }

    // 最近1小时滑动窗口的运行总和(随样本入队累加、出队递减)
    public long LastHourReadBytes { get; private set; }
    public long LastHourWriteBytes { get; private set; }

    // 折线图速度序列:读速率、写速率,限点数,旧点剔除
    public IReadOnlyList<double> ReadSpeedSeries => _readSpeedSeries;
    public IReadOnlyList<double> WriteSpeedSeries => _writeSpeedSeries;

    /// <summary>最近一个采样区间的读取速率(供物理盘最高读写摘要)。</summary>
    public long CurrentReadBytesPerSec =>
        _readSpeedSeries.Count > 0 ? (long)_readSpeedSeries[^1] : 0;

    /// <summary>最近一个采样区间的写入速率。</summary>
    public long CurrentWriteBytesPerSec =>
        _writeSpeedSeries.Count > 0 ? (long)_writeSpeedSeries[^1] : 0;

    /// <summary>
    /// [Obsolete] 旧总速度序列(read+write)。已迁移到 ReadSpeedSeries/WriteSpeedSeries。
    /// 保留仅为公共 API 兼容；每次 ApplySample 按 read+write 更新。
    /// </summary>
    [Obsolete("Use ReadSpeedSeries/WriteSpeedSeries instead. This property is kept for public API compatibility only.")]
    public IReadOnlyList<double> SpeedSeries => _speedSeries;

    private readonly List<double> _speedSeries = new();
    private readonly List<double> _readSpeedSeries = new();
    private readonly List<double> _writeSpeedSeries = new();

    // 滑动窗口样本队列:每样本记录时间戳与其对窗口的贡献量,出队时从运行总和扣除
    private readonly Queue<WindowSample> _window = new();
    private readonly int _maxSpeedPoints;

    private readonly struct WindowSample
    {
        public readonly DateTime Timestamp;
        public readonly long ReadBytes;
        public readonly long WriteBytes;

        public WindowSample(DateTime timestamp, long readBytes, long writeBytes)
        {
            Timestamp = timestamp;
            ReadBytes = readBytes;
            WriteBytes = writeBytes;
        }
    }

    public DiskAccumulator(int maxSpeedPoints)
    {
        _maxSpeedPoints = maxSpeedPoints < 1 ? 1 : maxSpeedPoints;
    }

    /// <summary>
    /// 估算口径的采样点(无精确区间字节时):deltaSeconds 为该样本覆盖的时间区间(秒),
    /// 区间累计量 = rate × deltaSeconds。采集器提供精确区间时应走
    /// <see cref="ApplyIntervalSample"/>。
    /// </summary>
    internal void ApplySample(long readBytesPerSec, long writeBytesPerSec, double deltaSeconds, DateTime timestamp, TimeSpan windowSpan)
        => ApplyIntervalSample(
            readBytesPerSec,
            writeBytesPerSec,
            (long)(readBytesPerSec * deltaSeconds),
            (long)(writeBytesPerSec * deltaSeconds),
            timestamp,
            windowSpan);

    /// <summary>
    /// 纳入一个采样点。readBytes/writeBytes 为该样本区间的实际字节数,直接计入累计量与滑动窗口。
    /// </summary>
    internal void ApplyIntervalSample(long readBytesPerSec, long writeBytesPerSec, long readBytes, long writeBytes, DateTime timestamp, TimeSpan windowSpan)
    {
        // M-09:饱和累加,避免极端值使 long 累加溢出为负后被格式化显示为 0 掩盖损坏。
        SinceStartReadBytes = SaturatingAdd(SinceStartReadBytes, readBytes);
        SinceStartWriteBytes = SaturatingAdd(SinceStartWriteBytes, writeBytes);
        TodayReadBytes = SaturatingAdd(TodayReadBytes, readBytes);
        TodayWriteBytes = SaturatingAdd(TodayWriteBytes, writeBytes);

        // 滑动窗口:入队并累加运行总和,再剔除早于 now-windowSpan 的样本(扣除其贡献)
        _window.Enqueue(new WindowSample(timestamp, readBytes, writeBytes));
        LastHourReadBytes = SaturatingAdd(LastHourReadBytes, readBytes);
        LastHourWriteBytes = SaturatingAdd(LastHourWriteBytes, writeBytes);
        var cutoff = timestamp - windowSpan;
        while (_window.Count > 0 && _window.Peek().Timestamp < cutoff)
        {
            var old = _window.Dequeue();
            LastHourReadBytes -= old.ReadBytes;
            LastHourWriteBytes -= old.WriteBytes;
        }

        // 速度序列:超出容量剔除最早(用 List+RemoveAt(0),点数小可接受)
#pragma warning disable CS0618
        _speedSeries.Add(readBytesPerSec + writeBytesPerSec);
        if (_speedSeries.Count > _maxSpeedPoints)
        {
            _speedSeries.RemoveAt(0);
        }
#pragma warning restore CS0618
        _readSpeedSeries.Add(readBytesPerSec);
        _writeSpeedSeries.Add(writeBytesPerSec);
        if (_readSpeedSeries.Count > _maxSpeedPoints)
        {
            _readSpeedSeries.RemoveAt(0);
            _writeSpeedSeries.RemoveAt(0);
        }
    }

    /// <summary>
    /// 仅清"本次启动后"累计与速度序列;"最近1小时"与"当天"按各自规则继续。
    /// </summary>
    internal void ResetSinceStart()
    {
        SinceStartReadBytes = 0;
        SinceStartWriteBytes = 0;
#pragma warning disable CS0618
        _speedSeries.Clear();
#pragma warning restore CS0618
        _readSpeedSeries.Clear();
        _writeSpeedSeries.Clear();
    }

    /// <summary>
    /// 跨零点重置"当天"累计(不影响其它两档)。
    /// </summary>
    internal void ResetToday()
    {
        TodayReadBytes = 0;
        TodayWriteBytes = 0;
    }

    /// <summary>
    /// 饱和加法(M-09):a + b 超过 long.MaxValue 时钳制为 long.MaxValue,
    /// 避免溢出环绕为负值后被格式化显示为 0 掩盖数据损坏。
    /// </summary>
    private static long SaturatingAdd(long a, long b)
    {
        if (b > 0 && a > long.MaxValue - b) return long.MaxValue;
        if (b < 0 && a < long.MinValue - b) return long.MinValue;
        return a + b;
    }
}
