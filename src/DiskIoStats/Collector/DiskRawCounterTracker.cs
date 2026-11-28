namespace DiskIoStats.Collector;

/// <summary>
/// LogicalDisk 累计计数器原始快照(某盘符的两个原始计数值)。
/// null 表示本轮该计数器读数失败:不更新基线、不产出区间,
/// 由下一轮一次性覆盖失败期间累计的字节,避免丢数或被 PurgeStaleDisks 误清。
/// </summary>
internal readonly record struct DiskRawCounterSnapshot(string DiskId, long? ReadRaw, long? WriteRaw);

/// <summary>
/// 一次差分得到的磁盘区间量。DeltaSeconds 为基线到本次读数的实际时长,
/// 为 0 表示区间无意义(时钟回退),此时字节数按 0 处理。
/// </summary>
internal readonly record struct DiskRawInterval(string DiskId, long ReadBytes, long WriteBytes, double DeltaSeconds);

/// <summary>
/// 磁盘累计计数器差分器:把"开机以来累计字节"的原始读数换算成区间精确字节。
///
/// Windows 的 LogicalDisk "Disk Read/Write Bytes/sec" 底层计数器是累计值
/// (CounterType=RateOfCountsPerSecond64),PerformanceCounter.NextValue() 返回的是它对
/// 时间求导后的平均速率,完成在两个采样间隙内的突发会被摊薄甚至读成 0
/// (实测 211 MB WriteThrough 突发后 NextValue() 返回 0,而本类差分得 211,005,440 字节)。
/// 与 <see cref="ProcessIoRateTracker"/> 对称,本类不做任何 IO,便于单元测试。
/// </summary>
internal sealed class DiskRawCounterTracker
{
    private readonly Dictionary<string, (long Read, long Write, DateTime At)> _baseline =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 至少产出过一次区间的盘符。Reset() **不清**它:暂停恢复后的首轮没有基线、产不出区间,
    /// 采集器需要据此继续上报占位样本,否则该盘符会从本轮 samples 中消失,
    /// 被 MainViewModel.PurgeStaleDisks 当成"磁盘已移除"连累计量一起清掉(含不可恢复的"当天"档)。
    /// 盘符真正消失时随基线一并清理。
    /// </summary>
    private readonly HashSet<string> _everReported = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 用本轮原始值更新基线,返回能差分出的磁盘区间量。
    /// 首次见到某盘符只建基线、不产出区间;原始值回退(计数器被重建、lodctr /r 重置)时
    /// 该方向按 0 字节处理并重建基线,不产出负数或虚假尖峰。
    /// </summary>
    public IReadOnlyList<DiskRawInterval> Update(IReadOnlyList<DiskRawCounterSnapshot> snapshots, DateTime now)
    {
        var current = new HashSet<string>(snapshots.Select(s => s.DiskId), StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _baseline.Keys.Where(k => !current.Contains(k)).ToList())
        {
            _baseline.Remove(stale);
            _everReported.Remove(stale);
        }

        var intervals = new List<DiskRawInterval>(snapshots.Count);
        foreach (var snapshot in snapshots)
        {
            if (snapshot.ReadRaw is not { } readRaw || snapshot.WriteRaw is not { } writeRaw)
            {
                // 读数失败:保留旧基线,使下一轮的区间覆盖整段失败期,字节不丢
                continue;
            }

            if (_baseline.TryGetValue(snapshot.DiskId, out var previous))
            {
                var deltaSeconds = (now - previous.At).TotalSeconds;
                // 字节差与墙钟无关,时钟回退时仍如实上报,只把 Δt 归零让调用方放弃速率
                var read = readRaw >= previous.Read ? readRaw - previous.Read : 0;
                var write = writeRaw >= previous.Write ? writeRaw - previous.Write : 0;
                intervals.Add(new DiskRawInterval(snapshot.DiskId, read, write, Math.Max(0, deltaSeconds)));
                _everReported.Add(snapshot.DiskId);
            }

            _baseline[snapshot.DiskId] = (readRaw, writeRaw, now);
        }

        return intervals;
    }

    /// <summary>
    /// 该盘符此前是否已至少产出过一次区间。用于区分"首轮预热(应整体不产出)"与
    /// "基线刚被丢弃或本轮读数失败(仍需占位上报)"。
    /// </summary>
    public bool WasReported(string diskId) => _everReported.Contains(diskId);

    /// <summary>
    /// 丢弃全部基线:暂停后恢复 / 系统睡眠恢复时调用,使暂停期间的 IO 不计入累计
    /// (下一轮仅重建基线、不产出区间),与 StatsAggregator.OnResume 的既有产品语义一致。
    /// 不清 <see cref="_everReported"/>:恢复首轮仍须为每个在管盘符产出占位样本。
    /// </summary>
    public void Reset() => _baseline.Clear();
}
