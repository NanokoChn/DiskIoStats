using DiskIoStats.Models;
using DiskIoStats.Stats;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class StatsAggregatorTests
{
    [TestMethod]
    public void AddSample_UsesActualDeltaSecondsForDiskTotals()
    {
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        aggregator.AddSample(new DiskSample("C:", 100, 200, now));
        aggregator.AddSample(new DiskSample("C:", 100, 200, now.AddSeconds(10)));

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(1100, acc.SinceStartReadBytes);
        Assert.AreEqual(2200, acc.SinceStartWriteBytes);
    }

    [TestMethod]
    public void AddSample_RemovesExpiredSamplesFromLastHourWindow()
    {
        // M-09:deltaSeconds 超过 max(10×采样周期, 60s) 时回落到采样周期,
        // 故测试用接近采样周期的时间差,避免触发上限夹值。
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 60);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        // 三个样本各间隔 60s(=采样周期),写入速度 10 B/s
        // 第一个样本 delta=60s -> 600 bytes;第二、三个同理
        // 窗口1小时:三个样本都在窗口内,LastHourWriteBytes = 600*3 = 1800
        aggregator.AddSample(new DiskSample("C:", 0, 10, now));
        aggregator.AddSample(new DiskSample("C:", 0, 10, now.AddSeconds(60)));
        aggregator.AddSample(new DiskSample("C:", 0, 10, now.AddSeconds(120)));

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(1_800, acc.LastHourWriteBytes);
    }

    /// <summary>
    /// M-09:系统睡眠/长时间挂起后 Δt 超限时应回落到采样周期,
    /// 不把整个睡眠时长乘入速率导致累计量暴涨。
    /// </summary>
    [TestMethod]
    public void AddSample_ClampsExcessiveDeltaSecondsToSampleInterval()
    {
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 5);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        aggregator.AddSample(new DiskSample("C:", 100, 0, now));
        // 睡眠 2 小时后恢复:Δt=7200s 远超上限 max(50, 60)=60s,应回落到 5s
        aggregator.AddSample(new DiskSample("C:", 100, 0, now.AddHours(2)));

        var acc = aggregator.GetAccumulators()["C:"];
        // 预期:100 * 5(首个样本 delta=采样周期) + 100 * 5(超限回落) = 1000
        Assert.AreEqual(1_000, acc.SinceStartReadBytes);
    }

    [TestMethod]
    public void AddSample_ResetsTodayTotalsWhenLocalDateChanges()
    {
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 60);

        aggregator.AddSample(new DiskSample("C:", 0, 10, new DateTime(2026, 7, 4, 23, 59, 0)));
        aggregator.AddSample(new DiskSample("C:", 0, 10, new DateTime(2026, 7, 5, 0, 0, 0)));

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(600, acc.TodayWriteBytes);
        Assert.AreEqual(1200, acc.SinceStartWriteBytes);
    }

    [TestMethod]
    public void DiskAccumulator_ResetSinceStartKeepsLastHourAndTodayTotals()
    {
        var acc = new DiskAccumulator(maxSpeedPoints: 60);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        acc.ApplySample(0, 10, 60, now, TimeSpan.FromHours(1));

        acc.ResetSinceStart();

        Assert.AreEqual(0, acc.SinceStartWriteBytes);
        Assert.AreEqual(600, acc.LastHourWriteBytes);
        Assert.AreEqual(600, acc.TodayWriteBytes);
    }

    [TestMethod]
    public void AddSample_PrefersExactIntervalBytesOverRateIntegration()
    {
        // 回归:速率被采样间隙摊薄为 0 时(实测 211 MB 亚秒级突发 NextValue() 读作 0),
        // 采集器差分出的区间字节仍必须完整计入累计量。
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        aggregator.AddSample(new DiskSample("C:", 0, 0, now)
        {
            IntervalReadBytes = 5_000_000,
            IntervalWriteBytes = 211_005_440
        });

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(5_000_000, acc.SinceStartReadBytes);
        Assert.AreEqual(211_005_440, acc.SinceStartWriteBytes);
        Assert.AreEqual(211_005_440, acc.LastHourWriteBytes);
        Assert.AreEqual(211_005_440, acc.TodayWriteBytes);
    }

    [TestMethod]
    public void AddSample_ExactIntervalBytes_AreNotCappedByLongDeltaSeconds()
    {
        // 回归:估算口径下 M-09 会把超长 Δt 回落到采样周期,导致睡眠/挂起期间的字节被丢弃。
        // 精确区间字节直接计入,不受 Δt 钳制影响。
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        aggregator.AddSample(new DiskSample("C:", 100, 100, now)
        {
            IntervalReadBytes = 100,
            IntervalWriteBytes = 100
        });
        aggregator.AddSample(new DiskSample("C:", 100, 100, now.AddHours(3))
        {
            IntervalReadBytes = 200,
            IntervalWriteBytes = 300
        });

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(300, acc.SinceStartReadBytes);
        Assert.AreEqual(400, acc.SinceStartWriteBytes);
    }

    [TestMethod]
    public void AddSample_WithoutIntervalBytes_KeepsRateIntegration()
    {
        // 兼容:未提供区间字节的采集器(含测试桩)仍按 rate × Δt 估算,行为与改动前一致。
        var aggregator = new StatsAggregator(sampleIntervalSeconds: 1);
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        aggregator.AddSample(new DiskSample("C:", 100, 200, now));
        aggregator.AddSample(new DiskSample("C:", 100, 200, now.AddSeconds(10)));

        var acc = aggregator.GetAccumulators()["C:"];
        Assert.AreEqual(1100, acc.SinceStartReadBytes);
        Assert.AreEqual(2200, acc.SinceStartWriteBytes);
    }
}
