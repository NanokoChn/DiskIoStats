using DiskIoStats.Ipc;

namespace DiskIoStats.Tests;

/// <summary>
/// IpcReconnectCoordinator 状态机单元测试(工作包 A P0-1)。
///
/// 覆盖审查报告必测场景:
/// 1. 初始状态允许立即连接
/// 2. 第一次真实失败后计数为 1,下一次时间为 now + 1s
/// 3. 退避期间多次 tick 不增加计数
/// 4. 第二次真实失败后退避为 2 秒
/// 5. 第五次以后退避封顶 16 秒
/// 6. 成功后计数归零
/// 7. 达到 10 次后停止自动尝试
/// 8. 手动关闭功能后状态完全重置
///
/// 所有测试不依赖真实时间等待,不使用 Thread.Sleep,不引入 mock 库。
/// </summary>
[TestClass]
public sealed class IpcReconnectCoordinatorTests
{
    /// <summary>固定基准时间,所有测试基于此时间推进,避免依赖真实时钟。</summary>
    private static readonly DateTime T0 = new DateTime(2026, 7, 14, 12, 0, 0, DateTimeKind.Utc);

    [TestMethod]
    public void Initial_CanAttemptImmediately()
    {
        // 场景1:初始状态允许立即连接
        var coordinator = new IpcReconnectCoordinator();
        Assert.AreEqual(0, coordinator.FailureCount);
        Assert.IsTrue(coordinator.CanAttempt(T0), "初始状态应允许立即重连");
        Assert.IsFalse(coordinator.IsExhausted);
    }

    [TestMethod]
    public void FirstFailure_CountIs1_NextAttemptAtPlus1s()
    {
        // 场景2:第一次真实失败后计数为 1,下一次时间为 now + 1s
        var coordinator = new IpcReconnectCoordinator();
        coordinator.RecordFailure(T0);

        Assert.AreEqual(1, coordinator.FailureCount);
        Assert.AreEqual(T0.AddSeconds(1), coordinator.NextAttemptAt);
        Assert.IsFalse(coordinator.CanAttempt(T0), "退避窗口内不应允许重连");
        Assert.IsFalse(coordinator.CanAttempt(T0.AddMilliseconds(999)), "1s 退避未满");
        Assert.IsTrue(coordinator.CanAttempt(T0.AddSeconds(1)), "1s 退避满后应允许");
    }

    [TestMethod]
    public void BackoffWindow_DoesNotIncrementCount()
    {
        // 场景3:退避期间多次 tick 不增加计数
        // 模拟 UI 定时器在退避窗口内多次调用 CanAttempt(不调用 RecordFailure)
        var coordinator = new IpcReconnectCoordinator();
        coordinator.RecordFailure(T0);  // 第一次失败,退避 1s

        // 模拟 1 秒 tick 在退避窗口内调用 CanAttempt 3 次
        Assert.IsFalse(coordinator.CanAttempt(T0));
        Assert.IsFalse(coordinator.CanAttempt(T0));
        Assert.IsFalse(coordinator.CanAttempt(T0));

        // 计数仍为 1,退避窗口未消耗额外尝试次数
        Assert.AreEqual(1, coordinator.FailureCount, "退避窗口内的 CanAttempt 不应递增计数");
    }

    [TestMethod]
    public void SecondFailure_BackoffIs2Seconds()
    {
        // 场景4:第二次真实失败后退避为 2 秒
        var coordinator = new IpcReconnectCoordinator();

        // 第一次失败(t=0),退避 1s
        coordinator.RecordFailure(T0);
        Assert.AreEqual(1, coordinator.FailureCount);

        // 退避期满后再次失败(t=1s),退避应为 2s → nextAttemptAt = t0+1s+2s = t0+3s
        coordinator.RecordFailure(T0.AddSeconds(1));
        Assert.AreEqual(2, coordinator.FailureCount);
        Assert.AreEqual(T0.AddSeconds(3), coordinator.NextAttemptAt, "第二次失败后退避应为 2 秒");

        // 验证退避窗口边界
        Assert.IsFalse(coordinator.CanAttempt(T0.AddSeconds(2).AddMilliseconds(999)));
        Assert.IsTrue(coordinator.CanAttempt(T0.AddSeconds(3)));
    }

    [TestMethod]
    public void FifthFailure_BackoffCapsAt16Seconds()
    {
        // 场景5:第五次以后退避封顶 16 秒
        // 退避序列:1s(1次), 2s(2次), 4s(3次), 8s(4次), 16s(5次), 16s(6次)...
        var coordinator = new IpcReconnectCoordinator();
        var t = T0;

        // 累计 5 次失败
        for (var i = 1; i <= 5; i++)
        {
            coordinator.RecordFailure(t);
            Assert.AreEqual(i, coordinator.FailureCount);
            t = coordinator.NextAttemptAt;  // 跳到退避期满
        }

        // 第 5 次失败后退避应为 16 秒
        // 计算:第5次失败在 t = T0 + 1 + 2 + 4 + 8 = T0+15s
        // 退避 16s → nextAttemptAt = T0+15s+16s = T0+31s
        Assert.AreEqual(T0.AddSeconds(31), coordinator.NextAttemptAt, "第五次失败后退避应封顶 16 秒");

        // 第 6 次失败仍为 16 秒
        coordinator.RecordFailure(coordinator.NextAttemptAt);
        Assert.AreEqual(6, coordinator.FailureCount);
        var sixthBackoff = coordinator.NextAttemptAt - T0.AddSeconds(31);
        Assert.AreEqual(16.0, sixthBackoff.TotalSeconds, 0.001, "第六次失败退避仍应为 16 秒");
    }

