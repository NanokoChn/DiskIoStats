namespace DiskIoStats.Helpers;

/// <summary>
/// WP4:通知渠道路由器——生产 UpdateAnomalies 实际分发通知到托盘/状态栏。
/// Toast 不在此路由器内;冷却(ShouldNotify)与去重仍由调用方负责。
/// NotifyInStatusBar 关闭时清理旧状态栏文本。
/// </summary>
internal static class NotificationChannelRouter
{
    /// <summary>
    /// 分发异常通知到各路渠道。
    /// </summary>
    /// <param name="trayEnabled">托盘气泡渠道是否开启。</param>
    /// <param name="trayMessage">托盘气泡文本。</param>
    /// <param name="trayAction">托盘回调(null 时跳过)。</param>
    /// <param name="statusBarEnabled">状态栏渠道是否开启。</param>
    /// <param name="statusBarMessage">状态栏文本。</param>
    /// <param name="statusBarAction">状态栏回调(null 时跳过)。</param>
    /// <param name="shouldClearStatusBar">是否需要清理旧状态栏文本(NotifyInStatusBar=false 时)。</param>
    /// <param name="clearStatusBar">清理旧状态栏文本回调。</param>
    /// <returns>各渠道实际分发的次数(供测试断言)。</returns>
    public static (int TrayDispatched, int StatusDispatched, bool Cleared) Dispatch(
        bool trayEnabled, string trayMessage, Action<string>? trayAction,
        bool statusBarEnabled, string statusBarMessage, Action<string>? statusBarAction,
        bool shouldClearStatusBar, Action? clearStatusBar)
    {
        var trayCount = 0;
        var statusCount = 0;

        if (trayEnabled && trayAction is not null)
        {
            trayAction(trayMessage);
            trayCount = 1;
        }

        if (statusBarEnabled && statusBarAction is not null)
        {
            statusBarAction(statusBarMessage);
            statusCount = 1;
        }

        var cleared = false;
        if (shouldClearStatusBar)
        {
            clearStatusBar?.Invoke();
            cleared = true;
        }

        return (trayCount, statusCount, cleared);
    }
}