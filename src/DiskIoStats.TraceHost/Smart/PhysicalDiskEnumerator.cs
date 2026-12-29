using System.Management;
using System.Text;

namespace DiskIoStats.TraceHost.Smart;

/// <summary>
/// 物理磁盘信息(WMI 查询结果)。
/// </summary>
public sealed class PhysicalDiskInfo
{
    /// <summary>物理盘索引(Win32_DiskDrive.Index,对应 \\.\PhysicalDriveN)。</summary>
    public int Index { get; init; }

    /// <summary>序列号(Win32_DiskDrive.SerialNumber,已 trim)。USB/网络盘可能为空。</summary>
    public string SerialNumber { get; init; } = string.Empty;

    /// <summary>型号(Win32_DiskDrive.Model)。</summary>
    public string Model { get; init; } = string.Empty;

    /// <summary>接口类型(Win32_DiskDrive.InterfaceType,如 "NVMe"/"SCSI"/"IDE")。</summary>
    public string InterfaceType { get; init; } = string.Empty;

    /// <summary>该物理盘包含的逻辑盘符列表(如 ["C:", "D:"])。无关联时为空列表。</summary>
    public List<string> LogicalDrives { get; init; } = new();

    /// <summary>每扇区字节数(Win32_DiskDrive.BytesPerSector)。用于 SATA LBA -> bytes 换算。</summary>
    public int BytesPerSector { get; init; } = 512;
}

/// <summary>
/// 单次 SMART 读取结果(采集层 DTO,TraceHost 内部使用)。
/// 与 IPC 层 <see cref="DiskIoStats.Attribution.Contracts.SmartDiskSnapshot"/> 的区别:
/// 本 DTO 保留 LBA 原始计数 + 扇区大小,采集侧换算为 bytes 后映射到 IPC DTO。
/// </summary>
public sealed class SmartDiskReading
{
    public int PhysicalIndex { get; init; }
    public string SerialNumber { get; init; } = string.Empty;
    public string Model { get; init; } = string.Empty;
    public string InterfaceType { get; init; } = string.Empty;
    public List<string> LogicalDrives { get; init; } = new();

    /// <summary>通电时长(小时)。null = 无此属性或读取失败。</summary>
    public int? PowerOnHours { get; init; }

    /// <summary>SSD 磨损百分比(0-255,>100 表示已超额定寿命)。null = 无此属性(HDD)或读取失败。</summary>
    public int? WearPercent { get; init; }

    /// <summary>累计写入 LBA 数(SATA ID 241)。null = 读取失败。换算 bytes = LBA × LogicalSectorSize。</summary>
    public long? TotalLbaWritten { get; init; }

    /// <summary>累计读取 LBA 数(SATA ID 242)。null = 读取失败。</summary>
    public long? TotalLbaRead { get; init; }

    /// <summary>每扇区字节数(512 或 4096)。用于 LBA -> bytes 换算。</summary>
    public int LogicalSectorSize { get; init; } = 512;

    /// <summary>传输类型:"NVMe" / "SATA" / "Unknown"。</summary>
    public string Transport { get; init; } = "Unknown";

    /// <summary>读取失败错误描述。null = 读取成功(部分属性仍可能为 null)。</summary>
    public string? Error { get; init; }
}

/// <summary>
/// 物理磁盘枚举器:通过 WMI 查询物理盘信息 + 物理盘↔逻辑盘符映射。
///
/// 查询链:
/// 1. Win32_DiskDrive -> 物理盘 Index / SerialNumber / Model / InterfaceType / BytesPerSector
/// 2. Win32_DiskDriveToDiskPartition -> 物理盘↔分区关联
/// 3. Win32_LogicalDiskToPartition -> 分区↔盘符关联
///
/// USB/网络盘无序列号时跳过。查询失败返回空列表不抛异常(降级)。
/// </summary>
public sealed class PhysicalDiskEnumerator
{
    /// <summary>
    /// 枚举所有有序列号的物理盘。线程安全(WMI 查询本身是 COM 调用,每次新建 ManagementObject)。
    /// </summary>
    public List<PhysicalDiskInfo> Enumerate()
    {
        var result = new List<PhysicalDiskInfo>();
        try
        {
            // 1. 查询所有物理盘
            using var searcher = new ManagementObjectSearcher(
                "SELECT Index, SerialNumber, Model, InterfaceType, BytesPerSector FROM Win32_DiskDrive");
            var disks = new Dictionary<int, PhysicalDiskInfo>();
            using var results = searcher.Get();
            foreach (var obj in results.Cast<ManagementObject>())
            {
                using (obj)
                {
                    var index = Convert.ToInt32(obj["Index"]);
                    var serial = (obj["SerialNumber"] as string ?? string.Empty).Trim();
                    var model = (obj["Model"] as string ?? string.Empty).Trim();
                    var iface = (obj["InterfaceType"] as string ?? string.Empty).Trim();
                    var bps = obj["BytesPerSector"] != null ? Convert.ToInt32(obj["BytesPerSector"]) : 512;
                    if (bps <= 0) bps = 512; // WMI 返回 0/负数时回退标准 512 扇区

                    // USB/网络盘无序列号时跳过
                    if (string.IsNullOrWhiteSpace(serial)) continue;

                    disks[index] = new PhysicalDiskInfo
                    {
                        Index = index,
                        SerialNumber = serial,
                        Model = model,
                        InterfaceType = iface,
                        BytesPerSector = bps,
                        LogicalDrives = new List<string>()
                    };
                }
            }

            // 2. 物理盘 -> 分区 -> 逻辑盘符映射
            MapLogicalDrives(disks);

            result.AddRange(disks.Values);
        }
        catch
        {
            // WMI 查询失败返回空列表,不抛异常(降级)
        }
        return result;
    }

