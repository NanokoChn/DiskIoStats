using DiskIoStats.Views;

namespace DiskIoStats.Tests;

/// <summary>
/// 首次引导三页导航状态契约:固定 3 页、前进/后退边界、首末页状态。
/// 纯状态对象,无 UI 依赖,页数固定为 3。
/// </summary>
[TestClass]
public sealed class OnboardingPageStateTests
{
    [TestMethod]
    public void NewState_StartsOnFirstPage()
    {
        var state = new OnboardingPageState();
        Assert.AreEqual(0, state.CurrentPageIndex);
        Assert.AreEqual(3, state.PageCount);
        Assert.IsFalse(state.CanGoBack);
        Assert.IsFalse(state.IsLastPage);
    }

    [TestMethod]
    public void MoveNext_StopsAtLastPage()
    {
        var state = new OnboardingPageState();
        for (var index = 0; index < 8; index++) state.MoveNext();
        Assert.AreEqual(2, state.CurrentPageIndex);
        Assert.IsTrue(state.IsLastPage);
    }

    [TestMethod]
    public void MovePrevious_StopsAtFirstPage()
    {
        var state = new OnboardingPageState();
        for (var index = 0; index < 2; index++) state.MoveNext();
        for (var index = 0; index < 8; index++) state.MovePrevious();
        Assert.AreEqual(0, state.CurrentPageIndex);
        Assert.IsFalse(state.CanGoBack);
    }

    [TestMethod]
    public void MoveNext_Once_AdvancesToSecondPage()
    {
        var state = new OnboardingPageState();
        state.MoveNext();
        Assert.AreEqual(1, state.CurrentPageIndex);
        Assert.IsTrue(state.CanGoBack);
        Assert.IsFalse(state.IsLastPage);
    }

    [TestMethod]
    public void MovePrevious_Once_ReturnsToFirstPage()
    {
        var state = new OnboardingPageState();
        state.MoveNext();
        state.MovePrevious();
        Assert.AreEqual(0, state.CurrentPageIndex);
        Assert.IsFalse(state.CanGoBack);
    }

    [TestMethod]
    public void IsLastPage_TrueOnlyOnPageThree()
    {
        var state = new OnboardingPageState();
        Assert.IsFalse(state.IsLastPage);
        state.MoveNext();
        Assert.IsFalse(state.IsLastPage);
        state.MoveNext();
        Assert.IsTrue(state.IsLastPage);
    }
}
