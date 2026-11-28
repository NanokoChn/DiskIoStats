using System.Management;
using DiskIoStats.Helpers;
using DiskIoStats.Models;

namespace DiskIoStats.Collector;

/// <summary>
/// 通过 WMI Win32_LogicalDisk 查询磁盘元数据。
/// 仅在启动时调用一次,不做周期扫描。
/// </summary>
public static class WmiDiskInfoProvider
{
    public static IReadOnlyList<DiskInfo> GetLogicalDisks()
    {
        var results = new List<DiskInfo>();
        try
        {
            using var searcher = new ManagementObjectSearcher(
                "SELECT DeviceID, DriveType, VolumeName, Size FROM Win32_LogicalDisk");
            // ManagementObjectCollection 实现 IDisposable,持有 COM 对象枚举器,必须显式释放。
            using var collection = searcher.Get();
            foreach (var obj in collection.Cast<ManagementObject>())
            {
                using (obj)
                {
                    var deviceId = obj["DeviceID"] as string ?? string.Empty;
                    if (string.IsNullOrEmpty(deviceId)) continue;

                    results.Add(BuildDiskInfo(
                        deviceId,
                        obj["DriveType"],
                        obj["Size"],
                        obj["VolumeName"] as string));
                }
            }
        }
        catch (Exception ex)
        {
            // WMI 在某些精简系统上不可用,降级返回空列表,不抛异常避免崩溃。
            // 记录到错误日志便于排查(WMI 服务未启动、COM 权限不足等)。
            ErrorLogger.Log(ex, "WmiDiskInfoProvider.GetLogicalDisks");
        }
        return results;
    }

    private static uint? SafeGetUInt(object? raw)
    {
        if (raw is null) return null;
        try { return Convert.ToUInt32(raw); }
        catch { return null; }
    }

    /// <summary>
    /// 安全读取 ulong(WMI 返回的 boxed object)。
    /// Win32_LogicalDisk.Size 对 4GB+ 盘会超出 uint 范围,必须用 ulong。
    /// </summary>
    private static ulong? SafeGetULong(object? raw)
    {
        if (raw is null) return null;
        try { return Convert.ToUInt64(raw); }
        catch { return null; }
    }

    /// <summary>
    /// 从 WMI 原始字段构造 DiskInfo。抽出为 internal 方法以便单元测试 IsReady 判定逻辑,
    /// 无需真实 WMI 查询。Win32_LogicalDisk 没有直接的 IsReady 字段:
    /// 未就绪盘(未插入媒体的可移动盘/光盘)的 Size 为 null,
    /// Size 可读且大于 0 时判定为就绪。
    /// </summary>
    internal static DiskInfo BuildDiskInfo(string deviceId, object? driveTypeRaw, object? sizeRaw, string? volumeName)
    {
        var size = SafeGetULong(sizeRaw);
        return new DiskInfo
        {
            DriveLetter = deviceId,
            DriveType = MapDriveType(SafeGetUInt(driveTypeRaw)),
            IsReady = size.HasValue && size.Value > 0,
            VolumeLabel = volumeName
        };
    }

    private static string MapDriveType(uint? code) => code switch
    {
        2 => "Removable",
        3 => "Fixed",
        4 => "Remote",
        5 => "CDROM",
        6 => "RAMDisk",
        _ => "Unknown"
    };
}
