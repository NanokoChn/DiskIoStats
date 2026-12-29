using System.Diagnostics;
using System.Text.RegularExpressions;
using DiskIoStats.Localization;
using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>
/// 基于 System.Diagnostics.PerformanceCounter 的磁盘 I/O 采集器。
/// 使用 LogicalDisk 类别,实例名为盘符(如 "C:"),排除 "_Total"。
/// 读原始累计计数器自行差分,产出区间精确字节(见 <see cref="DiskRawCounterTracker"/>)。
/// </summary>
public sealed class PerformanceCounterDiskIoCollector : IDiskIoCollector
{
    private const string CategoryName = "LogicalDisk";
    private const string ReadCounterName = "Disk Read Bytes/sec";
    private const string WriteCounterName = "Disk Write Bytes/sec";

    // 标记是否已释放,防止 Dispose 与 GetSamples 并发访问字典时抛 InvalidOperationException。
    private volatile bool _disposed;

    private readonly Dictionary<string, PerformanceCounter> _readCounters = new();
    private readonly Dictionary<string, PerformanceCounter> _writeCounters = new();
    private readonly object _counterLock = new();

    // 首轮无基线时 Update 返回空区间,天然承担"预热"职责,故不需要额外的预热标志。
    private readonly DiskRawCounterTracker _rawTracker = new();

    // H-03:采样轮次计数,每 ReenumerateInterval 轮重新枚举磁盘实例,
    // 检测新挂载/已移除的盘符,避免运行期间磁盘热插拔后采集失效。
    // 性能补救:从 12 轮(1分钟)降为 36 轮(3分钟),减少 PerformanceCounterCategory 创建开销;
    // 磁盘热插拔 3 分钟内检测到即可,不需要更高频率。
    private const int ReenumerateInterval = 36;
    private int _sampleRound;

    // 仅匹配盘符格式的实例名(如 "C:"、"D:"),排除 "HarddiskVolume1" 等非盘符实例与 "_Total"
    private static readonly Regex DriveLetterPattern = new("^[A-Z]:$", RegexOptions.Compiled);

    public PerformanceCounterDiskIoCollector()
    {
        if (!PerformanceCounterCategory.Exists(CategoryName))
        {
            throw new InvalidOperationException(
                L.Get("Status.LogicalDiskCounterMissing"));
        }

        var category = new PerformanceCounterCategory(CategoryName);
        var instances = category.GetInstanceNames()
            .Where(i => i != "_Total")
            .Where(i => DriveLetterPattern.IsMatch(i))
            .OrderBy(i => i)
            .ToArray();

        // 构造函数异常保护:若第 N 个计数器创建失败,清理已创建的计数器,避免资源泄漏。
        try
        {
            foreach (var instance in instances)
            {
                _readCounters[instance] = new PerformanceCounter(CategoryName, ReadCounterName, instance, readOnly: true);
                _writeCounters[instance] = new PerformanceCounter(CategoryName, WriteCounterName, instance, readOnly: true);
            }
        }
        catch
        {
            // 清理已创建的计数器
            foreach (var c in _readCounters.Values) c.Dispose();
            foreach (var c in _writeCounters.Values) c.Dispose();
            _readCounters.Clear();
            _writeCounters.Clear();
            throw;
        }
    }

    public IReadOnlyList<DiskSample> GetSamples()
    {
        // Dispose 后直接返回空集,防止后台线程与 Dispose 并发访问字典
        if (_disposed) return Array.Empty<DiskSample>();

        lock (_counterLock)
        {
            if (_disposed) return Array.Empty<DiskSample>();

            // H-03:周期性重枚举磁盘实例,检测热插拔。
            // 新挂载盘符创建计数器加入字典;消失盘符 Dispose 计数器并移除。
            _sampleRound++;
            if (_sampleRound >= ReenumerateInterval)
            {
                _sampleRound = 0;
                RefreshDiskInstances();
            }

            var now = DateTime.Now;
            var snapshots = new List<DiskRawCounterSnapshot>(_readCounters.Count);
            foreach (var (instance, readCounter) in _readCounters)
            {
                if (!_writeCounters.TryGetValue(instance, out var writeCounter))
                    continue;

                // RawValue 在磁盘移除或计数器实例失效时会抛 InvalidOperationException。
                // 传 null 让差分器保留旧基线,下一轮一次性覆盖失败期间的字节。
                snapshots.Add(new DiskRawCounterSnapshot(
                    instance,
                    TryReadRaw(readCounter),
                    TryReadRaw(writeCounter)));
            }

            var intervals = _rawTracker.Update(snapshots, now);
            var intervalByDisk = new Dictionary<string, DiskRawInterval>(StringComparer.OrdinalIgnoreCase);
            foreach (var interval in intervals)
            {
                intervalByDisk[interval.DiskId] = interval;
            }

            var samples = new List<DiskSample>(_readCounters.Count);
            foreach (var (instance, _) in _readCounters)
            {
                if (!intervalByDisk.TryGetValue(instance, out var iv))
                {
                    // 无区间只有两种来源:
                    // - 首轮预热(该盘从未产出过)→ 不产出样本,保留"预热中"状态语义;
                    // - 本轮读数失败 / 基线刚被暂停恢复丢弃 → 必须占位上报,否则该盘符缺席本轮
                    //   samples 会被 MainViewModel.PurgeStaleDisks 当作"磁盘已移除"清掉累计量。
                    if (_rawTracker.WasReported(instance))
                    {
                        samples.Add(new DiskSample(instance, 0, 0, now));
                    }
                    continue;
                }

                // 速率与区间字节同源:速率 = Δ字节 / 实际 Δt,不再依赖计数器的求导值。
                // Δt 设下界:同一秒内被重复调用(定时器 tick 与 Start() 的同步刷新相邻)时,
                // bytes/Δt 会得到 GB/s 级荒谬值并污染峰值序列与 disk_minute_stats.peak_*。
                var readBps = iv.DeltaSeconds > 0
                    ? SaturatingBytesPerSecond(iv.ReadBytes / Math.Max(iv.DeltaSeconds, MinRateDeltaSeconds))
                    : 0;
                var writeBps = iv.DeltaSeconds > 0
                    ? SaturatingBytesPerSecond(iv.WriteBytes / Math.Max(iv.DeltaSeconds, MinRateDeltaSeconds))
                    : 0;
                samples.Add(new DiskSample(instance, readBps, writeBps, now)
                {
                    IntervalReadBytes = iv.ReadBytes,
                    IntervalWriteBytes = iv.WriteBytes
                });
            }

            return samples;
        }
    }

