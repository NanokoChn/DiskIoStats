namespace DiskIoStats.Stats;

/// <summary>线性插值百分位。SQLite 无 PERCENTILE，分时基线在内存计算。</summary>
public static class PercentileUtil
{
    public static long P95(IReadOnlyList<long> samples)
    {
        return Compute(samples, 0.95);
    }

    public static long Compute(IReadOnlyList<long> samples, double percentile)
    {
        if (samples is null || samples.Count == 0)
        {
            return 0;
        }

        var sorted = samples.OrderBy(v => v).ToArray();
        if (sorted.Length == 1)
        {
            return sorted[0];
        }

        var rank = percentile * (sorted.Length - 1);
        var lo = (int)Math.Floor(rank);
        var hi = (int)Math.Ceiling(rank);
        if (lo == hi)
        {
            return sorted[lo];
        }

        var weight = rank - lo;
        return (long)Math.Round(sorted[lo] * (1 - weight) + sorted[hi] * weight);
    }
}
