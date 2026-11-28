using System.IO;
using DiskIoStats.Helpers;

namespace DiskIoStats.Tests;

[TestClass]
public sealed class ErrorLoggerTests
{
    /// <summary>
    /// P2-2:MigrateLegacyLogsAt 应把旧 error.log / error.log.old 合并到当天 error-YYYY-MM-DD.log,
    /// 然后删除两个旧文件。验证迁移头与内容顺序(旧日志在前)。
    /// </summary>
    [TestMethod]
    public void MigrateLegacyLogsAt_MergesLegacyErrorLogAndErrorLogOld_ThenDeletesThem()
    {
        var dir = CreateTempDirectory();
        try
        {
            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            // 当天已有日志(模拟当天已产生新错误)
            File.WriteAllText(todayLog, "[今日新错误]\r\n");
            File.WriteAllText(Path.Combine(dir, "error.log"), "[旧主日志]");
            File.WriteAllText(Path.Combine(dir, "error.log.old"), "[旧轮转日志]");

            ErrorLogger.MigrateLegacyLogsAt(dir);

            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log")), "error.log 应被删除");
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.old")), "error.log.old 应被删除");
            // P2 复审:成功删除旧文件后应清除 .migrated 哨兵,否则永久哨兵会吞掉未来同名新文件
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.migrated")), "error.log 删除成功后哨兵应被清除");
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.old.migrated")), "error.log.old 删除成功后哨兵应被清除");
            Assert.IsTrue(File.Exists(todayLog), "当天日志应存在");

            var content = File.ReadAllText(todayLog);
            // 迁移顺序:先迁移 error.log.old(数组首位),再 error.log,最后是当天已有内容
            StringAssert.Contains(content, "迁移自旧日志 error.log.old");
            StringAssert.Contains(content, "[旧轮转日志]");
            StringAssert.Contains(content, "迁移自旧日志 error.log");
            StringAssert.Contains(content, "[旧主日志]");
            StringAssert.Contains(content, "[今日新错误]");
            // 旧日志应在当天新错误之前(合并时旧内容在前)
            Assert.IsTrue(content.IndexOf("[旧主日志]", StringComparison.Ordinal) < content.IndexOf("[今日新错误]", StringComparison.Ordinal),
                "旧日志内容应合并到当天已有内容之前");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// P2-2:旧实现 LegacyOldLogPath = LogDir + ".old" 误指向 %AppData%\DiskIoStats.old。
    /// 迁移应在 error.log.old(而非 DiskIoStats.old)上操作。此测试构造 error.log.old 并验证它被迁移删除。
    /// </summary>
    [TestMethod]
    public void MigrateLegacyLogsAt_LegacyOldPathIsErrorLogOld_NotAppDataDotOld()
    {
        var dir = CreateTempDirectory();
        try
        {
            // 放一个 DiskIoStats.old 干扰文件:它不应被迁移(旧 bug 路径指向它,修复后不应触碰)
            var appDataDotOld = Path.Combine(dir, "DiskIoStats.old");
            File.WriteAllText(appDataDotOld, "[不应被迁移]");
            File.WriteAllText(Path.Combine(dir, "error.log.old"), "[应被迁移]");

            ErrorLogger.MigrateLegacyLogsAt(dir);

            // error.log.old 应被删除并合并到当天日志
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.old")), "error.log.old 应被迁移删除");
            // DiskIoStats.old 不应被迁移(修复后路径不再指向它)
            Assert.IsTrue(File.Exists(appDataDotOld), "DiskIoStats.old 不应被迁移触碰");

            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            Assert.IsTrue(File.Exists(todayLog));
            var content = File.ReadAllText(todayLog);
            StringAssert.Contains(content, "[应被迁移]");
            Assert.IsFalse(content.Contains("[不应被迁移]"), "DiskIoStats.old 内容不应出现在迁移结果中");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// 无旧文件时迁移不应抛异常,也不创建当天日志(无内容可迁移)。
    /// </summary>
    [TestMethod]
    public void MigrateLegacyLogsAt_NoLegacyFiles_DoesNothing()
    {
        var dir = CreateTempDirectory();
        try
        {
            ErrorLogger.MigrateLegacyLogsAt(dir);

            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            Assert.IsFalse(File.Exists(todayLog), "无旧文件时不应创建当天日志");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// P2 复审:幂等性。若旧文件删除失败(被占用/权限),下次启动不应重复合并产生重复日志。
    /// 用一个以 FileShare.Read 持有的 FileStream 真正阻止删除(File.Delete 抛 IOException):
    /// ReadAllText 仍可读(读共享兼容),但 Delete 因句柄占用失败 -> 哨兵保留 -> 再次迁移跳过。
    /// 不再用"删除后重建同名文件"的旧做法(那恰好把"永久哨兵吞新文件"的错误行为断言成正确)。
    /// </summary>
    [TestMethod]
    public void MigrateLegacyLogsAt_DeleteFailed_RetryDoesNotDuplicate()
    {
        var dir = CreateTempDirectory();
        FileStream? heldHandle = null;
        try
        {
            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            File.WriteAllText(Path.Combine(dir, "error.log"), "[旧主日志]");

            // 以 FileShare.Read 持有句柄:ReadAllText(也用 FileShare.Read)能读,但 File.Delete 失败。
            // 这真正模拟"合并成功但删除因占用失败"的真实场景。
            heldHandle = new FileStream(Path.Combine(dir, "error.log"),
                FileMode.Open, FileAccess.Read, FileShare.Read);

            // 首次迁移:合并成功,但删除因句柄占用失败,哨兵保留
            ErrorLogger.MigrateLegacyLogsAt(dir);
            var firstContent = File.ReadAllText(todayLog);
            Assert.AreEqual(1, CountOccurrences(firstContent, "迁移自旧日志 error.log"), "首次迁移应只出现一次迁移头");
            // 旧文件因占用仍在,哨兵保留
            Assert.IsTrue(File.Exists(Path.Combine(dir, "error.log")), "删除失败时旧文件应仍存在");
            Assert.IsTrue(File.Exists(Path.Combine(dir, "error.log.migrated")), "删除失败时哨兵应保留");

            // 再次迁移:哨兵存在应跳过,不重复合并
            ErrorLogger.MigrateLegacyLogsAt(dir);

            var secondContent = File.ReadAllText(todayLog);
            Assert.AreEqual(firstContent, secondContent, "哨兵存在时再次迁移不应改变当天日志(无重复)");
            Assert.AreEqual(1, CountOccurrences(secondContent, "迁移自旧日志 error.log"), "再次迁移不应产生重复迁移头");
            Assert.AreEqual(1, CountOccurrences(secondContent, "[旧主日志]"), "旧内容不应重复");
        }
        finally
        {
            heldHandle?.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>
    /// P2 复审回归防护:成功删除旧文件后哨兵应被清除,使未来同名新文件(如降级旧版本重新生成的
    /// error.log)能被正常合并,而非被永久哨兵吞掉(既不合并也不清理)。
    /// 旧实现删除成功后仍保留哨兵,此测试在旧实现下会失败(新 error.log 被跳过,内容丢失)。
    /// </summary>
    [TestMethod]
    public void MigrateLegacyLogsAt_AfterSuccessfulDelete_NewSameNameFileIsMigrated()
    {
        var dir = CreateTempDirectory();
        try
        {
            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            // 第一批旧日志
            File.WriteAllText(Path.Combine(dir, "error.log"), "[第一批旧日志]");

            // 首次迁移:合并 + 删除成功 -> 哨兵应被清除
            ErrorLogger.MigrateLegacyLogsAt(dir);
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log")), "首批旧文件应被删除");
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.migrated")), "删除成功后哨兵应被清除");
            var firstContent = File.ReadAllText(todayLog);
            StringAssert.Contains(firstContent, "[第一批旧日志]");

            // 模拟降级到旧版本重新生成 error.log(新内容)
            File.WriteAllText(Path.Combine(dir, "error.log"), "[第二批新日志]");

            // 再次迁移:旧哨兵已清除,新文件应被正常合并(而非被永久哨兵吞掉)
            ErrorLogger.MigrateLegacyLogsAt(dir);

            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log")), "第二批文件应被迁移删除");
            var secondContent = File.ReadAllText(todayLog);
            StringAssert.Contains(secondContent, "[第一批旧日志]", "首批内容应保留");
            StringAssert.Contains(secondContent, "[第二批新日志]", "第二批新内容应被合并(不应被哨兵吞掉)");
            // 第二批迁移头应出现(被正常合并),且旧文件再次删除后哨兵再次清除
            Assert.AreEqual(2, CountOccurrences(secondContent, "迁移自旧日志 error.log"),
                "两批都应各产生一次迁移头");
            Assert.IsFalse(File.Exists(Path.Combine(dir, "error.log.migrated")), "第二批删除成功后哨兵应再次清除");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void MigrateLegacyLogsAt_DeleteFailedThenAppended_MigratesOnlyNewContentAndCleansUp()
    {
        var dir = CreateTempDirectory();
        FileStream? heldHandle = null;
        try
        {
            var legacy = Path.Combine(dir, "error.log");
            var sentinel = legacy + ".migrated";
            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            File.WriteAllText(legacy, "[首批旧日志]");

            heldHandle = new FileStream(legacy, FileMode.Open, FileAccess.Read, FileShare.Read);
            ErrorLogger.MigrateLegacyLogsAt(dir);
            heldHandle.Dispose();
            heldHandle = null;

            File.AppendAllText(legacy, "[占用期间新增日志]");
            ErrorLogger.MigrateLegacyLogsAt(dir);

            var migrated = File.ReadAllText(todayLog);
            Assert.AreEqual(1, CountOccurrences(migrated, "[首批旧日志]"), "已迁移内容不应重复");
            Assert.AreEqual(1, CountOccurrences(migrated, "[占用期间新增日志]"), "删除失败后追加的内容必须继续迁移");
            Assert.IsFalse(File.Exists(legacy), "占用解除后应重试删除旧文件");
            Assert.IsFalse(File.Exists(sentinel), "旧文件删除后应清理迁移状态");
        }
        finally
        {
            heldHandle?.Dispose();
            Directory.Delete(dir, recursive: true);
        }
    }

    [TestMethod]
    public void MigrateLegacyLogsAt_OrphanedSentinelWithoutLegacyFile_IsRemoved()
    {
        var dir = CreateTempDirectory();
        try
        {
            var sentinel = Path.Combine(dir, "error.log.migrated");
            File.WriteAllText(sentinel, "stale-state");

            ErrorLogger.MigrateLegacyLogsAt(dir);

            Assert.IsFalse(File.Exists(sentinel), "旧文件不存在时应清理孤立哨兵，避免吞掉未来同名文件");
        }
        finally
        {
            Directory.Delete(dir, recursive: true);
        }
    }

    // ===== 测试隔离 seam(LogDirectoryOverride) =====

    /// <summary>
    /// 重定向后 Log 应写入重定向目录,而非默认 AppData 目录。
    /// 修复背景:此前测试运行会把预期失败写入真实 %AppData%\DiskIoStats\error-*.log。
    /// </summary>
    [TestMethod]
    public void Log_WithDirectoryOverride_WritesToOverrideDir()
    {
        var dir = CreateTempDirectory();
        var previous = ErrorLogger.LogDirectoryOverride;
        try
        {
            ErrorLogger.LogDirectoryOverride = dir;
            Assert.AreEqual(dir, ErrorLogger.CurrentLogDir, "重定向后 CurrentLogDir 应指向临时目录");

            ErrorLogger.Log(new InvalidOperationException("test-override-marker"), "ErrorLoggerTests");

            var todayLog = Path.Combine(dir, $"error-{DateTime.Now:yyyy-MM-dd}.log");
            Assert.IsTrue(File.Exists(todayLog), "重定向目录下应生成当天日志");
            var content = File.ReadAllText(todayLog);
            StringAssert.Contains(content, "test-override-marker", "日志内容应包含写入的异常");
            StringAssert.Contains(content, "ErrorLoggerTests", "日志应包含来源标注");
        }
        finally
        {
            ErrorLogger.LogDirectoryOverride = previous;
            Directory.Delete(dir, recursive: true);
        }
    }

    /// <summary>置 null 后恢复默认 AppData 目录(不残留测试目录)。</summary>
    [TestMethod]
    public void LogDirectoryOverride_Null_RestoresDefaultDir()
    {
        var dir = CreateTempDirectory();
        var previous = ErrorLogger.LogDirectoryOverride;
        try
        {
            ErrorLogger.LogDirectoryOverride = dir;
            Assert.AreEqual(dir, ErrorLogger.CurrentLogDir);

            ErrorLogger.LogDirectoryOverride = null;
            Assert.AreEqual(ErrorLogger.DefaultLogDir, ErrorLogger.CurrentLogDir,
                "置 null 后应恢复默认日志目录");
        }
        finally
        {
            ErrorLogger.LogDirectoryOverride = previous;
            Directory.Delete(dir, recursive: true);
        }
    }

    private static int CountOccurrences(string haystack, string needle)
    {
        int count = 0, i = 0;
        while ((i = haystack.IndexOf(needle, i, StringComparison.Ordinal)) >= 0)
        {
            count++;
            i += needle.Length;
        }
        return count;
    }

    private static string CreateTempDirectory()
    {
        var directory = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        return directory;
    }
}
