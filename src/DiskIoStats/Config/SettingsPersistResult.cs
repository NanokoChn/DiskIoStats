namespace DiskIoStats.Config;

/// <summary>
/// 设置持久化结果(A3 修复)。供 UpdateRuntimeSettings 返回,让调用方(SettingsWindow)
/// 能感知 settings.json 写入与开机自启注册是否成功,失败时弹框提示用户。
/// 旧实现这两个操作都静默吞异常,用户以为已保存但实际未生效。
/// </summary>
/// <param name="SettingsSaved">settings.json 写入是否成功。</param>
/// <param name="AutoStartRegistered">开机自启注册是否成功(未启用自启时返回 true)。</param>
public sealed record SettingsPersistResult(bool SettingsSaved, bool AutoStartRegistered)
{
    /// <summary>是否完全成功(配置保存与自启注册都成功)。</summary>
    public bool AllSucceeded => SettingsSaved && AutoStartRegistered;
}
