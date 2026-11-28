using DiskIoStats.Anomaly;
using DiskIoStats.History;
using Microsoft.Data.Sqlite;

namespace DiskIoStats.Tests;

/// <summary>
/// smart_alerts 表(Phase 3)仓储单元测试:Upsert 幂等更新不重复插行、升级/恢复刷新当前 wear、
/// COALESCE 保留 notified_at、TryMarkSmartAlertsNotified、Query 生命周期重叠/序列号过滤、
/// Active 查询可区分空表与失败、Purge 同事务清理两表、EnsureSchema 幂等重跑。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class HistoryStoreSmartWearTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_SmartWear_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    private static SmartAlertRecord Alert(
        string id,
        string serial,
        int wear,
        int severity,
        SmartAlertStatus status = SmartAlertStatus.Active,
        DateTime? detectedAt = null,
        DateTime? recoveredAt = null,
        DateTime? suppressedAt = null,
        DateTime? notifiedAt = null,
        string model = "M1")
    {
        return new SmartAlertRecord
        {
            Id = id,
            PhysicalSerial = serial,
            Model = model,
            WearPercent = wear,
            Severity = severity,
            Status = status,
            DetectedAt = detectedAt ?? new DateTime(2026, 8, 1, 10, 0, 0),
            RecoveredAt = recoveredAt,
            SuppressedAt = suppressedAt,
            NotifiedAt = notifiedAt
        };
    }

    // ===== Upsert =====

    [TestMethod]
    public void TryUpsertSmartAlerts_InsertsNewRows()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);

        var ok = store.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-001", 82, (int)AnomalySeverity.Warning, detectedAt: detected)
        });
        Assert.IsTrue(ok, "首次插入应成功");

        var rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual("a1", rows[0].Id);
        Assert.AreEqual("SN-001", rows[0].PhysicalSerial);
        Assert.AreEqual(82, rows[0].WearPercent);
        Assert.AreEqual((int)AnomalySeverity.Warning, rows[0].Severity);
        Assert.AreEqual(SmartAlertStatus.Active, rows[0].Status);
        Assert.AreEqual(detected, rows[0].DetectedAt);
        Assert.IsNull(rows[0].NotifiedAt, "首次写入变化时 NotifiedAt 应保持 null");
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_SameIdUpdatesInPlace_NoDuplicateRow()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);

        store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-002", 82, (int)AnomalySeverity.Warning, detectedAt: detected) });
        // 同 id 升级:刷新 wear/severity,不重复插行
        var ok = store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-002", 96, (int)AnomalySeverity.Critical, detectedAt: detected) });
        Assert.IsTrue(ok);

        var rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(1, rows.Count, "upsert 同 id 不应重复插行");
        Assert.AreEqual(96, rows[0].WearPercent, "当前 wear 应刷新为最新值");
        Assert.AreEqual((int)AnomalySeverity.Critical, rows[0].Severity);
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_UpgradeThenRecover_RefreshesRowKeepsDetectedAt()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        var recoveredAt = new DateTime(2026, 8, 1, 12, 0, 0);

        store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-003", 82, (int)AnomalySeverity.Warning, detectedAt: detected) });
        store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-003", 96, (int)AnomalySeverity.Critical, detectedAt: detected) });
        store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-003", 79, (int)AnomalySeverity.Critical, SmartAlertStatus.Recovered, detected, recoveredAt) });

        var rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(SmartAlertStatus.Recovered, rows[0].Status);
        Assert.AreEqual(79, rows[0].WearPercent, "恢复时 wear 应刷新为当前值");
        Assert.AreEqual((int)AnomalySeverity.Critical, rows[0].Severity, "等级保持升级后的值");
        Assert.AreEqual(detected, rows[0].DetectedAt, "DetectedAt 全程不变");
        Assert.AreEqual(recoveredAt, rows[0].RecoveredAt);
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_Coalesce_PreservesNotifiedAtOnStatusUpdate()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        var notifiedAt = new DateTime(2026, 8, 1, 10, 0, 5);

        store.TryUpsertSmartAlerts(new[] { Alert("a1", "SN-004", 82, (int)AnomalySeverity.Warning, detectedAt: detected) });
        Assert.IsTrue(store.TryMarkSmartAlertsNotified(new[] { "a1" }, notifiedAt));

        // 恢复/忽略更新不得抹掉历史通知时间:NotifiedAt 为 null 的更新应保留旧值
        var ok = store.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-004", 79, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered, detected,
                recoveredAt: new DateTime(2026, 8, 1, 12, 0, 0))
        });
        Assert.IsTrue(ok);

        var rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual(SmartAlertStatus.Recovered, rows[0].Status);
        Assert.AreEqual(notifiedAt, rows[0].NotifiedAt, "COALESCE 应保留历史通知时间");

        // 显式带 NotifiedAt 的更新应覆盖
        var newer = new DateTime(2026, 8, 1, 13, 0, 0);
        store.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-004", 79, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered, detected,
                recoveredAt: new DateTime(2026, 8, 1, 12, 0, 0), notifiedAt: newer)
        });
        rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(newer, rows[0].NotifiedAt, "显式通知时间应可覆盖");
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_InvalidSeverityOrStatus_RollsBackAndReturnsFalse()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);

        // Info=0 禁止写入(表 CHECK 约束)
        Assert.IsFalse(store.TryUpsertSmartAlerts(new[] { Alert("bad-sev", "SN-005", 82, 0, detectedAt: detected) }),
            "severity=Info(0) 应被 CHECK 拒绝");
        // 非法 status
        Assert.IsFalse(store.TryUpsertSmartAlerts(new[]
        {
            Alert("bad-status", "SN-005", 82, (int)AnomalySeverity.Warning, (SmartAlertStatus)3, detected)
        }), "status=3 应被 CHECK 拒绝");

        Assert.AreEqual(0, store.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, serial: null).Count,
            "被拒绝的事务不应留下任何行");
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_EmptyList_NoOpSuccess()
    {
        using var store = new HistoryStore(_tempDir);
        Assert.IsTrue(store.TryUpsertSmartAlerts(Array.Empty<SmartAlertRecord>()), "空列表应为无操作成功");
    }

    [TestMethod]
    public void TryUpsertSmartAlerts_AfterDispose_ReturnsFalse()
    {
        var logged = new List<string>();
        var store = new HistoryStore(_tempDir, (_, source) => logged.Add(source));
        store.Dispose();

        Assert.IsFalse(store.TryUpsertSmartAlerts(new[]
        {
            Alert("a1", "SN-006", 82, (int)AnomalySeverity.Warning)
        }), "数据库不可用时写入必须返回失败,不得误判成功");
        Assert.AreEqual(1, logged.Count, "应记录一次失败日志");
    }

    // ===== TryMarkSmartAlertsNotified =====

    [TestMethod]
    public void TryMarkSmartAlertsNotified_SetsOnlyGivenIds()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        var notifiedAt = new DateTime(2026, 8, 1, 10, 0, 5);

        store.TryUpsertSmartAlerts(new[]
        {
            Alert("n1", "SN-007", 82, (int)AnomalySeverity.Warning, detectedAt: detected),
            Alert("n2", "SN-007", 82, (int)AnomalySeverity.Warning, detectedAt: detected.AddHours(1))
        });

        Assert.IsTrue(store.TryMarkSmartAlertsNotified(new[] { "n1" }, notifiedAt));
        Assert.IsTrue(store.TryMarkSmartAlertsNotified(Array.Empty<string>(), notifiedAt), "空 id 列表应为无操作成功");

        var rows = store.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual(notifiedAt, rows.First(r => r.Id == "n1").NotifiedAt, "指定 id 应被标记");
        Assert.IsNull(rows.First(r => r.Id == "n2").NotifiedAt, "未指定 id 不应被标记");
    }

    // ===== QuerySmartAlerts(生命周期重叠) =====

    [TestMethod]
    public void QuerySmartAlerts_LifecycleOverlap_KeepsAlertsRecoveredInsideRange()
    {
        using var store = new HistoryStore(_tempDir);
        var from = new DateTime(2026, 8, 10, 0, 0, 0);
        var to = new DateTime(2026, 8, 20, 0, 0, 0);

        store.TryUpsertSmartAlerts(new[]
        {
            // 区间外创建、区间内恢复 → 应返回(不消失)
            Alert("a1", "SN-A", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered,
                detectedAt: new DateTime(2026, 8, 5, 0, 0, 0),
                recoveredAt: new DateTime(2026, 8, 12, 0, 0, 0)),
            // 区间内创建、仍活跃 → 应返回
            Alert("a2", "SN-A", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Active,
                detectedAt: new DateTime(2026, 8, 12, 0, 0, 0)),
            // 区间外创建、区间外恢复 → 不应返回
            Alert("a3", "SN-A", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered,
                detectedAt: new DateTime(2026, 8, 5, 0, 0, 0),
                recoveredAt: new DateTime(2026, 8, 8, 0, 0, 0)),
            // 区间外创建(晚于 to)→ 不应返回
            Alert("a4", "SN-A", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Active,
                detectedAt: new DateTime(2026, 8, 25, 0, 0, 0)),
            // 区间内创建、区间内忽略 → 应返回
            Alert("a5", "SN-A", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Suppressed,
                detectedAt: new DateTime(2026, 8, 12, 0, 0, 0),
                suppressedAt: new DateTime(2026, 8, 15, 0, 0, 0)),
            // 其他序列号:仅序列号过滤时返回
            Alert("a6", "SN-B", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Active,
                detectedAt: new DateTime(2026, 8, 12, 0, 0, 0))
        });

        var rows = store.QuerySmartAlerts(from, to, serial: null);
        var ids = rows.Select(r => r.Id).ToHashSet();
        CollectionAssert.AreEquivalent(new[] { "a1", "a2", "a5", "a6" }, ids.ToList(),
            "区间内恢复/忽略但区间外创建的告警不得消失;未过滤时所有序列号都应返回");
        Assert.IsFalse(ids.Contains("a3"), "区间外创建且区间外结束的告警不应返回");
        Assert.IsFalse(ids.Contains("a4"), "to 之后创建的告警不应返回");

        // 序列号过滤
        var onlyA = store.QuerySmartAlerts(from, to, serial: "SN-A");
        Assert.AreEqual(3, onlyA.Count, "按序列号过滤应只返回 SN-A");
        var onlyB = store.QuerySmartAlerts(from, to, serial: "SN-B");
        Assert.AreEqual(1, onlyB.Count);
        Assert.AreEqual("a6", onlyB[0].Id);

        // 按 detected_at DESC
        Assert.IsTrue(rows[0].DetectedAt >= rows[1].DetectedAt && rows[1].DetectedAt >= rows[2].DetectedAt,
            "应按 detected_at 倒序返回");
        Assert.AreEqual(new DateTime(2026, 8, 12, 0, 0, 0), rows[0].DetectedAt);
        Assert.AreEqual(new DateTime(2026, 8, 5, 0, 0, 0), rows[3].DetectedAt);
    }

    // ===== TryQueryActiveSmartAlerts =====

    [TestMethod]
    public void TryQueryActiveSmartAlerts_EmptyTable_SuccessWithEmptyList()
    {
        using var store = new HistoryStore(_tempDir);
        Assert.IsTrue(store.TryQueryActiveSmartAlerts(out var active), "空表是查询成功,不是失败");
        Assert.AreEqual(0, active.Count);
    }

    [TestMethod]
    public void TryQueryActiveSmartAlerts_ReturnsOnlyActive()
    {
        using var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        store.TryUpsertSmartAlerts(new[]
        {
            Alert("act-1", "SN-008", 82, (int)AnomalySeverity.Warning, detectedAt: detected),
            Alert("rec-1", "SN-008", 79, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered, detected,
                recoveredAt: detected.AddHours(2)),
            Alert("sup-1", "SN-009", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Suppressed, detected,
                suppressedAt: detected.AddHours(1))
        });

        Assert.IsTrue(store.TryQueryActiveSmartAlerts(out var active));
        Assert.AreEqual(1, active.Count, "只应返回 status=Active 的行");
        Assert.AreEqual("act-1", active[0].Id);
    }

    [TestMethod]
    public void TryQueryActiveSmartAlerts_DbUnavailable_ReturnsFalseNotEmptyTable()
    {
        var store = new HistoryStore(_tempDir);
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        store.TryUpsertSmartAlerts(new[] { Alert("act-1", "SN-010", 82, (int)AnomalySeverity.Warning, detectedAt: detected) });
        store.Dispose();

        Assert.IsFalse(store.TryQueryActiveSmartAlerts(out var active), "数据库不可用必须返回失败,不得误判为空表");
        Assert.AreEqual(0, active.Count, "失败时 out 应为空列表");
    }

    // ===== PurgeSmartData(两表同事务) =====

    [TestMethod]
    public void PurgeSmartData_RemovesOldSnapshotsAndEndedAlerts_KeepsRecentAndActive()
    {
        using var store = new HistoryStore(_tempDir);
        var old = DateTime.Now.AddDays(-400);
        var recent = DateTime.Now.AddDays(-10);

        // 快照:旧 + 新
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-OLD", CapturedAt = old, Transport = "NVMe", Model = "O" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-RECENT", CapturedAt = recent, Transport = "NVMe", Model = "R" }
        });

        // 告警:旧已恢复(应清) / 新已恢复(保留) / 旧但仍 Active(永不清理,供 hydration)
        store.TryUpsertSmartAlerts(new[]
        {
            Alert("old-rec", "SN-OLD", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered,
                detectedAt: old.AddDays(-10), recoveredAt: old),
            Alert("new-rec", "SN-RECENT", 82, (int)AnomalySeverity.Warning, SmartAlertStatus.Recovered,
                detectedAt: recent.AddDays(-10), recoveredAt: recent),
            Alert("old-act", "SN-OLD", 96, (int)AnomalySeverity.Critical, SmartAlertStatus.Active,
                detectedAt: old)
        });

        var purged = store.PurgeSmartData(retentionDays: 365);
        Assert.AreEqual(2, purged, "应清理 1 条旧快照 + 1 条旧已结束告警(两表合计)");

        Assert.AreEqual(0, store.QuerySmartSnapshots("SN-OLD", old.AddDays(-1), old.AddDays(1)).Count, "旧快照应被清理");
        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-RECENT", recent.AddDays(-1), recent.AddDays(1)).Count, "近期快照应保留");

        var alerts = store.QuerySmartAlerts(DateTime.MinValue, DateTime.MaxValue, serial: null);
        var alertIds = alerts.Select(a => a.Id).ToHashSet();
        Assert.IsFalse(alertIds.Contains("old-rec"), "超期已恢复告警应被清理");
        Assert.IsTrue(alertIds.Contains("new-rec"), "保留期内恢复的告警应保留");
        Assert.IsTrue(alertIds.Contains("old-act"), "Active 告警即使超期也不得清理(hydration 去重依赖)");
    }

    // ===== EnsureSchema =====

    [TestMethod]
    public void EnsureSchema_SmartAlertsTable_IdempotentAcrossReopen()
    {
        var detected = new DateTime(2026, 8, 1, 10, 0, 0);
        using (var store = new HistoryStore(_tempDir))
        {
            Assert.IsTrue(store.TryUpsertSmartAlerts(new[]
            {
                Alert("a1", "SN-011", 82, (int)AnomalySeverity.Warning, detectedAt: detected)
            }));
        }

        // 重新打开:EnsureSchema 幂等重跑,数据保留,表与索引存在
        using (var store2 = new HistoryStore(_tempDir))
        {
            var rows = store2.QuerySmartAlerts(detected.AddDays(-1), detected.AddDays(1), serial: null);
            Assert.AreEqual(1, rows.Count, "重开数据库后告警数据应保留");
            Assert.AreEqual("a1", rows[0].Id);

            var builder = new SqliteConnectionStringBuilder
            {
                DataSource = Path.Combine(_tempDir, "history.db"),
                Mode = SqliteOpenMode.ReadWrite,
                Pooling = false
            };
            using var conn = new SqliteConnection(builder.ToString());
            conn.Open();
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'table' AND name = 'smart_alerts';
                    """;
                Assert.AreEqual(1L, (long)cmd.ExecuteScalar()!, "smart_alerts 表应存在");
            }
            using (var cmd = conn.CreateCommand())
            {
                cmd.CommandText = """
                    SELECT COUNT(*) FROM sqlite_master
                    WHERE type = 'index' AND name = 'idx_smart_alerts_serial' AND tbl_name = 'smart_alerts';
                    """;
                Assert.AreEqual(1L, (long)cmd.ExecuteScalar()!, "idx_smart_alerts_serial 索引应存在");
            }
            // 已有表结构未被破坏(抽查)
            using var checkCmd = conn.CreateCommand();
            checkCmd.CommandText = """
                SELECT COUNT(*) FROM sqlite_master
                WHERE type = 'table' AND name IN ('smart_snapshots', 'anomaly_events', 'suppression_rules', 'app_disk_minute_stats');
                """;
            Assert.AreEqual(4L, (long)checkCmd.ExecuteScalar()!, "既有业务表应原样保留");
        }
    }
}
