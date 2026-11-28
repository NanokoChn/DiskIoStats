namespace DiskIoStats.Stats;

/// <summary>一次物理盘有效区间,按采样结束时刻归入 UTC 分钟。</summary>
internal sealed record PhysicalDiskMinuteSample(
    long SessionId,
    string DeviceKey,
    string Label,
    DateTime TimestampUtc,
    long ReadBytes,
    long WriteBytes,
    long PeakReadBps,
    long PeakWriteBps);

/// <summary>带版本号的分钟桶快照行;版本用于写入成功后只确认未再变化的桶。</summary>
internal sealed record PhysicalDiskMinuteBucket(History.PhysicalDiskMinuteStat Stat, long Version);

/// <summary>
/// 物理盘分钟桶累加器。只接收有效区间(包括实测 0/0),缺测不调用 Add。
/// 同一分钟多次采样合并成一个完整桶;写入成功后才按版本确认,失败保留待重试。
/// </summary>
internal sealed class PhysicalDiskMinuteAccumulator
{
    private readonly object _gate = new();
    private readonly Dictionary<BucketKey, Bucket> _buckets = new();
    private long _version;

    public bool HasPending
    {
        get
        {
            lock (_gate)
            {
                return _buckets.Count > 0;
            }
        }
    }

    public void Add(PhysicalDiskMinuteSample sample)
    {
        if (sample.SessionId <= 0 || string.IsNullOrWhiteSpace(sample.DeviceKey)) return;
        var minute = FloorToMinuteUtc(sample.TimestampUtc);
        lock (_gate)
        {
            var key = new BucketKey(sample.SessionId, sample.DeviceKey, minute);
            if (!_buckets.TryGetValue(key, out var bucket))
            {
                bucket = new Bucket();
                _buckets[key] = bucket;
            }
            bucket.ReadBytes += Math.Max(0, sample.ReadBytes);
            bucket.WriteBytes += Math.Max(0, sample.WriteBytes);
            bucket.PeakReadBps = Math.Max(bucket.PeakReadBps, sample.PeakReadBps);
            bucket.PeakWriteBps = Math.Max(bucket.PeakWriteBps, sample.PeakWriteBps);
            bucket.SampleCount++;
            bucket.Label = sample.Label;
            bucket.Version = ++_version;
        }
    }

    /// <summary>快照并移除?不:只返回已闭合(<paramref name="currentMinuteUtc"/>)的桶,待写成功后确认。</summary>
    public IReadOnlyList<PhysicalDiskMinuteBucket> SnapshotClosed(DateTime currentMinuteUtc)
    {
        var current = FloorToMinuteUtc(currentMinuteUtc);
        lock (_gate)
        {
            return BuildSnapshot(key => key.MinuteUtc < current);
        }
    }

    /// <summary>快照全部桶,供暂停/关闭尾段提交;不改变累加器状态。</summary>
    public IReadOnlyList<PhysicalDiskMinuteBucket> SnapshotAll()
    {
        lock (_gate)
        {
            return BuildSnapshot(static _ => true);
        }
    }

    /// <summary>
    /// 写入成功后确认快照。只有版本未变化的桶才会被移除;
    /// <paramref name="removeCurrentMinute"/>=false 时保留当前分钟桶(暂停后同一分钟续采会合并覆盖)。
    /// </summary>
    public void Acknowledge(
        IReadOnlyList<PhysicalDiskMinuteBucket> snapshot,
        DateTime currentMinuteUtc,
        bool removeCurrentMinute)
    {
        var current = FloorToMinuteUtc(currentMinuteUtc);
        lock (_gate)
        {
            foreach (var item in snapshot)
            {
                var key = new BucketKey(
                    item.Stat.SessionId, item.Stat.DeviceKey, item.Stat.MinuteStartUtc);
                if (!_buckets.TryGetValue(key, out var bucket) || bucket.Version != item.Version)
                {
                    continue;
                }
                if (!removeCurrentMinute && key.MinuteUtc >= current)
                {
                    continue;
                }
                _buckets.Remove(key);
            }
        }
    }

    public void Clear()
    {
        lock (_gate)
        {
            _buckets.Clear();
        }
    }

    internal static DateTime FloorToMinuteUtc(DateTime value)
    {
        var utc = value.Kind switch
        {
            DateTimeKind.Utc => value,
            DateTimeKind.Local => value.ToUniversalTime(),
            _ => DateTime.SpecifyKind(value, DateTimeKind.Utc)
        };
        return new DateTime(utc.Year, utc.Month, utc.Day, utc.Hour, utc.Minute, 0, DateTimeKind.Utc);
    }

    private IReadOnlyList<PhysicalDiskMinuteBucket> BuildSnapshot(Func<BucketKey, bool> predicate)
    {
        var rows = new List<PhysicalDiskMinuteBucket>(_buckets.Count);
        foreach (var (key, bucket) in _buckets)
        {
            if (!predicate(key)) continue;
            rows.Add(new PhysicalDiskMinuteBucket(
                new History.PhysicalDiskMinuteStat(
                    key.SessionId,
                    key.DeviceKey,
                    bucket.Label,
                    key.MinuteUtc,
                    bucket.ReadBytes,
                    bucket.WriteBytes,
                    bucket.PeakReadBps,
                    bucket.PeakWriteBps,
                    bucket.SampleCount),
                bucket.Version));
        }
        rows.Sort(static (a, b) =>
        {
            var byMinute = a.Stat.MinuteStartUtc.CompareTo(b.Stat.MinuteStartUtc);
            return byMinute != 0
                ? byMinute
                : string.CompareOrdinal(a.Stat.DeviceKey, b.Stat.DeviceKey);
        });
        return rows;
    }

    private readonly record struct BucketKey(long SessionId, string DeviceKey, DateTime MinuteUtc);

    private sealed class Bucket
    {
        public string Label = string.Empty;
        public long ReadBytes;
        public long WriteBytes;
        public long PeakReadBps;
        public long PeakWriteBps;
        public int SampleCount;
        public long Version;
    }
}
