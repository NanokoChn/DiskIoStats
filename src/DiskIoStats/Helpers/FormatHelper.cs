namespace DiskIoStats.Helpers;

/// <summary>
/// 速度格式化工具。自动按 B/s、KB/s、MB/s、GB/s 换算,保留 2 位小数。
/// </summary>
public static class FormatHelper
{
    /// <summary>double 重载:用于"分钟字节 / 60"等计算出的均速,四舍五入后走整型格式化。</summary>
    public static string FormatBytesPerSecond(double bytesPerSec)
        => FormatBytesPerSecond((long)Math.Round(bytesPerSec <= 0 ? 0 : bytesPerSec));

    public static string FormatBytesPerSecond(long bytesPerSec)
    {
        // 负值(理论上不应出现)按 0 处理
        var value = bytesPerSec < 0 ? 0 : bytesPerSec;
        const long Kb = 1024L;
        const long Mb = Kb * 1024L;
        const long Gb = Mb * 1024L;

        // 统一最小单位为 KB/s,避免 B/s 与 KB/s 混用导致位数跳动;
        // 但低于 1 KB/s 时显示 B/s,使极低速率(如 512 B/s)可辨识(L4 修复)。
        if (value >= Gb) return $"{value / (double)Gb:0.00} GB/s";
        if (value >= Mb) return $"{value / (double)Mb:0.00} MB/s";
        if (value >= Kb) return $"{value / (double)Kb:0.00} KB/s";
        return $"{value} B/s";
    }

    /// <summary>
    /// 累计字节量格式化:B/KB/MB/GB/TB,2 位小数。用于累计读 / 写量展示。
    /// </summary>
    public static string FormatBytes(long bytes)
    {
        var value = bytes < 0 ? 0 : bytes;
        const long Kb = 1024L;
        const long Mb = Kb * 1024L;
        const long Gb = Mb * 1024L;
        const long Tb = Gb * 1024L;

        if (value >= Tb) return $"{value / (double)Tb:0.00} TB";
        if (value >= Gb) return $"{value / (double)Gb:0.00} GB";
        if (value >= Mb) return $"{value / (double)Mb:0.00} MB";
        if (value >= Kb) return $"{value / (double)Kb:0.00} KB";
        return $"{value} B";
    }

    /// <summary>
    /// 紧凑字节数展示:>=1000 用 K/M/G 缩写(1 位小数),&lt;1000 用原值。
    /// 用于顶部累计数字等空间受限场景,Tooltip 应展示精确值。
    /// 注:此处 K/M/G 为 1000 进制(非 1024),用于人类可读的紧凑展示。
    /// </summary>
    public static string FormatBytesCompact(long bytes)
    {
        var value = bytes < 0 ? 0 : bytes;
        const long K = 1000L;
        const long M = K * 1000L;
        const long G = M * 1000L;

        if (value >= G) return $"{value / (double)G:0.0}G";
        if (value >= M) return $"{value / (double)M:0.0}M";
        if (value >= K) return $"{value / (double)K:0.0}K";
        return $"{value}";
    }
}
