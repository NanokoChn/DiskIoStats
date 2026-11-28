namespace DiskIoStats.Helpers;

/// <summary>托盘 tooltip / 菜单首行：当前写入最高应用（零新采集）。</summary>
public static class TrayTopWriterText
{
    public const int MaxLength = 72;

    public static string Format(bool isPaused, string? processName, long writeBytesPerSec)
    {
        if (isPaused)
        {
            return Truncate("监控已暂停");
        }

        if (string.IsNullOrWhiteSpace(processName) || writeBytesPerSec <= 0)
        {
            return Truncate("当前写入最高：暂无活跃写入");
        }

        var speed = FormatHelper.FormatBytesPerSecond(writeBytesPerSec);
        return Truncate($"当前写入最高（进程 I/O）：{processName.Trim()}（{speed}）");
    }

    private static string Truncate(string text)
    {
        if (text.Length <= MaxLength)
        {
            return text;
        }

        return text[..(MaxLength - 1)] + "…";
    }
}
