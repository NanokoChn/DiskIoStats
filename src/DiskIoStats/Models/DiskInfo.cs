namespace DiskIoStats.Models;

/// <summary>
/// 磁盘元数据。仅在启动时通过 WMI 查询一次,不参与周期刷新。
/// </summary>
public sealed class DiskInfo
{
    public string DriveLetter { get; init; } = string.Empty;
    public string DriveType { get; init; } = string.Empty;
    public bool IsReady { get; init; }
    public string? VolumeLabel { get; init; }
}
