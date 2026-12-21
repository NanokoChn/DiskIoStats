using System.IO;
using System.Text.Json;
using DiskIoStats.Anomaly;
using DiskIoStats.Config;
using DiskIoStats.Helpers;
using DiskIoStats.History;
using DiskIoStats.Localization;
using DiskIoStats.ViewModels;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;
using SQLitePCL;

namespace DiskIoStats.Tests;

/// <summary>
/// HistoryStore 单元测试。每个测试用独立临时目录隔离 SQLite 文件,避免相互污染。
/// 覆盖:建库 schema、分钟统计 upsert 与合并、趋势查询、异常事件迁移与查询、
/// 日报生成与查询、体积清理。
/// </summary>
[TestClass]
public class HistoryStoreTests
{
    /// <summary>
    /// 程序集级初始化:注册 SQLitePCL native provider + 把 ErrorLogger 与 SettingsStore
    /// 一并重定向到临时目录。
    /// Microsoft.Data.Sqlite 需配套 bundle 才能调用 Open(),测试程序集独立运行时必须显式初始化一次。
    /// ErrorLogger 重定向:避免测试运行把预期失败(如 CsvExporter 权限用例、HistoryStore 迁移用例)
    /// 写入真实 %AppData%\DiskIoStats\error-*.log,污染用户日志并掩盖真实运行错误(实测问题)。
    /// SettingsStore 重定向:MainViewModel 多处直接调 SettingsStore.Save(),不加隔离会把用户真实
    /// settings.json 覆盖成默认值(实测:列布局清空、自定义异常阈值与多个开关被重置,应用退回引导页)。
    /// 注意:MSTest 程序集内只允许一个 AssemblyInitialize 方法,故合并在此处。
    /// </summary>
    [AssemblyInitialize]
    public static void AssemblyInit(TestContext _)
    {
        Batteries_V2.Init();
        _tempErrorLogDir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "errorlogs", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempErrorLogDir);
        ErrorLogger.LogDirectoryOverride = _tempErrorLogDir;

        _tempSettingsDir = Path.Combine(Path.GetTempPath(), "DiskIoStats.Tests", "settings", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempSettingsDir);
        SettingsStore.DirectoryOverride = _tempSettingsDir;

