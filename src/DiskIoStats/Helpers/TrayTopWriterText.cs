using DiskIoStats.Localization;

namespace DiskIoStats.Helpers;

/// <summary>托盘 tooltip / 菜单首行：当前写入最高应用（零新采集）。</summary>
public static class TrayTopWriterText
{
    /// <summary>
    /// 托盘提示最大长度。低于 Windows <c>NOTIFYICONDATAW.szTip</c> 的 127 字符硬限制
    /// （128 个 WCHAR 含终止符），留出余量避免被系统静默截断。
    /// </summary>
    public const int MaxLength = 120;

    /// <summary>超长时的省略号。</summary>
    private const string Ellipsis = "…";

    /// <summary>进程名占位符哨兵：只用于在整句模板中定位进程名所在位置，不会出现在最终文本里。</summary>
    private const char NameSentinel = '\u0001';

    public static string Format(bool isPaused, string? processName, long writeBytesPerSec)
    {
        if (isPaused)
        {
            return TruncateTail(L.Get("Tray.Paused"));
        }

        if (string.IsNullOrWhiteSpace(processName) || writeBytesPerSec <= 0)
        {
            return TruncateTail(L.Get("Tray.Idle"));
        }

        var name = processName.Trim();
        var speed = FormatHelper.FormatBytesPerSecond(writeBytesPerSec);

        // 整句模板参数化（不按词拼接）：先把进程名位置替换为哨兵，
        // 再按"前缀 + 进程名 + 尾部速率"的实际长度预算中间截断，
        // 保证前缀与尾部速率在任何语言下都完整保留。
        var skeleton = L.Format("Tray.TopWriter", NameSentinel, speed);
        var marker = skeleton.IndexOf(NameSentinel);
        if (marker < 0)
        {
            // 模板缺占位符或格式非法（L.Format 已安全回退原模板）：退化为整体尾截断。
            return TruncateTail(skeleton);
        }

        var prefix = skeleton[..marker];
        var tail = skeleton[(marker + 1)..];
        var full = prefix + name + tail;
        if (full.Length <= MaxLength)
        {
            return full;
        }

        // 前缀与尾部速率必须完整保留:只压缩中间的进程名,避免托盘提示丢掉最有用的速率信息。
        var budget = MaxLength - prefix.Length - tail.Length - Ellipsis.Length;
        if (budget < 0)
        {
            // 极极端情况:前缀 + 省略号 + 速率本身已超限,只能兜底尾截断。
            return TruncateTail(full);
        }

        return prefix + name[..budget] + Ellipsis + tail;
    }

    /// <summary>兜底尾截断:仅在前缀与速率本身放不下时使用。</summary>
    private static string TruncateTail(string text)
    {
        if (text.Length <= MaxLength)
        {
            return text;
        }

        return text[..(MaxLength - 1)] + Ellipsis;
    }
}
