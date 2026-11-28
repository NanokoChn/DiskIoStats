namespace DiskIoStats.Models;

/// <summary>
/// 单次进程 I/O 采样数据。仅承载瞬时速度,不含累计量。
/// ProcessName 和 Pid 均来自单个进程实例,不会按同名进程合并。
/// </summary>
public sealed record ProcessIoSample(
    string ProcessName,
    int Pid,
    string? ExecutablePath,
    long ReadBytes,
    long WriteBytes,
    long ReadBytesPerSec,
    long WriteBytesPerSec,
    DateTime Timestamp,
    DateTime? StartTime = null)
{
    public long TotalBytes => ReadBytes + WriteBytes;

    public long TotalBytesPerSec => ReadBytesPerSec + WriteBytesPerSec;
}
