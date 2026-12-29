using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace DiskIoStats.Export;

/// <summary>
/// CSV 日志按大小滚动策略。
/// 当前活动文件名固定为 disk-io.csv;达到大小上限后重命名为带时间戳的归档文件
/// (如 disk-io-20260704-103000.csv),并保留最近 maxArchiveCount 个归档,超出删除最早的。
/// 归档文件名形如 disk-io-{yyyyMMdd-HHmmss}.csv,与活动文件 disk-io.csv 通过是否有连字符 + 时间戳区分,
/// 故 ListArchives 用正则精确匹配归档,不会误把活动文件计入归档列表。
/// </summary>
public sealed class CsvLogRollingPolicy
{
    /// <summary>活动文件名(无连字符 + 时间戳,不会匹配归档正则)。</summary>
    public const string ActiveFileName = "disk-io.csv";

    /// <summary>归档文件名前缀,与活动文件区分。</summary>
    private const string ArchivePrefix = "disk-io-";

    /// <summary>归档文件名正则:disk-io-{8位日期}-{6位时间}(-N 后缀可选).csv。</summary>
    private static readonly Regex ArchivePattern =
        new(@"^disk-io-(\d{8})-(\d{6})(?:-(\d+))?\.csv$", RegexOptions.Compiled);

    private readonly string _directory;
    private readonly long _maxFileSizeBytes;
    private readonly int _maxArchiveCount;

    public CsvLogRollingPolicy(string directory, long maxFileSizeBytes, int maxArchiveCount)
    {
        _directory = directory;
        // 非法值(<=0)回落到默认 10MB,而非 long.MaxValue(永不滚动导致活动文件无界增长)
        _maxFileSizeBytes = maxFileSizeBytes > 0 ? maxFileSizeBytes : 10L * 1024 * 1024;
        // 至少保留 1 个归档,配置非法值时回落到 5
        _maxArchiveCount = maxArchiveCount < 1 ? 5 : maxArchiveCount;
    }

    /// <summary>
    /// 当前活动文件是否应滚动(达到大小上限)。文件不存在或读取失败返回 false。
    /// </summary>
    public bool ShouldRoll(string filePath)
    {
        try
        {
            return File.Exists(filePath) && new FileInfo(filePath).Length >= _maxFileSizeBytes;
        }
        catch
        {
            // 文件被独占或无权限等情况:不滚动,避免主流程异常
            return false;
        }
    }

    /// <summary>
    /// 执行滚动:把活动文件重命名为带时间戳的归档,然后清理超出上限的归档。
    /// 失败时静默(best-effort),不抛出以免影响主流程。
    /// </summary>
    public void Roll(string currentFilePath)
    {
        try
        {
            if (!File.Exists(currentFilePath))
            {
                return;
            }

            var archivePath = GetUniqueArchivePath();
            // File.Move 在同卷下是原子操作,且不会覆盖已存在文件(若覆盖会抛异常,已通过 GetUniqueArchivePath 规避)
            File.Move(currentFilePath, archivePath);
        }
        catch
        {
            // 重命名失败(权限/独占/同名)时直接返回,活动文件继续被追加,下次 flush 再尝试滚动
            return;
        }

        PruneArchives();
    }

    /// <summary>
    /// 生成不冲突的归档文件路径。同秒内多次滚动时追加 -2、-3 后缀。
    /// </summary>
    private string GetUniqueArchivePath()
    {
        var baseName = $"{ArchivePrefix}{DateTime.Now:yyyyMMdd-HHmmss}";
        var path = Path.Combine(_directory, baseName + ".csv");
        int suffix = 2;
        while (File.Exists(path))
        {
            path = Path.Combine(_directory, $"{baseName}-{suffix}.csv");
            suffix++;
        }
        return path;
    }

    /// <summary>
    /// 列出当前目录下所有归档文件(不含活动文件)。M-4:按文件名解析的时间戳与数字后缀排序,
    /// 解析失败时回退到 LastWriteTimeUtc + Name;不再使用受 NTFS File System Tunneling
    /// 影响的 CreationTime(复制/移动文件后创建时间可能被旧归档值污染,导致淘汰错文件)。
    /// </summary>
    private List<FileInfo> ListArchives()
    {
        try
        {
            if (!Directory.Exists(_directory))
            {
                return new List<FileInfo>();
            }

            var items = new List<(FileInfo Info, DateTime SortTime, long Suffix)>();
            foreach (var path in Directory.GetFiles(_directory, "disk-io-*.csv"))
            {
                var match = ArchivePattern.Match(Path.GetFileName(path));
                if (!match.Success) continue;
                var info = new FileInfo(path);
                if (TryParseArchiveTimestamp(match, out var timestampUtc))
                {
                    items.Add((info, timestampUtc, ParseArchiveSuffix(match)));
                }
                else
                {
                    // 文件名时间戳非法(如手工改名):回退写入时间(UTC) + 文件名排序
                    items.Add((info, info.LastWriteTimeUtc, 0));
                }
            }

            return items
                .OrderBy(x => x.SortTime)
                .ThenBy(x => x.Suffix)
                .ThenBy(x => x.Info.LastWriteTimeUtc)
                .ThenBy(x => x.Info.Name, StringComparer.OrdinalIgnoreCase)
                .Select(x => x.Info)
                .ToList();
        }
        catch
        {
            return new List<FileInfo>();
        }
    }

    private static bool TryParseArchiveTimestamp(Match match, out DateTime timestampUtc)
    {
        // P2R-M2:归档文件名由本地时间生成,按 AssumeLocal 解析后转 UTC,
        // 与回退分支的 LastWriteTimeUtc 统一为同一 UTC 基准排序。
        if (DateTime.TryParseExact(
                $"{match.Groups[1].Value}-{match.Groups[2].Value}",
                "yyyyMMdd-HHmmss",
                CultureInfo.InvariantCulture,
                DateTimeStyles.AssumeLocal,
                out var localTime))
        {
            timestampUtc = localTime.ToUniversalTime();
            return true;
        }
        timestampUtc = default;
        return false;
    }

    /// <summary>解析可选的 -N 数字后缀(无后缀视作 0)。</summary>
    private static long ParseArchiveSuffix(Match match)
    {
        return match.Groups[3].Success
            && long.TryParse(match.Groups[3].Value, NumberStyles.None, CultureInfo.InvariantCulture, out var suffix)
            ? suffix
            : 0;
    }

    /// <summary>
    /// 删除超出保留上限的最早归档。best-effort,单个删除失败不影响整体。
    /// L-01:删除失败时停止本轮清理(保留最旧失败文件,不再删较新的),
    /// BUG5 修复:原 break 策略在最旧文件被长期占用时导致归档无界增长(每次 Roll 新增但删不掉旧)。
    /// 改为跳过删不掉的文件继续尝试下一个,同时保留硬上限保护:超限文件仍尝试删,
    /// 删不掉的跳过,至少能删掉可删的,减缓增长。
    /// </summary>
    private void PruneArchives()
    {
        var archives = ListArchives();
        // 只尝试删除超出上限的归档(从最旧开始),删不掉的跳过继续尝试
        var excess = archives.Count - _maxArchiveCount;
        for (int i = 0; i < excess && i < archives.Count; i++)
        {
            try
            {
                archives[i].Delete();
            }
            catch
            {
                // 删除失败(被占用等)跳过,继续尝试下一个较新归档
            }
        }
    }
}
