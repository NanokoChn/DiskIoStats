namespace DiskIoStats.Collector;

/// <summary>
/// 单个进程在某一时刻的累计 I/O 计数快照。
/// </summary>
public sealed record ProcessIoCounterSnapshot(
    int Pid,
    string ProcessName,
    string? ExecutablePath,
    ulong ReadBytes,
    ulong WriteBytes,
    DateTime Timestamp,
    DateTime? StartTime = null);
