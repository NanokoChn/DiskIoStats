using DiskIoStats.Localization;

namespace DiskIoStats.Helpers;

/// <summary>
/// WP4:协调主题即时应用与设置持久化的事务边界。
/// 可注入 apply/save 委托以便隔离测试,不依赖 WPF App.Current。
///
/// 事务语义:
///   oldTheme 快照 → 即时应用新主题 → 持久化;
///   应用失败 → VM/Runtime/磁盘保留 oldTheme,安全非模态 SettingsNoticeText;
///   持久化失败 → App 资源回滚 oldTheme,VM settings.Theme 恢复 oldTheme,磁盘保持旧值;
///   成功 → 资源、VM、磁盘一致为 newTheme。
/// </summary>
internal sealed class ThemeSettingsCoordinator
{
    private readonly Func<string, bool> _tryApplyTheme;
    private readonly Func<string> _getCurrentRuntimeTheme;
    private readonly Action<string> _setRuntimeTheme;
    private readonly Action<string> _showSettingsNotice;
    private readonly Action<Exception, string> _logError;

    /// <summary>
    /// 协调器:仅处理主题变更。其他设置字段由调用方自行管理。
    /// </summary>
    /// <param name="tryApplyTheme">尝试应用主题到 App 资源,返回成功/失败。内部应含回滚逻辑。</param>
    /// <param name="getCurrentRuntimeTheme">获取当前运行时主题字符串("System"/"Light"/"Dark")。</param>
    /// <param name="setRuntimeTheme">改写运行时 settings 对象的 Theme 属性(用于回滚)。</param>
    /// <param name="showSettingsNotice">UI 独立非模态安全文本(<see cref="MainViewModel.SettingsNoticeText"/>)。</param>
    /// <param name="logError">完整异常写入 ErrorLogger。</param>
    public ThemeSettingsCoordinator(
        Func<string, bool> tryApplyTheme,
        Func<string> getCurrentRuntimeTheme,
        Action<string> setRuntimeTheme,
        Action<string> showSettingsNotice,
        Action<Exception, string> logError)
    {
        _tryApplyTheme = tryApplyTheme ?? throw new ArgumentNullException(nameof(tryApplyTheme));
        _getCurrentRuntimeTheme = getCurrentRuntimeTheme ?? throw new ArgumentNullException(nameof(getCurrentRuntimeTheme));
        _setRuntimeTheme = setRuntimeTheme ?? throw new ArgumentNullException(nameof(setRuntimeTheme));
        _showSettingsNotice = showSettingsNotice ?? throw new ArgumentNullException(nameof(showSettingsNotice));
        _logError = logError ?? throw new ArgumentNullException(nameof(logError));
    }

