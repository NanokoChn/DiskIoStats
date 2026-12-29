using DiskIoStats.Collector;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class WmiPhysicalDiskTopologyProviderTests
{
    [TestMethod]
    public void Refresh_FailureStopsPresentingStaleTopologyAndRecoveryAdvancesRevision()
    {
        var fail = false;
        var known = new PhysicalDiskTopologySnapshot(
            new[]
            {
                new PhysicalDiskDescriptor(3, "uuid", "disk-a", "测试 SSD", new[] { "C:" })
            },
            IsKnown: true,
            StatusText: null);
        using var provider = new WmiPhysicalDiskTopologyProvider(() =>
            fail ? throw new InvalidOperationException("模拟 WMI 不可用") : known);

        provider.RefreshSynchronouslyForTesting();
        var first = provider.GetSnapshot();
        Assert.IsTrue(first.IsKnown);
        Assert.AreEqual(1, first.Revision);

        fail = true;
        provider.RefreshSynchronouslyForTesting();
        var failed = provider.GetSnapshot();
        Assert.IsFalse(failed.IsKnown, "刷新失败不得把旧清单继续当作已确认身份");
        Assert.AreEqual(0, failed.Devices.Count);
        StringAssert.Contains(failed.StatusText, "WMI");

        fail = false;
        provider.RefreshSynchronouslyForTesting();
        var recovered = provider.GetSnapshot();
        Assert.IsTrue(recovered.IsKnown);
        Assert.AreEqual(2, recovered.Revision, "成功刷新必须递增版本以解除身份待确认");
        Assert.AreEqual(1, recovered.Devices.Count);
    }

    /// <summary>
    /// H-9 回归:刷新在途期间(可能已读到换盘前旧清单)收到 RequestRefresh 不得被静默丢弃。
    /// 第一次陈旧返回不得推进 Revision,必须自动补刷一轮,由新清单推进 Revision。
    /// </summary>
    [TestMethod]
    public void RequestRefreshDuringInFlightQuery_StaleSnapshotDoesNotAdvanceRevision_AndRefreshesAgain()
    {
        using var firstQueryStarted = new ManualResetEventSlim(false);
        using var releaseFirstQuery = new ManualResetEventSlim(false);
        using var secondQueryStarted = new ManualResetEventSlim(false);
        using var releaseSecondQuery = new ManualResetEventSlim(false);
        var queryCount = 0;
        var oldSnapshot = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-a", "旧盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);
        var newSnapshot = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-b", "新盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);

        using var provider = new WmiPhysicalDiskTopologyProvider(() =>
        {
            var call = Interlocked.Increment(ref queryCount);
            if (call == 1)
            {
                firstQueryStarted.Set();
                releaseFirstQuery.Wait(TimeSpan.FromSeconds(10));
                return oldSnapshot;
            }
            secondQueryStarted.Set();
            releaseSecondQuery.Wait(TimeSpan.FromSeconds(10));
            return newSnapshot;
        });

        try
        {
            provider.RequestRefresh();
            Assert.IsTrue(firstQueryStarted.Wait(TimeSpan.FromSeconds(10)), "首次刷新查询应已开始");

            // 模拟首次查询在途期间发生换盘/计数回退并请求刷新
            provider.RequestRefresh();
            releaseFirstQuery.Set();

            Assert.IsTrue(secondQueryStarted.Wait(TimeSpan.FromSeconds(10)), "在途期间的刷新请求应触发补刷");
            Assert.AreEqual(2, Volatile.Read(ref queryCount), "应已启动第二次查询");
            var duringSecondQuery = provider.GetSnapshot();
            Assert.IsFalse(duringSecondQuery.IsKnown,
                "R-H2:从初始 null 状态恢复时,被取代的陈旧成功快照不得提前发布为 IsKnown=true");
            Assert.AreEqual(0, duringSecondQuery.Revision, "陈旧首次返回不得推进身份确认版本");
            Assert.AreEqual(0, duringSecondQuery.Devices.Count, "补刷完成前不应暴露陈旧清单");

            releaseSecondQuery.Set();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var final = provider.GetSnapshot();
            while (!final.IsKnown && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
                final = provider.GetSnapshot();
            }

            Assert.AreEqual(2, Volatile.Read(ref queryCount), "补刷只应进行一次");
            Assert.IsTrue(final.IsKnown, "补刷完成后应发布已确认清单");
            Assert.AreEqual(1, final.Revision, "补刷返回新清单后才推进版本一次");
            Assert.AreEqual("disk-b", final.Devices[0].UniqueId, "最终应发布补刷后的新清单");
        }
        finally
        {
            releaseFirstQuery.Set();
            releaseSecondQuery.Set();
        }
    }

    /// <summary>
    /// R-H2 回归:从失败态出发,恢复查询在途期间收到新 RequestRefresh,旧的 IsKnown=true 结果
    /// 不得提前发布(必须保留失败状态),直到紧接着的补刷完成才变为 IsKnown=true 并推进 Revision。
    /// </summary>
    [TestMethod]
    public void RequestRefreshDuringInFlightRecovery_DoesNotPublishStaleKnownSnapshot()
    {
        using var recoveryQueryStarted = new ManualResetEventSlim(false);
        using var releaseRecoveryQuery = new ManualResetEventSlim(false);
        using var refillQueryStarted = new ManualResetEventSlim(false);
        using var releaseRefillQuery = new ManualResetEventSlim(false);
        var queryCount = 0;
        var staleKnown = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-old", "旧盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);
        var freshKnown = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-new", "新盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);
        var failure = new PhysicalDiskTopologySnapshot(
            Array.Empty<PhysicalDiskDescriptor>(), IsKnown: false, StatusText: "WMI 暂不可用");

        using var provider = new WmiPhysicalDiskTopologyProvider(() =>
        {
            var call = Interlocked.Increment(ref queryCount);
            if (call == 1) return failure;
            if (call == 2)
            {
                recoveryQueryStarted.Set();
                releaseRecoveryQuery.Wait(TimeSpan.FromSeconds(10));
                return staleKnown;
            }
            refillQueryStarted.Set();
            releaseRefillQuery.Wait(TimeSpan.FromSeconds(10));
            return freshKnown;
        });

        try
        {
            // 先发布失败态
            provider.RefreshSynchronouslyForTesting();
            var failed = provider.GetSnapshot();
            Assert.IsFalse(failed.IsKnown);
            Assert.AreEqual("WMI 暂不可用", failed.StatusText);
            Assert.AreEqual(0, failed.Revision);

            // 从失败态恢复的查询在途,期间又收到新的 RequestRefresh
            provider.RequestRefresh();
            Assert.IsTrue(recoveryQueryStarted.Wait(TimeSpan.FromSeconds(10)), "恢复查询应已开始");
            provider.RequestRefresh();
            releaseRecoveryQuery.Set();

            Assert.IsTrue(refillQueryStarted.Wait(TimeSpan.FromSeconds(10)), "被取代的恢复查询返回后应立即补刷");
            Assert.AreEqual(3, Volatile.Read(ref queryCount), "应启动第三轮补刷查询");
            var duringRefill = provider.GetSnapshot();
            Assert.IsFalse(duringRefill.IsKnown,
                "R-H2:补刷完成前不得提前发布被取代的陈旧已知清单");
            Assert.AreEqual(0, duringRefill.Revision, "陈旧恢复结果不得推进版本");
            Assert.AreEqual(0, duringRefill.Devices.Count, "失败态下不得提前暴露陈旧设备清单");
            Assert.AreEqual("WMI 暂不可用", duringRefill.StatusText,
                "补刷完成前应保留原失败状态,不得清掉 _lastRefreshFailed");

            releaseRefillQuery.Set();
            var deadline = DateTime.UtcNow.AddSeconds(10);
            var final = provider.GetSnapshot();
            while (!final.IsKnown && DateTime.UtcNow < deadline)
            {
                Thread.Sleep(20);
                final = provider.GetSnapshot();
            }

            Assert.IsTrue(final.IsKnown, "补刷完成后才发布 IsKnown=true");
            Assert.AreEqual(1, final.Revision, "补刷完成后应推进版本");
            Assert.AreEqual("disk-new", final.Devices[0].UniqueId);
        }
        finally
        {
            releaseRecoveryQuery.Set();
            releaseRefillQuery.Set();
        }
    }

    /// <summary>
    /// R-H2 回归:在途查询期间已置位待补刷时调用 Dispose,查询返回后不得再启动补刷查询。
    /// </summary>
    [TestMethod]
    public void Dispose_DuringInFlightQuery_DoesNotStartFollowUpRefresh()
    {
        using var queryStarted = new ManualResetEventSlim(false);
        using var releaseQuery = new ManualResetEventSlim(false);
        var queryCount = 0;
        var known = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-a", "测试盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);

        var provider = new WmiPhysicalDiskTopologyProvider(() =>
        {
            Interlocked.Increment(ref queryCount);
            queryStarted.Set();
            releaseQuery.Wait(TimeSpan.FromSeconds(10));
            return known;
        });

        try
        {
            provider.RequestRefresh();
            Assert.IsTrue(queryStarted.Wait(TimeSpan.FromSeconds(10)), "首次查询应已开始");
            provider.RequestRefresh(); // 置位待补刷

            provider.Dispose();
            releaseQuery.Set();

            // 给潜在补刷任务留出启动窗口;若错误地启动补刷会立即递增 queryCount。
            Thread.Sleep(200);
            Assert.AreEqual(1, Volatile.Read(ref queryCount),
                "Dispose 后在途查询结束不得再启动补刷查询");
            var afterDispose = provider.GetSnapshot();
            Assert.IsFalse(afterDispose.IsKnown, "Dispose 后不得发布在途查询结果");
        }
        finally
        {
            releaseQuery.Set();
            provider.Dispose();
        }
    }

    /// <summary>
    /// R-H2 边界兜底:查询委托意外返回 null 时按失败快照处理,不得让刷新状态机永久卡死。
    /// </summary>
    [TestMethod]
    public void Refresh_NullSnapshot_IsTreatedAsFailureAndRecovers()
    {
        var queryCount = 0;
        var known = new PhysicalDiskTopologySnapshot(
            new[] { new PhysicalDiskDescriptor(0, "uuid", "disk-a", "测试盘", Array.Empty<string>()) },
            IsKnown: true,
            StatusText: null);
        using var provider = new WmiPhysicalDiskTopologyProvider(() =>
            Interlocked.Increment(ref queryCount) == 1 ? null! : known);

        provider.RefreshSynchronouslyForTesting();
        var failed = provider.GetSnapshot();
        Assert.IsFalse(failed.IsKnown, "查询返回 null 应按失败快照处理");
        Assert.AreEqual(0, failed.Devices.Count);

        provider.RefreshSynchronouslyForTesting();
        var recovered = provider.GetSnapshot();
        Assert.IsTrue(recovered.IsKnown, "null 失败后下一次刷新应正常恢复");
        Assert.AreEqual(1, recovered.Revision);
    }
}
