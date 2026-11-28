namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// NT 设备路径到逻辑盘符的解析结果。
/// ETW FileIOName 事件提供的文件名是 NT 路径(如 \Device\HarddiskVolume3\work\a.bin),
/// 需要通过 QueryDosDevice 建立的映射表解析为逻辑盘符(如 C:)。
/// </summary>
/// <param name="IsResolved">是否成功解析到逻辑盘符。UNC 路径、裸文件名、无盘符卷 → false。</param>
/// <param name="Drive">逻辑盘符(如 "C:"),未解析时为 "&lt;unknown&gt;"。</param>
public sealed record DriveResolution(bool IsResolved, string Drive)
{
    /// <summary>未解析的默认值,Drive = "&lt;unknown&gt;"。</summary>
    public static DriveResolution Unknown { get; } = new(false, "<unknown>");

    /// <summary>已解析的便捷构造。</summary>
    public static DriveResolution Resolved(string drive) => new(true, drive);
}

/// <summary>
/// NT 设备路径 → 逻辑盘符解析器接口。
/// 启动时通过 QueryDosDevice 建立 \Device\HarddiskVolumeN → C: 的映射表,
/// 收到 FileIOName 事件的 NT 路径时按最长前缀匹配解析。
///
/// 接口化便于单元测试用 fake resolver 替换(无需真实 QueryDosDevice 调用)。
/// </summary>
public interface ILogicalDriveResolver
{
    /// <summary>
    /// 解析 NT 设备路径为逻辑盘符。
    /// </summary>
    /// <param name="ntPath">ETW FileIOName 事件提供的文件名(NT 路径,如 \Device\HarddiskVolume3\work\a.bin)。</param>
    /// <returns>解析结果。无盘符卷、UNC、无法识别路径 → IsResolved=false, Drive="&lt;unknown&gt;"。</returns>
    DriveResolution Resolve(string? ntPath);

    /// <summary>
    /// 刷新盘符映射表。盘符可能因 USB 插拔、网络映射等动态变化。
    /// 调用方应在启动时和定期(如每小时)调用。
    /// </summary>
    void Refresh();

    /// <summary>
    /// 将 NT 设备路径转换为用户可读的 DOS 路径(如 C:\Users\file.txt)。
    /// ETW FileIOName 事件提供的 FileName 是 NT 路径(如 \Device\HarddiskVolume3\Users\file.txt),
    /// 直接展示给用户不友好。此方法用盘符替换 NT 设备前缀。
    /// 无法转换时(网络路径、裸文件名等)返回原始路径。
    /// 默认实现返回原始路径,由 QueryDosDeviceDriveResolver 重写。
    /// </summary>
    string? TryConvertToDosPath(string? ntPath) => ntPath;

    /// <summary>
    /// 一次调用同时返回盘符解析结果 + DOS 路径(修复:原实现 Resolve + TryConvertToDosPath 各扫描一次前缀表)。
    /// 高频回调内避免重复前缀匹配,降低 ETW 高负载下的 CPU 和锁竞争。
    /// 默认实现组合调用 Resolve + TryConvertToDosPath,由 QueryDosDeviceDriveResolver 重写为单次扫描。
    /// </summary>
    /// <param name="ntPath">ETW FileIOName 事件提供的文件名(NT 路径)。</param>
    /// <returns>(盘符解析结果, DOS 路径)。DOS 路径无法转换时返回原始路径。</returns>
    (DriveResolution resolution, string? dosPath) ResolveWithDosPath(string? ntPath)
        => (Resolve(ntPath), TryConvertToDosPath(ntPath));
}
