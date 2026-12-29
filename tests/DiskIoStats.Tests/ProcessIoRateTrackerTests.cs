using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ProcessIoRateTrackerTests
{
    [TestMethod]
    public void Update_ReturnsNoSampleForFirstSnapshot()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now)
        });

        Assert.AreEqual(0, samples.Count);
    }

    [TestMethod]
    public void Update_ComputesPeriodBytesAndBytesPerSecondFromCounterDelta()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 500, 800, now.AddSeconds(2), startTime)
        });

        Assert.AreEqual(1, samples.Count);
        Assert.AreEqual(10, samples[0].Pid);
        Assert.AreEqual("app", samples[0].ProcessName);
        Assert.AreEqual(@"C:\Tools\app.exe", samples[0].ExecutablePath);
        Assert.AreEqual(400, samples[0].ReadBytes);
        Assert.AreEqual(600, samples[0].WriteBytes);
        Assert.AreEqual(200, samples[0].ReadBytesPerSec);
        Assert.AreEqual(300, samples[0].WriteBytesPerSec);
    }

    [TestMethod]
    public void Update_RemovesExitedProcessesAndDoesNotThrow()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime),
            new ProcessIoCounterSnapshot(11, "gone", @"C:\Tools\gone.exe", 100, 200, now, startTime)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 200, 400, now.AddSeconds(1), startTime)
        });

        Assert.AreEqual(1, samples.Count);
        Assert.AreEqual(10, samples[0].Pid);
    }

    [TestMethod]
    public void Update_IgnoresCounterRollbackWithoutNegativeSample()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 1000, 1000, now)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 900, 1100, now.AddSeconds(1))
        });

        Assert.AreEqual(0, samples.Count);
    }

    [TestMethod]
    public void Update_TreatsReusedPidAfterExitAsFirstSnapshot()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "old", @"C:\Tools\old.exe", 1000, 1000, now)
        });
        tracker.Update(Array.Empty<ProcessIoCounterSnapshot>());

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "new", @"C:\Tools\new.exe", 50, 50, now.AddSeconds(2))
        });

        Assert.AreEqual(0, samples.Count);
    }

    [TestMethod]
    public void Update_PropagatesStartTimeToSample()
    {
        // StartTime(进程启动时间)需从 counter snapshot 透传到 sample,供侧栏"运行时间"显示。
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 500, 800, now.AddSeconds(2), startTime)
        });

        Assert.AreEqual(1, samples.Count);
        Assert.AreEqual(startTime, samples[0].StartTime);
    }

    /// <summary>
    /// P2-4:双方 StartTime 均为 null 时,旧实现回退到名称/路径相等并算差分,可能对 PID 复用(同名应用)产出失真样本。
    /// 修复后任一 StartTime 缺失即视为无法证明同进程,只更新基线、不产出样本。
    /// (原 Update_PropagatesNullStartTimeToSample 期望 1 样本是 P2-4 要修的失真行为。)
    /// </summary>
    [TestMethod]
    public void Update_BothNullStartTime_NoSample_OnlyUpdatesBaseline()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, null)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 500, 800, now.AddSeconds(2), null)
        });

        Assert.AreEqual(0, samples.Count, "任一 StartTime 缺失时不应产出差分样本,只更新基线");
    }

    /// <summary>
    /// P2-4:previous 有 StartTime、snapshot 为 null(反之亦然)时,无法证明同进程,不产出样本。
    /// </summary>
    [TestMethod]
    public void Update_OneNullStartTime_OtherPresent_NoSample()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);

        // previous 有 StartTime,snapshot 为 null
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });
        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 500, 800, now.AddSeconds(2), null)
        });
        Assert.AreEqual(0, samples.Count, "snapshot.StartTime 缺失时不应产出样本");

        // 反向:previous 为 null,snapshot 有 StartTime
        tracker.Reset();
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, null)
        });
        samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 500, 800, now.AddSeconds(2), startTime)
        });
        Assert.AreEqual(0, samples.Count, "previous.StartTime 缺失时不应产出样本");
    }

    /// <summary>
    /// P2 回归:睡眠/休眠恢复后首个差分的 Δt 覆盖整个睡眠区间(无上限),
    /// 睡眠期间累计字节被一次性折算进恢复时刻的单个样本。修复后 Δt 超过
    /// MaxDeltaSeconds 视为基线过期:仅更新基线、不产出样本,下一周期恢复正常差分。
    /// </summary>
    [TestMethod]
    public void Update_DeltaExceedsMaxWindow_NoSample_ThenResumesNormally()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        // 模拟睡眠 1 小时后的首个采样:Δt 远超上限,不得产出样本
        var afterSleep = now.AddHours(1);
        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 5_000_000, 8_000_000, afterSleep, startTime)
        });
        Assert.AreEqual(0, samples.Count, "Δt 超上限(睡眠恢复)不应产出样本,避免睡眠期累计误归因到单个样本");

        // 基线已更新:下一周期正常差分
        samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 5_000_400, 8_000_600, afterSleep.AddSeconds(2), startTime)
        });
        Assert.AreEqual(1, samples.Count, "基线更新后下一周期应恢复正常差分");
        Assert.AreEqual(400, samples[0].ReadBytes);
        Assert.AreEqual(600, samples[0].WriteBytes);
    }

    /// <summary>P2:恰好等于上限的 Δt 仍应产出样本(边界内)。</summary>
    [TestMethod]
    public void Update_DeltaAtMaxWindow_StillProducesSample()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 400, 500,
                now.AddSeconds(ProcessIoRateTracker.MaxDeltaSeconds), startTime)
        });

        Assert.AreEqual(1, samples.Count, "Δt 等于上限时仍在窗口内,应正常差分");
    }

    [TestMethod]
    public void Update_PidReuseBothNullStartTimeNewCountersBelowOld_NoSample()
    {
        // O2 回归保护:PID 复用且双方 StartTime 均为 null 时,若新进程累计 < 旧进程累计
        // (计数器被新进程重置),单调守卫 snapshot.ReadBytes >= previous.ReadBytes 应跳过本周期,不产生失真样本。
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "old", @"C:\Tools\old.exe", 1000, 1000, now, null)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "new", @"C:\Tools\new.exe", 50, 50, now.AddSeconds(2), null)
        });

        Assert.AreEqual(0, samples.Count);
    }

    [TestMethod]
    public void Update_PidReuseBothNullStartTimeNewCountersAboveOld_NoSample()
    {
        // O2 回归保护:双方 StartTime 均不可用时,名称/路径变化仍可识别 PID 已被复用。
        // 新进程的累计计数可能高于旧进程,不能据此计算跨进程差分。
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "old", @"C:\Tools\old.exe", 10, 10, now, null)
        });

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "new", @"C:\Tools\new.exe", 5000, 5000, now.AddSeconds(5), null)
        });

        Assert.AreEqual(0, samples.Count);
    }

    [TestMethod]
    public void UpdateAndReset_ConcurrentCalls_DoNotCorruptBaseline()
    {
        // 回归(审查 P1-3):关闭采集时 Reset 可能与后台 Update 并发;
        // 修复前 Dictionary 无锁,存在并发读写损坏风险。
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);

        var updater = Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++)
            {
                tracker.Update(new[]
                {
                    new ProcessIoCounterSnapshot(
                        10, "app", @"C:\Tools\app.exe",
                        (ulong)(i * 100), (ulong)(i * 200), now.AddSeconds(i), startTime)
                });
            }
        });
        var resetter = Task.Run(() =>
        {
            for (var i = 0; i < 2_000; i++) tracker.Reset();
        });

        Task.WaitAll(updater, resetter);

        tracker.Reset();
        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 999_999, 999_999, now.AddHours(1), startTime)
        });
        Assert.AreEqual(0, samples.Count, "并发 Reset 后首帧仍应只建基线");
    }

    [TestMethod]
    public void Update_ShortIntervalBelowMinRateDelta_ClampsDenominator()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        // Δt = 0.05s < MinRateDeltaSeconds(0.2s):速率分母应钳制到 0.2s,避免 4 倍速率放大
        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 200, 400, now.AddMilliseconds(50), startTime)
        });

        Assert.AreEqual(1, samples.Count);
        Assert.AreEqual(100, samples[0].ReadBytes);
        Assert.AreEqual(200, samples[0].WriteBytes);
        Assert.AreEqual(500, samples[0].ReadBytesPerSec, "100 字节 / 0.2s = 500 B/s");
        Assert.AreEqual(1000, samples[0].WriteBytesPerSec, "200 字节 / 0.2s = 1000 B/s");
    }

    [TestMethod]
    public void Reset_DiscardsPauseWindowSoNextUpdateDoesNotIncludePausedIo()
    {
        var tracker = new ProcessIoRateTracker();
        var now = new DateTime(2026, 7, 4, 12, 0, 0);
        var startTime = new DateTime(2026, 7, 4, 10, 0, 0);
        tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 100, 200, now, startTime)
        });

        tracker.Reset();

        var samples = tracker.Update(new[]
        {
            new ProcessIoCounterSnapshot(10, "app", @"C:\Tools\app.exe", 5000, 8000, now.AddSeconds(60), startTime)
        });

        Assert.AreEqual(0, samples.Count, "暂停恢复后首样本只更新基线,不得把暂停期间 I/O 折算进去");
    }
}
