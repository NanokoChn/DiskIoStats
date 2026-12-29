using System.IO;
using DiskIoStats.History;
using Microsoft.Data.Sqlite;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// 对账 OS 半边(<see cref="HistoryStore.QueryOsWindowSample"/>)的单元测试:
/// 盘符集合求和、整分钟对齐、会话覆盖度与"映射不可得"三件事都必须显式暴露给调用方,
/// 否则跨会话/停机的窗口会被误读成 OS 少记。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class HistoryStoreReconcileTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Reconcile_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    private static DiskMinuteStat Row(long session, string disk, DateTime minute, long read, long write) => new()
    {
        SessionId = session,
        DiskId = disk,
        MinuteStart = minute,
        ReadBytes = read,
        WriteBytes = write,
        PeakReadBps = read,
        PeakWriteBps = write,
        AvgReadBps = read,
        AvgWriteBps = write,
        SampleCount = 60,
    };

    [TestMethod]
    public void QueryOsWindowSample_SumsEveryDriveLetterOfThePhysicalDisk()
    {
        // 一个物理盘可挂多个盘符:OS 侧必须按集合求和,否则对账会凭空"少记"。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var start = new DateTime(2026, 9, 21, 10, 1, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            Row(sid, "C:", start, 1_000, 2_000),
            Row(sid, "D:", start, 3_000, 4_000),
            Row(sid, "E:", start, 100, 100),   // 不在盘符集合内
        });
        store.EndSession();

        var s = store.QueryOsWindowSample(new[] { "C:", "D:" }, start, start.AddMinutes(5));

        Assert.IsTrue(s.Available);
        Assert.AreEqual(4_000, s.ReadBytes);
        Assert.AreEqual(6_000, s.WriteBytes);
        CollectionAssert.AreEqual(new[] { "C:", "D:" }, s.DiskIds.ToArray());
    }

    [TestMethod]
    public void QueryOsWindowSample_NormalizesTrailingSlashAndCase()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var start = new DateTime(2026, 9, 21, 10, 1, 0);
        store.UpsertDiskMinuteStats(new[] { Row(sid, "C:", start, 700, 900) });
        store.EndSession();

        var s = store.QueryOsWindowSample(new[] { "c:\\", " C: " }, start, start.AddMinutes(5));

        Assert.IsTrue(s.Available);
        Assert.AreEqual(700, s.ReadBytes, "盘符大小写与尾部分隔符差异不得让 SUM 落空");
    }

    [TestMethod]
    public void QueryOsWindowSample_AlignsWindowToWholeMinutes()
    {
        // 窗口 10:00:30 → 10:06:30:两端各 30 秒不属于任何完整分钟行,
        // 参与求和的只能是 [10:01, 10:06) 的 5 行;边界行(10:00、10:06)必须排除。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var rows = new List<DiskMinuteStat>();
        for (int i = 0; i < 7; i++)
        {
            rows.Add(Row(sid, "C:", new DateTime(2026, 9, 21, 10, i, 0), 1_000, 2_000));
        }
        store.UpsertDiskMinuteStats(rows);
        store.EndSession();

        var s = store.QueryOsWindowSample(new[] { "C:" },
            new DateTime(2026, 9, 21, 10, 0, 30), new DateTime(2026, 9, 21, 10, 6, 30));

        Assert.AreEqual(new DateTime(2026, 9, 21, 10, 1, 0), s.AlignedFrom);
        Assert.AreEqual(new DateTime(2026, 9, 21, 10, 6, 0), s.AlignedTo);
        Assert.AreEqual(300, s.AlignedSeconds);
        Assert.AreEqual(5_000, s.ReadBytes, "只统计完整落在窗口内的分钟行");
        Assert.AreEqual(10_000, s.WriteBytes);
    }

    [TestMethod]
    public void QueryOsWindowSample_WindowShorterThanOneMinute_HasNoAlignedSpan()
    {
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        store.UpsertDiskMinuteStats(new[] { Row(sid, "C:", new DateTime(2026, 9, 21, 10, 1, 0), 1, 1) });
        store.EndSession();

        var s = store.QueryOsWindowSample(new[] { "C:" },
            new DateTime(2026, 9, 21, 10, 1, 10), new DateTime(2026, 9, 21, 10, 1, 40));

        Assert.AreEqual(0, s.AlignedSeconds, "不足一分钟的窗口对账无意义,交由调用方判 SmallSample");
        Assert.AreEqual(0, s.ReadBytes);
    }

    [TestMethod]
    public void QueryOsWindowSample_IgnoreMissingRowsForIdleDisks()
    {
        // 空闲盘不落行(#23 设计):缺分钟行不等于覆盖缺口,求和照常用现有行。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var start = new DateTime(2026, 9, 21, 10, 1, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            Row(sid, "C:", start, 1_000, 2_000),
            Row(sid, "C:", start.AddMinutes(2), 1_000, 2_000),   // 10:02 缺失(该盘空闲)
        });
        store.EndSession();

        var s = store.QueryOsWindowSample(new[] { "C:" }, start, start.AddMinutes(4));

        Assert.AreEqual(2_000, s.ReadBytes, "分钟行缺失只影响求和项,不影响已有行的求和");
        Assert.AreEqual(0, s.IntersectingSessionCount, "固定历史窗口与本测试的实时会话不相交,覆盖度归零是预期");
    }

    [TestMethod]
    public void QueryOsWindowSample_ReportsSessionsIntersectingTheWindow()
    {
        // 窗口跨两个会话 = 中间停过应用 → OS 半边有缺口,必须让调用方据此"不判定"。
        using var store = new HistoryStore(_tempDir);
        var first = store.BeginSession();
        Thread.Sleep(1_100);   // started_at/ended_at 只到秒,不留间隔会退化成零时长会话(overlap=0 不计入)
        store.EndSession();
        var second = store.BeginSession();   // 保持未闭合:ended_at IS NULL
        Assert.IsTrue(first != second && first > 0 && second > 0);

        // 会话起止只能由 BeginSession/EndSession 按真实时钟写入,故窗口取"现在往前 30 分钟、
        // 右端落在未来"才能把未闭合的第二个会话也数进来。
        // 精确的覆盖算术在 HistoryViewModel 的对账纯函数里用固定输入测(见 HistoryReconcileTests)。
        var to = DateTime.Now.AddMinutes(5);
        var s = store.QueryOsWindowSample(new[] { "C:" }, DateTime.Now.AddMinutes(-30), to);

        Assert.AreEqual(2, s.IntersectingSessionCount, "已结束会话与未闭合会话都要被数出来");
        Assert.IsTrue(s.CoveredSeconds > 250,
            $"覆盖秒数应为两个相交会话的 overlap 之和(未闭合会话按窗口右端截断),实得 {s.CoveredSeconds:F0}");
    }

    [TestMethod]
    public void QueryOsWindowSample_OpenSession_CoversToWindowEnd()
    {
        using var store = new HistoryStore(_tempDir);
        store.BeginSession();   // 不 EndSession:当前会话仍在运行

        // 会话起点 = 现在(BeginSession 时刻),窗口右端落在未来才能把这段未闭合会话数进来。
        var from = DateTime.Now.AddMinutes(-5);
        var to = DateTime.Now.AddMinutes(10);
        var s = store.QueryOsWindowSample(new[] { "C:" }, from, to);

        Assert.AreEqual(1, s.IntersectingSessionCount);
        Assert.IsTrue(s.CoveredSeconds > 500,
            $"ended_at 为 NULL 的会话应按窗口右端截断计入,实得 {s.CoveredSeconds:F0} 秒");
    }

    [TestMethod]
    public void QueryOsWindowSample_NoDriveMapping_IsNotAvailable()
    {
        using var store = new HistoryStore(_tempDir);
        var from = new DateTime(2026, 9, 21, 10, 0, 0);

        foreach (var ids in new[] { Array.Empty<string>(), new[] { "  " } })
        {
            var s = store.QueryOsWindowSample(ids, from, from.AddMinutes(30));
            Assert.IsFalse(s.Available, "盘符映射不可得时不得当成 OS 侧 0 字节");
            Assert.AreEqual(0, s.ReadBytes);
        }
    }

    [TestMethod]
    public void QueryOsWindowSample_InvalidLogicalDrivesJson_YieldsNoMapping()
    {
        // ParseLogicalDrives 对非法 JSON 返回空表 = "OS 对照不可用",不得硬塞默认盘符。
        Assert.AreEqual(0, HistoryStore.ParseLogicalDrives("{not json}").Count);
        using var store = new HistoryStore(_tempDir);
        var from = new DateTime(2026, 9, 21, 10, 0, 0);

        var s = store.QueryOsWindowSample(HistoryStore.ParseLogicalDrives("{not json}"), from, from.AddMinutes(30));

        Assert.IsFalse(s.Available);
    }
    // ===== M-12:写入规范化与历史未规范化 disk_id 行的查询兼容 =====

    /// <summary>绕过 UpsertDiskMinuteStats 的规范化,直接按历史原样写入 disk_minute_stats 行。</summary>
    private static void InsertRawDiskMinuteRows(
        string dbPath,
        params (long SessionId, string DiskId, DateTime MinuteStart, long Read, long Write)[] rows)
    {
        using var conn = new SqliteConnection($"Data Source={dbPath};Pooling=False");
        conn.Open();
        foreach (var r in rows)
        {
            using var cmd = conn.CreateCommand();
            cmd.CommandText = """
                INSERT INTO disk_minute_stats
                    (session_id, disk_id, minute_start, read_bytes, write_bytes,
                     peak_read_bps, peak_write_bps, avg_read_bps, avg_write_bps, sample_count)
                VALUES
                    (@sid, @disk, @minute, @rb, @wb, @rb, @wb, @rb, @wb, 1);
                """;
            cmd.Parameters.AddWithValue("@sid", r.SessionId);
            cmd.Parameters.AddWithValue("@disk", r.DiskId);
            cmd.Parameters.AddWithValue("@minute", r.MinuteStart.ToString("yyyy-MM-ddTHH:mm:ss"));
            cmd.Parameters.AddWithValue("@rb", r.Read);
            cmd.Parameters.AddWithValue("@wb", r.Write);
            cmd.ExecuteNonQuery();
        }
    }

    [TestMethod]
    public void UpsertDiskMinuteStats_NormalizesDriveLetterBeforeWriting()
    {
        // M-12:新写入的盘符统一规范化为 "C:" 形态;非盘符标识(如 "应用")规范化后保持原样。
        using var store = new HistoryStore(_tempDir);
        var sid = store.BeginSession();
        var start = new DateTime(2026, 9, 21, 10, 1, 0);
        store.UpsertDiskMinuteStats(new[]
        {
            Row(sid, "c:\\", start, 100, 200),
            Row(sid, "应用", start, 1, 2),
        });
        store.EndSession();

        var summaries = store.QueryDiskSessionSummaries(sid);
        Assert.IsTrue(summaries.Any(s => s.DiskId == "C:"), "盘符写入前应规范化为 C:");
        Assert.IsTrue(summaries.Any(s => s.DiskId == "应用"), "非盘符标识不得被规范化破坏");
    }

    [TestMethod]
    public void QueryOsWindowSample_AndTrendHours_MatchLegacyDiskIdRows()
    {
        // M-12:历史库可能存有未规范化的 "C:\" 与 "c:" 行,查询侧必须在 SQL 内按同一规则
        // (去空白/去尾部斜杠/转大写)归一后再匹配,两种旧写法都要命中求和,不能漏算。
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 9, 21, 10, 1, 0);
        InsertRawDiskMinuteRows(
            Path.Combine(_tempDir, "history.db"),
            (0, "C:\\", minute, 1_000, 2_000),
            (0, "c:", minute, 3_000, 4_000),
            (0, "D:", minute, 500, 500));

        var sample = store.QueryOsWindowSample(new[] { "C:" }, minute, minute.AddMinutes(5));
        Assert.IsTrue(sample.Available);
        Assert.AreEqual(4_000, sample.ReadBytes, "历史 \"C:\\\" 与 \"c:\" 行都要命中求和");
        Assert.AreEqual(6_000, sample.WriteBytes);

        var trend = store.QueryDiskTrendHours(new[] { "C:" }, minute, minute.AddMinutes(5));
        var point = trend.Points.Single();
        Assert.AreEqual(4_000L, point.ReadBytes);
        Assert.AreEqual(6_000L, point.WriteBytes);
    }

    [TestMethod]
    public void QueryDiskMinuteTrend_NormalizesDiskIdAndMatchesLegacyTrailingSlashRows()
    {
        // M-7:QueryDiskMinuteTrend 与写侧/其他查询同规则归一,历史 "c:\" 行与规范 "C:" 行
        // 均能按任意大小写/尾斜杠写法查回。
        using var store = new HistoryStore(_tempDir);
        var minute = new DateTime(2026, 9, 21, 10, 1, 0);
        InsertRawDiskMinuteRows(
            Path.Combine(_tempDir, "history.db"),
            (5, "c:\\", minute, 1_000, 2_000),
            (5, "C:", minute.AddMinutes(1), 3_000, 4_000));

        var byLowerWithSlash = store.QueryDiskMinuteTrend(5, "c:\\");
        Assert.AreEqual(2, byLowerWithSlash.Count, "小写带尾斜杠查询应命中历史 \"c:\\\" 与规范 \"C:\" 两行");
        Assert.AreEqual(1_000L, byLowerWithSlash[0].ReadBytes);
        Assert.AreEqual(3_000L, byLowerWithSlash[1].ReadBytes);

        var byCanonical = store.QueryDiskMinuteTrend(5, "C:");
        Assert.AreEqual(2, byCanonical.Count, "规范 \"C:\" 查询应兼容历史 \"c:\\\" 行");
        Assert.AreEqual(1_000L, byCanonical[0].ReadBytes);
        Assert.AreEqual(3_000L, byCanonical[1].ReadBytes);
    }

    // ===== io_reconciliation 表:建表、幂等覆盖、状态往返、随 SMART 一起清理 =====

    private static ReconciliationRecord Rec(string serial, DateTime from, DateTime to,
                                            ReconcileState state, double? writeRatio = null) => new()
    {
        PhysicalSerial = serial,
        WindowFrom = from,
        WindowTo = to,
        DiskIds = """["C:"]""",
        Transport = "NVMe",
        State = state,
        WindowSeconds = (to - from).TotalSeconds,
        CoveredSeconds = (to - from).TotalSeconds,
        QuantizationBytes = 512_000,
        OsReadBytes = 1_000,
        OsWriteBytes = 2_000,
        WriteRatio = writeRatio,
        ComputedAt = new DateTime(2026, 9, 21, 12, 0, 0),
    };

    [TestMethod]
    public void IoReconciliation_SurvivesReopen_AndExistingDataStaysReadable()
    {
        // 新表走 CREATE TABLE IF NOT EXISTS:老库(有 SMART 快照与分钟行)重开时必须补建表,
        // 且既有数据一行都不能动(已有表 schema 是仓库级禁区)。
        var captured = new DateTime(2026, 9, 20, 10, 0, 0);
        using (var first = new HistoryStore(_tempDir))
        {
            var sid = first.BeginSession();
            first.UpsertDiskMinuteStats(new[] { Row(sid, "C:", captured, 10, 20) });
            first.UpsertSmartSnapshots(new[] { SnapRecord(captured) });
            first.EndSession();
        }

        using var second = new HistoryStore(_tempDir);
        Assert.AreEqual(1, second.QuerySmartSnapshots("SN-NVME", captured.AddHours(-1), captured.AddHours(1)).Count,
            "重开不得影响既有 SMART 快照");
        Assert.IsTrue(second.TryUpsertReconciliations(new[]
        {
            Rec("SN-NVME", captured, captured.AddHours(1), ReconcileState.WithinTolerance, 1.01),
        }));
        var rows = second.QueryReconciliations("SN-NVME");
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(ReconcileState.WithinTolerance, rows[0].State);
    }

    private static SmartSnapshotRecord SnapRecord(DateTime at) => new()
    {
        PhysicalSerial = "SN-NVME",
        CapturedAt = at,
        TotalBytesRead = 1,
        TotalBytesWritten = 2,
        Transport = "NVMe",
        Model = "Colorful CN600",
        LogicalDrives = """["C:"]""",
    };

    [TestMethod]
    public void UpsertReconciliations_SameWindowOverwritesNotAccumulates()
    {
        using var store = new HistoryStore(_tempDir);
        var from = new DateTime(2026, 9, 20, 10, 0, 0);
        var to = from.AddHours(1);

        Assert.IsTrue(store.TryUpsertReconciliations(new[] { Rec("SN-1", from, to, ReconcileState.OsUnderReports, 0.4) }));
        Assert.IsTrue(store.TryUpsertReconciliations(new[] { Rec("SN-1", from, to, ReconcileState.WithinTolerance, 1.0) }));

        var rows = store.QueryReconciliations("SN-1");
        Assert.AreEqual(1, rows.Count, "对账是派生数据,同窗口重算应覆盖");
        Assert.AreEqual(ReconcileState.WithinTolerance, rows[0].State);
        Assert.AreEqual(1.0, rows[0].WriteRatio!.Value, 6);
        Assert.AreEqual(2_000, rows[0].OsWriteBytes, "覆盖而非累加:OS 侧字节不得翻倍");
    }

    [TestMethod]
    public void UpsertReconciliations_EmptyListIsSuccess()
    {
        using var store = new HistoryStore(_tempDir);
        Assert.IsTrue(store.TryUpsertReconciliations(Array.Empty<ReconciliationRecord>()));
    }

    [TestMethod]
    public void QueryReconciliations_RoundTripsEveryStateAndNullables()
    {
        using var store = new HistoryStore(_tempDir);
        var baseTime = new DateTime(2026, 9, 1, 6, 0, 0);
        var expected = new List<ReconciliationRecord>();
        foreach (ReconcileState state in Enum.GetValues<ReconcileState>())
        {
            var from = baseTime.AddHours((int)state);
            var record = Rec("SN-ALL", from, from.AddHours(1), state);
            // 设备侧不可用的状态:两侧字节与比值都必须是 NULL,而不是 0。
            if (state is ReconcileState.NoDeviceCounter or ReconcileState.NeedsUnitCalibration)
            {
                record.QuantizationBytes = 0;
            }
            expected.Add(record);
        }
        Assert.IsTrue(store.TryUpsertReconciliations(expected));

        var rows = store.QueryReconciliations("SN-ALL");

        Assert.AreEqual(expected.Count, rows.Count);
        CollectionAssert.AreEqual(
                expected.Select(x => (int)x.State).ToList(),
                rows.Select(x => (int)x.State).ToList(),
                "state 的整数编码是落库契约,顺序不得变化;查询按 window_to 升序");
        Assert.IsTrue(rows.All(x => x.DeviceReadBytes is null && x.DeviceWriteBytes is null));
        Assert.IsTrue(rows.All(x => x.ReadRatio is null));
        Assert.AreEqual("""["C:"]""", rows[0].DiskIds);
        Assert.AreEqual(1_000, rows[0].OsReadBytes);
    }

    [TestMethod]
    public void QueryReconciliations_FiltersByWindowRightEdge()
    {
        using var store = new HistoryStore(_tempDir);
        var from = new DateTime(2026, 9, 10, 0, 0, 0);
        Assert.IsTrue(store.TryUpsertReconciliations(new[]
        {
            Rec("SN-1", from, from.AddHours(1), ReconcileState.WithinTolerance),
            Rec("SN-1", from.AddDays(1), from.AddDays(1).AddHours(1), ReconcileState.WithinTolerance),
            Rec("SN-2", from, from.AddHours(1), ReconcileState.WithinTolerance),
        }));

        Assert.AreEqual(1, store.QueryReconciliations("SN-1", from, from.AddHours(2)).Count,
            "时间过滤作用在窗口右端 window_to");
        Assert.AreEqual(3, store.QueryReconciliations(null).Count, "serial 传 null = 全部盘");
        Assert.AreEqual(2, store.QueryReconciliations("SN-1").Count);
    }

    private static DateTime NowAtWholeSecond()
    {
        var n = DateTime.Now;
        return new DateTime(n.Year, n.Month, n.Day, n.Hour, n.Minute, n.Second);
    }

    [TestMethod]
    public void PurgeSmartData_AlsoDropsExpiredReconciliationWindows()
    {
        using var store = new HistoryStore(_tempDir);
        // captured_at/window_* 都是秒级存储(FormatDateTime),用整秒时刻比对才有意义。
        var now = NowAtWholeSecond();
        var expired = now.AddDays(-400);
        var fresh = now.AddDays(-1);
        Assert.IsTrue(store.TryUpsertReconciliations(new[]
        {
            Rec("SN-1", expired, expired.AddHours(1), ReconcileState.WithinTolerance),
            Rec("SN-1", fresh, fresh.AddHours(1), ReconcileState.WithinTolerance),
        }));

        Assert.AreEqual(1, store.PurgeSmartData(365), "对账结果与 SMART 同生命周期(365 天)");
        var left = store.QueryReconciliations("SN-1");
        Assert.AreEqual(1, left.Count);
        Assert.AreEqual(fresh, left[0].WindowFrom);
    }
}
