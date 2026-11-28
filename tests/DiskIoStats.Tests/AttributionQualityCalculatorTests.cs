using DiskIoStats.Attribution.Contracts;

namespace DiskIoStats.Tests;

/// <summary>
/// AttributionQualityCalculator 确定性单元测试(P0-6 归因质量状态机)。
///
/// 验证方案 §6 "unknown 的真实定位" 的质量阈值:
/// - 占比 ≤ 1%:Normal,重置连续窗口
/// - 占比 > 1%:连续窗口++,达到 3 则 Degraded
/// - 占比 > 5%:立即 Alert
///
/// 测试矩阵:
/// | 占比 | 连续窗口 | 预期状态 | 预期新连续 |
/// | 0.5% | 0 | Normal | 0 |
/// | 2% | 0 | Normal | 1 |
/// | 2% | 2 | Degraded | 3 |
/// | 6% | 0 | Alert | 1 |
/// | 2% | 5 | Degraded | 6 |
/// | 0.5% | 5 | Normal | 0 |
/// </summary>
[TestClass]
public sealed class AttributionQualityCalculatorTests
{
    // ===== Normal 分支(占比 ≤ 1%)=====

    [TestMethod]
    public void RatioBelowOnePercent_ReturnsNormal_ResetsConsecutive()
    {
        var state = AttributionQualityCalculator.Update(0.005, 0, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    [TestMethod]
    public void RatioExactlyOnePercent_ReturnsNormal_ResetsConsecutive()
    {
        // 边界:占比 = 1% 不触发降级(阈值是 > 1%)
        var state = AttributionQualityCalculator.Update(0.01, 5, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    [TestMethod]
    public void RatioZero_ReturnsNormal_ResetsConsecutive()
    {
        var state = AttributionQualityCalculator.Update(0.0, 10, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    // ===== Degraded 分支(占比 > 1%,连续 ≥ 3)=====

    [TestMethod]
    public void RatioAboveOnePercent_FirstWindow_ReturnsNormal_IncrementsConsecutive()
    {
        // 第 1 个窗口 > 1%:连续=1,不足 3,仍 Normal
        var state = AttributionQualityCalculator.Update(0.02, 0, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(1, consecutive);
    }

    [TestMethod]
    public void RatioAboveOnePercent_SecondWindow_ReturnsNormal_IncrementsConsecutive()
    {
        // 第 2 个窗口 > 1%:连续=2,不足 3,仍 Normal
        var state = AttributionQualityCalculator.Update(0.02, 1, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(2, consecutive);
    }

    [TestMethod]
    public void RatioAboveOnePercent_ThirdWindow_ReturnsDegraded()
    {
        // 第 3 个窗口 > 1%:连续=3,触发 Degraded
        var state = AttributionQualityCalculator.Update(0.02, 2, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state);
        Assert.AreEqual(3, consecutive);
    }

    [TestMethod]
    public void RatioAboveOnePercent_FourthWindow_StaysDegraded()
    {
        // 第 4 个窗口 > 1%:连续=4,仍 Degraded
        var state = AttributionQualityCalculator.Update(0.015, 3, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state);
        Assert.AreEqual(4, consecutive);
    }

    // ===== Alert 分支(占比 > 5%)=====

    [TestMethod]
    public void RatioAboveFivePercent_ReturnsAlert_Immediately()
    {
        // 单窗口 > 5%:立即 Alert,无需连续
        var state = AttributionQualityCalculator.Update(0.06, 0, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Alert, state);
        Assert.AreEqual(1, consecutive);
    }

    [TestMethod]
    public void RatioExactlyFivePercent_ReturnsDegraded_NotAlert()
    {
        // 边界:占比 = 5% 不触发 Alert(阈值是 > 5%),但 > 1% 计入连续
        var state = AttributionQualityCalculator.Update(0.05, 2, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state);
        Assert.AreEqual(3, consecutive);
    }

    [TestMethod]
    public void RatioAboveFivePercent_IncrementsConsecutive()
    {
        // Alert 也计入连续窗口(Alert 是 Degraded 的超集)
        var state = AttributionQualityCalculator.Update(0.10, 5, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Alert, state);
        Assert.AreEqual(6, consecutive);
    }

    // ===== 状态转换 =====

    [TestMethod]
    public void AlertToDegraded_WhenRatioDropsBelowFiveButAboveOne()
    {
        // Alert(6%) → 下一窗口 2%(仍 > 1%):连续已 ≥ 3,转为 Degraded
        var state = AttributionQualityCalculator.Update(0.02, 3, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state);
        Assert.AreEqual(4, consecutive);
    }

    [TestMethod]
    public void AlertToNormal_WhenRatioDropsBelowOne()
    {
        // Alert(6%) → 下一窗口 0.5%(≤ 1%):恢复 Normal,重置连续
        var state = AttributionQualityCalculator.Update(0.005, 5, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    [TestMethod]
    public void DegradedToNormal_WhenRatioDropsBelowOne()
    {
        // Degraded → 下一窗口 0.5%:恢复 Normal,重置连续
        var state = AttributionQualityCalculator.Update(0.005, 3, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    [TestMethod]
    public void DegradedToAlert_WhenRatioExceedsFive()
    {
        // Degraded → 下一窗口 6%:立即 Alert
        var state = AttributionQualityCalculator.Update(0.06, 3, out var consecutive);
        Assert.AreEqual(AttributionQualityState.Alert, state);
        Assert.AreEqual(4, consecutive);
    }

    // ===== 多窗口序列模拟 =====

    [TestMethod]
    public void Sequence_NormalThenDegradedThenRecovery()
    {
        // 模拟完整生命周期:正常 → 降级 → 恢复
        int consecutive = 0;
        AttributionQualityState state;

        // 窗口 1-2:正常(0.5%)
        state = AttributionQualityCalculator.Update(0.005, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        state = AttributionQualityCalculator.Update(0.005, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);

        // 窗口 3-5:质量下降(2%),窗口 5 触发 Degraded
        state = AttributionQualityCalculator.Update(0.02, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);  // consecutive=1
        state = AttributionQualityCalculator.Update(0.02, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);  // consecutive=2
        state = AttributionQualityCalculator.Update(0.02, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state); // consecutive=3

        // 窗口 6:恢复(0.5%)
        state = AttributionQualityCalculator.Update(0.005, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }

    [TestMethod]
    public void Sequence_AlertThenDegradedThenNormal()
    {
        // 模拟:告警 → 降级 → 正常
        int consecutive = 0;
        AttributionQualityState state;

        // 窗口 1:告警(6%)
        state = AttributionQualityCalculator.Update(0.06, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Alert, state);
        Assert.AreEqual(1, consecutive);

        // 窗口 2-3:降级区间(2%),连续已 ≥ 3 触发 Degraded
        state = AttributionQualityCalculator.Update(0.02, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);  // consecutive=2, 不足 3
        state = AttributionQualityCalculator.Update(0.02, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Degraded, state); // consecutive=3

        // 窗口 4:恢复(0.3%)
        state = AttributionQualityCalculator.Update(0.003, consecutive, out consecutive);
        Assert.AreEqual(AttributionQualityState.Normal, state);
        Assert.AreEqual(0, consecutive);
    }
}
