using System.IO;
using System.Security.Cryptography;
using System.Text;

namespace DiskIoStats.Helpers;

/// <summary>
/// 全局异常日志写入器。按日期滚动:error-YYYY-MM-DD.log,保留最近 7 天(C9 优化)。
/// 旧实现单文件 error.log + error.log.old 仅保留 1 份,长期运行错误历史丢失。
/// 写入失败静默吞,绝不影响主流程。路径:%AppData%\DiskIoStats\。
/// 兼容:启动时若发现旧 error.log/error.log.old,合并到当天文件后删除,平滑迁移。
/// </summary>
public static class ErrorLogger
{
    private static string LogDir = DefaultLogDir;
    private static string? _logDirectoryOverride;

    /// <summary>默认日志目录(%AppData%\DiskIoStats)。</summary>
    internal static string DefaultLogDir => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData),
        "DiskIoStats");

    /// <summary>
    /// 测试隔离 seam:重定向日志目录,避免测试运行把预期错误写入真实 AppData
    /// (实测:测试触发的 CsvExporter/HistoryStore 等预期失败会出现在用户 error-*.log 中)。
    /// 置 null 恢复默认目录。仅测试初始化/清理时调用,运行期不应变更。
    /// </summary>
    internal static string? LogDirectoryOverride
    {
        get => _logDirectoryOverride;
        set
        {
            _logDirectoryOverride = value;
            LogDir = value ?? DefaultLogDir;
            // 目录变更后允许在新目录重新执行旧日志迁移与过期清理
            _migrationDone = false;
        }
    }

    /// <summary>当前生效的日志目录(诊断/测试断言用)。</summary>
    internal static string CurrentLogDir => LogDir;

    /// <summary>保留天数。超过 7 天的日志文件启动时清理。</summary>
    private const int RetentionDays = 7;

    // 旧单文件路径(error.log / error.log.old)在 MigrateLegacyLogsAt 内按 logDir 拼装,
    // 不再用静态字段持有(供测试在临时目录验证迁移)。P2-2:旧值 LogDir+".old" 已修正为 error.log.old。

    /// <summary>
    /// 并发锁:Log 可被 Dispatcher / AppDomain / TaskScheduler 三处同时调用,
    /// 文件追加非原子,加锁避免日志丢失或异常。
    /// </summary>
    private static readonly object _lock = new();

    /// <summary>是否已执行过迁移(进程内只迁移一次,避免每次 Log 都检查)。</summary>
    private static bool _migrationDone;

    /// <summary>上次执行过期日志清理的本地日期;跨日写日志时再次清理,避免常驻进程无限累积。</summary>
    private static DateTime _lastPurgeDate;

    /// <summary>
    /// 追加一条异常记录。source 标注来源(Dispatcher / AppDomain / TaskScheduler)便于排查。
    /// </summary>
    public static void Log(Exception ex, string source)
    {
        lock (_lock)
        {
            try
            {
                Directory.CreateDirectory(LogDir);
                var today = DateTime.Now.Date;
                // 首次调用时迁移旧日志并清理过期文件(进程内只执行一次)
                if (!_migrationDone)
                {
                    MigrateLegacyLogs();
                    PurgeExpiredLogs();
                    _lastPurgeDate = today;
                    _migrationDone = true;
                }
                else if (_lastPurgeDate != today)
                {
                    // 跨日再次清理:长期常驻进程无需重启也能淘汰超过保留天数的日志
                    PurgeExpiredLogs();
                    _lastPurgeDate = today;
                }

                var logPath = Path.Combine(LogDir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
                var message =
                    $"[{DateTime.Now:yyyy-MM-dd HH:mm:ss}] [{source}] " +
                    $"{ex.GetType().FullName}: {ex.Message}\r\n" +
                    $"Stack: {ex.StackTrace}\r\n\r\n";
                File.AppendAllText(logPath, message);
            }
            catch
            {
                // 日志写入本身失败不再抛出,避免异常处理器二次崩溃
            }
        }
    }

    /// <summary>
    /// 迁移旧 error.log / error.log.old 到当天日志文件后删除,平滑过渡到按日期滚动。
    /// 旧文件内容追加到 error-今日.log 顶部,保留历史错误记录不丢失。
    /// </summary>
    private static void MigrateLegacyLogs() => MigrateLegacyLogsAt(LogDir);

    /// <summary>
    /// 在指定日志目录执行旧日志迁移(供测试在临时目录验证,不污染真实 AppData)。
    /// 迁移 error.log 与 error.log.old 到当天 error-YYYY-MM-DD.log,完成后删除旧文件。
    /// 幂等状态记录已迁移的字节长度与前缀哈希。删除失败时，下次只迁移新增后缀并重试删除；
    /// 文件被截断或替换时按新代次完整迁移。删除成功或旧文件已不存在时清理状态文件。
    /// </summary>
    internal static void MigrateLegacyLogsAt(string logDir)
    {
        var todayLog = Path.Combine(logDir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
        var legacyLog = Path.Combine(logDir, "error.log");
        var legacyOld = Path.Combine(logDir, "error.log.old");
        foreach (var legacy in new[] { legacyOld, legacyLog })
        {
            try
            {
                var sentinel = legacy + ".migrated";
                if (!File.Exists(legacy))
                {
                    TryDelete(sentinel);
                    continue;
                }

                var bytes = File.ReadAllBytes(legacy);
                var migratedLength = GetMigratedPrefixLength(sentinel, bytes);
                if (migratedLength < bytes.Length)
                {
                    var content = migratedLength == 0
                        ? File.ReadAllText(legacy)
                        : Encoding.UTF8.GetString(bytes, migratedLength, bytes.Length - migratedLength);
                    var header = $"===== 迁移自旧日志 {Path.GetFileName(legacy)} =====\r\n";
                    // 若当天日志已存在,先读旧内容再合并写入(旧日志在前,新日志在后)
                    if (File.Exists(todayLog))
                    {
                        var existing = File.ReadAllText(todayLog);
                        File.WriteAllText(todayLog, header + content + "\r\n" + existing);
                    }
                    else
                    {
                        File.WriteAllText(todayLog, header + content);
                    }
                }

                // 记录已迁移的文件代次。删除失败后若旧程序继续追加,下次只迁移新增后缀；
                // 若文件被截断或替换,前缀哈希不匹配,按新代次完整迁移。
                WriteMigrationState(sentinel, bytes);
                try
                {
                    File.Delete(legacy);
                    TryDelete(sentinel);
                }
                catch
                {
                    // 旧文件删除失败不阻断。状态文件保留，下次重试删除并处理可能新增的后缀。
                }
            }
            catch
            {
                // 迁移失败不阻断:旧文件保留,下次启动再试
            }
        }
    }

    private static int GetMigratedPrefixLength(string sentinel, byte[] currentBytes)
    {
        try
        {
            if (!File.Exists(sentinel)) return 0;
            var lines = File.ReadAllLines(sentinel);
            if (lines.Length != 2
                || !int.TryParse(lines[0], out var length)
                || length < 0
                || length > currentBytes.Length)
            {
                return 0;
            }

            var prefixHash = Convert.ToHexString(SHA256.HashData(currentBytes.AsSpan(0, length)));
            return string.Equals(prefixHash, lines[1], StringComparison.OrdinalIgnoreCase) ? length : 0;
        }
        catch
        {
            return 0;
        }
    }

    private static void WriteMigrationState(string sentinel, byte[] bytes)
    {
        var hash = Convert.ToHexString(SHA256.HashData(bytes));
        File.WriteAllText(sentinel, $"{bytes.Length}\r\n{hash}");
    }

    private static void TryDelete(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 清理失败不阻断；下次迁移会再次尝试。
        }
    }

    /// <summary>
    /// 清理超过保留天数的日志文件(error-YYYY-MM-DD.log)。
    /// 按文件名解析日期,早于 RetentionDays 前的删除。
    /// </summary>
    private static void PurgeExpiredLogs()
    {
        try
        {
            var cutoff = DateTime.Now.Date.AddDays(-RetentionDays);
            foreach (var file in Directory.EnumerateFiles(LogDir, "error-*.log"))
            {
                // 文件名格式 error-YYYY-MM-DD.log,取 basename 的日期部分
                var name = Path.GetFileNameWithoutExtension(file);
                // 去掉 "error-" 前缀
                if (name.Length <= 6) continue;
                var dateStr = name[6..];
                if (DateTime.TryParseExact(dateStr, "yyyy-MM-dd", null,
                        System.Globalization.DateTimeStyles.None, out var fileDate))
                {
                    if (fileDate < cutoff)
                    {
                        try { File.Delete(file); } catch { /* 单文件删除失败不影响其他 */ }
                    }
                }
            }
        }
        catch
        {
            // 清理失败不阻断日志写入
        }
    }
}