        // MainViewModel.ApplySettings 会按默认 StartWithWindows=false 调 SetEnabled,
        // 不隔离会删除当前用户真实的 Run\DiskIoStats 项。
        AutoStartManager.SuppressRegistrationForTesting = true;
    }

    /// <summary>
    /// 程序集级清理:删除临时目录,但**不**把两个 override 复位成默认值。
    /// 原因:测试遗留的后台任务(采集失败上报、IPC 重连超时)可能在清理之后才调用 ErrorLogger.Log,
    /// 若此刻目录已复位为 %AppData%,这些测试字符串就会写进用户真实的 error-YYYY-MM-DD.log
    /// (实测到 "磁盘采集连续 3 次失败:counter broken" 与 IpcClient 超时出现在真实日志中)。
    /// 进程随即退出,保留重定向没有副作用。
    /// </summary>
    [AssemblyCleanup]
    public static void AssemblyCleanup()
    {
        try
        {
            if (Directory.Exists(_tempErrorLogDir))
            {
                Directory.Delete(_tempErrorLogDir, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结果
        }
        try
        {
            if (Directory.Exists(_tempSettingsDir))
            {
                Directory.Delete(_tempSettingsDir, recursive: true);
            }
        }
        catch
        {
            // 临时目录清理失败不影响测试结果
        }
    }

    private static string _tempErrorLogDir = string.Empty;

    private static string _tempSettingsDir = string.Empty;

    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_History_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    [TestMethod]
    public void Constructor_CreatesDatabaseFile()
    {
        using var store = new HistoryStore(_tempDir);
        var dbPath = Path.Combine(_tempDir, "history.db");
        Assert.IsTrue(File.Exists(dbPath), "history.db 应在构造后创建");
    }

    [TestMethod]
    public void Constructor_WhenDatabaseDirectoryCannotBeCreated_LogsInitializationFailure()
    {
        var filePath = Path.Combine(_tempDir, "not-a-directory");
        File.WriteAllText(filePath, "occupied");
        var logged = new List<(Exception Exception, string Source)>();

        using var store = new HistoryStore(filePath, (ex, source) => logged.Add((ex, source)));

        Assert.AreEqual(1, logged.Count, "初始化失败应且仅应记录一次");
        Assert.AreEqual("HistoryStore.Initialize", logged[0].Source);
        Assert.IsInstanceOfType<IOException>(logged[0].Exception);
        Assert.AreEqual("历史数据写入失败，请查看错误日志", store.LastWriteWarning,
            "构造失败后状态栏应能读到写入不可用提示");
    }

    [TestMethod]
    public void UpsertMinuteStat_AfterDispose_SetsLastWriteWarning()
    {
        var store = new HistoryStore(_tempDir);
        store.Dispose();
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "app",
            MinuteStart = new DateTime(2026, 8, 13, 12, 0, 0),
            ReadBytes = 1,
            WriteBytes = 1
        });

        Assert.AreEqual("历史数据写入失败，请查看错误日志", store.LastWriteWarning);
    }

    [TestMethod]
    public void UpsertAppDiskMinuteStats_AfterDispose_SetsLastWriteWarning()
    {
        var store = new HistoryStore(_tempDir);
        store.Dispose();
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat
            {
                SessionId = 1,
                AppName = "app",
                DiskId = "C:",
                MinuteStart = new DateTime(2026, 8, 13, 12, 0, 0),
                ReadBytes = 1,
                WriteBytes = 1,
                SampleCount = 1
            }
        });

        Assert.AreEqual("历史数据写入失败，请查看错误日志", store.LastWriteWarning);
    }

    [TestMethod]
    public void LastWriteWarning_FollowsCurrentLanguage_AfterLanguageSwitch()
    {
        try
        {
            using var store = new HistoryStore(_tempDir);
            store.FailMinuteWrites = true;

            // 构造后才切换语言:失败提示必须在触发时读取当前语言,而非缓存构造期文案。
            L.SetLanguageForTesting(L.EnUs);
            store.UpsertMinuteStat(new AppMinuteStat
            {
                AppName = "app",
                MinuteStart = new DateTime(2026, 8, 13, 12, 0, 0),
                ReadBytes = 1,
                WriteBytes = 1
            });

            Assert.AreEqual(
                L.LoadDictionaryForTesting(L.EnUs)["History.WriteFailureWarning"],
                store.LastWriteWarning,
                "en-US 下写入失败提示应动态读取英文语言包");
            Assert.IsFalse(store.LastWriteWarning!.Contains("历史"), "英文提示不应泄漏中文");
        }
        finally
        {
            L.ResetForTesting();
        }
    }

    [TestMethod]
    public void UpsertMinuteStat_Success_ClearsLastWriteWarning()
    {
        using var store = new HistoryStore(_tempDir);
        store.FailMinuteWrites = true;
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "app",
            MinuteStart = new DateTime(2026, 8, 13, 12, 0, 0),
            ReadBytes = 1,
            WriteBytes = 1
        });
        Assert.AreEqual("历史数据写入失败，请查看错误日志", store.LastWriteWarning);

        store.FailMinuteWrites = false;
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "app",
            MinuteStart = new DateTime(2026, 8, 13, 12, 0, 0),
            ReadBytes = 1,
            WriteBytes = 1
        });

        Assert.IsNull(store.LastWriteWarning);
    }

    /// <summary>
    /// P2 回归:schema_version 此前只建表从未写入(E1 实测生产库为空表),
    /// 与"元数据表 schema_version 记录数据库版本"的文档口径不符。
    /// 修复后初始化必须写入当前版本基线,且重复打开(INSERT OR IGNORE)不产生重复行。
    /// </summary>
    [TestMethod]
    public void Initialize_WritesSchemaVersionBaseline_Idempotent()
    {
        using (var store = new HistoryStore(_tempDir))
        {
            // 触发初始化即可
        }
        // 第二次打开:INSERT OR IGNORE 不应重复插入
        using (var store = new HistoryStore(_tempDir)) { }

        var dbPath = Path.Combine(_tempDir, "history.db");
        using var connection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        connection.Open();
        using var cmd = connection.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*), MAX(version) FROM schema_version;";
        using var reader = cmd.ExecuteReader();
        Assert.IsTrue(reader.Read());
        Assert.AreEqual(1, reader.GetInt32(0), "schema_version 应恰好一行(幂等,不重复插入)");
        Assert.AreEqual(HistoryStore.CurrentSchemaVersion, reader.GetInt32(1), "版本值应为当前基线");
    }

    [TestMethod]
    public void UpsertMinuteStat_InsertsNewRow()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 9, 10, 30, 0);
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = minute,
            ReadBytes = 1024,
            WriteBytes = 2048,
            PeakReadBps = 100,
            PeakWriteBps = 200
        });

        var points = store.QueryTrend(new HistoryTrendQuery
        {
            AppName = "chrome",
            From = minute.AddMinutes(-1),
            To = minute.AddMinutes(1)
        });

        Assert.AreEqual(1, points.Count);
        Assert.AreEqual(1024L, points[0].ReadBytes);
        Assert.AreEqual(2048L, points[0].WriteBytes);
    }

    [TestMethod]
    public void UpsertMinuteStat_SameMinuteMergesByAccumulation()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 9, 10, 30, 0);

        // 同一分钟内多次采样:字节累加,峰值取最大
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "app1", MinuteStart = minute,
            ReadBytes = 100, WriteBytes = 200, PeakReadBps = 50, PeakWriteBps = 80
        });
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "app1", MinuteStart = minute,
            ReadBytes = 150, WriteBytes = 250, PeakReadBps = 90, PeakWriteBps = 70
        });

        var points = store.QueryTrend(new HistoryTrendQuery
        {
            AppName = "app1",
            From = minute.AddMinutes(-1),
            To = minute.AddMinutes(1)
        });

        Assert.AreEqual(1, points.Count);
        Assert.AreEqual(250L, points[0].ReadBytes, "读字节应累加 100+150=250");
        Assert.AreEqual(450L, points[0].WriteBytes, "写字节应累加 200+250=450");
        Assert.AreEqual(90L, points[0].PeakReadBps, "峰值读应取 MAX(50,90)=90");
        Assert.AreEqual(80L, points[0].PeakWriteBps, "峰值写应取 MAX(80,70)=80");
    }

    [TestMethod]
    public void UpsertMinuteStats_BatchInsertsAllApps()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 9, 11, 0, 0);

        store.UpsertMinuteStats(new[]
        {
            new AppMinuteStat { AppName = "a", MinuteStart = minute, ReadBytes = 10, WriteBytes = 20, PeakReadBps = 1, PeakWriteBps = 2 },
            new AppMinuteStat { AppName = "b", MinuteStart = minute, ReadBytes = 30, WriteBytes = 40, PeakReadBps = 3, PeakWriteBps = 4 }
        });

        var apps = store.ListKnownApps();
        CollectionAssert.AreEquivalent(new[] { "a", "b" }, apps);

        // 空应用名查询应返回聚合(按 minute_start group)
        var points = store.QueryTrend(new HistoryTrendQuery
        {
            AppName = null,
            From = minute.AddMinutes(-1),
            To = minute.AddMinutes(1)
        });
        Assert.AreEqual(1, points.Count, "空 AppName 应聚合所有应用到同一分钟");
        Assert.AreEqual(40L, points[0].ReadBytes, "聚合读 = 10+30");
        Assert.AreEqual(60L, points[0].WriteBytes, "聚合写 = 20+40");
    }

    [TestMethod]
    public void QueryTrend_FiltersByTimeRange()
    {
        using var store = new HistoryStore(_tempDir);
        var m1 = new DateTime(2026, 7, 9, 10, 0, 0);
        var m2 = new DateTime(2026, 7, 9, 10, 5, 0);
        var m3 = new DateTime(2026, 7, 9, 10, 10, 0);

        store.UpsertMinuteStat(new AppMinuteStat { AppName = "x", MinuteStart = m1, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "x", MinuteStart = m2, ReadBytes = 2, WriteBytes = 2, PeakReadBps = 2, PeakWriteBps = 2 });
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "x", MinuteStart = m3, ReadBytes = 3, WriteBytes = 3, PeakReadBps = 3, PeakWriteBps = 3 });

        var points = store.QueryTrend(new HistoryTrendQuery
        {
            AppName = "x",
            From = m2,
            To = m3
        });

        Assert.AreEqual(2, points.Count, "应只返回 m2 和 m3");
        Assert.AreEqual(2L, points[0].ReadBytes);
        Assert.AreEqual(3L, points[1].ReadBytes);
    }

    // ===== S2: 连接关闭后查询降级 =====

    /// <summary>
    /// S2:连接被关闭(如 Dispose 竞态/IO 异常)而 _dbFailed 仍为 false 时,
    /// 查询应统一按"数据库不可用"降级——返回空集或抛统一异常,
    /// 而不是暴露 ExecuteReader 的 "connection is not open" 底层异常。
    /// </summary>
    [TestMethod]
    public void QueryTrend_WhenConnectionClosed_DegradesGracefully()
    {
        var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 9, 10, 0, 0);
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "x", MinuteStart = minute,
            ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1
        });

        // 关闭连接(模拟 Dispose 竞态后连接失效),此时 _dbFailed 仍为 false
        store.Dispose();

        var query = new HistoryTrendQuery
        {
            AppName = "x",
            From = minute.AddMinutes(-1),
            To = minute.AddMinutes(1)
        };

        // throwOnError=false:返回空集,不抛底层异常
        var points = store.QueryTrend(query);
        Assert.IsNotNull(points);
        Assert.AreEqual(0, points.Count, "连接关闭后查询应返回空集而非抛底层 ExecuteReader 异常");

        // throwOnError=true:抛统一的"数据库不可用"异常
        var ex = Assert.ThrowsException<InvalidOperationException>(() => store.QueryTrend(query, throwOnError: true));
        Assert.AreEqual("HistoryStore 数据库不可用", ex.Message);
    }

    [TestMethod]
    public void MigrateAnomalyEventsFromJson_ImportsAllEvents()
    {
        using var store = new HistoryStore(_tempDir);
        var jsonPath = Path.Combine(_tempDir, "anomaly-events.json");

        var events = new List<AnomalyEvent>
        {
            new()
            {
                Id = "evt1",
                DiskId = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                Severity = AnomalySeverity.Warning,
                Status = AnomalyStatus.Recovered,
                StartedAt = new DateTime(2026, 7, 8, 14, 0, 0),
                EndedAt = new DateTime(2026, 7, 8, 14, 5, 0),
                PeakBytesPerSec = 80L * 1024 * 1024,
                TotalReadBytes = 1024,
                TotalWriteBytes = 2048,
                RuleSummary = "短时大量写入",
                SuspectedProcesses = new List<AnomalySuspect>
                {
                    new("chrome", "1234", null, "1MB/s", "80MB/s", 1024, 80L*1024*1024)
                }
            },
            new()
            {
                Id = "evt2",
                DiskId = "D:",
                Type = AnomalyType.SustainedHigh,
                Direction = AnomalyDirection.Read,
                Severity = AnomalySeverity.Critical,
                Status = AnomalyStatus.Active,
                StartedAt = new DateTime(2026, 7, 9, 9, 0, 0),
                PeakBytesPerSec = 100L * 1024 * 1024,
                TotalReadBytes = 4096,
                TotalWriteBytes = 0,
                RuleSummary = "持续高读取"
            }
        };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(events));

        var migrated = store.MigrateAnomalyEventsFromJson(jsonPath);
        Assert.AreEqual(2, migrated, "应迁移 2 条事件");

        // 幂等:再次迁移不应重复插入
        var migratedAgain = store.MigrateAnomalyEventsFromJson(jsonPath);
        Assert.AreEqual(0, migratedAgain, "重复迁移应跳过已存在的 id");

        var queried = store.QueryAnomalyEvents(
            new DateTime(2026, 7, 1), new DateTime(2026, 7, 31));
        Assert.AreEqual(2, queried.Count);
        var evt1 = queried.First(e => e.Id == "evt1");
        Assert.AreEqual("C:", evt1.DiskId);
        Assert.AreEqual(AnomalyType.Burst, evt1.Type);
        Assert.AreEqual(1, evt1.SuspectedProcesses.Count);
        Assert.AreEqual("chrome", evt1.SuspectedProcesses[0].ProcessName);
    }

    [TestMethod]
    public void MigrateAnomalyEventsFromJson_MissingFileReturnsZero()
    {
        using var store = new HistoryStore(_tempDir);
        var migrated = store.MigrateAnomalyEventsFromJson(Path.Combine(_tempDir, "nonexistent.json"));
        Assert.AreEqual(0, migrated);
    }

    // ============== S1: 抑制规则 SQLite 持久化 ==============

    [TestMethod]
    public void MigrateSuppressionsFromJson_ImportsAllRules()
    {
        using var store = new HistoryStore(_tempDir);
        var jsonPath = Path.Combine(_tempDir, "anomaly-suppressions.json");

        var rules = new List<SuppressionRule>
        {
            new()
            {
                Id = "sup1",
                TargetType = "Disk",
                TargetValue = "C:",
                Type = AnomalyType.Burst,
                Direction = AnomalyDirection.Write,
                CreatedAt = new DateTime(2026, 7, 8, 14, 0, 0),
                ExpiresAt = new DateTime(2026, 7, 8, 15, 0, 0)
            },
            new()
            {
                Id = "sup2",
                TargetType = "Application",
                TargetValue = "chrome.exe",
                CreatedAt = new DateTime(2026, 7, 9, 9, 0, 0)
                // Type/Direction 为 null,验证可空枚举往返
            }
        };
        File.WriteAllText(jsonPath, JsonSerializer.Serialize(rules));

        var migrated = store.MigrateSuppressionsFromJson(jsonPath);
        Assert.AreEqual(2, migrated, "应迁移 2 条规则");

        // 幂等:再次迁移不应重复插入
        var migratedAgain = store.MigrateSuppressionsFromJson(jsonPath);
        Assert.AreEqual(0, migratedAgain, "重复迁移应跳过已存在的 id");

        var queried = store.QuerySuppressionRules();
        Assert.AreEqual(2, queried.Count);
        var sup1 = queried.First(r => r.Id == "sup1");
        Assert.AreEqual("Disk", sup1.TargetType);
        Assert.AreEqual("C:", sup1.TargetValue);
        Assert.AreEqual(AnomalyType.Burst, sup1.Type);
        Assert.AreEqual(AnomalyDirection.Write, sup1.Direction);
        Assert.AreEqual(new DateTime(2026, 7, 8, 15, 0, 0), sup1.ExpiresAt);
        var sup2 = queried.First(r => r.Id == "sup2");
        Assert.IsNull(sup2.Type, "可空枚举应为 null");
        Assert.IsNull(sup2.Direction, "可空枚举应为 null");
        Assert.IsNull(sup2.ExpiresAt, "可空 ExpiresAt 应为 null");
    }

    [TestMethod]
    public void MigrateSuppressionsFromJson_MissingFileReturnsZero()
    {
        using var store = new HistoryStore(_tempDir);
        var migrated = store.MigrateSuppressionsFromJson(Path.Combine(_tempDir, "nonexistent.json"));
        Assert.AreEqual(0, migrated);
    }

    [TestMethod]
    public void UpsertSuppressionRules_InsertsAndUpdates()
    {
        using var store = new HistoryStore(_tempDir);

        var rule = new SuppressionRule
        {
            Id = "upsert-sup",
            TargetType = "Disk",
            TargetValue = "D:",
            Type = AnomalyType.SustainedHigh,
            Direction = AnomalyDirection.Read,
            CreatedAt = new DateTime(2026, 7, 10, 10, 0, 0),
            ExpiresAt = new DateTime(2026, 7, 10, 11, 0, 0)
        };
        store.UpsertSuppressionRules(new[] { rule });

        var queried = store.QuerySuppressionRules();
        Assert.AreEqual(1, queried.Count);
        Assert.AreEqual(new DateTime(2026, 7, 10, 11, 0, 0), queried[0].ExpiresAt);

        // upsert 同 id 更新 ExpiresAt(模拟用户延长暂停)
        rule.ExpiresAt = new DateTime(2026, 7, 10, 12, 0, 0);
        store.UpsertSuppressionRules(new[] { rule });

        var queriedAgain = store.QuerySuppressionRules();
        Assert.AreEqual(1, queriedAgain.Count, "upsert 不应新增行");
        Assert.AreEqual(new DateTime(2026, 7, 10, 12, 0, 0), queriedAgain[0].ExpiresAt, "ExpiresAt 应被更新");
    }

    [TestMethod]
    public void QuerySuppressionRules_ReturnsEmptyOnNewDb()
    {
        using var store = new HistoryStore(_tempDir);
        var rules = store.QuerySuppressionRules();
        Assert.AreEqual(0, rules.Count, "新库应返回空列表");
    }

    [TestMethod]
    public void UpsertAnomalyEvent_UpdatesExistingById()
    {
        using var store = new HistoryStore(_tempDir);
        var ev = new AnomalyEvent
        {
            Id = "upsert-test",
            DiskId = "C:",
            Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write,
            Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Active,
            StartedAt = new DateTime(2026, 7, 9, 10, 0, 0),
            PeakBytesPerSec = 50,
            TotalReadBytes = 0,
            TotalWriteBytes = 100,
            RuleSummary = "初始"
        };
        store.UpsertAnomalyEvent(ev);

        // 同 id 更新状态与结束时间
        ev.Status = AnomalyStatus.Recovered;
        ev.EndedAt = new DateTime(2026, 7, 9, 10, 10, 0);
        ev.RuleSummary = "已恢复";
        store.UpsertAnomalyEvent(ev);

        var queried = store.QueryAnomalyEvents(
            new DateTime(2026, 7, 9, 0, 0, 0),
            new DateTime(2026, 7, 9, 23, 59, 59));
        Assert.AreEqual(1, queried.Count, "同 id 不应新增");
        Assert.AreEqual(AnomalyStatus.Recovered, queried[0].Status);
        Assert.AreEqual("已恢复", queried[0].RuleSummary);
        Assert.AreEqual(new DateTime(2026, 7, 9, 10, 10, 0), queried[0].EndedAt);
    }

    [TestMethod]
    public void UpsertAnomalyEvents_AfterDispose_DoesNotThrow()
    {
        var loggedSources = new List<string>();
        var store = new HistoryStore(_tempDir, (_, source) => loggedSources.Add(source));
        store.Dispose();

        var ev = new AnomalyEvent
        {
            Id = "disposed-write",
            DiskId = "C:",
            StartedAt = DateTime.Now,
            RuleSummary = "transaction failure logging regression"
        };

        store.UpsertAnomalyEvent(ev);
        store.UpsertAnomalyEvents(new[] { ev });

        CollectionAssert.AreEqual(
            new[] { "HistoryStore.UpsertAnomalyEvent", "HistoryStore.UpsertAnomalyEvents" },
            loggedSources,
            "两个异常事件写入入口都应记录失败，且测试不得写入真实用户 error.log");
    }

    [TestMethod]
    public void QueryAnomalyEvents_FiltersByDisk()
    {
        using var store = new HistoryStore(_tempDir);
        var start = new DateTime(2026, 7, 9, 10, 0, 0);
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "d1", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Recovered, StartedAt = start,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "c"
        });
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "d2", DiskId = "D:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Recovered, StartedAt = start,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "d"
        });

        var cOnly = store.QueryAnomalyEvents(start.AddMinutes(-1), start.AddMinutes(1), diskId: "C:");
        Assert.AreEqual(1, cOnly.Count);
        Assert.AreEqual("C:", cOnly[0].DiskId);
    }

    [TestMethod]
    public void GenerateDailySummary_AggregatesByApp()
    {
        using var store = new HistoryStore(_tempDir);
        var day = new DateTime(2026, 7, 8);
        // 应用 a 在当天两个分钟点有数据
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "a", MinuteStart = day.AddHours(10).AddMinutes(0), ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20 });
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "a", MinuteStart = day.AddHours(14).AddMinutes(30), ReadBytes = 300, WriteBytes = 400, PeakReadBps = 50, PeakWriteBps = 60 });
        // 应用 b
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "b", MinuteStart = day.AddHours(9), ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 100, PeakWriteBps = 200 });

        var affected = store.GenerateDailySummary(day);
        Assert.AreEqual(2, affected, "应聚合出 a 和 b 两个应用行");

        var summaries = store.QueryDailySummaries(day, day);
        Assert.AreEqual(2, summaries.Count);
        var aRow = summaries.First(s => s.AppName == "a");
        Assert.AreEqual(400L, aRow.TotalRead, "a 总读 = 100+300");
        Assert.AreEqual(600L, aRow.TotalWrite, "a 总写 = 200+400");
        Assert.AreEqual(50L, aRow.PeakReadBps, "a 峰值读 = MAX(10,50)");
        Assert.AreEqual(60L, aRow.PeakWriteBps, "a 峰值写 = MAX(20,60)");
        Assert.IsTrue(aRow.PeakHour.HasValue, "应有峰值小时");
    }

    [TestMethod]
    public void GenerateDailySummary_IsIdempotent()
    {
        using var store = new HistoryStore(_tempDir);
        var day = new DateTime(2026, 7, 8);
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "a", MinuteStart = day.AddHours(10), ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20 });

        store.GenerateDailySummary(day);
        store.GenerateDailySummary(day); // 重复生成不应翻倍

        var summaries = store.QueryDailySummaries(day, day);
        Assert.AreEqual(1, summaries.Count);
        Assert.AreEqual(100L, summaries[0].TotalRead, "重复生成不应累加");
    }

    [TestMethod]
    public void HasDailySummary_ReturnsFalseBeforeGeneration()
    {
        using var store = new HistoryStore(_tempDir);
        var day = new DateTime(2026, 7, 8);
        Assert.IsFalse(store.HasDailySummary(day));

        store.UpsertMinuteStat(new AppMinuteStat { AppName = "a", MinuteStart = day.AddHours(10), ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        store.GenerateDailySummary(day);
        Assert.IsTrue(store.HasDailySummary(day));
    }

    [TestMethod]
    public void PurgeOldData_RemovesOldMinuteStatsButKeepsActiveAnomalies()
    {
        using var store = new HistoryStore(_tempDir);
        var oldDate = DateTime.Now.AddDays(-100);
        var recentDate = DateTime.Now.AddDays(-1);

        store.UpsertMinuteStat(new AppMinuteStat { AppName = "old", MinuteStart = oldDate, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "recent", MinuteStart = recentDate, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });

        // 旧异常事件:已恢复的应被清理,Active 的应保留
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "old-recovered", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Recovered, StartedAt = oldDate,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "old"
        });
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "old-active", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Critical,
            Status = AnomalyStatus.Active, StartedAt = oldDate,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "active"
        });

        var purged = store.PurgeOldData(retentionDays: 90);
        Assert.IsTrue(purged >= 1, "应至少清理 1 条超期 minute_stats");

        var apps = store.ListKnownApps();
        CollectionAssert.DoesNotContain(apps, "old", "旧应用的 minute_stats 应被清理");
        CollectionAssert.Contains(apps, "recent", "近期应用应保留");

        // 分钟保留不得缩短异常窗口；已恢复事件由 PurgeAnomalyEvents 单独清理
        var anomalies = store.QueryAnomalyEvents(oldDate.AddDays(-1), DateTime.Now);
        Assert.IsTrue(anomalies.Any(e => e.Id == "old-active"), "Active 异常即使超期也应保留");
        Assert.IsTrue(anomalies.Any(e => e.Id == "old-recovered"), "PurgeOldData 不应按分钟保留删除异常事件");

        store.PurgeAnomalyEvents(90);
        anomalies = store.QueryAnomalyEvents(oldDate.AddDays(-1), DateTime.Now);
        Assert.IsTrue(anomalies.Any(e => e.Id == "old-active"), "Active 异常即使超期也应保留");
        Assert.IsFalse(anomalies.Any(e => e.Id == "old-recovered"), "已恢复的旧异常应由 PurgeAnomalyEvents 清理");
    }

    [TestMethod]
    public void PurgeAnomalyEvents_OnlyRemovesAnomalyEvents_KeepsMinuteStats()
    {
        // F-01 回归:设置保存路径按"异常历史保留天数"(默认 30)清理时,
        // 只允许清 anomaly_events,不得波及分钟级明细(它们按 90 天维护策略保留)。
        using var store = new HistoryStore(_tempDir);
        var fortyDaysAgo = DateTime.Now.AddDays(-40);

        store.UpsertMinuteStat(new AppMinuteStat { AppName = "app40d", MinuteStart = fortyDaysAgo, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "ev-40d-recovered", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Recovered, StartedAt = fortyDaysAgo,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "old"
        });
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "ev-40d-active", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Critical,
            Status = AnomalyStatus.Active, StartedAt = fortyDaysAgo,
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "active"
        });

        var purged = store.PurgeAnomalyEvents(retentionDays: 30);
        Assert.AreEqual(1, purged, "只应清理 1 条已恢复的超期异常事件");

        var anomalies = store.QueryAnomalyEvents(fortyDaysAgo.AddDays(-1), DateTime.Now);
        Assert.IsFalse(anomalies.Any(e => e.Id == "ev-40d-recovered"), "超期已恢复异常应被清理");
        Assert.IsTrue(anomalies.Any(e => e.Id == "ev-40d-active"), "Active 异常即使超期也应保留");

        CollectionAssert.Contains(store.ListKnownApps(), "app40d",
            "30-90 天区间的分钟级明细不得被异常保留策略清理(F-01)");
    }

    [TestMethod]
    public void PurgeAnomalyEvents_NonPositiveRetention_NoOp()
    {
        using var store = new HistoryStore(_tempDir);
        store.UpsertAnomalyEvent(new AnomalyEvent
        {
            Id = "ev", DiskId = "C:", Type = AnomalyType.Burst,
            Direction = AnomalyDirection.Write, Severity = AnomalySeverity.Warning,
            Status = AnomalyStatus.Recovered, StartedAt = DateTime.Now.AddDays(-100),
            PeakBytesPerSec = 1, TotalReadBytes = 0, TotalWriteBytes = 0, RuleSummary = "r"
        });
        Assert.AreEqual(0, store.PurgeAnomalyEvents(retentionDays: 0));
        Assert.AreEqual(0, store.PurgeAnomalyEvents(retentionDays: -5));
    }

    [TestMethod]
    public void ListKnownApps_ReturnsDistinctSorted()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 9, 10, 0, 0);
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "zebra", MinuteStart = minute, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "apple", MinuteStart = minute, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });
        // 同应用同分钟再次 upsert 不应产生重复
        store.UpsertMinuteStat(new AppMinuteStat { AppName = "apple", MinuteStart = minute, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1 });

        var apps = store.ListKnownApps();
        CollectionAssert.AreEqual(new[] { "apple", "zebra" }, apps, "应去重并按字母序返回");
    }

    // ===== P0:disk_minute_stats 按盘分钟统计 =====

    [TestMethod]
    public void UpsertDiskMinuteStats_InsertsNewRows()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var minute = new DateTime(2026, 7, 15, 10, 30, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = minute, ReadBytes = 1024, WriteBytes = 2048, PeakReadBps = 100, PeakWriteBps = 200, AvgReadBps = 50, AvgWriteBps = 80, SampleCount = 5 },
            new DiskMinuteStat { SessionId = sid, DiskId = "D:", MinuteStart = minute, ReadBytes = 512, WriteBytes = 256, PeakReadBps = 60, PeakWriteBps = 30, AvgReadBps = 30, AvgWriteBps = 15, SampleCount = 5 }
        });

        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.AreEqual(2, summaries.Count, "应返回 2 个磁盘的汇总");
    }

    [TestMethod]
    public void UpsertDiskMinuteStats_SameKeyAccumulates()
    {
        // 主键 (session_id, disk_id, minute_start) 相同时累加(同一分钟多次写入时合并)
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var minute = new DateTime(2026, 7, 15, 10, 30, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = minute, ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 100, PeakWriteBps = 200, AvgReadBps = 50, AvgWriteBps = 100, SampleCount = 5 }
        });
        // 同一键再次写入:累加
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = minute, ReadBytes = 3000, WriteBytes = 6000, PeakReadBps = 300, PeakWriteBps = 600, AvgReadBps = 150, AvgWriteBps = 300, SampleCount = 10 }
        });

        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.AreEqual(1, summaries.Count);
        Assert.AreEqual(4000L, summaries[0].TotalRead, "应累加为 1000+3000=4000");
        Assert.AreEqual(8000L, summaries[0].TotalWrite, "应累加为 2000+6000=8000");
        Assert.AreEqual(300L, summaries[0].PeakReadBps, "峰值取 MAX(100,300)=300");
        Assert.AreEqual(15, summaries[0].SampleCount, "样本数应累加 5+10=15");
    }

    [TestMethod]
    public void QueryDiskSessionSummaries_AggregatesByDisk_DescendingByTotalIo()
    {
        // 多分钟多盘:汇总按盘聚合,按总读写降序
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        var stats = new List<DiskMinuteStat>();
        // C: 3 分钟,每分钟 read=1000 write=1000 → 总 read=3000 write=3000
        for (int i = 0; i < 3; i++)
            stats.Add(new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = t0.AddMinutes(i), ReadBytes = 1000, WriteBytes = 1000, PeakReadBps = 100, PeakWriteBps = 100, AvgReadBps = 50, AvgWriteBps = 50, SampleCount = 5 });
        // D: 2 分钟,每分钟 read=2000 write=2000 → 总 read=4000 write=4000(更大,应排前)
        for (int i = 0; i < 2; i++)
            stats.Add(new DiskMinuteStat { SessionId = sid, DiskId = "D:", MinuteStart = t0.AddMinutes(i), ReadBytes = 2000, WriteBytes = 2000, PeakReadBps = 200, PeakWriteBps = 200, AvgReadBps = 100, AvgWriteBps = 100, SampleCount = 5 });

        store.UpsertDiskMinuteStats(stats);

        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.AreEqual(2, summaries.Count);
        Assert.AreEqual("D:", summaries[0].DiskId, "D: 总 IO 8000 应排前");
        Assert.AreEqual("C:", summaries[1].DiskId);
        Assert.AreEqual(4000L, summaries[0].TotalRead);
        Assert.AreEqual(4000L, summaries[0].TotalWrite);
        Assert.AreEqual(3000L, summaries[1].TotalRead);
        Assert.AreEqual(3000L, summaries[1].TotalWrite);
        // 峰值取最大
        Assert.AreEqual(200L, summaries[0].PeakReadBps);
        // 样本数累加
        Assert.AreEqual(10, summaries[0].SampleCount);
        Assert.AreEqual(15, summaries[1].SampleCount);
    }

    [TestMethod]
    public void QueryDiskMinuteTrend_ReturnsPerMinuteData()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = t0, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 },
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = t0.AddMinutes(1), ReadBytes = 300, WriteBytes = 400, PeakReadBps = 30, PeakWriteBps = 40, AvgReadBps = 15, AvgWriteBps = 20, SampleCount = 3 },
            new DiskMinuteStat { SessionId = sid, DiskId = "D:", MinuteStart = t0, ReadBytes = 500, WriteBytes = 600, PeakReadBps = 50, PeakWriteBps = 60, AvgReadBps = 25, AvgWriteBps = 30, SampleCount = 3 }
        });

        var trend = store.QueryDiskMinuteTrend(sid, "C:");
        Assert.AreEqual(2, trend.Count, "C: 应有 2 个分钟点");
        Assert.AreEqual(t0, trend[0].MinuteStart);
        Assert.AreEqual(100L, trend[0].ReadBytes);
        Assert.AreEqual(t0.AddMinutes(1), trend[1].MinuteStart);
        Assert.AreEqual(300L, trend[1].ReadBytes);
    }

    [TestMethod]
    public void HasDiskMinuteStats_ReturnsFalseForEmpty_TrueForPopulated()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        Assert.IsFalse(store.HasDiskMinuteStats(sid),
            "无数据时应返回 false(旧会话兼容检测)");

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = t0, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 }
        });

        Assert.IsTrue(store.HasDiskMinuteStats(sid),
            "有数据时应返回 true");
        Assert.IsFalse(store.HasDiskMinuteStats(sid + 999),
            "其他会话应返回 false");
    }

    [TestMethod]
    public void PurgeOldData_RemovesOldDiskMinuteStats()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var oldDate = DateTime.Now.AddDays(-100);
        var recentDate = DateTime.Now.AddDays(-1);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = oldDate, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1, AvgReadBps = 1, AvgWriteBps = 1, SampleCount = 1 },
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = recentDate, ReadBytes = 1, WriteBytes = 1, PeakReadBps = 1, PeakWriteBps = 1, AvgReadBps = 1, AvgWriteBps = 1, SampleCount = 1 }
        });

        var purged = store.PurgeOldData(retentionDays: 90);
        Assert.IsTrue(purged >= 1, "应清理旧 disk_minute_stats 记录");

        // 旧数据被清理,近期数据保留(按 session_id 查询趋势应只剩 1 个近期点)
        var trend = store.QueryDiskMinuteTrend(sid, "C:");
        Assert.AreEqual(1, trend.Count, "旧数据应被清理,仅保留近期 1 条");
        Assert.IsTrue(trend[0].MinuteStart >= recentDate.AddMinutes(-1), "保留的应为近期数据");
    }

    [TestMethod]
    public void EmptyDiskMinuteStatsBatch_DoesNotThrow()
    {
        // 空批量 upsert 不应抛异常
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        store.UpsertDiskMinuteStats(Array.Empty<DiskMinuteStat>());

        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.AreEqual(0, summaries.Count);
    }

    // ===== Fix-5:崩溃会话 ended_at 纳入 disk_minute_stats =====

    [TestMethod]
    public void BeginSession_EndedAtUsesDiskMinuteStats_WhenAppStatsEmpty()
    {
        // Fix-5:进程采集关闭但磁盘统计正常时,ended_at 应取 disk_minute_stats 的最新 minute_start,
        // 而非退化为 started_at(零时长会话)。
        // 注:GetLastFinishedSession 要求会话时长 ≥ 5 分钟,故用未来时间戳模拟长会话。
        using var store = new HistoryStore(_tempDir);

        store.BeginSession();  // started_at ≈ now

        // 写入 disk_minute_stats,minute_start 设为 6 分钟后(模拟会话运行了 6 分钟)
        var futureMinute = DateTime.Now.AddMinutes(6);
        futureMinute = new DateTime(futureMinute.Year, futureMinute.Month, futureMinute.Day,
            futureMinute.Hour, futureMinute.Minute, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { DiskId = "C:", MinuteStart = futureMinute, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 }
        });
        // 模拟崩溃:不调用 EndSession,直接释放
        store.Dispose();

        // 重新打开:BeginSession 应补全会话 1 的 ended_at
        using var store2 = new HistoryStore(_tempDir);
        store2.BeginSession();

        // 查询上次会话:ended_at 应为 futureMinute,而非 started_at
        var lastSession = store2.GetLastFinishedSession();
        Assert.IsNotNull(lastSession, "应能查到已结束的会话(时长 ≥ 5 分钟)");
        Assert.IsTrue(lastSession.EndedAt >= futureMinute.AddSeconds(-1),
            $"ended_at 应取 disk_minute_stats 的最新 minute_start({futureMinute}),实际 {lastSession.EndedAt}");
    }

    [TestMethod]
    public void BeginSession_EndedAtUsesMaxOfBothTables()
    {
        // Fix-5:app_minute_stats 和 disk_minute_stats 都有数据时,ended_at 取两者最大值
        using var store = new HistoryStore(_tempDir);

        store.BeginSession();  // started_at ≈ now

        // app_minute_stats 更早(5 分钟后),disk_minute_stats 更晚(8 分钟后)
        var appMinute = DateTime.Now.AddMinutes(5);
        var diskMinute = DateTime.Now.AddMinutes(8);
        appMinute = new DateTime(appMinute.Year, appMinute.Month, appMinute.Day, appMinute.Hour, appMinute.Minute, 0);
        diskMinute = new DateTime(diskMinute.Year, diskMinute.Month, diskMinute.Day, diskMinute.Hour, diskMinute.Minute, 0);

        store.UpsertMinuteStats(new[]
        {
            new AppMinuteStat { AppName = "test", MinuteStart = appMinute, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10 }
        });
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { DiskId = "C:", MinuteStart = diskMinute, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 }
        });

        store.Dispose();

        using var store2 = new HistoryStore(_tempDir);
        store2.BeginSession();

        var lastSession = store2.GetLastFinishedSession();
        Assert.IsNotNull(lastSession, "应能查到已结束的会话");
        Assert.IsTrue(lastSession.EndedAt >= diskMinute.AddSeconds(-1),
            $"ended_at 应取两表最大值({diskMinute}),实际 {lastSession.EndedAt}");
    }

    // ===== Fix-7:ToDictionary 重复键回归 =====

    [TestMethod]
    public void QueryDiskSessionSummaries_MixedCaseDiskIds_NoDuplicateKey()
    {
        // Fix-7:数据库存在大小写不同的同盘记录时,QueryDiskSessionSummaries 应正确返回,
        // 不触发 ToDictionary 重复键异常(虽然 SQL 层通常已归并,但 BuildDiskBreakdown 也需容错)。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var t0 = new DateTime(2026, 7, 15, 10, 0, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = t0, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 },
            new DiskMinuteStat { SessionId = sid, DiskId = "c:", MinuteStart = t0.AddMinutes(1), ReadBytes = 50, WriteBytes = 100, PeakReadBps = 5, PeakWriteBps = 10, AvgReadBps = 3, AvgWriteBps = 5, SampleCount = 3 }
        });

        // 查询不应抛异常(SQLite 大小写不敏感的 DISTINCT 可能合并,也可能不合并)
        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.IsTrue(summaries.Count >= 1, "至少返回 1 个磁盘汇总");
    }

    // ===== Fix-B/Fix-C:会话隔离与部分分钟查询回归 =====

    [TestMethod]
    public void QueryDiskSessionSummaries_DifferentSessionsSameMinute_DoesNotMerge()
    {
        // Fix-C:同一分钟内快速关闭重启的两次会话,各自写入相同 (disk_id, minute_start),
        // 主键含 session_id,不会 upsert 到同一行。按 session_id 查询应各自独立。
        using var store = new HistoryStore(_tempDir);
        var sid1 = store.BeginSession();
        var minute = new DateTime(2026, 7, 15, 10, 0, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid1, DiskId = "C:", MinuteStart = minute, ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 100, PeakWriteBps = 200, AvgReadBps = 50, AvgWriteBps = 100, SampleCount = 5 }
        });

        // 模拟快速关闭重启:同一分钟的第二次会话
        var sid2 = store.BeginSession();
        Assert.AreNotEqual(sid1, sid2, "两次会话应有不同的 session_id");

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid2, DiskId = "C:", MinuteStart = minute, ReadBytes = 3000, WriteBytes = 4000, PeakReadBps = 300, PeakWriteBps = 400, AvgReadBps = 150, AvgWriteBps = 200, SampleCount = 5 }
        });

        // 各自独立查询,不应串数据
        var s1 = store.QueryDiskSessionSummaries(sid1);
        Assert.AreEqual(1, s1.Count);
        Assert.AreEqual(1000L, s1[0].TotalRead, "会话 1 应只有自己的 1000 字节");

        var s2 = store.QueryDiskSessionSummaries(sid2);
        Assert.AreEqual(1, s2.Count);
        Assert.AreEqual(3000L, s2[0].TotalRead, "会话 2 应只有自己的 3000 字节");
    }

    [TestMethod]
    public void QueryDiskSessionSummaries_BySessionId_IncludesPartialMinute()
    {
        // Fix-B:minute_start 向下取整(如 10:00:45 → 10:00:00)会早于 started_at。
        // 时间范围查询 minute_start >= started_at 会漏掉首个部分分钟;
        // 按 session_id 查询不受时间范围限制,能正确包含。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();

        // 模拟:started_at ≈ now,但 minute_start 向下取整为当前分钟起点(可能早于 started_at)
        var now = DateTime.Now;
        var flooredMinute = new DateTime(now.Year, now.Month, now.Day, now.Hour, now.Minute, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = flooredMinute, ReadBytes = 500, WriteBytes = 800, PeakReadBps = 50, PeakWriteBps = 80, AvgReadBps = 25, AvgWriteBps = 40, SampleCount = 3 }
        });

        // 按 session_id 查询应找到这条记录,即使 flooredMinute 可能 < started_at
        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.AreEqual(1, summaries.Count, "按 session_id 查询应包含首个部分分钟");
        Assert.AreEqual(500L, summaries[0].TotalRead);
    }

    [TestMethod]
    public void BeginSession_CrashRecovery_EndedAtNotBeforeStartedAt()
    {
        // Fix-D:崩溃恢复时,全局 MAX(minute_start) 可能来自更早会话的记录,
        // 导致 ended_at < started_at(负时长)。MAX(subquery, started_at) 确保 ended_at >= started_at。
        using var store = new HistoryStore(_tempDir);
        var sid1 = store.BeginSession();

        // 写入很旧的 disk_minute_stats(模拟更早会话的残留数据)
        var oldMinute = DateTime.Now.AddHours(-2);
        oldMinute = new DateTime(oldMinute.Year, oldMinute.Month, oldMinute.Day, oldMinute.Hour, oldMinute.Minute, 0);

        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid1, DiskId = "C:", MinuteStart = oldMinute, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 3 }
        });

        // 模拟崩溃:不调用 EndSession,直接释放
        store.Dispose();

        // 重新打开:BeginSession 应补全会话 1 的 ended_at
        using var store2 = new HistoryStore(_tempDir);
        store2.BeginSession();

        // 直接查询会话 1 的原始记录(不受 5 分钟时长过滤限制)
        var session1 = store2.GetSessionById(sid1);
        Assert.IsNotNull(session1, "应能查到会话 1");
        Assert.AreNotEqual(DateTime.MinValue, session1.EndedAt, "ended_at 应已被补全(非 NULL)");
        Assert.IsTrue(session1.EndedAt >= session1.StartedAt,
            $"ended_at({session1.EndedAt}) 不应早于 started_at({session1.StartedAt})");
    }

    [TestMethod]
    public void BeginSession_CrashRecovery_NoStats_ClosesPreviousSession()
    {
        // 第四轮复审 P1-1:崩溃会话完全没有统计行时,subquery 为 NULL。
        // SQLite 标量 MAX(NULL, started_at) 返回 NULL(与聚合 MAX 不同),
        // 旧实现 ended_at 保持 NULL,会话无法恢复。
        // 修复后用 COALESCE(subquery, started_at) 兜底,确保 ended_at 非 NULL 且 >= started_at。
        using var store = new HistoryStore(_tempDir);
        var sid1 = store.BeginSession();

        // 不写入任何统计行(零统计场景:极短会话或进程采集关闭且磁盘无 IO)
        // 模拟崩溃:不调用 EndSession,直接释放
        store.Dispose();

        // 重新打开:BeginSession 应补全会话 1 的 ended_at(即使无统计行)
        using var store2 = new HistoryStore(_tempDir);
        var sid2 = store2.BeginSession();

        // 断言 1:会话 1 的 ended_at 已被补全为非 NULL(非 MinValue)
        var session1 = store2.GetSessionById(sid1);
        Assert.IsNotNull(session1, "应能查到会话 1");
        Assert.AreNotEqual(DateTime.MinValue, session1.EndedAt,
            "零统计崩溃会话的 ended_at 也应被补全为非 NULL");
        Assert.IsTrue(session1.EndedAt >= session1.StartedAt,
            $"ended_at({session1.EndedAt}) 不应早于 started_at({session1.StartedAt})");

        // 断言 2:恢复后数据库只有一个 ended_at IS NULL 的开放会话(新会话 sid2)
        Assert.AreEqual(1, store2.CountOpenSessions(),
            "崩溃恢复后应只剩一个开放会话(本次启动的新会话)");
    }

    // ===== P2:disk_minute_stats 表迁移原子化 =====

    [TestMethod]
    public void MigrateDiskMinuteStatsSchema_FromOldSchema_PreservesData()
    {
        // P2:旧表(无 session_id,主键 disk_id+minute_start)应被单事务原子迁移到新表,
        // 旧数据保留(session_id=0),_old 表清理完成。
        var dbPath = Path.Combine(_tempDir, "history.db");
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);
        var minuteStr = minute.ToString("yyyy-MM-ddTHH:mm:ss");

        // 直接用 SqliteConnection 创建旧 schema 并插入数据
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE disk_minute_stats (
                    disk_id        TEXT    NOT NULL,
                    minute_start   TEXT    NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    peak_read_bps  INTEGER NOT NULL,
                    peak_write_bps INTEGER NOT NULL,
                    avg_read_bps   INTEGER NOT NULL,
                    avg_write_bps  INTEGER NOT NULL,
                    sample_count   INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (disk_id, minute_start)
                ) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"""
                INSERT INTO disk_minute_stats
                    (disk_id, minute_start, read_bytes, write_bytes,
                     peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                VALUES
                    ('C:', '{minuteStr}', 1024, 2048, 100, 200, 50, 80, 5),
                    ('D:', '{minuteStr}', 512, 256, 60, 30, 30, 15, 3);
                """;
            cmd.ExecuteNonQuery();
        }

        // 用 HistoryStore 打开,触发 EnsureSchema → MigrateDiskMinuteStatsSchema
        using (var store = new HistoryStore(_tempDir))
        {
            // 验证:旧数据保留(session_id=0)
            var summaries = store.QueryDiskSessionSummaries(0);
            Assert.AreEqual(2, summaries.Count, "迁移后应保留 2 个磁盘的旧数据");
            var cDrive = summaries.First(s => s.DiskId == "C:");
            Assert.AreEqual(1024L, cDrive.TotalRead, "C: 读字节应保留");
            Assert.AreEqual(2048L, cDrive.TotalWrite, "C: 写字节应保留");
            Assert.AreEqual(5, cDrive.SampleCount, "C: 样本数应保留");

            // 验证:新表支持 session_id(写入新会话数据)
            var sid = store.BeginSession();
            store.UpsertDiskMinuteStats(new[]
            {
                new DiskMinuteStat { SessionId = sid, DiskId = "E:", MinuteStart = minute, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 2 }
            });
            var newSummaries = store.QueryDiskSessionSummaries(sid);
            Assert.AreEqual(1, newSummaries.Count, "新会话数据应可正常写入新表");
        }

        // 验证:_old 表已删除(迁移原子完成)
        using var conn2 = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn2.Open();
        using var cmd2 = conn2.CreateCommand();
        cmd2.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='disk_minute_stats_old'";
        Assert.AreEqual(0L, cmd2.ExecuteScalar(), "迁移后不应残留 _old 表");
    }

    [TestMethod]
    public void MigrateDiskMinuteStatsSchema_AlreadyMigrated_IsIdempotent()
    {
        // P2:已迁移的表(session_id 列存在)再次启动不应重新迁移,数据不丢失,无 _old 残留。
        var dbPath = Path.Combine(_tempDir, "history.db");
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);

        long sid;
        using (var store = new HistoryStore(_tempDir))
        {
            sid = store.BeginSession();
            store.UpsertDiskMinuteStats(new[]
            {
                new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = minute, ReadBytes = 1024, WriteBytes = 2048, PeakReadBps = 100, PeakWriteBps = 200, AvgReadBps = 50, AvgWriteBps = 80, SampleCount = 5 }
            });
        }

        // 再次打开:已迁移,不应重新迁移
        using (var store2 = new HistoryStore(_tempDir))
        {
            var summaries = store2.QueryDiskSessionSummaries(sid);
            Assert.AreEqual(1, summaries.Count, "重复启动后数据应保留");
            Assert.AreEqual(1024L, summaries[0].TotalRead, "数据应未被迁移破坏");
            Assert.AreEqual("C:", summaries[0].DiskId, "盘符应保留");
        }

        // 验证:无 _old 表残留
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='disk_minute_stats_old'";
        Assert.AreEqual(0L, cmd.ExecuteScalar(), "幂等启动不应残留 _old 表");
    }

    [TestMethod]
    public void MigrateDiskMinuteStatsSchema_SessionIdWithWrongPrimaryKey_RebuildsAndPreservesSession()
    {
        // 过渡 schema 已有 session_id,但主键仍未包含它。迁移不能只按列存在性判断完成。
        var dbPath = Path.Combine(_tempDir, "history.db");
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);
        var minuteStr = minute.ToString("yyyy-MM-ddTHH:mm:ss");

        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE disk_minute_stats (
                    session_id     INTEGER NOT NULL DEFAULT 0,
                    disk_id        TEXT    NOT NULL,
                    minute_start   TEXT    NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    peak_read_bps  INTEGER NOT NULL,
                    peak_write_bps INTEGER NOT NULL,
                    avg_read_bps   INTEGER NOT NULL,
                    avg_write_bps  INTEGER NOT NULL,
                    sample_count   INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (disk_id, minute_start)
                ) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
            cmd.CommandText = $"""
                INSERT INTO disk_minute_stats
                    (session_id, disk_id, minute_start, read_bytes, write_bytes,
                     peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                VALUES (42, 'C:', '{minuteStr}', 1024, 2048, 100, 200, 50, 80, 5);
                """;
            cmd.ExecuteNonQuery();
        }

        using (var store = new HistoryStore(_tempDir))
        {
            var summaries = store.QueryDiskSessionSummaries(42);
            Assert.AreEqual(1, summaries.Count, "错误主键 schema 重建后应保留原 session_id 数据");
            Assert.AreEqual(1024L, summaries[0].TotalRead);
        }

        using var verifyConnection = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        verifyConnection.Open();
        using var verifyCommand = verifyConnection.CreateCommand();
        verifyCommand.CommandText = """
            SELECT name, pk
            FROM pragma_table_info('disk_minute_stats')
            WHERE pk > 0
            ORDER BY pk;
            """;
        using var reader = verifyCommand.ExecuteReader();
        var primaryKeyColumns = new List<string>();
        while (reader.Read()) primaryKeyColumns.Add(reader.GetString(0));
        CollectionAssert.AreEqual(
            new[] { "session_id", "disk_id", "minute_start" },
            primaryKeyColumns,
            "迁移后复合主键顺序必须匹配 upsert 冲突目标");
    }

    [TestMethod]
    public void RecoverOldDiskMinuteTableIfNeeded_MergesResidualOldTable()
    {
        // P2:旧版本非原子迁移中断(rename 后未 copy/drop)导致 _old 残留。
        // 新版本启动时应将 _old 数据 merge 到当前表(session_id=0),然后删除 _old。
        var dbPath = Path.Combine(_tempDir, "history.db");
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);
        var minuteStr = minute.ToString("yyyy-MM-ddTHH:mm:ss");

        // 第一步:用 HistoryStore 创建新 schema 并写入数据
        long sid;
        using (var store = new HistoryStore(_tempDir))
        {
            sid = store.BeginSession();
            store.UpsertDiskMinuteStats(new[]
            {
                new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = minute, ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 100, PeakWriteBps = 200, AvgReadBps = 50, AvgWriteBps = 100, SampleCount = 5 }
            });
        }

        // 第二步:直接创建残留 _old 表(模拟旧版本非原子迁移中断残留)
        using (var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                CREATE TABLE disk_minute_stats_old (
                    disk_id        TEXT    NOT NULL,
                    minute_start   TEXT    NOT NULL,
                    read_bytes     INTEGER NOT NULL,
                    write_bytes    INTEGER NOT NULL,
                    peak_read_bps  INTEGER NOT NULL,
                    peak_write_bps INTEGER NOT NULL,
                    avg_read_bps   INTEGER NOT NULL,
                    avg_write_bps  INTEGER NOT NULL,
                    sample_count   INTEGER NOT NULL DEFAULT 1,
                    PRIMARY KEY (disk_id, minute_start)
                ) WITHOUT ROWID;
                """;
            cmd.ExecuteNonQuery();
            // C: 行:merge 后 session_id=0,与原数据(session_id=sid)主键不同,不冲突
            // D: 行:新数据,应被 merge
            cmd.CommandText = $"""
                INSERT INTO disk_minute_stats_old
                    (disk_id, minute_start, read_bytes, write_bytes,
                     peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                VALUES
                    ('C:', '{minuteStr}', 999, 999, 999, 999, 999, 999, 999),
                    ('D:', '{minuteStr}', 512, 256, 60, 30, 30, 15, 3);
                """;
            cmd.ExecuteNonQuery();
        }

        // 第三步:用 HistoryStore 打开,触发 RecoverOldDiskMinuteTableIfNeeded
        using (var store2 = new HistoryStore(_tempDir))
        {
            // 验证:_old 数据已 merge(session_id=0)
            var migratedSummaries = store2.QueryDiskSessionSummaries(0);
            Assert.IsTrue(migratedSummaries.Any(s => s.DiskId == "D:"),
                "残留 _old 表的 D: 数据应被 merge 到主表");
            var dDrive = migratedSummaries.First(s => s.DiskId == "D:");
            Assert.AreEqual(512L, dDrive.TotalRead, "D: 读字节应被恢复");
            Assert.AreEqual(3, dDrive.SampleCount, "D: 样本数应被恢复");

            // 验证:原有新会话数据未被破坏(session_id=sid 的 C: 仍是 1000)
            var sessionSummaries = store2.QueryDiskSessionSummaries(sid);
            Assert.AreEqual(1, sessionSummaries.Count, "原新会话数据应保留");
            Assert.AreEqual(1000L, sessionSummaries[0].TotalRead,
                "原 C: 数据(session_id=sid)应未被 _old 覆盖");
        }

        // 验证:_old 表已删除
        using var conn2 = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn2.Open();
        using var cmd2 = conn2.CreateCommand();
        cmd2.CommandText = "SELECT COUNT(*) FROM sqlite_master WHERE type='table' AND name='disk_minute_stats_old'";
        Assert.AreEqual(0L, cmd2.ExecuteScalar(), "恢复后 _old 表应被删除");
    }

    // ===== Fix-F:BuildDiskBreakdown 盘符去重 =====

    // ===== 热力图小时聚合:ReadBytes / WriteBytes / TotalBytes 分离 =====

    [TestMethod]
    public void QueryHourlyHeatmap_ReturnsSeparateReadWriteAndTotal()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);

        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome", MinuteStart = minute,
            ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 10, PeakWriteBps = 20
        });

        var cells = store.QueryHourlyHeatmap(minute.AddMinutes(-1), minute.AddMinutes(1));
        Assert.AreEqual(1, cells.Count);
        Assert.AreEqual(1000L, cells[0].ReadBytes, "ReadBytes 应为 1000");
        Assert.AreEqual(2000L, cells[0].WriteBytes, "WriteBytes 应为 2000");
        Assert.AreEqual(3000L, cells[0].TotalBytes, "TotalBytes 应为 ReadBytes+WriteBytes=3000");
        Assert.AreEqual("2026-07-10", cells[0].DayText);
        Assert.AreEqual(14, cells[0].Hour);
    }

    [TestMethod]
    public void QueryHourlyHeatmap_MultipleAppsSameHour_SumsSeparately()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);

        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome", MinuteStart = minute,
            ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 10, PeakWriteBps = 20
        });
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "notepad", MinuteStart = minute,
            ReadBytes = 500, WriteBytes = 800, PeakReadBps = 5, PeakWriteBps = 8
        });

        var cells = store.QueryHourlyHeatmap(minute.AddMinutes(-1), minute.AddMinutes(1));
        Assert.AreEqual(1, cells.Count, "同一小时应聚合为一行");
        Assert.AreEqual(1500L, cells[0].ReadBytes, "ReadBytes 应为 1000+500=1500");
        Assert.AreEqual(2800L, cells[0].WriteBytes, "WriteBytes 应为 2000+800=2800");
        Assert.AreEqual(4300L, cells[0].TotalBytes, "TotalBytes 应为 1500+2800=4300");
    }

    [TestMethod]
    public void QueryHourlyHeatmap_WithAppNameFilter_OnlyReturnsThatApp()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 7, 10, 14, 30, 0);

        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome", MinuteStart = minute,
            ReadBytes = 1000, WriteBytes = 2000, PeakReadBps = 10, PeakWriteBps = 20
        });
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "notepad", MinuteStart = minute,
            ReadBytes = 500, WriteBytes = 800, PeakReadBps = 5, PeakWriteBps = 8
        });

        var cells = store.QueryHourlyHeatmap(minute.AddMinutes(-1), minute.AddMinutes(1), "chrome");
        Assert.AreEqual(1, cells.Count);
        Assert.AreEqual(1000L, cells[0].ReadBytes, "只应包含 chrome 的 ReadBytes");
        Assert.AreEqual(2000L, cells[0].WriteBytes, "只应包含 chrome 的 WriteBytes");
        Assert.AreEqual(3000L, cells[0].TotalBytes);
    }

    [TestMethod]
    public void BuildDiskBreakdown_MixedCaseDiskIds_OutputOnceEach()
    {
        // Fix-F:数据库存在大小写不同的同盘记录(C: / c:)时,
        // BuildDiskBreakdown 应只输出一次 C:,而非两次。
        var summaries = new List<DiskSessionSummary>
        {
            new() { DiskId = "C:", TotalRead = 1024, TotalWrite = 2048 },
            new() { DiskId = "c:", TotalRead = 512, TotalWrite = 1024 }
        };

        var (readText, writeText) = MainViewModel.BuildDiskBreakdown(summaries);

        // C: 应只出现一次(读和写各一段)
        var readCount = readText.Split("C:", StringSplitOptions.None).Length - 1;
        Assert.AreEqual(1, readCount, $"读取明细中 C: 应只出现一次,实际文本: {readText}");
        var writeCount = writeText.Split("C:", StringSplitOptions.None).Length - 1;
        Assert.AreEqual(1, writeCount, $"写入明细中 C: 应只出现一次,实际文本: {writeText}");
    }

    // ===== PurgeOldData 扩展:清理 sessions + suppression_rules =====

    [TestMethod]
    public void PurgeOldData_RemovesOldSessionsButKeepsOpenOnes()
    {
        using var store = new HistoryStore(_tempDir);

        // 创建一个旧会话(已结束,100天前)和一个近期会话(已结束)
        // BeginSession 插入 started_at=now,无法指定旧时间,需直接用 SQL 插入旧数据
        store.BeginSession(); // 近期会话
        store.EndSession();

        // 直接插入一条 100 天前已结束的旧会话
        var oldEndedAt = DateTime.Now.AddDays(-100);
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_tempDir, "history.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "INSERT INTO sessions (started_at, ended_at) VALUES (@start, @end);";
            cmd.Parameters.AddWithValue("@start", oldEndedAt.AddDays(-1).ToString("yyyy-MM-ddTHH:mm:ss"));
            cmd.Parameters.AddWithValue("@end", oldEndedAt.ToString("yyyy-MM-ddTHH:mm:ss"));
            cmd.ExecuteNonQuery();
        }

        var purged = store.PurgeOldData(retentionDays: 90);
        Assert.IsTrue(purged >= 1, "应清理旧会话");

        // 验证:近期会话保留,旧会话已删
        using (var conn = new SqliteConnection($"Data Source={Path.Combine(_tempDir, "history.db")}"))
        {
            conn.Open();
            using var cmd = conn.CreateCommand();
            cmd.CommandText = "SELECT COUNT(*) FROM sessions WHERE ended_at IS NOT NULL AND ended_at < @cutoff;";
            cmd.Parameters.AddWithValue("@cutoff", DateTime.Now.AddDays(-90).ToString("yyyy-MM-ddTHH:mm:ss"));
            Assert.AreEqual(0, (long)cmd.ExecuteScalar()!, "90天前已结束的会话应被清理");
        }
    }

    [TestMethod]
    public void PurgeOldData_RemovesExpiredSuppressionRulesButKeepsPermanentOnes()
    {
        using var store = new HistoryStore(_tempDir);

        // 过期规则(ExpiresAt 在过去)
        var expiredRule = new SuppressionRule
        {
            Id = "expired-1",
            TargetType = "Disk",
            TargetValue = "C:",
            CreatedAt = DateTime.Now.AddDays(-10),
            ExpiresAt = DateTime.Now.AddDays(-1) // 已过期
        };
        // 永久规则(ExpiresAt = null)
        var permanentRule = new SuppressionRule
        {
            Id = "permanent-1",
            TargetType = "Application",
            TargetValue = "chrome.exe",
            CreatedAt = DateTime.Now.AddDays(-10)
            // ExpiresAt = null,永久规则
        };
        // 未过期规则(ExpiresAt 在未来)
        var activeRule = new SuppressionRule
        {
            Id = "active-1",
            TargetType = "Disk",
            TargetValue = "D:",
            CreatedAt = DateTime.Now.AddDays(-1),
            ExpiresAt = DateTime.Now.AddDays(1) // 未过期
        };
        store.UpsertSuppressionRules(new[] { expiredRule, permanentRule, activeRule });

        var purged = store.PurgeOldData(retentionDays: 90);
        Assert.IsTrue(purged >= 1, "应至少清理 1 条过期规则");

        var remaining = store.QuerySuppressionRules();
        CollectionAssert.DoesNotContain(remaining.Select(r => r.Id).ToList(), "expired-1", "过期规则应被清理");
        CollectionAssert.Contains(remaining.Select(r => r.Id).ToList(), "permanent-1", "永久规则应保留");
        CollectionAssert.Contains(remaining.Select(r => r.Id).ToList(), "active-1", "未过期规则应保留");
    }

    // ===== P1-4/P2-11c:抑制规则生命周期(WP2) =====

    [TestMethod]
    public void UpsertSuppressionRule_SingleRule_InsertsAndUpdates()
    {
        using var store = new HistoryStore(_tempDir);

        var rule = new SuppressionRule
        {
            Id = "single-upsert",
            TargetType = "Disk",
            TargetValue = "C:",
            Direction = AnomalyDirection.Write,
            CreatedAt = new DateTime(2026, 7, 20, 10, 0, 0),
            ExpiresAt = new DateTime(2026, 7, 20, 11, 0, 0)
        };
        store.UpsertSuppressionRule(rule);

        var queried = store.QuerySuppressionRules();
        Assert.AreEqual(1, queried.Count);
        Assert.AreEqual("single-upsert", queried[0].Id);

        // 续期:同 Id 更新 ExpiresAt
        rule.ExpiresAt = new DateTime(2026, 7, 20, 12, 0, 0);
        store.UpsertSuppressionRule(rule);

        var queriedAgain = store.QuerySuppressionRules();
        Assert.AreEqual(1, queriedAgain.Count, "单条 upsert 不应新增行");
        Assert.AreEqual(new DateTime(2026, 7, 20, 12, 0, 0), queriedAgain[0].ExpiresAt, "ExpiresAt 应被更新");
    }

    [TestMethod]
    public void DeleteSuppressionRule_RemovesById()
    {
        using var store = new HistoryStore(_tempDir);

        var rule1 = new SuppressionRule { Id = "del-1", TargetType = "Disk", TargetValue = "C:" };
        var rule2 = new SuppressionRule { Id = "del-2", TargetType = "Application", TargetValue = "chrome.exe" };
        store.UpsertSuppressionRules(new[] { rule1, rule2 });
        Assert.AreEqual(2, store.QuerySuppressionRules().Count);

        store.DeleteSuppressionRule("del-1");

        var remaining = store.QuerySuppressionRules();
        Assert.AreEqual(1, remaining.Count, "删除 1 条后应剩 1 条");
        Assert.AreEqual("del-2", remaining[0].Id, "应保留未删除的规则");
    }

    [TestMethod]
    public void DeleteExpiredSuppressionRules_RemovesExpiredKeepsPermanent()
    {
        using var store = new HistoryStore(_tempDir);

        var now = DateTime.Now;
        var expired = new SuppressionRule
        {
            Id = "exp",
            TargetType = "Disk",
            TargetValue = "C:",
            CreatedAt = now.AddHours(-2),
            ExpiresAt = now.AddHours(-1) // 已过期
        };
        var permanent = new SuppressionRule
        {
            Id = "perm",
            TargetType = "Application",
            TargetValue = "chrome.exe",
            CreatedAt = now.AddDays(-1)
            // ExpiresAt = null,永久
        };
        var active = new SuppressionRule
        {
            Id = "act",
            TargetType = "Disk",
            TargetValue = "D:",
            CreatedAt = now,
            ExpiresAt = now.AddHours(1) // 未过期
        };
        store.UpsertSuppressionRules(new[] { expired, permanent, active });

        var deleted = store.DeleteExpiredSuppressionRules(now);
        Assert.AreEqual(1, deleted, "应删除 1 条过期规则");

        var remaining = store.QuerySuppressionRules();
        CollectionAssert.DoesNotContain(remaining.Select(r => r.Id).ToList(), "exp", "过期规则应被删除");
        CollectionAssert.Contains(remaining.Select(r => r.Id).ToList(), "perm", "永久规则应保留");
        CollectionAssert.Contains(remaining.Select(r => r.Id).ToList(), "act", "未过期规则应保留");
    }

    [TestMethod]
    public void SuppressionRule_SemanticKey_NormalizesTargetValue()
    {
        var rule1 = new SuppressionRule { TargetType = "Disk", TargetValue = " c: ", Type = AnomalyType.Burst, Direction = AnomalyDirection.Write };
        var rule2 = new SuppressionRule { TargetType = "Disk", TargetValue = "C:", Type = AnomalyType.Burst, Direction = AnomalyDirection.Write };
        var rule3 = new SuppressionRule { TargetType = "Disk", TargetValue = "C:", Type = AnomalyType.Burst, Direction = AnomalyDirection.Read };

        Assert.AreEqual(rule1.SemanticKey(), rule2.SemanticKey(), "大小写/空白差异应视为同语义键");
        Assert.AreNotEqual(rule1.SemanticKey(), rule3.SemanticKey(), "方向不同应产生不同语义键");
    }

    // ===== WP2: semantic-key dedup =====

    [TestMethod]
    public void UpsertSuppressionRuleWithDedup_SameSemanticKey_OnlyOneRowRemains()
    {
        using var store = new HistoryStore(_tempDir);

        // Insert two rules with different IDs but same semantic key
        var rule1 = new SuppressionRule
        {
            Id = "dedup-1", TargetType = "Disk", TargetValue = "C:",
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(1)
        };
        var rule2 = new SuppressionRule
        {
            Id = "dedup-2", TargetType = "Disk", TargetValue = "C:",  // same semantic key
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(2)
        };

        store.UpsertSuppressionRules(new[] { rule1, rule2 });
        Assert.AreEqual(2, store.QuerySuppressionRules().Count, "两条不同 Id 应都插入");

        // Now use dedup upsert: should delete both old rows and insert one new
        var newRule = new SuppressionRule
        {
            Id = Guid.NewGuid().ToString(), TargetType = "Disk", TargetValue = "C:",
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(3)
        };
        var result = store.UpsertSuppressionRuleWithDedup(newRule);
        Assert.IsTrue(result, "dedup upsert 应成功");

        var remaining = store.QuerySuppressionRules();
        Assert.AreEqual(1, remaining.Count, "同语义键应只保留一条");
        Assert.AreEqual(newRule.Id, remaining[0].Id, "应保留新规则的 Id");
    }

    [TestMethod]
    public void UpsertSuppressionRuleWithDedup_DifferentSemanticKeys_Coexist()
    {
        using var store = new HistoryStore(_tempDir);

        var ruleC = new SuppressionRule
        {
            Id = "c-disk", TargetType = "Disk", TargetValue = "C:",
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(1)
        };
        var ruleD = new SuppressionRule
        {
            Id = "d-disk", TargetType = "Disk", TargetValue = "D:",  // different disk
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(1)
        };

        store.UpsertSuppressionRuleWithDedup(ruleC);
        store.UpsertSuppressionRuleWithDedup(ruleD);

        var remaining = store.QuerySuppressionRules();
        Assert.AreEqual(2, remaining.Count, "不同语义键应共存");
        CollectionAssert.AreEquivalent(
            new[] { "c-disk", "d-disk" }, remaining.Select(r => r.Id).ToList());
    }

    /// <summary>
    /// WP2:dedup DELETE 使用 SemanticKey 同款规范化(UPPER/TRIM)。
    /// 插入 " c: " 和 "C:" 不同 Id 后 dedup,只剩一条。
    /// </summary>
    [TestMethod]
    public void UpsertSuppressionRuleWithDedup_WhitespaceAndCase_NormalizedToOneRow()
    {
        using var store = new HistoryStore(_tempDir);
        var rule1 = new SuppressionRule
        {
            Id = "ws-1", TargetType = "Disk", TargetValue = " c: ",  // whitespace
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(1)
        };
        var rule2 = new SuppressionRule
        {
            Id = "ws-2", TargetType = "Disk", TargetValue = "C:",    // different casing, no whitespace
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(2)
        };
        // Both are inserted with their raw target_value
        store.UpsertSuppressionRules(new[] { rule1, rule2 });
        Assert.AreEqual(2, store.QuerySuppressionRules().Count, "两条不同 Id 应都插入");

        // Now dedup upsert: should DELETE both old rows (normalized match) and insert one new
        var newRule = new SuppressionRule
        {
            Id = Guid.NewGuid().ToString(), TargetType = "Disk", TargetValue = "c:",
            Type = AnomalyType.Burst, Direction = AnomalyDirection.Write,
            CreatedAt = DateTime.Now, ExpiresAt = DateTime.Now.AddHours(3)
        };
        var result = store.UpsertSuppressionRuleWithDedup(newRule);
        Assert.IsTrue(result, "dedup upsert 应成功");

        var remaining = store.QuerySuppressionRules();
        Assert.AreEqual(1, remaining.Count, "规范化匹配后应只剩一条");
        Assert.AreEqual(newRule.Id, remaining[0].Id);
    }

    [TestMethod]
    public void QueryMergedDiskMinutes_MergesCrossSessionSameNaturalMinute()
    {
        using var store = new HistoryStore(_tempDir);
        var t0 = new DateTime(2026, 8, 29, 10, 0, 0);
        var sid1 = store.BeginSession();
        var sid2 = store.BeginSession();
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid1, DiskId = "C:", MinuteStart = t0, ReadBytes = 100, WriteBytes = 200, PeakReadBps = 10, PeakWriteBps = 20, AvgReadBps = 5, AvgWriteBps = 10, SampleCount = 2 },
            new DiskMinuteStat { SessionId = sid2, DiskId = "C:", MinuteStart = t0, ReadBytes = 50, WriteBytes = 80, PeakReadBps = 40, PeakWriteBps = 30, AvgReadBps = 25, AvgWriteBps = 40, SampleCount = 2 }
        });

        var merged = store.QueryMergedDiskMinutes(t0);
        Assert.AreEqual(1, merged.Count);
        Assert.AreEqual(150L, merged[0].ReadBytes);
        Assert.AreEqual(280L, merged[0].WriteBytes);
        Assert.AreEqual(40L, merged[0].PeakReadBps);
        Assert.AreEqual(4, merged[0].SampleCount);
        Assert.AreEqual(15L, merged[0].AvgReadBps);
    }

    [TestMethod]
    public void QueryTimeSlotSamples_EmptyStore_ReturnsEmpty()
    {
        using var store = new HistoryStore(_tempDir);
        var rows = store.QueryTimeSlotSamples(DateTime.Now.AddDays(-1), DateTime.Now);
        Assert.AreEqual(0, rows.Count);
    }

    [TestMethod]
    public void QueryTopAppsAtMinute_ReturnsAppWithoutSessionMerge()
    {
        using var store = new HistoryStore(_tempDir);
        var t0 = new DateTime(2026, 8, 29, 11, 0, 0);
        store.UpsertMinuteStat(new AppMinuteStat
        {
            AppName = "chrome",
            MinuteStart = t0,
            ReadBytes = 10,
            WriteBytes = 20,
            SampleCount = 1
        });
        var apps = store.QueryTopAppsAtMinute(t0, 5);
        Assert.AreEqual(1, apps.Count);
        Assert.AreEqual("chrome", apps[0].AppName);
        Assert.AreEqual(20L, apps[0].WriteBytes);
    }
}
