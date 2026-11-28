using DiskIoStats.Helpers;
using Microsoft.Win32;

namespace DiskIoStats.Config;

public static class AutoStartManager
{
    private const string RunKeyPath = @"Software\Microsoft\Windows\CurrentVersion\Run";
    private const string ValueName = "DiskIoStats";

    /// <summary>
    /// 仅测试程序集使用:为 true 时 SetEnabled 不触碰真实注册表。
    /// 测试会构造 MainViewModel 并保存默认设置(StartWithWindows=false),
    /// 若不隔离会删除当前用户真实的 Run\DiskIoStats 项。
    /// </summary>
    internal static bool SuppressRegistrationForTesting { get; set; }

    /// <summary>
    /// 启用/禁用开机自启(写注册表 CurrentUser\Run)。
    /// 返回值:A3 修复--失败时返回 false 并记录到 error.log,供调用方提示用户。
    /// 旧实现完全吞异常,用户勾选了"开机自启"但注册表写入失败时无感知。
    /// </summary>
    /// <returns>true 成功;false 失败(组策略限制/权限不足),详见 error.log。</returns>
    public static bool SetEnabled(bool enabled)
    {
        if (SuppressRegistrationForTesting) return true;
        try
        {
            using var key = Registry.CurrentUser.OpenSubKey(RunKeyPath, writable: true)
                ?? Registry.CurrentUser.CreateSubKey(RunKeyPath, writable: true);
            if (key is null)
            {
                return false;
            }

            if (!enabled)
            {
                key.DeleteValue(ValueName, throwOnMissingValue: false);
                return true;
            }

            var exePath = Environment.ProcessPath;
            if (string.IsNullOrWhiteSpace(exePath))
            {
                return false;
            }

            key.SetValue(ValueName, $"\"{exePath}\"");
            return true;
        }
        catch (Exception ex)
        {
            // A3:不再静默吞,记录到 error.log;返回 false 让调用方提示用户
            ErrorLogger.Log(ex, "AutoStartManager.SetEnabled");
            return false;
        }
    }
}
