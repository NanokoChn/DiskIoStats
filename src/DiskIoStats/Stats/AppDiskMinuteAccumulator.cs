using DiskIoStats.Attribution.Contracts;
using DiskIoStats.History;

namespace DiskIoStats.Stats;

/// <summary>
/// ETW 归因窗口 → app×盘 分钟桶累加器(Phase 2)。
///
/// 消费**原始 <see cref="SnapshotRecord"/>**(禁止使用 MainViewModel 按 (Pid, TargetDrive)
/// 合并后的 ActualDriveSamples):每个窗口(5s/10s/30s/60s,由 ProcessSampleIntervalSeconds 配置)内
/// 按 (ProcessName, TargetDrive) 分组累加 read/write,同一窗口同一键 SampleCount(=Windows) 只 +1,
/// 不同窗口分别 +1。
///
/// 时间归属:窗口按 <see cref="SnapshotRecord.WindowEndedAt"/> 归属分钟(Utc→本地、Local 原值、
/// Unspecified 按本地解释,再截断到分钟);桶键 (SessionId, MinuteStart, AppName, DiskId)。
/// 正常分钟 tick 只落盘已关闭分钟(< MinuteStart 当前分钟),当前分钟留在内存,禁止改写为 flush 时刻分钟。
///
/// 线程契约:AddSnapshots/DrainClosed/DrainAll/Clear 均由 UI 线程调用(_attributionTimer 与
/// _minuteTimer 均为 DispatcherTimer),本类不做线程同步。
/// </summary>
public sealed class AppDiskMinuteAccumulator
{
    private sealed class Bucket
    {
        public long ReadBytes;
        public long WriteBytes;
        public int Windows;
    }

    private readonly Dictionary<(long SessionId, DateTime MinuteStart, string AppName, string DiskId), Bucket> _buckets = new();

    /// <summary>是否存在未落盘桶(含当前分钟)。</summary>
    public bool HasPending => _buckets.Count > 0;

    /// <summary>
    /// 累加一批原始快照。窗口按各自 WindowEndedAt 归属分钟;
    /// 同一窗口内相同 (ProcessName, TargetDrive) 只计一个 Windows。
    /// </summary>
    public void AddSnapshots(long sessionId, IReadOnlyList<SnapshotRecord> snapshots)
    {
        if (snapshots is null || snapshots.Count == 0) return;

        foreach (var snap in snapshots)
        {
            if (snap.Samples is null || snap.Samples.Count == 0) continue;
            var minuteStart = NormalizeMinute(snap.WindowEndedAt);
            // 窗口内唯一键集合:同一窗口同一 (app, disk) 的 Windows 只 +1(字节可来自多条样本)
            var windowKeys = new HashSet<(string App, string Disk)>();

            foreach (var sample in snap.Samples)
            {
                var app = string.IsNullOrWhiteSpace(sample.ProcessName) ? "<unknown>" : sample.ProcessName;
                var disk = string.IsNullOrWhiteSpace(sample.TargetDrive) ? "<unknown>" : sample.TargetDrive;
                // 无读写字节的组不生成可视化行,避免空 I/O 伪造贡献
                if (sample.ReadBytes <= 0 && sample.WriteBytes <= 0) continue;

                var key = (sessionId, minuteStart, app, disk);
                if (!_buckets.TryGetValue(key, out var bucket))
                {
                    bucket = new Bucket();
                    _buckets[key] = bucket;
                }
                bucket.ReadBytes += sample.ReadBytes;
                bucket.WriteBytes += sample.WriteBytes;
                if (windowKeys.Add((app, disk)))
                {
                    bucket.Windows++;
                }
            }
        }
    }

    /// <summary>
    /// 取出所有 MinuteStart &lt; currentMinuteStart 的已关闭分钟桶并移除。
    /// 当前分钟(== currentMinuteStart)留在内存,下一次 tick 再提交。
    /// </summary>
    public List<AppDiskMinuteStat> DrainClosed(DateTime currentMinuteStart)
    {
        var result = new List<AppDiskMinuteStat>();
        foreach (var kv in _buckets)
        {
            if (kv.Key.MinuteStart < currentMinuteStart)
            {
                result.Add(ToStat(kv.Key, kv.Value));
            }
        }
        foreach (var stat in result)
        {
            _buckets.Remove((stat.SessionId, stat.MinuteStart, stat.AppName, stat.DiskId));
        }
        return result;
    }

    /// <summary>取出全部桶(含当前分钟)并清空。用于关闭/Reset 显式 flush。</summary>
    public List<AppDiskMinuteStat> DrainAll()
    {
        var result = new List<AppDiskMinuteStat>(_buckets.Count);
        foreach (var kv in _buckets)
        {
            result.Add(ToStat(kv.Key, kv.Value));
        }
        _buckets.Clear();
        return result;
    }

    /// <summary>丢弃全部未落盘桶(不产出)。用于 ProcessCollection 关闭/暂停/Reset 时丢弃未闭合桶。</summary>
    public void Clear() => _buckets.Clear();

    private static AppDiskMinuteStat ToStat(
        (long SessionId, DateTime MinuteStart, string AppName, string DiskId) key,
        Bucket bucket)
    {
        return new AppDiskMinuteStat
        {
            SessionId = key.SessionId,
            MinuteStart = key.MinuteStart,
            AppName = key.AppName,
            DiskId = key.DiskId,
            ReadBytes = bucket.ReadBytes,
            WriteBytes = bucket.WriteBytes,
            SampleCount = bucket.Windows
        };
    }

    /// <summary>时间规范化:Utc→本地、Local 原值、Unspecified 按本地解释,截断到分钟。</summary>
    internal static DateTime NormalizeMinute(DateTime time)
    {
        var local = time.Kind switch
        {
            DateTimeKind.Utc => time.ToLocalTime(),
            DateTimeKind.Local => time,
            _ => DateTime.SpecifyKind(time, DateTimeKind.Local)
        };
        return new DateTime(local.Year, local.Month, local.Day, local.Hour, local.Minute, 0, DateTimeKind.Local);
    }
}