    /// <summary>
    /// 建立 物理盘 Index -> 逻辑盘符 列表 的映射。
    /// Win32_DiskDriveToDiskPartition.Antecedent 引用 Win32_DiskDrive.DeviceID="\\\\.\\PHYSICALDRIVE{index}"
    /// Win32_LogicalDiskToPartition.Antecedent 引用 Win32_DiskPartition.DeviceID="Disk #{index}, Partition #{n}"
    /// </summary>
    private void MapLogicalDrives(Dictionary<int, PhysicalDiskInfo> disks)
    {
        if (disks.Count == 0) return;

        // 物理盘 Index -> 盘符列表
        // 通过 DiskDriveToDiskPartition + LogicalDiskToPartition 两步关联

        // 通用方案:查询所有 Win32_LogicalDiskToPartition 关联,建立 分区 -> 盘符 映射
        var partitionToDrive = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        try
        {
            using var ldpSearcher = new ManagementObjectSearcher(
                "SELECT Antecedent, Dependent FROM Win32_LogicalDiskToPartition");
            using var ldpResults = ldpSearcher.Get();
            foreach (var obj in ldpResults.Cast<ManagementObject>())
            {
                using (obj)
                {
                    var antecedent = obj["Antecedent"] as string ?? string.Empty;
                    var dependent = obj["Dependent"] as string ?? string.Empty;
                    // Antecedent: "\\SERVER\root\cimv2:Win32_DiskPartition.DeviceId="Disk #0, Partition #0""
                    // Dependent:  "\\SERVER\root\cimv2:Win32_LogicalDisk.DeviceID="C:""
                    var partKey = ExtractDeviceId(antecedent);  // "Disk #0, Partition #0"
                    var driveLetter = ExtractDeviceId(dependent); // "C:"
                    if (!string.IsNullOrEmpty(partKey) && !string.IsNullOrEmpty(driveLetter))
                    {
                        partitionToDrive[partKey] = driveLetter;
                    }
                }
            }
        }
        catch
        {
            return;
        }

        // 查询所有 Win32_DiskDriveToDiskPartition 关联,建立 物理盘 Index -> 盘符列表
        try
        {
            using var dd2pSearcher = new ManagementObjectSearcher(
                "SELECT Antecedent, Dependent FROM Win32_DiskDriveToDiskPartition");
            using var dd2pResults = dd2pSearcher.Get();
            foreach (var obj in dd2pResults.Cast<ManagementObject>())
            {
                using (obj)
                {
                    var antecedent = obj["Antecedent"] as string ?? string.Empty;
                    var dependent = obj["Dependent"] as string ?? string.Empty;
                    // Antecedent: "\\...\Win32_DiskDrive.DeviceID="\\\\.\\PHYSICALDRIVE0""
                    // Dependent:  "\\...\Win32_DiskPartition.DeviceId="Disk #0, Partition #0""
                    var driveKey = ExtractDeviceId(antecedent);  // "\\\\.\\PHYSICALDRIVE0"
                    var partKey = ExtractDeviceId(dependent);    // "Disk #0, Partition #0"

                    var diskIndex = ParsePhysicalDriveIndex(driveKey);
                    if (diskIndex.HasValue && disks.TryGetValue(diskIndex.Value, out var info) &&
                        partitionToDrive.TryGetValue(partKey, out var driveLetter))
                    {
                        info.LogicalDrives.Add(driveLetter);
                    }
                }
            }
        }
        catch
        {
            // 降级:无盘符关联
        }
    }

    /// <summary>
    /// 从 WMI 对象路径提取 DeviceID 值。
    /// 输入: "\\SERVER\root\cimv2:Win32_DiskPartition.DeviceId="Disk #0, Partition #0""
    /// 输出: "Disk #0, Partition #0"(去除引号)
    /// </summary>
    internal static string ExtractDeviceId(string? path)
    {
        if (string.IsNullOrEmpty(path)) return string.Empty;
        var idx = path.IndexOf("DeviceID=\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) idx = path.IndexOf("DeviceId=\"", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return string.Empty;
        var start = idx + "DeviceID=\"".Length;
        // 兼容大小写
        if (start > path.Length) return string.Empty;
        var end = path.IndexOf('"', start);
        if (end < 0) return string.Empty;
        return path.Substring(start, end - start);
    }

    /// <summary>
    /// 从物理盘 DeviceID 字符串解析盘索引。
    /// 输入: "\\\\.\\PHYSICALDRIVE0" -> 0
    /// 输入: "\\\\.\\PHYSICALDRIVE2" -> 2
    /// </summary>
    internal static int? ParsePhysicalDriveIndex(string? driveKey)
    {
        if (string.IsNullOrEmpty(driveKey)) return null;
        // 匹配 PHYSICALDRIVE 后的数字
        var idx = driveKey.IndexOf("PHYSICALDRIVE", StringComparison.OrdinalIgnoreCase);
        if (idx < 0) return null;
        var numStart = idx + "PHYSICALDRIVE".Length;
        if (numStart >= driveKey.Length) return null;
        var numStr = new StringBuilder();
        for (int i = numStart; i < driveKey.Length && char.IsDigit(driveKey[i]); i++)
        {
            numStr.Append(driveKey[i]);
        }
        return int.TryParse(numStr.ToString(), out var n) ? n : null;
    }
}