    [TestMethod]
    public void Success_ResetsCountAndBackoff()
    {
        // 场景6:成功后计数归零
        var coordinator = new IpcReconnectCoordinator();
        coordinator.RecordFailure(T0);
        coordinator.RecordFailure(T0.AddSeconds(1));
        Assert.AreEqual(2, coordinator.FailureCount);

        coordinator.RecordSuccess();

        Assert.AreEqual(0, coordinator.FailureCount);
        Assert.AreEqual(DateTime.MinValue, coordinator.NextAttemptAt);
        Assert.IsTrue(coordinator.CanAttempt(T0), "成功后应立即可重连");
    }

    [TestMethod]
    public void TenFailures_StopsAutoReconnect()
    {
        // 场景7:达到 10 次后停止自动尝试
        var coordinator = new IpcReconnectCoordinator();
        var t = T0;

        for (var i = 1; i <= IpcReconnectCoordinator.MaxAttempts; i++)
        {
            coordinator.RecordFailure(t);
            Assert.AreEqual(i, coordinator.FailureCount);
            t = coordinator.NextAttemptAt;
        }

        Assert.IsTrue(coordinator.IsExhausted, "达到最大次数后应标记为耗尽");
        Assert.IsFalse(coordinator.CanAttempt(t), "耗尽后即使退避期满也不应允许重连");
        Assert.IsFalse(coordinator.CanAttempt(t.AddHours(1)), "耗尽后任何时间都不应允许重连");
    }

    [TestMethod]
    public void Reset_ClearsAllState()
    {
        // 场景8:手动关闭功能后状态完全重置
        var coordinator = new IpcReconnectCoordinator();
        coordinator.RecordFailure(T0);
        coordinator.RecordFailure(T0.AddSeconds(1));
        coordinator.RecordFailure(T0.AddSeconds(3));
        Assert.AreEqual(3, coordinator.FailureCount);
        Assert.AreNotEqual(DateTime.MinValue, coordinator.NextAttemptAt);

        coordinator.Reset();

        Assert.AreEqual(0, coordinator.FailureCount);
        Assert.AreEqual(DateTime.MinValue, coordinator.NextAttemptAt);
        Assert.IsFalse(coordinator.IsExhausted);
        Assert.IsTrue(coordinator.CanAttempt(T0), "重置后应允许立即重连");
    }

    [TestMethod]
    public void ComputeBackoffMs_MatchesExpectedSequence()
    {
        // 验证退避序列:1s, 2s, 4s, 8s, 16s, 16s, 16s...
        Assert.AreEqual(1000, IpcReconnectCoordinator.ComputeBackoffMs(1));
        Assert.AreEqual(2000, IpcReconnectCoordinator.ComputeBackoffMs(2));
        Assert.AreEqual(4000, IpcReconnectCoordinator.ComputeBackoffMs(3));
        Assert.AreEqual(8000, IpcReconnectCoordinator.ComputeBackoffMs(4));
        Assert.AreEqual(16000, IpcReconnectCoordinator.ComputeBackoffMs(5));
        Assert.AreEqual(16000, IpcReconnectCoordinator.ComputeBackoffMs(6));
        Assert.AreEqual(16000, IpcReconnectCoordinator.ComputeBackoffMs(10));
    }

    [TestMethod]
    public void SuccessAfterExhaustion_AllowsReconnect()
    {
        // 边界场景:耗尽后通过 RecordSuccess 重置,应可再次重连
        // 场景:用户手动重新启用功能 → StopTraceHost.Reset → 重新启动 → 连接成功
        var coordinator = new IpcReconnectCoordinator();
        var t = T0;
        for (var i = 0; i < IpcReconnectCoordinator.MaxAttempts; i++)
        {
            coordinator.RecordFailure(t);
            t = coordinator.NextAttemptAt;
        }
        Assert.IsTrue(coordinator.IsExhausted);

        coordinator.Reset();
        Assert.IsFalse(coordinator.IsExhausted);
        Assert.IsTrue(coordinator.CanAttempt(T0));
    }

    // ===== E1 修复:累计重连语义 =====

    [TestMethod]
    public void RecordSuccess_IncrementsTotalReconnectCount()
    {
        // E1:真实重连成功应递增 TotalReconnectCount
        var coordinator = new IpcReconnectCoordinator();
        Assert.AreEqual(0, coordinator.TotalReconnectCount, "初始应为 0");

        coordinator.RecordFailure(T0);
        coordinator.RecordSuccess();
        Assert.AreEqual(1, coordinator.TotalReconnectCount, "重连成功后应为 1");
    }

    [TestMethod]
    public void RecordNormalConnectionSuccess_DoesNotIncrementTotalReconnectCount()
    {
        // E1:正常轮询连接不应递增 TotalReconnectCount
        var coordinator = new IpcReconnectCoordinator();
        Assert.AreEqual(0, coordinator.TotalReconnectCount);

        // 多次正常连接
        coordinator.RecordNormalConnectionSuccess();
        coordinator.RecordNormalConnectionSuccess();
        coordinator.RecordNormalConnectionSuccess();
        Assert.AreEqual(0, coordinator.TotalReconnectCount, "正常轮询不应递增累计重连数");
    }

    [TestMethod]
    public void FailureThenReconnectThenNormal_TotalReconnectStaysOne()
    {
        // E1:断线→重连成功(累计=1)→正常轮询(累计保持 1)
        var coordinator = new IpcReconnectCoordinator();
        coordinator.RecordFailure(T0);
        coordinator.RecordSuccess();
        Assert.AreEqual(1, coordinator.TotalReconnectCount, "重连后累计=1");

        coordinator.RecordNormalConnectionSuccess();
        coordinator.RecordNormalConnectionSuccess();
        Assert.AreEqual(1, coordinator.TotalReconnectCount, "正常轮询后累计应保持 1");
    }
}
