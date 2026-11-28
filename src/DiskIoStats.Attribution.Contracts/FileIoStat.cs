namespace DiskIoStats.Attribution.Contracts;

/// <summary>
/// 单个文件路径的 I/O 统计(P1:文件级归因)。
/// 附属于 <see cref="ProcessDiskIoSample"/>，反映某进程在某盘上 Top-N 文件的读写量。
/// </summary>
/// <param name="FilePath">完整 NT 路径(如 \Device\HarddiskVolume3\Users\xxx\file.txt)。</param>
/// <param name="ReadBytes">本采样窗口内从该文件读取的字节数。</param>
/// <param name="WriteBytes">本采样窗口内写入该文件的字节数。</param>
public sealed record FileIoStat(string FilePath, long ReadBytes, long WriteBytes);
