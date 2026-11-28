namespace DiskIoStats.Models;

/// <summary>
/// 单次磁盘采样数据。仅承载速度与本区间字节,不含累计量(累计量由 Stats 层维护)。
/// </summary>
public sealed record DiskSample(
    string DiskId,
    long ReadBytesPerSec,
    long WriteBytesPerSec,
    DateTime Timestamp)
{
    /// <summary>
    /// 本采样区间内的精确读取字节(由累计计数器差分得到)。
    /// null 表示采集器未提供,消费方回退到 rate × Δt 估算口径。
    /// </summary>
    public long? IntervalReadBytes { get; init; }

    /// <summary>
    /// 本采样区间内的精确写入字节(由累计计数器差分得到)。
    /// null 表示采集器未提供,消费方回退到 rate × Δt 估算口径。
    /// </summary>
    public long? IntervalWriteBytes { get; init; }

    public long TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;
}
