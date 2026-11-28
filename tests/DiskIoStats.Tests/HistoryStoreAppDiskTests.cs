using System.IO;
using DiskIoStats.History;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// app_disk_minute_stats 表的单元测试:upsert 累加幂等、SessionId 参与主键、
/// Top-N 应用×盘热力图(先选应用再返回全部盘行)、Shares 按盘过滤、
/// Purge 使用传入 retentionDays 的 cutoff、disk_id 索引、空输入安全。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class HistoryStoreAppDiskTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_AppDisk_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    // ===== Upsert 累加幂等 =====

    [TestMethod]
    public void UpsertAppDiskMinuteStats_SameKeyAccumulates()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        var stat = new AppDiskMinuteStat
        {
            SessionId = 1, AppName = "App", DiskId = "C:", MinuteStart = minute,
            ReadBytes = 100, WriteBytes = 50, SampleCount = 1
        };

        store.UpsertAppDiskMinuteStats(new[] { stat });
        store.UpsertAppDiskMinuteStats(new[] { stat });

        var rows = QuerySessionRows(_tempDir, 1);
        Assert.AreEqual(1, rows.Count, "同 key 两次写入应仍是 1 行");
        Assert.AreEqual(200, rows.ReadBytes, "read_bytes 应累加翻倍");
        Assert.AreEqual(100, rows.WriteBytes, "write_bytes 应累加翻倍");
        Assert.AreEqual(2, rows.SampleCount, "sample_count 应累加");
    }

    [TestMethod]
    public void UpsertAppDiskMinuteStats_BatchSingleTransaction()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "A", DiskId = "C:", MinuteStart = minute, ReadBytes = 1, WriteBytes = 1, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "B", DiskId = "D:", MinuteStart = minute, ReadBytes = 2, WriteBytes = 2, SampleCount = 1 }
        });

        var rows = QuerySessionRows(_tempDir, 1);
        Assert.AreEqual(2, rows.Count, "一次批量调用应写入两行");
        Assert.AreEqual(3, rows.ReadBytes);
        Assert.AreEqual(3, rows.WriteBytes);
    }

    [TestMethod]
    public void UpsertAppDiskMinuteStats_EmptyList_DoesNothing()
    {
        using var store = new HistoryStore(_tempDir);
        store.UpsertAppDiskMinuteStats(Array.Empty<AppDiskMinuteStat>());
        store.UpsertAppDiskMinuteStats(null!);
        // 不抛异常即可,库中无 app_disk 行
        var rows = QuerySessionRows(_tempDir, 1);
        Assert.AreEqual(0, rows.Count);
    }

    // ===== SessionId 参与主键 =====

    [TestMethod]
    public void UpsertAppDiskMinuteStats_SessionIdIsPartOfPrimaryKey()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);

        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "App", DiskId = "C:", MinuteStart = minute, ReadBytes = 100, WriteBytes = 10, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 2, AppName = "App", DiskId = "C:", MinuteStart = minute, ReadBytes = 200, WriteBytes = 20, SampleCount = 2 }
        });

        var s1 = QuerySessionRows(_tempDir, 1);
        var s2 = QuerySessionRows(_tempDir, 2);
        Assert.AreEqual(1, s1.Count, "session 1 应保留独立行,不被 session 2 覆盖");
        Assert.AreEqual(1, s2.Count, "session 2 应保留独立行");
        Assert.AreEqual(100, s1.ReadBytes);
        Assert.AreEqual(200, s2.ReadBytes);
        Assert.AreEqual(1, s1.SampleCount);
        Assert.AreEqual(2, s2.SampleCount);
        Assert.AreEqual(2, QuerySessionRows(_tempDir, null).Count, "两个会话合计 2 行(按全量计数验证)");
    }

    // ===== Top-N 应用×盘热力图 =====

    [TestMethod]
    public void QueryAppDiskHeatmap_SelectsTopNApps_ReturnsAllTheirDisks()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);

        // 12 个应用:Alpha 总量最高(3000)且占两个盘;中间 10 个总量 2900..290;Zeta 最低(10)。
        var stats = new List<AppDiskMinuteStat>
        {
            new() { SessionId = 1, AppName = "Alpha", DiskId = "C:", MinuteStart = minute, ReadBytes = 1000, WriteBytes = 0, SampleCount = 1 },
            new() { SessionId = 1, AppName = "Alpha", DiskId = "D:", MinuteStart = minute, ReadBytes = 2000, WriteBytes = 0, SampleCount = 1 }
        };
        for (var i = 0; i < 10; i++)
        {
            stats.Add(new AppDiskMinuteStat
            {
                SessionId = 1, AppName = "App" + i, DiskId = "C:", MinuteStart = minute,
                ReadBytes = 2900 - i * 290, WriteBytes = 0, SampleCount = 1
            });
        }
        stats.Add(new AppDiskMinuteStat { SessionId = 1, AppName = "Zeta", DiskId = "C:", MinuteStart = minute, ReadBytes = 10, WriteBytes = 0, SampleCount = 1 });
        store.UpsertAppDiskMinuteStats(stats);

        var rows = store.QueryAppDiskHeatmap(minute.AddMinutes(-1), minute.AddMinutes(1), topN: 10);
        // Top-10 应用 = Alpha + App0..App8;返回其全部盘行:Alpha 2 行 + 其余 9 行 = 11 行。
        Assert.AreEqual(11, rows.Count, "应返回 Top-10 应用的全部 app_name×disk_id 行");

        var alphaRows = rows.Where(r => r.AppName == "Alpha").ToList();
        Assert.AreEqual(2, alphaRows.Count, "Top-1 应用应返回其全部盘行");
        CollectionAssert.AreEquivalent(new[] { "C:", "D:" }, alphaRows.Select(r => r.DiskId).ToArray());
        Assert.AreEqual(3000, alphaRows.Sum(r => r.TotalBytes), "Alpha 两盘总量应完整保留");
        Assert.AreEqual(0, rows.Count(r => r.AppName == "App9"), "第 11 名应用不应出现在 Top-10 中");
        Assert.AreEqual(0, rows.Count(r => r.AppName == "Zeta"), "最低总量应用不应出现在 Top-10 中");
    }

    [TestMethod]
    public void QueryAppDiskHeatmap_TopNParameterRespected()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        var stats = new List<AppDiskMinuteStat>();
        for (var i = 0; i < 12; i++)
        {
            stats.Add(new AppDiskMinuteStat
            {
                SessionId = 1, AppName = "App" + i, DiskId = "C:", MinuteStart = minute,
                ReadBytes = 1200 - i * 100, WriteBytes = 0, SampleCount = 1
            });
        }
        store.UpsertAppDiskMinuteStats(stats);

        var top5 = store.QueryAppDiskHeatmap(minute.AddMinutes(-1), minute.AddMinutes(1), topN: 5);
        Assert.AreEqual(5, top5.Count, "LIMIT 应参数化生效");
        Assert.AreEqual("App0", top5[0].AppName, "按 app_name 升序返回");
        Assert.AreEqual("App4", top5[^1].AppName);
    }

    [TestMethod]
    public void QueryAppDiskHeatmap_EmptyRange_ReturnsEmpty()
    {
        using var store = new HistoryStore(_tempDir);
        var rows = store.QueryAppDiskHeatmap(new DateTime(2026, 1, 1), new DateTime(2026, 1, 2));
        Assert.AreEqual(0, rows.Count);
    }

    // ===== Shares 按盘过滤 =====

    [TestMethod]
    public void QueryAppDiskShares_FiltersByDisk()
    {
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "Alpha", DiskId = "C:", MinuteStart = minute, ReadBytes = 100, WriteBytes = 10, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "Alpha", DiskId = "D:", MinuteStart = minute, ReadBytes = 300, WriteBytes = 30, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "Beta", DiskId = "C:", MinuteStart = minute, ReadBytes = 200, WriteBytes = 20, SampleCount = 1 }
        });

        // 无过滤:按应用聚合(跨盘合计),总量降序 Alpha(440) > Beta(220)
        var all = store.QueryAppDiskShares(minute.AddMinutes(-1), minute.AddMinutes(1));
        Assert.AreEqual(2, all.Count);
        Assert.AreEqual("Alpha", all[0].AppName);
        Assert.AreEqual(440, all[0].TotalBytes);
        Assert.AreEqual(400, all[0].ReadBytes);
        Assert.AreEqual(40, all[0].WriteBytes);
        Assert.AreEqual("Beta", all[1].AppName);

        // 按盘精确过滤:D: 上只有 Alpha 一行
        var dOnly = store.QueryAppDiskShares(minute.AddMinutes(-1), minute.AddMinutes(1), diskId: "D:");
        Assert.AreEqual(1, dOnly.Count);
        Assert.AreEqual("Alpha", dOnly[0].AppName);
        Assert.AreEqual(300, dOnly[0].ReadBytes);
        Assert.AreEqual(30, dOnly[0].WriteBytes);

        // 空/空白盘过滤参数 = 不过滤
        Assert.AreEqual(2, store.QueryAppDiskShares(minute.AddMinutes(-1), minute.AddMinutes(1), diskId: "").Count);
        Assert.AreEqual(2, store.QueryAppDiskShares(minute.AddMinutes(-1), minute.AddMinutes(1), diskId: "   ").Count);

        // 不存在的盘 = 空集
        Assert.AreEqual(0, store.QueryAppDiskShares(minute.AddMinutes(-1), minute.AddMinutes(1), diskId: "Z:").Count);
    }

    [TestMethod]
    public void QueryAppDiskShares_WhenDisposedAfterAvailabilityCheck_DegradesWithoutLoggingConnectionRace()
    {
        var loggedSources = new List<string>();
        var store = new HistoryStore(_tempDir, (_, source) => loggedSources.Add(source));
        store.BeforeHistoryStoreLockForTesting = store.Dispose;

        var rows = store.QueryAppDiskShares(
            new DateTime(2026, 8, 8, 9, 0, 0),
            new DateTime(2026, 8, 8, 11, 0, 0));

        Assert.AreEqual(0, rows.Count, "连接在查询获取锁前关闭时应按数据库不可用降级");
        CollectionAssert.DoesNotContain(
            loggedSources,
            "HistoryStore.QueryAppDiskShares",
            "Dispose 竞态不应记录 ExecuteReader connection is not open 错误");
        store.Dispose();
    }

    [TestMethod]
    public void DiskHistoryQueries_WhenDisposedBeforeLock_DegradeWithoutLoggingConnectionRace()
    {
        var loggedSources = new List<string>();
        var store = new HistoryStore(_tempDir, (_, source) => loggedSources.Add(source));
        store.BeforeHistoryStoreLockForTesting = store.Dispose;

        var trend = store.QueryDiskTrendHours(
            new[] { "C:" },
            new DateTime(2026, 8, 8, 9, 0, 0),
            new DateTime(2026, 8, 8, 11, 0, 0));
        var heatmap = store.QueryDiskDayHeatmap(
            new DateTime(2026, 8, 8, 9, 0, 0),
            new DateTime(2026, 8, 8, 11, 0, 0));

        Assert.AreEqual(0, trend.Points.Count, "连接在磁盘趋势查询获取锁前关闭时应按数据库不可用降级");
        Assert.AreEqual(0, heatmap.Cells.Count, "连接在磁盘热力图查询获取锁前关闭时应按数据库不可用降级");
        CollectionAssert.DoesNotContain(
            loggedSources,
            "HistoryStore.QueryDiskTrendHours",
            "Dispose 竞态不应记录磁盘趋势 ExecuteReader connection is not open 错误");
        CollectionAssert.DoesNotContain(
            loggedSources,
            "HistoryStore.QueryDiskDayHeatmap",
            "Dispose 竞态不应记录磁盘热力图 ExecuteReader connection is not open 错误");
        store.Dispose();
    }

    // ===== Purge 使用传入 retentionDays 的 cutoff =====

    [TestMethod]
    public void PurgeOldData_UsesPassedRetentionDaysCutoff()
    {
        using var store = new HistoryStore(_tempDir);
        var oldish = DateTime.Now.AddDays(-40);
        var recent = DateTime.Now.AddDays(-1);
        store.UpsertAppDiskMinuteStats(new[]
        {
            new AppDiskMinuteStat { SessionId = 1, AppName = "Old", DiskId = "C:", MinuteStart = oldish, ReadBytes = 1, WriteBytes = 1, SampleCount = 1 },
            new AppDiskMinuteStat { SessionId = 1, AppName = "New", DiskId = "C:", MinuteStart = recent, ReadBytes = 1, WriteBytes = 1, SampleCount = 1 }
        });

        // retentionDays=90:40 天前的行应保留
        store.PurgeOldData(retentionDays: 90);
        Assert.AreEqual(2, store.QueryAppDiskShares(recent.AddDays(-60), DateTime.Now.AddDays(1)).Count,
            "90 天档位下 40 天前的数据不应被清理");

        // retentionDays=30:同一数据在 30 天档位下,40 天前的行被清理,近期行保留
        store.PurgeOldData(retentionDays: 30);
        var rows = store.QueryAppDiskShares(recent.AddDays(-60), DateTime.Now.AddDays(1));
        Assert.AreEqual(1, rows.Count, "30 天档位下 40 天前的行应被清理");
        Assert.AreEqual("New", rows[0].AppName, "近期行应保留");
    }

    [TestMethod]
    public void PurgeOldData_DoesNotTouchSmartSnapshots()
    {
        // smart_snapshots 独立 365 天保留,不因 app_disk 清理逻辑改变(与 HistoryStoreSmartTests 的隔离断言一致)。
        using var store = new HistoryStore(_tempDir);
        var old = DateTime.Now.AddDays(-100);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-100", CapturedAt = old, Transport = "NVMe", Model = "M" }
        });

        store.PurgeOldData(retentionDays: 90);

        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-100", old.AddDays(-1), old.AddDays(1)).Count,
            "PurgeOldData 不应清理 smart_snapshots(独立 365d 保留)");
    }

    // ===== 索引 =====

    [TestMethod]
    public void EnsureSchema_CreatesDiskIdIndex()
    {
        using var store = new HistoryStore(_tempDir);
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(_tempDir, "history.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*) FROM sqlite_master
            WHERE type = 'index' AND name = 'idx_app_disk_disk' AND tbl_name = 'app_disk_minute_stats';
            """;
        Assert.AreEqual(1L, (long)cmd.ExecuteScalar()!, "EnsureSchema 应创建 idx_app_disk_disk 索引");
    }

    // ===== Helpers =====

    /// <summary>
    /// 用独立连接直接统计某 session 的 app_disk_minute_stats 行(公开查询均按时间范围聚合,
    /// 无法按 session 断言主键隔离,故此处用裸 SQL 验证)。sessionId 为 null 时统计全表。
    /// </summary>
    private static (long Count, long ReadBytes, long WriteBytes, long SampleCount) QuerySessionRows(string dbDir, long? sessionId)
    {
        var builder = new SqliteConnectionStringBuilder
        {
            DataSource = Path.Combine(dbDir, "history.db"),
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false
        };
        using var conn = new SqliteConnection(builder.ToString());
        conn.Open();
        using var cmd = conn.CreateCommand();
        cmd.CommandText = """
            SELECT COUNT(*),
                   COALESCE(SUM(read_bytes), 0),
                   COALESCE(SUM(write_bytes), 0),
                   COALESCE(SUM(sample_count), 0)
            FROM app_disk_minute_stats
            WHERE @sid IS NULL OR session_id = @sid;
            """;
        cmd.Parameters.AddWithValue("@sid", (object?)sessionId ?? DBNull.Value);
        using var reader = cmd.ExecuteReader();
        if (!reader.Read()) return (0, 0, 0, 0);
        return (reader.GetInt64(0), reader.GetInt64(1), reader.GetInt64(2), reader.GetInt64(3));
    }
}
