namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// FileIO 名称类事件类型(WP-A Gate A 诊断)。
/// EtwDiskIoAttributor 分别订阅 FileIOName/FileIOFileCreate/FileIOFileRundown,
/// 通过此枚举告知聚合器事件来源,用于验证 FileRundown 是否补齐已有文件对象。
/// </summary>
public enum FileNameEventType
{
    /// <summary>FileIOName(文件命名/重命名)。</summary>
    Name,

    /// <summary>FileIOFileCreate(文件新建)。</summary>
    Create,

    /// <summary>FileIOFileRundown(ETW 启动时对已存在文件对象的补发)。</summary>
    Rundown
}
