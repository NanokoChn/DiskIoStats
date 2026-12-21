using DiskIoStats.Localization;

namespace DiskIoStats.Helpers;

/// <summary>
/// WP4:首次关闭到托盘的提示协调器。
/// 注入托盘可用性/气泡发送/窗口操作/通知回调/错误日志委托,隔离 WPF 依赖以便行为测试。
/// 不依赖 WPF App.Current,所有副作用通过委托注入。
///
/// "成功呈现"定义:
///   a) 托盘气泡成功;或
///   b) 托盘缺失/气泡失败后,Show+Activate 和页内非模态 notice 均成功。
/// 两类成功都调用 markHintShown,且只一次。
/// show/activate 或 notice 任一抛异常时捕获、记录并返回 CompleteFailure,不标记。
/// </summary>
internal sealed class CloseToTrayHintCoordinator
{
    private readonly Func<bool> _isTrayAvailable;
    private readonly Func<bool> _tryShowBalloon;
    private readonly Func<bool> _tryShowAndActivateWindow;
    private readonly Func<string, bool> _tryShowTransientNotice;
    private readonly Func<bool> _isHintShown;
    private readonly Func<bool> _tryMarkHintShown;
    private readonly Action<Exception, string> _logError;

    /// <param name="isTrayAvailable">托盘宿主是否存在(通常检查 TrayHost 引用)。</param>
    /// <param name="tryShowBalloon">调用 TrayHost.ShowCloseToTrayHint(),返回 true=气泡发送成功(未抛异常)。</param>
    /// <param name="tryShowAndActivateWindow">显示并激活主窗口,返回 true=成功(未抛异常),false=捕获异常。</param>
    /// <param name="tryShowTransientNotice">显示页内瞬时非模态提示文本,返回 true=成功(未抛异常),false=捕获异常。</param>
    /// <param name="isHintShown">查询提示是否已展示(读 CloseToTrayHintShown)。</param>
    /// <param name="tryMarkHintShown">尝试持久化标记提示已展示，返回 true=持久化成功。</param>
    /// <param name="logError">完整异常记录到 ErrorLogger,供行为测试验证异常记录。</param>
    public CloseToTrayHintCoordinator(
        Func<bool> isTrayAvailable,
        Func<bool> tryShowBalloon,
        Func<bool> tryShowAndActivateWindow,
        Func<string, bool> tryShowTransientNotice,
        Func<bool> isHintShown,
        Func<bool> tryMarkHintShown,
        Action<Exception, string> logError)
    {
        _isTrayAvailable = isTrayAvailable;
        _tryShowBalloon = tryShowBalloon;
        _tryShowAndActivateWindow = tryShowAndActivateWindow;
        _tryShowTransientNotice = tryShowTransientNotice;
        _isHintShown = isHintShown;
        _tryMarkHintShown = tryMarkHintShown;
        _logError = logError;
    }

    /// <summary>提示结果模型(供测试断言)。</summary>
    public enum HintResult
    {
        /// <summary>提示已展示过,跳过。</summary>
        AlreadyShown,
        /// <summary>托盘气泡成功发送,窗口保持隐藏,已标记展示。</summary>
        TraySuccess,
        /// <summary>托盘不可用,窗口已恢复显示 + 页内提示,已标记展示。</summary>
        TrayMissingWindowShown,
        /// <summary>气泡发送失败但窗口恢复 + 页内提示成功,已标记展示。</summary>
        BalloonFailedWindowShown,
        /// <summary>show/activate 或 notice 任一抛异常(已记录),未标记展示。</summary>
        CompleteFailure,
        /// <summary>提示成功呈现但持久化标记失败(rollback),不阻断 UI 但后续可重试。</summary>
        HintShownNotPersisted
    }

    /// <summary>
    /// 执行首次关闭到托盘提示流程。
    /// 已展示过 → 跳过,无副作用。
    /// 托盘可用 + 气泡成功 → 标记已展示,窗口保持隐藏。
    /// 托盘缺失 → Show+Activate + notice;均成功 → 标记已展示;任一抛异常 → CompleteFailure(不标记)。
    /// 气泡失败 → Show+Activate + notice;均成功 → 标记已展示;任一抛异常 → CompleteFailure(不标记)。
    /// </summary>
    public HintResult TryShowHint()
    {
        if (_isHintShown())
        {
            return HintResult.AlreadyShown;
        }

        if (!_isTrayAvailable())
        {
            return TryFallbackHint(HintResult.TrayMissingWindowShown, L.Get("CloseHint.TrayMissing"));
        }

        // 托盘可用:尝试气泡
        var balloonOk = _tryShowBalloon();
        if (!balloonOk)
        {
            return TryFallbackHint(HintResult.BalloonFailedWindowShown, L.Get("CloseHint.BalloonFailed"));
        }

        // 气泡成功:尝试持久化标记,失败则回滚并返回 NotPersisted(不阻断 UI,后续可重试)
        if (!_tryMarkHintShown())
            return HintResult.HintShownNotPersisted;
        return HintResult.TraySuccess;
    }

    /// <summary>
    /// 回退提示:Show+Activate 窗口 + 页内瞬时非模态提示。
    /// 两者均成功 → 标记已展示 → 返回 successResult。
    /// 任一抛异常 → 捕获、记录 → 返回 CompleteFailure(不标记),不向调用方冒泡异常。
    /// </summary>
    private HintResult TryFallbackHint(HintResult successResult, string noticeText)
    {
        var showOk = false;
        var noticeOk = false;

        try
        {
            showOk = _tryShowAndActivateWindow();
        }
        catch (Exception ex)
        {
            _logError(ex, "CloseToTrayHintCoordinator.ShowAndActivate");
        }

        try
        {
            noticeOk = _tryShowTransientNotice(noticeText);
        }
        catch (Exception ex)
        {
            _logError(ex, "CloseToTrayHintCoordinator.ShowTransientNotice");
        }

        if (showOk && noticeOk)
        {
            if (!_tryMarkHintShown())
                return HintResult.HintShownNotPersisted;
            return successResult;
        }

        return HintResult.CompleteFailure;
    }
}
