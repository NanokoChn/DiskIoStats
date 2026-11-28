namespace DiskIoStats.Stats;

/// <summary>
/// 阈值方向:读 / 写。
/// </summary>
public enum ThresholdDirection
{
    Read,
    Write
}

/// <summary>
/// 单条活跃异常提示。CurrentValue/ThresholdValue 均为 B/s,UI 转换为可读单位。
/// </summary>
public sealed record ThresholdAlert(
    string DiskId,
    ThresholdDirection Direction,
    long CurrentValue,
    long ThresholdValue);

/// <summary>
/// 异常阈值监控器。维护每磁盘"连续超阈值计数"(读 / 写分别计数),
/// 默认连续 3 个采样周期超阈值才触发提示,避免瞬时尖峰误报。
/// 一旦某方向本次未超阈值,对应计数立即清零,提示随之消除。
/// </summary>
public sealed class ThresholdMonitor
{
    private readonly long _readThreshold;
    private readonly long _writeThreshold;
    private readonly int _consecutiveCountRequired;

    // 每磁盘连续超阈值次数,读 / 写分别维护。未在字典中视为 0。
    private readonly Dictionary<string, int> _readConsecutive = new();
    private readonly Dictionary<string, int> _writeConsecutive = new();

    public ThresholdMonitor(long readThreshold, long writeThreshold, int consecutiveCountRequired)
    {
        _readThreshold = readThreshold;
        _writeThreshold = writeThreshold;
        // 非法值兜底:至少 1,避免永远不触发
        _consecutiveCountRequired = consecutiveCountRequired < 1 ? 1 : consecutiveCountRequired;
    }

    /// <summary>
    /// 用本次采样的瞬时速率更新指定磁盘的连续计数,返回该磁盘当前活跃的告警列表(0~2 条)。
    /// 注意:Update 仅返回该磁盘的告警;若其他磁盘本周期未采样,其告警状态保持不变(由调用方累计)。
    /// </summary>
    public IReadOnlyList<ThresholdAlert> Update(string diskId, long readBytesPerSec, long writeBytesPerSec)
    {
        // 读方向:超阈值则计数 +1,否则清零(下次重新累计 N 次)
        if (readBytesPerSec > _readThreshold)
        {
            _readConsecutive[diskId] = (_readConsecutive.TryGetValue(diskId, out var r) ? r : 0) + 1;
        }
        else
        {
            _readConsecutive.Remove(diskId);
        }

        // 写方向同上
        if (writeBytesPerSec > _writeThreshold)
        {
            _writeConsecutive[diskId] = (_writeConsecutive.TryGetValue(diskId, out var w) ? w : 0) + 1;
        }
        else
        {
            _writeConsecutive.Remove(diskId);
        }

        var alerts = new List<ThresholdAlert>(2);
        if (_readConsecutive.TryGetValue(diskId, out var rc) && rc >= _consecutiveCountRequired)
        {
            alerts.Add(new ThresholdAlert(diskId, ThresholdDirection.Read, readBytesPerSec, _readThreshold));
        }
        if (_writeConsecutive.TryGetValue(diskId, out var wc) && wc >= _consecutiveCountRequired)
        {
            alerts.Add(new ThresholdAlert(diskId, ThresholdDirection.Write, writeBytesPerSec, _writeThreshold));
        }
        return alerts;
    }

    /// <summary>
    /// 清理已移除磁盘的连续计数,防止盘符复用时残留旧计数导致误报。
    /// </summary>
    public void PurgeStaleDisks(IReadOnlyCollection<string> activeDiskIds)
    {
        var staleRead = _readConsecutive.Keys
            .Where(k => !activeDiskIds.Contains(k))
            .ToList();
        foreach (var key in staleRead) _readConsecutive.Remove(key);

        var staleWrite = _writeConsecutive.Keys
            .Where(k => !activeDiskIds.Contains(k))
            .ToList();
        foreach (var key in staleWrite) _writeConsecutive.Remove(key);
    }

    /// <summary>
    /// 清空所有计数与告警状态。在重置统计时调用,避免历史计数残留导致误报。
    /// </summary>
    public void Reset()
    {
        _readConsecutive.Clear();
        _writeConsecutive.Clear();
    }
}
