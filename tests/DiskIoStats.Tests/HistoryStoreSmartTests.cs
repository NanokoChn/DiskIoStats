using System.IO;
using DiskIoStats.History;
using Microsoft.VisualStudio.TestTools.UnitTesting;

namespace DiskIoStats.Tests;

/// <summary>
/// smart_snapshots 表的单元测试:upsert 幂等覆盖、按盘+时间范围查询、
/// 独立保留策略 PurgeSmartData(365d) 与 PurgeOldData 的交叉行为。
/// 依赖 HistoryStoreTests.AssemblyInit 已注册 SQLitePCL native provider。
/// </summary>
[TestClass]
public class HistoryStoreSmartTests
{
    private string _tempDir = string.Empty;

    [TestInitialize]
    public void Setup()
    {
        _tempDir = Path.Combine(Path.GetTempPath(), "DiskIoStats_Smart_Test_" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_tempDir);
    }

    [TestCleanup]
    public void Cleanup()
    {
        try { Directory.Delete(_tempDir, recursive: true); } catch { /* 忽略 */ }
    }

    // ===== Upsert 幂等覆盖 =====

    [TestMethod]
    public void UpsertSmartSnapshots_InsertsNewRows()
    {
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-001", CapturedAt = captured,
                PowerOnHours = 1000, WearPercent = 5,
                TotalBytesWritten = 1024L * 1024 * 100, TotalBytesRead = 1024L * 1024 * 200,
                Transport = "NVMe", Model = "Samsung 980", LogicalDrives = "[\"C:\"]"
            }
        });

        var rows = store.QuerySmartSnapshots("SN-001", captured.AddMinutes(-1), captured.AddMinutes(1));
        Assert.AreEqual(1, rows.Count);
        Assert.AreEqual("SN-001", rows[0].PhysicalSerial);
        Assert.AreEqual(1000, rows[0].PowerOnHours);
        Assert.AreEqual(5, rows[0].WearPercent);
        Assert.AreEqual("NVMe", rows[0].Transport);
    }

    [TestMethod]
    public void UpsertSmartSnapshots_SameKeyOverwritesNotAccumulates()
    {
        // SMART 是累计值快照,同 (serial, captured_at) 应覆盖而非累加。
        // 这与 disk_minute_stats 的累加语义不同,是关键区别。
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 10, 0, 0);

        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-002", CapturedAt = captured,
                PowerOnHours = 1000, WearPercent = 5,
                TotalBytesWritten = 100, TotalBytesRead = 200,
                Transport = "NVMe", Model = "M1"
            }
        });
        // 同时间戳再次写入(模拟重试/重复采集),应覆盖
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-002", CapturedAt = captured,
                PowerOnHours = 1001, WearPercent = 6,
                TotalBytesWritten = 150, TotalBytesRead = 250,
                Transport = "NVMe", Model = "M1"
            }
        });

        var rows = store.QuerySmartSnapshots("SN-002", captured.AddMinutes(-1), captured.AddMinutes(1));
        Assert.AreEqual(1, rows.Count, "同 (serial, captured_at) 应覆盖,不产生重复行");
        Assert.AreEqual(1001, rows[0].PowerOnHours, "应取覆盖后的值");
        Assert.AreEqual(150, rows[0].TotalBytesWritten);
        Assert.AreEqual(6, rows[0].WearPercent);
    }

    [TestMethod]
    public void UpsertSmartSnapshots_BatchInsertsMultipleDisks()
    {
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 11, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = captured, Transport = "NVMe", Model = "A" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-B", CapturedAt = captured, Transport = "SATA", Model = "B" }
        });

        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-A", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-B", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
    }

    [TestMethod]
    public void UpsertSmartSnapshots_NullAttributes_PreservedAsNull()
    {
        // HDD 无 WearPercent,读取失败时所有值都为 null + Error 非空。
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 12, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord
            {
                PhysicalSerial = "SN-HDD", CapturedAt = captured,
                PowerOnHours = null, WearPercent = null,
                TotalBytesWritten = null, TotalBytesRead = null,
                Transport = "SATA", Model = "WD Blue",
                Error = "SMART read failed"
            }
        });

        var rows = store.QuerySmartSnapshots("SN-HDD", captured.AddMinutes(-1), captured.AddMinutes(1));
        Assert.AreEqual(1, rows.Count);
        Assert.IsNull(rows[0].PowerOnHours);
        Assert.IsNull(rows[0].WearPercent);
        Assert.IsNull(rows[0].TotalBytesWritten);
        Assert.AreEqual("SMART read failed", rows[0].Error);
    }

    [TestMethod]
    public void UpsertSmartSnapshots_EmptyList_DoesNothing()
    {
        using var store = new HistoryStore(_tempDir);
        store.UpsertSmartSnapshots(Array.Empty<SmartSnapshotRecord>());
        // 不抛异常即可
        Assert.AreEqual(0, store.QuerySmartSnapshots("any", DateTime.MinValue, DateTime.MaxValue).Count);
    }

    // ===== 查询 =====

    [TestMethod]
    public void QuerySmartSnapshots_FiltersByTimeRange()
    {
        using var store = new HistoryStore(_tempDir);
        var t1 = new DateTime(2026, 8, 1, 10, 0, 0);
        var t2 = new DateTime(2026, 8, 5, 10, 0, 0);
        var t3 = new DateTime(2026, 8, 8, 10, 0, 0);

        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-X", CapturedAt = t1, Transport = "NVMe", Model = "X" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-X", CapturedAt = t2, Transport = "NVMe", Model = "X" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-X", CapturedAt = t3, Transport = "NVMe", Model = "X" }
        });

        // 查询 [t2, t3],应返回 2 条(t2, t3),不包含 t1
        var rows = store.QuerySmartSnapshots("SN-X", t2, t3);
        Assert.AreEqual(2, rows.Count);
        Assert.AreEqual(t2, rows[0].CapturedAt, "应按 captured_at 升序");
        Assert.AreEqual(t3, rows[1].CapturedAt);
    }

    [TestMethod]
    public void QuerySmartSnapshots_OnlyReturnsMatchingSerial()
    {
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = captured, Transport = "NVMe", Model = "A" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-B", CapturedAt = captured, Transport = "NVMe", Model = "B" }
        });

        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-A", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
        Assert.AreEqual(0, store.QuerySmartSnapshots("SN-Z", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
    }

    [TestMethod]
    public void QuerySmartSnapshots_EmptySerial_ReturnsEmpty()
    {
        using var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = captured, Transport = "NVMe", Model = "A" }
        });

        Assert.AreEqual(0, store.QuerySmartSnapshots("", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
        Assert.AreEqual(0, store.QuerySmartSnapshots("   ", captured.AddMinutes(-1), captured.AddMinutes(1)).Count);
    }

    [TestMethod]
    public void QuerySmartSnapshots_ThrowOnError_AfterDispose_Throws()
    {
        // M-13:库不可用时 throwOnError=true 必须抛出,与其余支持该参数的查询语义一致。
        var store = new HistoryStore(_tempDir);
        var captured = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = captured, Transport = "NVMe", Model = "A" }
        });
        store.Dispose();

        Assert.ThrowsException<InvalidOperationException>(() =>
                store.QuerySmartSnapshots("SN-A", captured.AddMinutes(-1), captured.AddMinutes(1), throwOnError: true),
            "库不可用且 throwOnError=true 时应抛出 InvalidOperationException");
        Assert.AreEqual(0,
            store.QuerySmartSnapshots("SN-A", captured.AddMinutes(-1), captured.AddMinutes(1)).Count,
            "throwOnError=false 仍按空集降级");
        store.Dispose();
    }

    [TestMethod]
    public void ListSmartSerials_ReturnsDistinctSorted()
    {
        using var store = new HistoryStore(_tempDir);
        var t = new DateTime(2026, 8, 8, 10, 0, 0);
        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-Z", CapturedAt = t, Transport = "NVMe", Model = "Z" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-A", CapturedAt = t, Transport = "NVMe", Model = "A" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-Z", CapturedAt = t.AddHours(1), Transport = "NVMe", Model = "Z" }
        });

        var serials = store.ListSmartSerials();
        CollectionAssert.AreEqual(new[] { "SN-A", "SN-Z" }, serials, "应去重并按字母序返回");
    }

    // ===== 保留策略 =====

    [TestMethod]
    public void PurgeSmartData_RemovesOldSnapshots_KeepsRecent()
    {
        using var store = new HistoryStore(_tempDir);
        var old = DateTime.Now.AddDays(-400); // 超过 365 天
        var recent = DateTime.Now.AddDays(-10);

        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-OLD", CapturedAt = old, Transport = "NVMe", Model = "O" },
            new SmartSnapshotRecord { PhysicalSerial = "SN-NEW", CapturedAt = recent, Transport = "NVMe", Model = "N" }
        });

        var purged = store.PurgeSmartData(retentionDays: 365);
        Assert.AreEqual(1, purged, "应清理 1 条超过 365 天的快照");

        Assert.AreEqual(0, store.QuerySmartSnapshots("SN-OLD", old.AddDays(-1), old.AddDays(1)).Count, "旧快照应被清理");
        Assert.AreEqual(1, store.QuerySmartSnapshots("SN-NEW", recent.AddDays(-1), recent.AddDays(1)).Count, "近期快照应保留");
    }

    [TestMethod]
    public void PurgeOldData_DoesNotPurgeSmartSnapshots()
    {
        // PurgeOldData(90d) 不应触碰 smart_snapshots(独立 365d 保留)。
        // 这是关键隔离性:90 天清理不应误删仍需保留 365 天的 SMART 历史。
        using var store = new HistoryStore(_tempDir);
        var old = DateTime.Now.AddDays(-100); // 超过 90 天但未超过 365 天

        store.UpsertSmartSnapshots(new[]
        {
            new SmartSnapshotRecord { PhysicalSerial = "SN-100", CapturedAt = old, Transport = "NVMe", Model = "M" }
        });

        store.PurgeOldData(retentionDays: 90);

        var rows = store.QuerySmartSnapshots("SN-100", old.AddDays(-1), old.AddDays(1));
        Assert.AreEqual(1, rows.Count, "PurgeOldData(90d) 不应清理 smart_snapshots(独立 365d 保留)");
    }

    [TestMethod]
    public void PurgeOldData_RemovesOldDiskMinuteStats()
    {
        // disk_minute_stats 90 天保留(Phase 2 定义 app_disk_minute_stats 的清理,不在 Phase 1 范围)。
        using var store = new HistoryStore(_tempDir);
        var old = DateTime.Now.AddDays(-100);
        var recent = DateTime.Now.AddDays(-1);

        var sid = store.BeginSession();
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = old, ReadBytes = 1, WriteBytes = 1 }
        });
        store.UpsertDiskMinuteStats(new[]
        {
            new DiskMinuteStat { SessionId = sid, DiskId = "C:", MinuteStart = recent, ReadBytes = 1, WriteBytes = 1 }
        });

        var purged = store.PurgeOldData(retentionDays: 90);
        Assert.IsTrue(purged >= 1, "应至少清理 1 条旧 disk_minute_stats");
    }
}
