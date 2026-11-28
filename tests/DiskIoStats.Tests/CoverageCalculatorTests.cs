using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Tests;

/// <summary>
/// CoverageCalculator 确定性单元测试(工作包 A P0-2)。
///
/// 替代管理员 Gate A S6(因无法制造真实 ETW buffer overflow 而跳过的环境性测试)。
/// 验证 Coverage 判定逻辑的所有分支,不依赖真实 ETW 会话。
///
/// 测试矩阵(审查报告 P0-2 必测):
/// | 条件 | 预期 |
/// | 非 Running | Unknown |
/// | Running 且 EventsProcessed=0 | Unknown |
/// | EventsLost>0 | Partial |
/// | UnmappedEvents>0 | Partial |
/// | UnresolvedNames>0 | Partial |
/// | EvictedMappings>0 | Partial |
/// | 所有计数为零但 baseline=false | Partial |
/// | 所有计数为零且 baseline=true | Full |
/// </summary>
[TestClass]
public sealed class CoverageCalculatorTests
{
    // ===== Unknown 分支 =====

    [TestMethod]
    public void NonRunningState_ReturnsUnknown()
    {
        // 所有非 Running 状态均返回 Unknown(Disabled/Stopped/PermissionDenied/Failed)
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Disabled, 100, 0, 0, 0, 0, true));
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Stopped, 100, 0, 0, 0, 0, true));
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.PermissionDenied, 100, 0, 0, 0, 0, true));
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Failed, 100, 0, 0, 0, 0, true));
    }

    [TestMethod]
    public void RunningButNoEventsProcessed_ReturnsUnknown()
    {
        // Running 但 EventsProcessed=0(数据不足)
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Running, 0, 0, 0, 0, 0, true));
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Running, 0, 10, 5, 3, 2, false));
    }

    // ===== Partial 分支(各计数器非零)=====

    [TestMethod]
    public void EventsLostPositive_ReturnsPartial()
    {
        // EventsLost > 0 → Partial(即使基线已建立)
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 1, 0, 0, 0, true));
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 999, 0, 0, 0, true));
    }

    [TestMethod]
    public void UnmappedEventsPositive_ReturnsPartial()
    {
        // UnmappedEvents > 0 → Partial
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 1, 0, 0, true));
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 999, 0, 0, true));
    }

    [TestMethod]
    public void UnresolvedNamesPositive_ReturnsPartial()
    {
        // UnresolvedNames > 0 → Partial
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 1, 0, true));
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 999, 0, true));
    }

    [TestMethod]
    public void EvictedMappingsPositive_ReturnsPartial()
    {
        // EvictedMappings > 0 → Partial
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 0, 1, true));
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 0, 999, true));
    }

    [TestMethod]
    public void AnyCounterPositive_ReturnsPartial_EvenWithoutBaseline()
    {
        // 多个计数器同时非零 → Partial(基线未建立也不影响)
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 1, 2, 3, 4, false));
    }

    // ===== Partial 分支(基线未建立)=====

    [TestMethod]
    public void AllZeroButNoBaseline_ReturnsPartial()
    {
        // 所有计数为零但 baseline=false → Partial(保守判定)
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 0, 0, false));
    }

    // ===== Full 分支 =====

    [TestMethod]
    public void AllZeroAndBaselineEstablished_ReturnsFull()
    {
        // 所有计数为零且 baseline=true → Full
        Assert.AreEqual(CoverageState.Full,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 0, 0, 0, 0, true));
    }

    // ===== 优先级验证 =====

    [TestMethod]
    public void NonRunningTakesPrecedenceOverCounters()
    {
        // 非 Running 优先于任何计数器(即使 EventsLost>0)
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Stopped, 100, 999, 999, 999, 999, true));
    }

    [TestMethod]
    public void ZeroEventsTakesPrecedenceOverCounters()
    {
        // EventsProcessed=0 优先于计数器(即使 EventsLost>0,数据不足时仍 Unknown)
        Assert.AreEqual(CoverageState.Unknown,
            CoverageCalculator.Compute(EtwAttributionState.Running, 0, 999, 999, 999, 999, true));
    }

    [TestMethod]
    public void CountersTakePrecedenceOverBaseline()
    {
        // 计数器非零优先于基线检查(计数器非零时无论基线状态都返回 Partial)
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 1, 0, 0, 0, false));
        Assert.AreEqual(CoverageState.Partial,
            CoverageCalculator.Compute(EtwAttributionState.Running, 100, 1, 0, 0, 0, true));
    }
}