    /// <summary>
    /// 生产异步主题变更事务。协调器内部读取 oldTheme,不允许调用方提前改 VM。
    /// 事务语义:
    ///   - new==old: 调用 saveCallback(oldTheme) 保存其他设置,不应用主题。
    ///   - apply new 成功: 调用 saveCallback(newTheme);保存成功则资源/VM/磁盘一致新值;
    ///     保存失败则资源回滚 old、VM theme 回滚 old、磁盘仍旧值。
    ///   - apply new 失败: 资源保持 old;调用 saveCallback(oldTheme) 以保存其他设置;
    ///     保存成功返回 ThemeApplyFailed,保存也失败返回 ThemeApplyFailedAndSaveFailed;
    ///     VM theme 保持 old。
    /// </summary>
    /// <param name="newTheme">用户选择的新主题("System"/"Light"/"Dark")。</param>
    /// <param name="saveSettingsWithThemeAsync">
    /// 持久化回调,接收实际应写入磁盘的 theme 参数(由协调器决定 old 或 new)。
    /// 调用方应在此参数指定的 theme 下保存完整设置,返回 true=保存成功。
    /// </param>
    /// <returns>AllSucceeded / ThemeApplyFailed / SaveFailed / ThemeApplyFailedAndSaveFailed / SaveFailedNoThemeChange</returns>
    public async Task<ThemeCommitResult> TryCommitThemeAsync(
        string newTheme,
        Func<string, Task<bool>> saveSettingsWithThemeAsync)
    {
        var oldTheme = _getCurrentRuntimeTheme();
        var themeChanged = !string.Equals(newTheme, oldTheme, StringComparison.Ordinal);

        if (!themeChanged)
        {
            // 主题无变化:仍调用 saveCallback(oldTheme→与 newTheme 相同)以保存其他设置
            var saved = await saveSettingsWithThemeAsync(oldTheme);
            if (!saved)
            {
                _showSettingsNotice(L.Get("Settings.Notice.SaveFailed"));
                return ThemeCommitResult.SaveFailedNoThemeChange;
            }
            return ThemeCommitResult.AllSucceeded;
        }

        // 1. 即时应用新主题到 App 资源
        var applied = _tryApplyTheme(newTheme);
        if (!applied)
        {
            // 应用失败:资源已由 TryApplyTheme 内部回滚,VM theme 保持 old
            // 仍调用 saveCallback(oldTheme) 以保存用户同时修改的其他设置
            var saved = await saveSettingsWithThemeAsync(oldTheme);
            if (!saved)
            {
                _showSettingsNotice(L.Get("Settings.Notice.ThemeApplyAndSaveFailed"));
                return ThemeCommitResult.ThemeApplyFailedAndSaveFailed;
            }
            _showSettingsNotice(L.Get("Settings.Notice.ThemeApplyFailed"));
            return ThemeCommitResult.ThemeApplyFailed;
        }

        // 2. 持久化
        var saveOk = await saveSettingsWithThemeAsync(newTheme);
        if (!saveOk)
        {
            // 保存失败:尝试回滚 App 资源到 oldTheme
            // WP4:检测回滚结果。回滚成功 → VM 同步回滚 + 标准提示;
            // 回滚失败 → 不盲目标 VM,给出明确失败提示。
            if (RollbackAppTheme(oldTheme))
            {
                _setRuntimeTheme(oldTheme);
                _showSettingsNotice(L.Get("Settings.Notice.SaveFailedRolledBack"));
            }
            else
            {
                _showSettingsNotice(L.Get("Settings.Notice.SaveFailedNoRollback"));
                // 不回滚 VM theme——App 资源处于不一致状态,不假装已恢复
            }
            return ThemeCommitResult.SaveFailed;
        }

        // 成功:资源/VM/磁盘一致为 newTheme
        _setRuntimeTheme(newTheme);
        return ThemeCommitResult.AllSucceeded;
    }

    /// <summary>
    /// 纯运行时主题原子切换(即时应用 + 回滚,不涉及持久化)。
    /// 可用于启动时或手动测试场景。
    /// </summary>
    public bool TryApplyRuntimeOnly(string newTheme)
    {
        var oldTheme = _getCurrentRuntimeTheme();
        if (string.Equals(newTheme, oldTheme, StringComparison.Ordinal))
        {
            return true; // 无变更
        }
        var applied = _tryApplyTheme(newTheme);
        if (!applied)
        {
            _setRuntimeTheme(oldTheme);
            _showSettingsNotice(L.Get("Settings.Notice.ThemeApplyFailedRuntime"));
            return false;
        }
        _setRuntimeTheme(newTheme);
        return true;
    }

    /// <summary>
    /// WP4:回滚 App 资源到 oldTheme。返回 true 表示回滚成功,
    /// false 表示回滚也失败(调用方不应盲目标 VM 为 oldTheme)。
    /// 异常时记录日志并返回 false。
    /// </summary>
    private bool RollbackAppTheme(string oldTheme)
    {
        try
        {
            var applied = _tryApplyTheme(oldTheme);
            if (!applied)
            {
                _logError(new InvalidOperationException(
                    $"Rollback theme '{oldTheme}' returned false"),
                    "ThemeSettingsCoordinator.RollbackAppTheme");
            }
            return applied;
        }
        catch (Exception ex)
        {
            _logError(ex, "ThemeSettingsCoordinator.RollbackAppTheme");
            return false;
        }
    }
}

/// <summary>
/// 主题提交结果枚举。
/// 注意:ThemeApplyFailedAndSaveFailed 与 SaveFailedNoThemeChange 同时标注
/// "应用失败+保存失败"与"无变化+保存失败"两种不同语义。
/// </summary>
internal enum ThemeCommitResult
{
    AllSucceeded,
    /// <summary>新主题应用失败(保存成功,其他设置已写入磁盘,Theme 保持旧值)。</summary>
    ThemeApplyFailed,
    /// <summary>新主题应用成功但持久化失败(已回滚资源与 VM)。</summary>
    SaveFailed,
    /// <summary>新主题应用失败且持久化也失败(双重失败,Theme 保持旧值,磁盘未变更)。</summary>
    ThemeApplyFailedAndSaveFailed,
    /// <summary>主题未变更但其他设置保存失败。</summary>
    SaveFailedNoThemeChange
}
