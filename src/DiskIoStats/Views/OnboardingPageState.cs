namespace DiskIoStats.Views;

/// <summary>
/// 首次引导的三页导航状态。只负责页码边界,不依赖任何 UI 类型:
/// 页数固定为 3,前进到末页后停止,后退到首页后停止。
/// </summary>
internal sealed class OnboardingPageState
{
    public int PageCount => 3;
    public int CurrentPageIndex { get; private set; }
    public bool CanGoBack => CurrentPageIndex > 0;
    public bool IsLastPage => CurrentPageIndex == PageCount - 1;

    public void MoveNext()
    {
        if (!IsLastPage) CurrentPageIndex++;
    }

    public void MovePrevious()
    {
        if (CanGoBack) CurrentPageIndex--;
    }
}