    /// <summary>计算速率时采用的最小时间间隔(秒),避免采样间隙过小放大速率。</summary>
    private const double MinRateDeltaSeconds = 0.2;

    private static long SaturatingBytesPerSecond(double bytesPerSecond)
        => bytesPerSecond >= long.MaxValue ? long.MaxValue : (long)Math.Round(bytesPerSecond);

    /// <summary>
    /// 读取原始累计计数值;实例失效时返回 null 而非 0,以便调用方区分"真的没流量"与"读不到"。
    /// </summary>
    private static long? TryReadRaw(PerformanceCounter counter)
    {
        try
        {
            return counter.RawValue;
        }
        catch (InvalidOperationException)
        {
            return null;
        }
    }

    /// <summary>
    /// 丢弃区间差分基线:暂停恢复 / 系统睡眠恢复后调用,使暂停期间的磁盘 I/O 不计入累计量。
    /// 下一轮仅重建基线不产出区间,与 StatsAggregator.OnResume 语义配对。
    /// </summary>
    public void DiscardIntervalBaseline()
    {
        lock (_counterLock)
        {
            _rawTracker.Reset();
        }
    }

    /// <summary>
    /// 重新枚举 LogicalDisk 实例并 diff 更新计数器字典(H-03)。
    /// 新增盘符创建计数器(首轮仅建差分基线,下一轮起产出区间);消失盘符 Dispose 计数器并移除,
    /// 使 GetSamples 不再返回僵尸盘。
    /// </summary>
    private void RefreshDiskInstances()
    {
        string[] currentInstances;
        try
        {
            var category = new PerformanceCounterCategory(CategoryName);
            currentInstances = category.GetInstanceNames()
                .Where(i => i != "_Total")
                .Where(i => DriveLetterPattern.IsMatch(i))
                .ToArray();
        }
        catch
        {
            // 枚举失败(计数器暂时不可用)时保持现状,下次再试
            return;
        }

        var currentSet = new HashSet<string>(currentInstances, StringComparer.OrdinalIgnoreCase);

        // 移除已消失盘符的计数器
        var staleInstances = _readCounters.Keys
            .Where(k => !currentSet.Contains(k))
            .ToList();
        foreach (var instance in staleInstances)
        {
            try { _readCounters[instance].Dispose(); } catch { }
            try { _writeCounters[instance].Dispose(); } catch { }
            _readCounters.Remove(instance);
            _writeCounters.Remove(instance);
        }

        // 新增盘符创建计数器;首轮仅由差分器建基线,下一轮起产出区间
        foreach (var instance in currentInstances)
        {
            if (_readCounters.ContainsKey(instance)) continue;
            PerformanceCounter? readCounter = null;
            try
            {
                readCounter = new PerformanceCounter(CategoryName, ReadCounterName, instance, readOnly: true);
                var writeCounter = new PerformanceCounter(CategoryName, WriteCounterName, instance, readOnly: true);
                _readCounters[instance] = readCounter;
                _writeCounters[instance] = writeCounter;
                readCounter = null; // 已移交字典,由 Dispose 统一释放
            }
            catch
            {
                // write 创建失败时释放已创建的 read;单个计数器创建失败不影响其他盘符
                try { readCounter?.Dispose(); } catch { }
            }
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;

        lock (_counterLock)
        {
            foreach (var c in _readCounters.Values) c.Dispose();
            foreach (var c in _writeCounters.Values) c.Dispose();
            _readCounters.Clear();
            _writeCounters.Clear();
        }
    }
}
