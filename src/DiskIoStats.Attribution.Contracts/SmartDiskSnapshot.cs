namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// 单个物理盘的 SMART 读取结果(IPC DTO)。
///
/// 采集侧(TraceHost SmartReader)读取原始 SMART 属性后,将 LBA 换算为字节,
/// 填充本 DTO 通过 IPC 回传主程序。IPC 只传 bytes,不传 LBA(消除重复字段)。
///
/// 可空属性表示该盘不支持或读取失败的属性(分层降级):
/// - <see cref="PowerOnHours"/> null = 读不到通电时长(极少见)
/// - <see cref="WearPercent"/> null = 无磨损概念(HDD)或读取失败(SATA 厂商 ID 不支持)
/// - <see cref="TotalBytesWritten"/>/<see cref="TotalBytesRead"/> null = 读不到累计读写量
///
/// <see cref="Error"/> 非空表示该盘整体读取失败(如 USB 桥接不支持 SMART passthrough),
/// 此时其他属性均为 null,主程序据此显示降级提示。
/// </summary>
/// <param name="PhysicalSerial">物理盘序列号(SMART 绑物理盘,盘符会变)。无序列号的盘(USB/网络)被跳过。</param>
/// <param name="Model">磁盘型号(来自 WMI Win32_DiskDrive.Model)。</param>
/// <param name="LogicalDrives">该物理盘对应的逻辑盘符列表(如 ["C:"] 或 ["C:","D:"])。多分区盘含多个。无盘符映射时为空列表。</param>
/// <param name="PowerOnHours">通电时长(小时)。SMART ID 9 / NVMe Power On Hours。null = 读取失败。</param>
/// <param name="WearPercent">SSD 磨损百分比(0-100)。NVMe Percentage Used / SATA Media Wearout Indicator。null = 无此属性(HDD)或读取失败。</param>
/// <param name="TotalBytesWritten">累计写入字节数(已换算:LBA × 逻辑扇区大小)。null = 读取失败。</param>
/// <param name="TotalBytesRead">累计读取字节数(已换算)。null = 读取失败。</param>
/// <param name="Transport">传输类型:"NVMe" / "SATA" / "Unknown"。</param>
/// <param name="Error">整体读取失败时的错误描述。null = 读取成功(部分属性仍可能为 null)。</param>
public sealed record SmartDiskSnapshot(
    string PhysicalSerial,
    string Model,
    IReadOnlyList<string> LogicalDrives,
    int? PowerOnHours,
    int? WearPercent,
    long? TotalBytesWritten,
    long? TotalBytesRead,
    string Transport,
    string? Error = null);
