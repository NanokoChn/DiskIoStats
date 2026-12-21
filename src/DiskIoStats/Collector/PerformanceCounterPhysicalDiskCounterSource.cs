using System.Diagnostics;
using DiskIoStats.Localization;

namespace DiskIoStats.Collector;

/// <summary>
/// Windows PhysicalDisk 计数器边界。读取两个累计字节计数器的原始值,
/// 由 <see cref="PhysicalDiskIoCollector"/> 负责差分与设备身份关联。
/// </summary>
internal sealed class PerformanceCounterPhysicalDiskCounterSource : IPhysicalDiskCounterSource
{
    private const string CategoryName = "PhysicalDisk";
    private const string ReadCounterName = "Disk Read Bytes/sec";
    private const string WriteCounterName = "Disk Write Bytes/sec";
    private const int ReenumerateInterval = 36;

    private readonly object _gate = new();
    private readonly Dictionary<string, (PerformanceCounter Read, PerformanceCounter Write)> _counters =
        new(StringComparer.OrdinalIgnoreCase);
    private int _sampleRound;
    private bool _disposed;
    private bool _counterTypeVerified;

    public PerformanceCounterPhysicalDiskCounterSource()
    {
        if (!PerformanceCounterCategory.Exists(CategoryName))
        {
            throw new InvalidOperationException(
                L.Get("PhysicalDisk.Counter.CategoryMissing"));
        }
        if (!PerformanceCounterCategory.CounterExists(ReadCounterName, CategoryName)
            || !PerformanceCounterCategory.CounterExists(WriteCounterName, CategoryName))
        {
            throw new InvalidOperationException(
                L.Get("PhysicalDisk.Counter.CounterMissing"));
        }

        var instances = EnumerateInstances();
        foreach (var instance in instances)
        {
            TryAddCounters(instance);
        }
        VerifyCounterTypes(instances);
    }

    public IReadOnlyList<PhysicalDiskCounterFrame> Read()
    {
        lock (_gate)
        {
            if (_disposed) return Array.Empty<PhysicalDiskCounterFrame>();

            _sampleRound++;
            if (_sampleRound >= ReenumerateInterval)
            {
                _sampleRound = 0;
                RefreshInstances();
            }

            var frames = new List<PhysicalDiskCounterFrame>(_counters.Count);
            foreach (var (instance, pair) in _counters)
            {
                frames.Add(new PhysicalDiskCounterFrame(
                    instance,
                    TryReadRaw(pair.Read),
                    TryReadRaw(pair.Write)));
            }
            return frames;
        }
    }

    public void Dispose()
    {
        lock (_gate)
        {
            if (_disposed) return;
            _disposed = true;
            foreach (var pair in _counters.Values)
            {
                pair.Read.Dispose();
                pair.Write.Dispose();
            }
            _counters.Clear();
        }
    }

    private static string[] EnumerateInstances()
    {
        var category = new PerformanceCounterCategory(CategoryName);
        return category.GetInstanceNames()
            .Where(i => !string.Equals(i, "_Total", StringComparison.OrdinalIgnoreCase))
            .OrderBy(i => i, StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }

    private void RefreshInstances()
    {
        string[] current;
        try
        {
            current = EnumerateInstances();
        }
        catch
        {
            return;
        }

        var currentSet = current.ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var stale in _counters.Keys.Where(k => !currentSet.Contains(k)).ToList())
        {
            var pair = _counters[stale];
            try { pair.Read.Dispose(); } catch { }
            try { pair.Write.Dispose(); } catch { }
            _counters.Remove(stale);
        }
        foreach (var instance in current)
        {
            if (!_counters.ContainsKey(instance))
            {
                TryAddCounters(instance);
            }
        }
        VerifyCounterTypes(current);
    }

    private void TryAddCounters(string instance)
    {
        try
        {
            var read = new PerformanceCounter(CategoryName, ReadCounterName, instance, readOnly: true);
            var write = new PerformanceCounter(CategoryName, WriteCounterName, instance, readOnly: true);
            _counters[instance] = (read, write);
            // 首次读取会建立计数器采样状态;失败由 Read 的 null 语义接手。
            _ = read.RawValue;
            _ = write.RawValue;
        }
        catch
        {
            // 单个实例不可用不阻断其他物理盘。
        }
    }

    private void VerifyCounterTypes(string[] instances)
    {
        if (_counterTypeVerified || instances.Length == 0) return;
        if (!_counters.TryGetValue(instances[0], out var pair)) return;

        var accepted = new[]
        {
            PerformanceCounterType.RateOfCountsPerSecond64,
            PerformanceCounterType.CounterDelta64
        };
        if (!accepted.Contains(pair.Read.CounterType) || !accepted.Contains(pair.Write.CounterType))
        {
            throw new InvalidOperationException(
                L.Format("PhysicalDisk.Counter.TypeMismatch", pair.Read.CounterType, pair.Write.CounterType));
        }
        _counterTypeVerified = true;
    }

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
}
