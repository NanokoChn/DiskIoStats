using DiskIoStats.Anomaly;

namespace DiskIoStats.Stats;

public readonly record struct TimeSlotKey(string DiskId, int Weekday, int Hour, AnomalyDirection Direction);

/// <summary>小时 × 星期 P95 缓存。仅供 SustainedHigh 叠加，不替换 Burst/LowSustained。</summary>
public sealed class TimeSlotBaseline
{
    public const int MinLearningDays = 7;
    public const int DefaultLookbackDays = 14;

    private readonly Dictionary<TimeSlotKey, long> _p95 = new();
    private readonly object _gate = new();
    private int _distinctDays;

    public int DistinctDays
    {
        get { lock (_gate) return _distinctDays; }
    }

    public bool IsReady
    {
        get { lock (_gate) return _distinctDays >= MinLearningDays; }
    }

    public int DaysRemaining
    {
        get { lock (_gate) return Math.Max(0, MinLearningDays - _distinctDays); }
    }

    public static int Weekday(DateTime localTime) => (int)localTime.DayOfWeek;

    public static int ClampMinuteRetentionDays(int days)
    {
        if (days <= 0)
        {
            return 90;
        }

        return Math.Clamp(days, 14, 365);
    }

    public static int ClampLookbackDays(int days, int minuteRetentionDays)
    {
        var cap = Math.Clamp(minuteRetentionDays, 14, 365);
        return Math.Clamp(days, 7, cap);
    }

    public void Replace(IReadOnlyList<TimeSlotSample> samples)
    {
        lock (_gate)
        {
            _p95.Clear();
            _distinctDays = samples
                .Select(s => s.MinuteStart.Date)
                .Distinct()
                .Count();

            foreach (var group in samples.GroupBy(s => new TimeSlotKey(
                         s.DiskId,
                         Weekday(s.MinuteStart),
                         s.MinuteStart.Hour,
                         s.Direction)))
            {
                _p95[group.Key] = PercentileUtil.P95(group.Select(x => x.AvgBytesPerSec).ToList());
            }
        }
    }

    public bool TryGetP95(string diskId, AnomalyDirection direction, DateTime localTime, out long p95)
    {
        var key = new TimeSlotKey(diskId, Weekday(localTime), localTime.Hour, direction);
        lock (_gate)
        {
            return _p95.TryGetValue(key, out p95) && p95 > 0;
        }
    }

    /// <summary>SustainedHigh 门槛 = max(固定阈值, 槽位 P95)。未就绪则退回固定阈值。</summary>
    public long ResolveSustainedHighThreshold(long fixedThreshold, string diskId, AnomalyDirection direction, DateTime localTime)
    {
        if (!IsReady || !TryGetP95(diskId, direction, localTime, out var p95))
        {
            return fixedThreshold;
        }

        return Math.Max(fixedThreshold, p95);
    }
}

public readonly record struct TimeSlotSample(
    string DiskId,
    DateTime MinuteStart,
    AnomalyDirection Direction,
    long AvgBytesPerSec);
